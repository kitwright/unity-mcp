// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.Services;
using KitWright.Editor.Settings;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Scripting
{
    [InitializeOnLoad]
    internal sealed class RoslynServerScriptCompiler : IScriptCompiler
    {
        internal const string CompilerName = "RoslynServer";
        private const string StateKey = "KitWright.SnippetServer";
        private const string AnsweredKey = "KitWright.SnippetServerAnswered";
        private const byte PingRequest = 0, CompileRequest = 1;
        private const int StartMilliseconds = 15000;
        private const int ResumeWaitMilliseconds = 2000;
        private const int MaxStarts = 3;
        private const int MaxKeptImages = 64;
        private const int MaxAnswerBytes = 64 << 20;

        private const int AnsweredRequestMilliseconds = 1500;
        internal static int RequestMilliseconds = 5000;
        private const int PatchServerHangs = 30000;
        internal static string HostOverride;
        internal static Func<string[]> ReferencesOverride;

        private sealed class Server
        {
            public Process Process;
            public string Pipe;
            public byte[] Key;
            public volatile bool Ready;
        }

        private static readonly Dictionary<string, (byte[] Image, List<ScriptCompilationError> Warnings)> Images =
            new Dictionary<string, (byte[], List<ScriptCompilationError>)>(StringComparer.Ordinal);
        private static string[] _imagePaths;
        private static long _imageStamp;

        private static Server _server;
        private static Task _resuming;
        private static Task _confirming;
        private static int _starts;
        private static bool _startedAhead;
        private static string _disabled;
        private static DateTime _retryAt;
        private static DateTime _answeredAt;
        private static Server _patchServer;
        private static string _patchServerState;
        private static Task _askingPatchServer;

        internal static string MissedPatches { get; private set; }
        private static DateTime _askPatchServerAt;

        private static readonly string[] Defines = EditorUserBuildSettings.activeScriptCompilationDefines;
        private static readonly string UnityContents = Path.GetFullPath(EditorApplication.applicationContentsPath);
        private static readonly string ProjectRoot = ApplicationPaths.ProjectRoot;
        private static readonly string MonoLibRoot = RoslynCscScriptCompiler.ResolveMonoLibRoot();

        public string Name => CompilerName;

        internal static bool Serves => IsRunning && SessionState.GetBool(AnsweredKey, false);

        internal static bool IsRunning => _server != null && !HasExited(_server.Process);

        internal static bool IsReady => IsRunning && _server.Ready;

        internal static int? ProcessId => IsRunning ? _server.Process.Id : (int?)null;

        static RoslynServerScriptCompiler()
        {
            UnityEditor.Compilation.CompilationPipeline.compilationFinished += _ => Images.Clear();
            AssemblyReloadEvents.beforeAssemblyReload += EndReads;

            var state = SessionState.GetString(StateKey, "");
            if (state.Length == 0)
                return;

            _server = Attach(state);
            if (_server == null)
            {
                Start();
                return;
            }

            _confirming = ConfirmAsync(_server, RequestMilliseconds);
            if (SessionState.GetBool(AnsweredKey, false))
                _resuming = _confirming;
        }

        internal static void EndReads()
        {
            if (_confirming != null && !_confirming.Wait(ResumeWaitMilliseconds))
                Kill(_server);
            if (_askingPatchServer != null && !_askingPatchServer.IsCompleted && !_askingPatchServer.Wait(ResumeWaitMilliseconds))
                Kill(_patchServer);
        }

        internal static void StartAhead()
        {
            if (_startedAhead)
                return;

            _startedAhead = true;
            Threading.EditorThreadHelper.OnNextUpdate(() =>
            {
                if (!IsRunning)
                    Start();
            });
        }

        internal static async Task<bool> ReadyAsync()
        {
            if (!IsRunning)
            {
                Start();
                return false;
            }

            if (!IsReady && _resuming != null && !_resuming.IsCompleted)
                await Task.WhenAny(_resuming, Task.Delay(ResumeWaitMilliseconds));
            if (IsReady)
                SessionState.SetBool(AnsweredKey, true);
            return IsReady;
        }

        public ScriptCompilationResult Compile(string code)
        {
            if (!IsReady)
                return ScriptCompilationResult.HandOff(CompilerName, "The compile process is not ready.");

            code = code ?? string.Empty;
            var paths = References();
            var stamp = StampOf(paths);
            if (paths != _imagePaths || stamp != _imageStamp)
            {
                Images.Clear();
                _imagePaths = paths;
                _imageStamp = stamp;
            }

            if (Images.TryGetValue(code, out var kept))
                return ScriptCompilationResult.Success(CompilerName, Assembly.Load(kept.Image), kept.Warnings);

            var server = _server;
            var limit = DateTime.UtcNow - _answeredAt < TimeSpan.FromMinutes(10)
                ? Math.Min(AnsweredRequestMilliseconds, RequestMilliseconds)
                : RequestMilliseconds;
            limit += code.Length / 1000 * 50;
            var answer = Ask(server, code, paths, limit, limit, out var silence);
            if (answer == null)
            {
                Drop(server);
                return ScriptCompilationResult.HandOff(CompilerName, $"The compile process did not answer ({silence}).");
            }

            _starts = 0;
            _answeredAt = DateTime.UtcNow;
            if (answer.Failure != null)
                return ScriptCompilationResult.HandOff(CompilerName, "The compile process failed: " + answer.Failure);
            if (answer.Image == null)
                return Failed(answer, code);

            if (Images.Count >= MaxKeptImages)
                Images.Clear();
            Images[code] = (answer.Image, answer.Warnings);
            return ScriptCompilationResult.Success(CompilerName, Assembly.Load(answer.Image), answer.Warnings);
        }

        private static Answer Ask(Server server, string code, string[] paths, int limit, int hangs, out string silence)
        {
            silence = null;
            try
            {
                var request = Task.Run(() => Send(server, CompileRequest, code, paths, limit, hangs));
                if (server == _patchServer)
                    _askingPatchServer = request;
                if (request.Wait(limit))
                    return request.Result;
                silence = "no answer";
            }
            catch (Exception ex)
            {
                var cause = ex is AggregateException aggregate ? aggregate.InnerException : ex;
                silence = $"{cause.GetType().Name}: {cause.Message}";
            }

            return null;
        }

        private static ScriptCompilationResult Failed(Answer answer, string code)
        {
            if (!answer.Errors.All(error => InProcessRoslynScriptCompiler.IsConclusive(error, code)))
                answer.Errors.RemoveAll(answer.PastDeclarations.Contains);
            return ScriptCompilationResult.CompilationFailed(CompilerName, answer.Errors, "The compile process reported compilation errors.");
        }

        internal static ScriptCompilationResult CompileAgainstPatches(string code)
        {
            MissedPatches = null;
            var state = Interop.KitWrightEngine.SnippetServer();
            if (state == null)
                return ScriptCompilationResult.HandOff(CompilerName, "No patch is in.");
            if (DateTime.UtcNow < _askPatchServerAt)
                return WithoutPatches("The patch server did not answer lately.");

            if (_patchServerState != state)
            {
                var parts = state.Split('|');
                _patchServer = new Server
                {
                    Process = Process.GetProcessById(int.Parse(parts[0], CultureInfo.InvariantCulture)),
                    Pipe = parts[1],
                    Key = Convert.FromBase64String(parts[2])
                };
                _patchServerState = state;
            }

            var answer = Ask(_patchServer, code, References(), RequestMilliseconds + code.Length / 1000 * 50, PatchServerHangs, out var silence);
            if (answer == null)
            {
                _askPatchServerAt = DateTime.UtcNow.AddMinutes(1);
                return WithoutPatches($"The patch server did not answer ({silence}).");
            }

            const string unreachable = nameof(NotSupportedException) + ": ";
            if (answer.Failure?.StartsWith(unreachable, StringComparison.Ordinal) == true)
            {
                HotReload.Editor.HotReloadEngine.RequestRecompile();
                return ScriptCompilationResult.CompilationFailed(CompilerName, new List<ScriptCompilationError>
                {
                    new ScriptCompilationError
                    {
                        code = "KW0001",
                        text = answer.Failure.Substring(unreachable.Length) + ". A snippet reaches it only once Unity has compiled the edit: " +
                               "call request_recompile (after Play Mode), then this again."
                    }
                });
            }

            if (answer.Failure != null)
                return WithoutPatches("The patch server failed: " + answer.Failure);
            if (answer.Image == null)
                return Failed(answer, code);

            var assembly = Assembly.Load(answer.Image);
            var loaded = new HashSet<string>(AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name));
            var missing = assembly.GetReferencedAssemblies().FirstOrDefault(a => IsPatch(a.Name) && !loaded.Contains(a.Name));
            return missing == null
                ? ScriptCompilationResult.Success(CompilerName, assembly, answer.Warnings)
                : WithoutPatches(missing.Name + " is not in yet.");
        }

        private static ScriptCompilationResult WithoutPatches(string reason)
        {
            MissedPatches = reason;
            return ScriptCompilationResult.HandOff(CompilerName, reason);
        }

        private static bool IsPatch(string assembly)
        {
            var end = assembly.LastIndexOf(".kw", StringComparison.Ordinal);
            return end > 0 && int.TryParse(assembly.Substring(end + 3), out _);
        }

        private static string[] References() => ReferencesOverride?.Invoke() ?? InProcessRoslynScriptCompiler.ReferencePaths(MonoLibRoot);

        internal static long StampOf(string[] paths)
        {
            var stamp = 0L;
            foreach (var path in paths)
            {
                if (path.StartsWith(UnityContents, StringComparison.OrdinalIgnoreCase))
                    continue;
                var file = new FileInfo(path);
                if (file.Exists)
                    stamp = unchecked(stamp * 31 + file.LastWriteTimeUtc.Ticks + file.Length * 7919);
            }

            return stamp;
        }

        private static void Start()
        {
            if (_disabled != null)
            {
                if (DateTime.UtcNow < _retryAt)
                    return;
                _disabled = null;
                _starts = 0;
            }

            if (_starts >= MaxStarts)
            {
                Disable($"it stopped {MaxStarts} times in a row", retry: true);
                return;
            }

            _starts++;
            try
            {
                new RoslynCscScriptCompiler().TryResolveToolchain(out var host, out var csc, out _, out var error);
                host = HostOverride ?? host;
                var dll = ServerPath();
                if (error != null || Path.GetFileNameWithoutExtension(host) != "dotnet" || !File.Exists(dll))
                {
                    Disable(error ?? "no dotnet or no " + dll);
                    return;
                }

                var key = new byte[32];
                using (var random = RandomNumberGenerator.Create())
                    random.GetBytes(key);
                var editor = Process.GetCurrentProcess().Id;
                var pipe = $"kw-snip-{Hash128.Compute(ProjectRoot).ToString().Substring(0, 8)}-{editor}-{Guid.NewGuid().ToString("N").Substring(0, 4)}";
                var info = new ProcessStartInfo(host, $"\"{dll}\" compile {pipe} {editor}")
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ProjectRoot,
                };
                info.EnvironmentVariables["KW_SNIPPET_KEY"] = Convert.ToBase64String(key);
                info.EnvironmentVariables["KW_ROSLYN_DIR"] = Path.GetDirectoryName(csc);

                var server = new Server { Process = Process.Start(info), Pipe = pipe, Key = key };
                _server = server;
                SessionState.SetString(StateKey, string.Join("|", server.Process.Id.ToString(CultureInfo.InvariantCulture),
                    server.Process.StartTime.Ticks.ToString(CultureInfo.InvariantCulture), pipe, Convert.ToBase64String(key), Build()));
                _resuming = null;
                _confirming = ConfirmAsync(server, StartMilliseconds);
            }
            catch (Exception ex)
            {
                Disable($"{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void Disable(string reason, bool retry = false)
        {
            _retryAt = retry ? DateTime.UtcNow.AddMinutes(1) : DateTime.MaxValue;
            _disabled = reason;
            PluginDebugLogger.Log($"[KitWright MCP Server] execute_code compile process is off {(retry ? "for a minute" : "until the next domain reload")}: {reason}");
        }

        private static Server Attach(string state)
        {
            try
            {
                var parts = state.Split('|');
                var process = Process.GetProcessById(int.Parse(parts[0], CultureInfo.InvariantCulture));
                if (process.StartTime.Ticks != long.Parse(parts[1], CultureInfo.InvariantCulture))
                    return null;

                var server = new Server { Process = process, Pipe = parts[2], Key = Convert.FromBase64String(parts[3]) };
                if (parts.Length > 4 && parts[4] == Build())
                    return server;

                Kill(server);
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool HasExited(Process process)
        {
            try { return process == null || process.HasExited; }
            catch (Exception) { return true; }
        }

        private static string Build()
        {
            var dll = new FileInfo(ServerPath());
            return $"{dll.LastWriteTimeUtc.Ticks}-{dll.Length}";
        }

        private static void Kill(Server server)
        {
            try { if (!HasExited(server.Process)) server.Process.Kill(); }
            catch (Exception) { }
        }

        private static void Drop(Server server)
        {
            server.Ready = false;
            Kill(server);
            if (_server == server)
                _server = null;
            _answeredAt = default;
            SessionState.EraseBool(AnsweredKey);
        }

        private static Task ConfirmAsync(Server server, int answerMilliseconds)
        {
            return Task.Run(() =>
            {
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < StartMilliseconds && !HasExited(server.Process))
                {
                    try
                    {
                        Send(server, PingRequest, null, null, 200, answerMilliseconds);
                        server.Ready = true;
                        break;
                    }
                    catch (TimeoutException) { }
                    catch (IOException) { Thread.Sleep(50); }
                    catch (Exception ex)
                    {
                        if (_server == server)
                            Disable($"{ex.GetType().Name}: {ex.Message}");
                        Kill(server);
                        return;
                    }
                }

                if (server.Ready)
                {
                    FirstCompile(server);
                }
                else if (!HasExited(server.Process))
                {
                    if (_server == server)
                        Disable("it never answered", retry: true);
                    Kill(server);
                }
            });
        }

        private static void FirstCompile(Server server)
        {
            try
            {
                Builtins.ExecuteCodeSafetyPolicy.TryFindViolation(InProcessRoslynScriptCompiler.TypicalSnippet, true, out _, out _);
                var code = LoopGuardInjector.Inject(Builtins.ScriptExecutionFunctions.BuildCodeForCompilation(
                    InProcessRoslynScriptCompiler.TypicalSnippet, "KitWrightWarmUp", false, out _));
                Send(server, CompileRequest, LoopGuardInjector.GuardRecursion(code), References(), ResumeWaitMilliseconds, StartMilliseconds);
                _answeredAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                PluginDebugLogger.Log("[KitWright MCP Server] first compile in the compile process failed: " + ex.Message);
            }
        }

        private sealed class Answer
        {
            public string Failure;
            public byte[] Image;
            public List<ScriptCompilationError> Errors = new List<ScriptCompilationError>();
            public List<ScriptCompilationError> Warnings = new List<ScriptCompilationError>();
            public List<ScriptCompilationError> PastDeclarations = new List<ScriptCompilationError>();
        }

        private static Answer Send(Server server, byte kind, string code, string[] paths, int connectMilliseconds, int answerMilliseconds)
        {
            var nonce = Guid.NewGuid().ToByteArray();
            var request = new MemoryStream();
            var writer = new BinaryWriter(request, Encoding.UTF8);
            writer.Write(nonce);
            writer.Write(kind);
            if (kind == CompileRequest)
            {
                writer.Write(code);
                foreach (var list in new[] { Defines, paths })
                {
                    writer.Write(list.Length);
                    foreach (var value in list)
                        writer.Write(value);
                }
            }

            writer.Flush();
            using (var pipe = new NamedPipeClientStream(".", server.Pipe, PipeDirection.InOut))
            {
                pipe.Connect(connectMilliseconds);
                using var deadline = new Timer(_ => Kill(server), null, answerMilliseconds, Timeout.Infinite);
                var bytes = request.ToArray();
                pipe.Write(bytes, 0, bytes.Length);
                pipe.Flush();

                var reader = new BinaryReader(pipe, Encoding.UTF8);
                var length = reader.ReadInt32();
                if (length < 0 || length > MaxAnswerBytes)
                    throw new IOException($"The answer is too long to be one: {length} bytes.");
                var payload = reader.ReadBytes(length);
                var signature = reader.ReadBytes(32);
                using (var hmac = new HMACSHA256(server.Key))
                {
                    if (payload.Length != length || !hmac.ComputeHash(nonce.Concat(payload).ToArray()).SequenceEqual(signature))
                        throw new IOException("The answer is not signed by the process this Editor started.");
                }

                return kind == CompileRequest ? Read(payload) : null;
            }
        }

        private static Answer Read(byte[] payload)
        {
            var reader = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
            var answer = new Answer();
            if (!reader.ReadBoolean())
            {
                answer.Failure = reader.ReadString();
                return answer;
            }

            var length = reader.ReadInt32();
            if (length > 0)
                answer.Image = reader.ReadBytes(length);
            for (var i = reader.ReadInt32(); i > 0; i--)
            {
                var isError = reader.ReadBoolean();
                var diagnostic = new ScriptCompilationError
                {
                    code = reader.ReadString(),
                    line = reader.ReadInt32(),
                    column = reader.ReadInt32(),
                    text = reader.ReadString()
                };
                if (reader.ReadBoolean())
                    answer.PastDeclarations.Add(diagnostic);
                (isError ? answer.Errors : answer.Warnings).Add(diagnostic);
            }

            return answer;
        }

        private static string ServerPath() => Path.Combine(
            UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(RoslynServerScriptCompiler).Assembly)?.resolvedPath
                ?? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(UnityEditor.Compilation.CompilationPipeline
                    .GetAssemblyDefinitionFilePathFromAssemblyName("KitWright.Editor")) ?? "", "..")),
            "Server~", "bin", "KitWright.PatchServer.dll");

        internal static void Stop()
        {
            if (_server != null)
                Drop(_server);
            SessionState.EraseString(StateKey);
            SessionState.EraseBool(AnsweredKey);
            Images.Clear();
            _resuming = null;
            _disabled = null;
            _starts = 0;
            _answeredAt = default;
        }
    }

    internal sealed class PatchServerScriptCompiler : IScriptCompiler
    {
        public string Name => RoslynServerScriptCompiler.CompilerName;

        public ScriptCompilationResult Compile(string code) =>
            RoslynServerScriptCompiler.CompileAgainstPatches(code ?? string.Empty);
    }
}
