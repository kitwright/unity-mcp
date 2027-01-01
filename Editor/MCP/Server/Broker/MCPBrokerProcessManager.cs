// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace KitWright.Editor.MCP.Server
{
    [InitializeOnLoad]
    internal static class MCPBrokerProcessManager
    {
        // Both waits are off the editor thread and end as soon as they can: the limits only have to outlast a
        // machine out of CPU and memory, where the compile, about a second otherwise, took over 40.
        private const int CompileTimeoutMs = 120000;
        private const int StartTimeoutMs = 30000;
        private const int StartProbeDelayMs = 125;
        private const int ProbeTimeoutMs = 500;
        // A live broker on a loaded machine can take seconds to answer, and replacing it cuts the calls it holds.
        private static readonly int[] PatientProbeTimeoutsMs = { ProbeTimeoutMs, 1500, 3000 };
        private static readonly object Gate = new object();
        private static readonly string ProjectRoot;
        private static readonly string RuntimeDirectory;
        private static MCPBrokerRuntimePaths _defaultPaths;

        // The asset database cannot be queried from the static constructor, so the broker
        // source path is resolved on first real use and cached only once it is found.
        private static MCPBrokerRuntimePaths DefaultPaths
        {
            get
            {
                if (_defaultPaths == null || string.IsNullOrEmpty(_defaultPaths.SourcePath))
                {
                    _defaultPaths = new MCPBrokerRuntimePaths(
                        Path.Combine(RuntimeDirectory, "broker.pid"),
                        RuntimeDirectory,
                        ResolveBrokerSourcePath(ProjectRoot));
                }

                return _defaultPaths;
            }
        }

        public static string LastError { get; private set; }

        static MCPBrokerProcessManager()
        {
            ProjectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Directory.GetCurrentDirectory();
            RuntimeDirectory = Path.Combine(ProjectRoot, "Library", "KitWrightMcp", "Broker");

            EditorApplication.quitting += StopOnQuit;
        }

        public static Task<BrokerConnectionInfo> ConnectAsync(int port, string monoPathOverride)
        {
            return ConnectAsync(port, monoPathOverride, DefaultPaths);
        }

        /// <summary>
        /// The broker to attach to, started if needed; null when none can be had. The probe that found it is from
        /// before the await resumed, up to a tick ago after a reload: one that has gone since is started again, and
        /// one still there is not asked a second time on the editor thread.
        /// </summary>
        internal static async Task<BrokerConnectionInfo> ConnectAsync(
            int port, string monoPathOverride, MCPBrokerRuntimePaths paths)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!await EnsureRunningAsync(port, monoPathOverride, paths).ConfigureAwait(true))
                    break;

                if (TryReadState(paths.PidFilePath, out var state) && state.Port == port &&
                    (IsBrokerProcess(state) || TryProbeBroker(port, state.Token, out var health) && health.Pid == state.Pid))
                {
                    return new BrokerConnectionInfo { Pid = state.Pid, Port = state.Port, Token = state.Token };
                }
            }

            return null;
        }

        /// <summary>
        /// Spawns the broker if needed, then waits for its health probe off the editor thread: a
        /// blocking sleep would freeze the editor UI, including the Connect button's own progress indicator.
        /// </summary>
        internal static async Task<bool> EnsureRunningAsync(
            int port, string monoPathOverride, MCPBrokerRuntimePaths paths)
        {
            // The first launch after an install or upgrade compiles the broker. Off the editor thread, which it
            // would freeze, and before SpawnBroker stops an older broker: until then that one holds its clients'
            // calls. The await returns to the editor thread, which SpawnBroker still needs; the synchronous
            // EnsureRunning below enters through Task.Run precisely so that return has no blocked thread to wait for.
            LastError = null;
            var mono = ResolveMono(monoPathOverride);
            // After a reload the broker is normally still up, and asking it here spares the editor thread the ~10 ms
            // SpawnBroker would block on the same question. A silent one is left to SpawnBroker and its patient probes.
            var (answering, brokerExe) = await Task.Run(() =>
                IsAnsweringOn(port, paths) ? (true, (string)null)
                : (false, string.IsNullOrEmpty(mono) ? null : EnsureBrokerExe(paths, mono))).ConfigureAwait(true);
            if (answering)
                return true;

            var outcome = SpawnBroker(port, mono, brokerExe, paths, out var process, out var token);
            if (outcome != BrokerSpawn.Spawned)
                return outcome == BrokerSpawn.AlreadyRunning;

            var pid = process.Id;
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < StartTimeoutMs && !process.HasExited)
            {
                if (TryProbeBroker(port, token, out var health) && health.Pid == pid)
                {
                    Debug.Log("[KitWright MCP Server] Broker started (pid=" + pid + ", port=" + port + ").");
                    return true;
                }

                await Task.Delay(StartProbeDelayMs).ConfigureAwait(false);
            }

            LastError = process.HasExited
                ? "Broker process exited with code " + process.ExitCode + ". See " + Path.Combine(paths.CacheDirectory,
                    "broker-" + ProjectIdentity.PinFromProjectPath(ProjectRoot) + ".log")
                : "Broker process started but did not pass health checks.";
            Debug.LogWarning("[KitWright MCP Server] " + LastError);
            lock (Gate)
            {
                KillVerifiedProcess(pid);
                DeletePidFile(paths.PidFilePath);
            }
            return false;
        }

        /// <summary>Synchronous wrapper for callers that cannot await (tests).</summary>
        internal static bool EnsureRunning(int port, string monoPathOverride, MCPBrokerRuntimePaths paths)
        {
            // Task.Run so the async method runs with no synchronization context: any await
            // inside that wanted the editor thread back would deadlock against this
            // GetResult(), which already owns it. Mono is resolved here because that lookup
            // is the one part that needs editor APIs.
            var mono = ResolveMono(monoPathOverride);
            return Task.Run(() => EnsureRunningAsync(port, mono, paths)).GetAwaiter().GetResult();
        }

        private static bool IsAnsweringOn(int port, MCPBrokerRuntimePaths paths)
        {
            lock (Gate)
            {
                return TryReadState(paths.PidFilePath, out var state) && state.Port == port &&
                       TryProbeBroker(port, state.Token, out var health) && health.Pid == state.Pid;
            }
        }

        private enum BrokerSpawn { AlreadyRunning, Spawned, Failed }

        private static BrokerSpawn SpawnBroker(int port, string mono, string brokerExe, MCPBrokerRuntimePaths paths,
            out Process process, out string token)
        {
            process = null;
            token = null;

            lock (Gate)
            {
                if (TryReadState(paths.PidFilePath, out var existing))
                {
                    if (existing.Port == port && IsAnswering(existing))
                    {
                        LastError = null;
                        return BrokerSpawn.AlreadyRunning;
                    }

                    // Ours, but on the wrong port (the setting changed), of another protocol (package upgrade)
                    // or hung: replace it, on the same port when that is the one asked for.
                    if (!TryStopRecorded(existing))
                    {
                        LastError = "The previous broker (pid " + existing.Pid + ") could not be stopped.";
                        return BrokerSpawn.Failed;
                    }

                    DeletePidFile(paths.PidFilePath);
                }

                if (IsTcpPortOpen(port))
                {
                    LastError = existing != null && existing.Port == port
                        ? "Port is already in use, but it is not a verified KitWright broker."
                        : "Port is already in use by another process.";
                    return BrokerSpawn.Failed;
                }

                if (string.IsNullOrEmpty(mono))
                {
                    LastError = "Unity-bundled Mono runtime was not found.";
                    Debug.LogWarning("[KitWright MCP Server] " + LastError);
                    return BrokerSpawn.Failed;
                }

                if (string.IsNullOrEmpty(brokerExe))
                {
                    LastError = LastError ?? "Broker executable could not be prepared.";
                    Debug.LogWarning("[KitWright MCP Server] " + LastError);
                    return BrokerSpawn.Failed;
                }

                var spawnToken = Guid.NewGuid().ToString("N");
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = mono,
                        Arguments = BuildSpawnArguments(brokerExe, port,
                            ProjectIdentity.PinFromProjectPath(ApplicationPaths.ProjectRoot)),
                        // A process's working directory cannot be deleted on Windows, and this one outlives a
                        // crashed Editor: not inside the Library folder its user may be about to delete.
                        WorkingDirectory = Path.GetTempPath(),
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    // Not an argument: every user of the machine can list those.
                    startInfo.EnvironmentVariables[TokenVariable] = spawnToken;
                    process = Process.Start(startInfo);
                    if (process == null)
                    {
                        LastError = "Failed to start broker process.";
                        return BrokerSpawn.Failed;
                    }
                }
                catch (Exception ex)
                {
                    LastError = "Failed to start broker process: " + ex.Message;
                    Debug.LogError("[KitWright MCP Server] " + LastError);
                    return BrokerSpawn.Failed;
                }

                var state = new BrokerProcessState
                {
                    Pid = process.Id,
                    Port = port,
                    Token = spawnToken,
                    Protocol = MCPBrokerProtocol.Version
                };
                WriteState(paths.PidFilePath, state);

                token = spawnToken;
                return BrokerSpawn.Spawned;
            }
        }

        public static bool IsRunning(out int pid, out int port)
        {
            return IsRunning(DefaultPaths, out pid, out port);
        }

        internal static bool TryGetConnectionInfo(MCPBrokerRuntimePaths paths, int expectedPort, out BrokerConnectionInfo connection)
        {
            connection = null;
            if (!TryReadState(paths.PidFilePath, out var state) || state.Port != expectedPort)
                return false;

            if (!IsAnswering(state))
                return false;

            connection = new BrokerConnectionInfo
            {
                Pid = state.Pid,
                Port = state.Port,
                Token = state.Token
            };
            return true;
        }

        internal static bool IsRunning(MCPBrokerRuntimePaths paths, out int pid, out int port)
        {
            pid = 0;
            port = 0;

            if (!TryReadState(paths.PidFilePath, out var state))
                return false;

            if (!TryProbeBroker(state.Port, state.Token, out var health) || health.Pid != state.Pid)
                return false;

            pid = state.Pid;
            port = state.Port;
            return true;
        }

        public static void Stop()
        {
            Stop(DefaultPaths);
        }

        // A -batchmode editor (our own CI runs -batchmode -runTests) shares the broker with any
        // interactive editor on the same project, so its exit must not take the broker down.
        internal static bool ShouldStopOnQuit(bool isBatchMode) => !isBatchMode;

        private static void StopOnQuit()
        {
            if (ShouldStopOnQuit(Application.isBatchMode))
                Stop();
        }

        internal static void Stop(MCPBrokerRuntimePaths paths)
        {
            lock (Gate)
            {
                if (!TryReadState(paths.PidFilePath, out var state))
                    return;

                if (TryStopRecorded(state))
                    DeletePidFile(paths.PidFilePath);
            }
        }

        /// <summary>
        /// Whether the port is held by the broker this project started, of whatever protocol version and whether or
        /// not it answers right now. One left from before a package upgrade, or hung, is replaced on its port, where
        /// every client expects it.
        /// </summary>
        internal static bool HoldsPort(int port) => HoldsPort(DefaultPaths, port);

        internal static bool HoldsPort(MCPBrokerRuntimePaths paths, int port) =>
            TryReadState(paths.PidFilePath, out var state) && state.Port == port &&
            (IsBrokerProcess(state) || TryReadHealth(port, state.Token, out _));

        // The recorded pid, still the broker: a pid handed on to another process belongs to one that started
        // after the file was written.
        private static bool IsBrokerProcess(BrokerProcessState state)
        {
            try
            {
                using (var process = Process.GetProcessById(state.Pid))
                {
                    return !process.HasExited &&
                           process.ProcessName.IndexOf("mono", StringComparison.OrdinalIgnoreCase) >= 0 &&
                           process.StartTime.ToUniversalTime() <= state.WrittenAtUtc.AddSeconds(2);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAnswering(BrokerProcessState state)
        {
            var alive = IsBrokerProcess(state);
            foreach (var timeoutMs in PatientProbeTimeoutsMs)
            {
                if (TryReadHealth(state.Port, state.Token, out var health, timeoutMs))
                    return health.Pid == state.Pid && health.Protocol == MCPBrokerProtocol.Version;

                if (!alive)
                    break;
            }

            return false;
        }

        // False when the broker is still running: its pid file is then the only way back to its port.
        private static bool TryStopRecorded(BrokerProcessState state)
        {
            if (!IsBrokerProcess(state) &&
                !(TryReadHealth(state.Port, state.Token, out var health) && health.Pid == state.Pid))
            {
                return true;
            }

            SendShutdown(state.Port, state.Token);
            WaitForExit(state.Pid, 2500);
            KillVerifiedProcess(state.Pid);
            return !IsBrokerProcess(state);
        }

        internal static bool TryProbeBroker(int port, string token, out BrokerHealth health)
        {
            if (TryReadHealth(port, token, out health) && health.Protocol == MCPBrokerProtocol.Version)
                return true;

            health = null;
            return false;
        }

        private static bool TryReadHealth(int port, string token, out BrokerHealth health,
            int timeoutMs = ProbeTimeoutMs)
        {
            health = null;
            if (port <= 0 || string.IsNullOrEmpty(token))
                return false;

            try
            {
                using (var client = new TcpClient())
                {
                    var reply = MCPBrokerHttp.Send(client, port, "GET", MCPBrokerProtocol.HealthPath, timeoutMs, null,
                        (MCPBrokerProtocol.TokenHeader, token));
                    if (reply.Status != (int)HttpStatusCode.OK)
                        return false;

                    var dict = JsonCodec.Deserialize(reply.Body) as Dictionary<string, object>;
                    if (dict == null)
                        return false;

                    health = new BrokerHealth
                    {
                        Name = GetString(dict, "name"),
                        Pid = GetInt(dict, "pid"),
                        Protocol = GetInt(dict, "protocol"),
                        Pending = GetInt(dict, "pending")
                    };

                    return string.Equals(health.Name, MCPBrokerProtocol.Name, StringComparison.Ordinal) &&
                           health.Pid > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        internal static string ResolveMono(string overridePath)
        {
            if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
                return overridePath;

            var exe = Application.platform == RuntimePlatform.WindowsEditor ? "mono.exe" : "mono";
            var contents = EditorApplication.applicationContentsPath ?? string.Empty;
            var candidates = new[]
            {
                Path.Combine(contents, "MonoBleedingEdge", "bin", exe),
                Path.Combine(contents, "Resources", "Scripting", "MonoBleedingEdge", "bin", exe),
                Path.Combine(contents, "Data", "MonoBleedingEdge", "bin", exe)
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            try
            {
                if (Directory.Exists(contents))
                {
                    foreach (var dir in Directory.GetDirectories(contents, "MonoBleedingEdge", SearchOption.AllDirectories))
                    {
                        var candidate = Path.Combine(dir, "bin", exe);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        internal static string EnsureBrokerExe(MCPBrokerRuntimePaths paths, string mono, int timeoutMs = CompileTimeoutMs)
        {
            try
            {
                if (string.IsNullOrEmpty(paths.SourcePath) || !File.Exists(paths.SourcePath))
                {
                    LastError = "Broker source file is missing from the package.";
                    return null;
                }

                Directory.CreateDirectory(paths.CacheDirectory);
                var cacheSource = Path.Combine(paths.CacheDirectory, "keepalive-broker.cs");
                // Not keepalive-broker.exe: 1.1.0 reuses that name by date and passes a token argument this
                // broker does not read, so after a downgrade it would never start.
                var cacheExe = Path.Combine(paths.CacheDirectory, "keepalive-broker-env.exe");
                // The source the exe was built from, written only after a good build. Not the file dates: a package
                // unpacked before this exe was built carries an older date than the exe of the version it replaces.
                var builtSource = Path.Combine(paths.CacheDirectory, "keepalive-broker.built.txt");

                if (File.Exists(cacheExe) && File.Exists(builtSource) &&
                    File.ReadAllText(builtSource) == File.ReadAllText(paths.SourcePath))
                {
                    return cacheExe;
                }

                CopyOverReadOnly(paths.SourcePath, cacheSource);

                var compiler = ResolveCompiler(mono);
                if (string.IsNullOrEmpty(compiler))
                {
                    LastError = "Unity-bundled C# compiler was not found.";
                    return null;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = mono,
                    Arguments = Quote(compiler) + " -nologo -target:exe -out:" + Quote(cacheExe) + " " + Quote(cacheSource),
                    WorkingDirectory = paths.CacheDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };

                using (var process = Process.Start(startInfo))
                {
                    if (process == null)
                    {
                        LastError = "Failed to start Unity-bundled C# compiler.";
                        return null;
                    }

                    // Drained concurrently: a compiler that filled the stderr buffer blocked, so
                    // stdout never hit EOF and the sequential read hung past the timeout below.
                    var stdoutRead = process.StandardOutput.ReadToEndAsync();
                    var stderrRead = process.StandardError.ReadToEndAsync();

                    if (!process.WaitForExit(timeoutMs))
                    {
                        try { process.Kill(); } catch { }
                        LastError = "Broker compile timed out.";
                        return null;
                    }

                    // Bounded: EOF needs every writer to close, and a diagnostic is not worth
                    // blocking the editor for if one does not.
                    try { Task.WaitAll(new Task[] { stdoutRead, stderrRead }, 2000); } catch { }
                    var stdout = stdoutRead.Status == TaskStatus.RanToCompletion ? stdoutRead.Result : string.Empty;
                    var stderr = stderrRead.Status == TaskStatus.RanToCompletion ? stderrRead.Result : string.Empty;

                    if (process.ExitCode != 0 || !File.Exists(cacheExe))
                    {
                        LastError = "Broker compile failed: " + (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
                        return null;
                    }
                }

                CopyOverReadOnly(cacheSource, builtSource);
                return cacheExe;
            }
            catch (Exception ex)
            {
                LastError = "Broker compile failed: " + ex.Message;
                return null;
            }
        }

        // A package kept in Perforce is read-only and a copy keeps the flag, so the next package version could not
        // write its broker over the last one's.
        private static void CopyOverReadOnly(string from, string to)
        {
            if (File.Exists(to))
                File.SetAttributes(to, FileAttributes.Normal);
            File.Copy(from, to, true);
        }

        private static string ResolveCompiler(string mono)
        {
            var monoBin = Path.GetDirectoryName(mono);
            if (string.IsNullOrEmpty(monoBin))
                return null;

            var candidates = new[]
            {
                Path.GetFullPath(Path.Combine(monoBin, "..", "lib", "mono", "4.5", "mcs.exe")),
                Path.GetFullPath(Path.Combine(monoBin, "..", "lib", "mono", "4.5", "csc.exe")),
                Path.GetFullPath(Path.Combine(monoBin, "..", "lib", "mono", "msbuild", "Current", "bin", "Roslyn", "csc.exe"))
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        private static string ResolveBrokerSourcePath(string projectRoot)
        {
            try
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(MCPBrokerProcessManager).Assembly);
                if (package != null && !string.IsNullOrEmpty(package.resolvedPath))
                {
                    var path = Path.Combine(package.resolvedPath, "Editor", "MCP", "Server", "Broker", "keepalive-broker.cs.txt");
                    if (File.Exists(path))
                        return path;
                }
            }
            catch
            {
            }

            // Installed from the Asset Store the package lives under Assets/ at a path
            // the buyer can rename or move, so PackageInfo returns null and guessing
            // folder names cannot work. Ask the asset database where the file actually is.
            try
            {
                foreach (var guid in AssetDatabase.FindAssets("keepalive-broker"))
                {
                    var assetPath = AssetDatabase.GUIDToAssetPath(guid);
                    if (assetPath.EndsWith("/keepalive-broker.cs.txt", StringComparison.Ordinal))
                        return Path.GetFullPath(assetPath);
                }
            }
            catch
            {
            }

            var candidates = new[]
            {
                Path.Combine(Application.dataPath, "unity-mcp", "Editor", "MCP", "Server", "Broker", "keepalive-broker.cs.txt"),
                Path.Combine(projectRoot, "Packages", "com.kitwright.unity.mcp", "Editor", "MCP", "Server", "Broker", "keepalive-broker.cs.txt")
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        private static void SendShutdown(int port, string token)
        {
            try
            {
                using (var client = new TcpClient())
                    MCPBrokerHttp.Send(client, port, "POST", MCPBrokerProtocol.ShutdownPath, 1000, null,
                        (MCPBrokerProtocol.TokenHeader, token));
            }
            catch
            {
            }
        }

        private static void WriteState(string pidFilePath, BrokerProcessState state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(pidFilePath));
            // The token in it runs tools: narrowed while the file is still empty.
            File.WriteAllText(pidFilePath, string.Empty);
            AtomicFile.RestrictToOwner(pidFilePath);
            File.WriteAllText(pidFilePath,
                state.Pid + "\n" +
                state.Port + "\n" +
                state.Token + "\n" +
                state.Protocol + "\n" +
                ProjectIdentity.PinFromProjectPath(ProjectRoot) + "\n");
        }

        private static bool TryReadState(string pidFilePath, out BrokerProcessState state)
        {
            state = null;
            try
            {
                if (!File.Exists(pidFilePath))
                    return false;

                var lines = File.ReadAllLines(pidFilePath);
                // A copied or cloned project brings the original's file along in Library: not our broker.
                if (lines.Length < 4 ||
                    lines.Length > 4 && lines[4] != ProjectIdentity.PinFromProjectPath(ProjectRoot))
                {
                    return false;
                }

                if (!int.TryParse(lines[0], out var pid) ||
                    !int.TryParse(lines[1], out var port) ||
                    !int.TryParse(lines[3], out var protocol))
                {
                    return false;
                }

                state = new BrokerProcessState
                {
                    Pid = pid,
                    Port = port,
                    Token = lines[2],
                    Protocol = protocol,
                    WrittenAtUtc = File.GetLastWriteTimeUtc(pidFilePath)
                };

                // Keep stale protocol records readable so upgrades can shut down a
                // previously started broker with its recorded token before starting
                // the new protocol version.
                return state.Pid > 0 &&
                       state.Port > 0 &&
                       !string.IsNullOrEmpty(state.Token);
            }
            catch
            {
                return false;
            }
        }

        private static void DeletePidFile(string pidFilePath)
        {
            try
            {
                if (File.Exists(pidFilePath))
                    File.Delete(pidFilePath);
            }
            catch
            {
            }
        }

        private static bool IsTcpPortOpen(int port)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var result = client.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!result.AsyncWaitHandle.WaitOne(250))
                        return false;

                    client.EndConnect(result);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void WaitForExit(int pid, int timeoutMs)
        {
            try
            {
                var process = Process.GetProcessById(pid);
                if (!process.HasExited)
                    process.WaitForExit(timeoutMs);
            }
            catch
            {
            }
        }

        private static void KillVerifiedProcess(int pid)
        {
            try
            {
                var process = Process.GetProcessById(pid);
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(2000);
                }
            }
            catch
            {
            }
        }

        internal const string TokenVariable = "KITWRIGHT_BROKER_TOKEN";

        // The broker reads its protocol version from here rather than declaring its own, so a bump
        // touches one file. Dropping the argument would make it answer 0 and fail every health
        // probe, which is the same silent fallback-to-HTTP a mismatched constant used to cause.
        internal static string BuildSpawnArguments(string brokerExe, int port, string pin)
        {
            return Quote(brokerExe) + " --port " + port +
                   " --pin " + pin + " --protocol " + MCPBrokerProtocol.Version;
        }

        private static string Quote(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            return dict.TryGetValue(key, out var value) ? value?.ToString() ?? string.Empty : string.Empty;
        }

        private static int GetInt(Dictionary<string, object> dict, string key)
        {
            if (!dict.TryGetValue(key, out var value) || value == null)
                return 0;

            if (value is int intValue)
                return intValue;

            if (value is long longValue)
                return (int)longValue;

            if (value is double doubleValue)
                return (int)doubleValue;

            if (int.TryParse(value.ToString(), out var parsed))
                return parsed;

            return 0;
        }

        internal sealed class BrokerHealth
        {
            public string Name;
            public int Pid;
            public int Protocol;
            public int Pending;
        }

        internal sealed class BrokerConnectionInfo
        {
            public int Pid;
            public int Port;
            public string Token;
        }

        internal sealed class MCPBrokerRuntimePaths
        {
            public MCPBrokerRuntimePaths(string pidFilePath, string cacheDirectory, string sourcePath)
            {
                PidFilePath = pidFilePath;
                CacheDirectory = cacheDirectory;
                SourcePath = sourcePath;
            }

            public string PidFilePath { get; }
            public string CacheDirectory { get; }
            public string SourcePath { get; }
        }

        private sealed class BrokerProcessState
        {
            public int Pid;
            public int Port;
            public string Token;
            public int Protocol;
            public DateTime WrittenAtUtc;
        }
    }
}
