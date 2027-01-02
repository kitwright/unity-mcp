// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace KitWright.HotReload.Editor
{
    [InitializeOnLoad]
    public static class HotReloadEngine
    {
        private const string LastSeqKey = "KitWright.HotReload.LastSeq";
        private const string ServerPidKey = "KitWright.HotReload.ServerPid";
        private const string HistoryKey = "KitWright.HotReload.History";
        private const string SavedAutoRefreshKey = "KitWright.HotReload.SavedAutoRefresh";
        private const string RecompileWantedKey = "KitWright.HotReload.RecompileWanted";
        private const string ServerStartKey = "KitWright.HotReload.ServerStart";
        private const string SnippetPipeKey = "KitWright.HotReload.SnippetPipe";
        private const double PollSeconds = 0.1;
        private const long SlowMs = 3000;
        private static readonly string[] AutoRefreshKeys = { "kAutoRefresh", "kAutoRefreshMode" };

        private static readonly string HoldersDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KitWright", "AutoRefreshHolders");

        private static readonly string OutDir = Path.GetFullPath(Path.Combine("Library", "KitWright", "HotReload"));
        private static readonly string AssembliesDir = Path.Combine("Library", "ScriptAssemblies");
        private static readonly Dictionary<string, string> loadedStamps = StampsIn(AssembliesDir);
        private static readonly Dictionary<string, (int seq, List<string> inlined)> reapplied = new Dictionary<string, (int, List<string>)>();
        private static readonly List<Outcome> history = new List<Outcome>();
        private static readonly object applyLock = new object();
        private static readonly object historyLock = new object();
        private static double nextPoll;
        private static int lastSeq;
        private static volatile bool stateDirty;
        private static volatile bool reloading;
        private static volatile bool recompileWanted;
        private static long recompileDueTicks;
        private static volatile bool wantedForNewScriptsOnly;
        private static volatile bool compilesNewScriptsOnly;

        public const string OffKey = "KitWright.HotReload.Off";
        private const string WarnedOffKey = "KitWright.HotReload.WarnedOff";
        private const string AutoRecompileKey = "KitWright.HotReload.AutoRecompile";
        private static readonly string ApplyingFlag = Path.Combine(OutDir, "applying.flag");
        private static volatile string whyOff;

        public static bool Enabled => whyOff == null && File.Exists(ServerPath());

        private static string CheckOff()
        {
            if (EditorPrefs.GetBool(OffKey, false)) return $"EditorPrefs {OffKey} is set.";
            if (!File.Exists(ServerPath()))
                return Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(ServerPath())))
                    ? "Patch server not built: " + ServerPath()
                    : "This copy of KitWright came without the patch server, which a .unitypackage cannot carry; install the package from git to have it.";
            if (FindDotnet(EditorApplication.applicationContentsPath) == null)
                return "Unity's own dotnet was not found under " + EditorApplication.applicationContentsPath;
            if (File.Exists(ApplyingFlag))
            {
                var lines = File.ReadAllLines(ApplyingFlag);
                var at = lines.Length > 1 ? $" (patch {lines[0]}, last step: {lines[lines.Length - 1]})" : "";
                return $"The last Editor session ended while a patch was being applied{at}; delete {ApplyingFlag} to turn it on again.";
            }
            var failed = MonoMethodFlags.SelfTest();
            return failed == null ? null : $"This Unity's runtime does not lay out its methods as the engine expects ({failed}).";
        }

        private static List<string> ApplyGuarded(Outcome outcome)
        {
            File.WriteAllText(ApplyingFlag, outcome.seq.ToString(CultureInfo.InvariantCulture));
            PatchApplier.TraceFile = ApplyingFlag;
            try
            {
                var inlined = PatchApplier.Apply(outcome);
                if (EditsBurstCode(outcome)) JobsUtility.JobCompilerEnabled = false;
                return inlined;
            }
            finally
            {
                PatchApplier.TraceFile = null;
                File.Delete(ApplyingFlag);
            }
        }

        private static bool EditsBurstCode(Outcome outcome) =>
            outcome.partial.Any(p => p.StartsWith("EditBurstCompiled:", StringComparison.Ordinal));

        public static event Action<string, string, string> OutcomeRecorded;

        static HotReloadEngine()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            whyOff = CheckOff();
            if (whyOff != null)
            {
                if (!EditorPrefs.GetBool(OffKey, false) && SessionState.GetString(WarnedOffKey, "") != whyOff)
                {
                    SessionState.SetString(WarnedOffKey, whyOff);
                    Debug.LogWarning($"[KitWright Hot Reload] Off, code changes compile as usual. {whyOff}");
                }
                ReleaseAutoRefresh();
                return;
            }
            lastSeq = SessionState.GetInt(LastSeqKey, -1);
            if (lastSeq < 0) lastSeq = LatestSeqOnDisk();
            SessionState.SetInt(LastSeqKey, lastSeq);
            recompileWanted = SessionState.GetBool(RecompileWantedKey, false);
            LoadHistory();
            Run();
            ReapplyAfterReload();
        }

        private static volatile int generation;
        private static bool running;

        private static void Run()
        {
            EnsureServer();
            DisableAutoRefresh();
            running = true;
            EditorApplication.update += Poll;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            CompilationPipeline.compilationFinished += CompileEnded;
            var mine = ++generation;
            var wake = written = OutcomeWritten();
            var idleMs = Application.platform == RuntimePlatform.WindowsEditor ? 1000 : 50;
            new Thread(() => BackgroundLoop(mine, wake, idleMs)) { IsBackground = true }.Start();
        }

        public static string SetEnabled(bool on)
        {
            if (on)
            {
                EditorPrefs.DeleteKey(OffKey);
                if (running) return null;
                whyOff = CheckOff();
                if (whyOff != null) return whyOff;
                lastSeq = LatestSeqOnDisk();
                SessionState.SetInt(LastSeqKey, lastSeq);
                reloading = false;
                Run();
                return null;
            }

            EditorPrefs.SetBool(OffKey, true);
            if (!running) return whyOff;
            lock (applyLock)
            {
                PersistState();
                whyOff = CheckOff();
                running = false;
                generation++;
                EditorApplication.update -= Poll;
                AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
                CompilationPipeline.compilationFinished -= CompileEnded;
            }
            StopServer();
            ReleaseAutoRefresh();
            EditorApplication.delayCall += () => AssetDatabase.Refresh();
            return whyOff;
        }

        private static void StopServer()
        {
            var pid = SessionState.GetInt(ServerPidKey, 0);
            if (IsAlive(pid))
            {
                try { using (var process = Process.GetProcessById(pid)) process.Kill(); }
                catch (Exception) { }
            }
            SessionState.SetInt(ServerPidKey, 0);
            SessionState.SetInt(ServerRestartsKey, 0);
            SessionState.SetBool(ServerGaveUpKey, false);
        }

        public static string OutcomesSince(string sinceUtcIso)
        {
            var since = ParseUtc(sinceUtcIso);
            List<Outcome> hits;
            lock (historyLock)
                hits = history.Where(o => ParseUtc(o.created_at) >= since).ToList();
            return hits.Count == 0 ? null : JsonUtility.ToJson(new HistoryData { items = hits });
        }

        public static string SnippetServer()
        {
            lock (historyLock)
                if (!history.Any(o => o.verdict != SameText && !string.IsNullOrEmpty(o.baseline) && o.baseline == BaselineStamp(o.assembly))) return null;
            var pid = SessionState.GetInt(ServerPidKey, 0);
            var pipe = SessionState.GetString(SnippetPipeKey, "");
            return pipe.Length > 0 && IsAlive(pid) ? pid.ToString(CultureInfo.InvariantCulture) + "|" + pipe : null;
        }

        private static DateTime ParseUtc(string iso) =>
            DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        public static string ServerState() => ReadServerState(Path.Combine(OutDir, "server.json"));

        internal static string ReadServerState(string path)
        {
            try { return OnlyIfServerAlive(File.ReadAllText(path)); }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return "{\"state\":\"busy\"}"; }
        }

        internal static string OnlyIfServerAlive(string json)
        {
            if (string.IsNullOrEmpty(json)) return json;
            var match = System.Text.RegularExpressions.Regex.Match(json, "\"pid\"\\s*:\\s*(\\d+)");
            return !match.Success || IsAlive(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)) ? json : null;
        }

        [Serializable]
        private sealed class ServerInfo { public string state; }

        [Serializable]
        private sealed class StatusData
        {
            public string status;
            public string why_off;
            public string server;
            public string last_verdict;
            public string last_message;
            public string last_at;
        }

        public static string Status()
        {
            Outcome last;
            lock (historyLock) last = history.LastOrDefault(o => o.verdict != SameText);
            var json = ServerState();
            var server = string.IsNullOrEmpty(json) ? "" : JsonUtility.FromJson<ServerInfo>(json).state ?? "";
            var current = last != null && last.baseline == BaselineStamp(last.assembly);
            string status;
            if (!Enabled) status = "off";
            else if (server != "" && server != "ready") status = "busy";
            else if (!current || last.verdict == "no_change") status = "idle";
            else if (last.verdict == "compile_error") status = "compile_error";
            else status = NeedsRecompile(last) ? "needs_recompile" : "patched";
            return JsonUtility.ToJson(new StatusData
            {
                status = status,
                why_off = whyOff ?? "",
                server = server,
                last_verdict = last?.verdict ?? "",
                last_message = last?.message ?? "",
                last_at = last?.created_at ?? "",
            });
        }

        private static void Poll()
        {
            if (outcomeSeen) { outcomeSeen = false; ProcessOutcomes(); }
            if (EditorApplication.timeSinceStartup < nextPoll) return;
            nextPoll = EditorApplication.timeSinceStartup + PollSeconds;
            ProcessOutcomes();
            if (stateDirty) PersistState();
            KeepServerAlive();
            AssetChanges.Poll();
            RecompileIfWanted();
        }

        private static volatile bool outcomeSeen;

        internal static string NextOutcomePath() => Path.Combine(OutDir, $"outcome-{lastSeq + 1:D6}.json");

        private static bool NextOutcomeExists() => File.Exists(NextOutcomePath());

        public static bool OutcomePending()
        {
            if (!running) return false;
            if (!Monitor.TryEnter(applyLock)) return true;
            try { return NextOutcomeExists(); }
            finally { Monitor.Exit(applyLock); }
        }

        private static readonly Action signalTick = (Action)typeof(EditorApplication)
            .GetMethod("SignalTick", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)
            ?.CreateDelegate(typeof(Action));

        private static double nextServerCheck;
        private const int MaxServerRestarts = 3;
        private const string ServerRestartsKey = "KitWright.HotReload.ServerRestarts";
        private const string ServerGaveUpKey = "KitWright.HotReload.ServerGaveUp";

        private static void KeepServerAlive()
        {
            if (EditorApplication.timeSinceStartup < nextServerCheck) return;
            nextServerCheck = EditorApplication.timeSinceStartup + 5;
            var restarts = SessionState.GetInt(ServerRestartsKey, 0);
            if (IsAlive(SessionState.GetInt(ServerPidKey, 0))) return;
            if (restarts >= MaxServerRestarts)
            {
                if (SessionState.GetBool(ServerGaveUpKey, false)) return;
                SessionState.SetBool(ServerGaveUpKey, true);
                RecompileIfSavedUnanswered();
                Debug.LogWarning($"[KitWright Hot Reload] The patch server stopped again after {MaxServerRestarts} restarts and is not started any more this session, so script edits are no longer patched or compiled on their own: use Assets > Refresh, or restart the Editor. Its log is Library/KitWright/HotReload/server.log.");
                return;
            }
            SessionState.SetInt(ServerRestartsKey, ++restarts);
            Debug.LogWarning($"[KitWright Hot Reload] The patch server stopped; starting it again ({restarts}/{MaxServerRestarts}). Its log is Library/KitWright/HotReload/server.log.");
            EnsureServer();
        }

        private static void RecompileIfSavedUnanswered()
        {
            long.TryParse(SessionState.GetString(ServerStartKey, ""), out var started);
            var answered = OutcomeFiles().Select(f => File.GetLastWriteTimeUtc(f.path))
                .Concat(loadedStamps.Keys.Select(name => File.GetLastWriteTimeUtc(Path.Combine(AssembliesDir, name + ".dll"))))
                .Append(new DateTime(started, DateTimeKind.Utc))
                .Max();
            if (ScriptSavedSince(answered, "Assets", "Packages")) RequestRecompile();
        }

        internal static bool ScriptSavedSince(DateTime utc, params string[] dirs) => dirs.Where(Directory.Exists)
            .Any(dir => new DirectoryInfo(dir).EnumerateFiles("*.cs", SearchOption.AllDirectories)
                .Any(f => f.LastWriteTimeUtc > utc && !AssetChanges.IsHidden(Path.GetFullPath(dir), f.FullName)));

        internal static void RequestRecompile(bool forNewScript = false)
        {
            wantedForNewScriptsOnly = forNewScript && (wantedForNewScriptsOnly || !recompileWanted);
            Volatile.Write(ref recompileDueTicks, Stopwatch.GetTimestamp() + Stopwatch.Frequency);
            recompileWanted = true;
        }

        internal static bool CompileNow(bool unseenScript)
        {
            if (unseenScript) recompileWanted = true;
            if (!recompileWanted) return false;
            Volatile.Write(ref recompileDueTicks, 0);
            RecompileIfWanted();
            return !recompileWanted;
        }

        private static void RecompileIfWanted()
        {
            if (!recompileWanted || Stopwatch.GetTimestamp() < Volatile.Read(ref recompileDueTicks)) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            if (!EditorPrefs.GetBool(AutoRecompileKey, true)) return;
            recompileWanted = false;
            SessionState.SetBool(RecompileWantedKey, false);
            var newScriptsOnly = wantedForNewScriptsOnly;
            wantedForNewScriptsOnly = false;
            AssetDatabase.Refresh();
            compilesNewScriptsOnly = newScriptsOnly && EditorApplication.isCompiling;
        }

        internal static bool CompilesNewScriptsOnly()
        {
            if (!compilesNewScriptsOnly || (recompileWanted && !wantedForNewScriptsOnly) || AssetChanges.ImportsWait()) return false;
            return loadedStamps.All(d => StampOnDisk(d.Key) == d.Value);
        }

        private static void BackgroundLoop(int mine, WaitHandle written, int idleMs)
        {
            try { PatchApplier.Warm(); }
            catch (Exception) { }
            while (!reloading && mine == generation)
            {
                written.WaitOne(NextOutcomeExists() ? 50 : idleMs);
                if (NextOutcomeExists()) { outcomeSeen = true; signalTick?.Invoke(); }
            }
        }

        private static EventWaitHandle written;

        private static EventWaitHandle OutcomeWritten() => Application.platform == RuntimePlatform.WindowsEditor
            ? new EventWaitHandle(false, EventResetMode.AutoReset, "KitWrightHotReload-" + Process.GetCurrentProcess().Id)
            : new EventWaitHandle(false, EventResetMode.AutoReset);

        private static long nextListingTicks;

        private static bool WorthListing()
        {
            if (Enumerable.Range(lastSeq + 1, 3).Any(seq => File.Exists(Path.Combine(OutDir, $"outcome-{seq:D6}.json")))) return true;
            var now = Stopwatch.GetTimestamp();
            if (now < nextListingTicks) return false;
            nextListingTicks = now + Stopwatch.Frequency;
            return true;
        }

        private static void ProcessOutcomes()
        {
            if (!WorthListing()) return;
            lock (applyLock)
            {
                foreach (var (seq, path) in OutcomeFiles().Where(f => f.seq > lastSeq))
                {
                    Outcome outcome = null;
                    try { outcome = JsonUtility.FromJson<Outcome>(File.ReadAllText(path)); }
                    catch (IOException) { return; }
                    catch (ArgumentException) { }
                    if (outcome == null)
                    {
                        lastSeq = seq;
                        stateDirty = true;
                        Debug.LogWarning($"[KitWright Hot Reload] Skipped {Path.GetFileName(path)}, which cannot be read; call request_recompile to be sure the running code matches the files.");
                        continue;
                    }
                    if (EditorApplication.isCompiling && outcome.baseline != BaselineStamp(outcome.assembly) && outcome.baseline == StampOnDisk(outcome.assembly) &&
                        DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(5)) return;
                    lastSeq = seq;
                    Handle(outcome);
                    stateDirty = true;
                }
            }
        }

        private static void PersistState()
        {
            lock (applyLock)
            {
                stateDirty = false;
                SessionState.SetInt(LastSeqKey, lastSeq);
                SessionState.SetBool(RecompileWantedKey, recompileWanted);
                SaveHistory();
            }
        }

        private static void CompileEnded(object context) => compilesNewScriptsOnly = false;

        private static void BeforeReload()
        {
            reloading = true;
            written?.Set();
            PersistState();
        }

        public const string SameText = "same";

        private static void TakeOver(Outcome same)
        {
            Outcome last;
            lock (historyLock) last = history.LastOrDefault(o => o.verdict != SameText && o.assembly == same.assembly);
            if (last == null || last.baseline != BaselineStamp(last.assembly) || (!last.needs_recompile && last.verdict != "compile_error")) return;
            (same.verdict, same.message, same.details, same.partial, same.mode, same.baseline, same.needs_recompile) =
                (last.verdict, last.message, last.details, last.partial, last.mode, last.baseline, last.needs_recompile);
        }

        private static void Remember(Outcome outcome)
        {
            bool Like(Outcome o) => (o.verdict == SameText) == (outcome.verdict == SameText);
            outcome.detours = new DetourInfo[0];
            lock (historyLock)
            {
                history.Add(outcome);
                if (history.Count(Like) > 50) history.RemoveAt(history.FindIndex(Like));
            }
        }

        private static void Handle(Outcome outcome)
        {
            if (outcome.verdict == SameText)
            {
                TakeOver(outcome);
                Remember(outcome);
                return;
            }
            var started = Stopwatch.GetTimestamp();
            outcome.delay_ms = (long)(DateTime.UtcNow - ParseUtc(outcome.created_at)).TotalMilliseconds;
            reapplied.TryGetValue(outcome.assembly ?? "", out var done);
            var superseded = outcome.seq < done.seq;
            if (!superseded && !string.IsNullOrEmpty(outcome.patch))
            {
                if (outcome.baseline != BaselineStamp(outcome.assembly))
                {
                    outcome.verdict = "not_applied";
                    outcome.message = "The patch was built against another compile of " + outcome.assembly;
                }
                else if (Debugger.IsAttached)
                {
                    outcome.verdict = "not_applied";
                    outcome.message = "A debugger is attached, so the patch was not applied";
                    outcome.details = new[] { "A method detour under Mono's debugger can crash the Editor; Unity compiles the change instead." };
                }
                else
                {
                    try
                    {
                        var inlined = done.seq == outcome.seq && done.inlined != null ? done.inlined : ApplyGuarded(outcome);
                        var stale = inlined.Select(m => "Inlined into its callers, which keep the old code: " + m);
                        if (inlined.Count > 0 && outcome.verdict == "applied")
                        {
                            outcome.verdict = "inlined";
                            outcome.details = outcome.details.Concat(stale).ToArray();
                        }
                        else if (outcome.verdict == "partial") outcome.partial = outcome.partial.Concat(stale).ToArray();
                    }
                    catch (Exception e)
                    {
                        outcome.verdict = "not_applied";
                        outcome.message = "Applying the patch failed: " + e.Message;
                        outcome.details = outcome.details.Append(e.ToString()).ToArray();
                    }
                }
            }
            else if (!superseded && outcome.verdict == "no_change" && outcome.baseline == BaselineStamp(outcome.assembly))
                PatchApplier.Revert(outcome.assembly);
            else if (!superseded && outcome.mode == "corrected" && (outcome.verdict == "compile_error" || outcome.verdict == "not_applied"))
                PatchApplier.Revert(outcome.assembly);
            outcome.apply_ms = (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency;
            if (outcome.delay_ms > SlowMs || outcome.apply_ms > SlowMs)
                Debug.LogWarning($"[KitWright Hot Reload] Slow patch #{outcome.seq}: it waited {outcome.delay_ms / 1000.0:F1} s for the Editor and took {outcome.apply_ms / 1000.0:F1} s to apply.");
            if (string.IsNullOrEmpty(outcome.message)) outcome.message = Describe(outcome);
            outcome.needs_recompile = NeedsRecompile(outcome);
            Remember(outcome);
            if (outcome.verdict == "compile_error" || outcome.verdict == "not_applied" || outcome.verdict == "partial")
                Debug.LogWarning($"[KitWright Hot Reload] {outcome.message}\n{string.Join("\n", outcome.details.Concat(outcome.partial.Select(HotReloadReasons.Explain)))}");
            if (outcome.needs_recompile || outcome.files.Any(AssetChanges.IsUnseen)) RequestRecompile(forNewScript: !outcome.needs_recompile);
            try { OutcomeRecorded?.Invoke(outcome.verdict, ActivityText(outcome), outcome.created_at); }
            catch (Exception) { }
        }

        private static readonly string[] LimitsOfRunningCalls = { "EditAsyncMethod:", "EditCoroutine:", "EditLambdaCapture:" };

        internal static bool NeedsRecompile(Outcome outcome) => outcome.verdict switch
        {
            "not_applied" => true,
            "inlined" => true,
            "partial" => !outcome.partial.All(p => LimitsOfRunningCalls.Any(limit => p.StartsWith(limit, StringComparison.Ordinal))),
            "compile_error" => outcome.mode == "corrected",
            _ => false,
        };

        private static string ActivityText(Outcome o)
        {
            var members = string.Join(", ", o.members.Take(3).Select(ShortMember)) + (o.members.Length > 3 ? $" +{o.members.Length - 3}" : "");
            var file = o.files.Length > 0 ? " · " + Path.GetFileName(o.files[0]) : "";
            switch (o.verdict)
            {
                case "applied": return "Patched " + members + file;
                case "inlined": return "Patched " + members + ", callers that inlined it keep the old code" + file + " · Unity will recompile";
                case "partial": return "Patched with limits: " + string.Join("; ", o.partial.Take(2).Select(HotReloadReasons.Explain)) + file + (NeedsRecompile(o) ? " · Unity will recompile" : "");
                case "no_change": return "No code change to patch" + file;
                case "compile_error": return "Compile error: " + (o.details.FirstOrDefault() ?? o.message) + file;
                case "not_applied": return o.message + file + " · Unity will recompile";
                default: return o.message + file;
            }
        }

        private static string ShortMember(string member)
        {
            var scope = member.IndexOf("::", StringComparison.Ordinal);
            var space = scope > 0 ? member.LastIndexOf(' ', scope) : -1;
            return space >= 0 ? member.Substring(space + 1) : member;
        }

        private static string Describe(Outcome o) => o.verdict switch
        {
            "applied" => "Patched: " + string.Join(", ", o.members.Take(5)),
            "partial" => "Patched with limits: " + string.Join("; ", o.partial),
            "no_change" => "No code change to patch",
            "not_applied" => "Not patched: " + string.Join("; ", o.details.Take(3)),
            _ => o.verdict,
        };

        private static void ReapplyAfterReload()
        {
            var latest = new Dictionary<string, Outcome>();
            foreach (var (_, path) in OutcomeFiles())
            {
                try
                {
                    var o = JsonUtility.FromJson<Outcome>(File.ReadAllText(path));
                    if (o.baseline != BaselineStamp(o.assembly)) continue;
                    if (o.mode == "corrected" && (o.verdict == "compile_error" || o.verdict == "not_applied")) { latest.Remove(o.assembly); continue; }
                    if (o.verdict == "compile_error" || o.verdict == "not_applied") continue;
                    if (string.IsNullOrEmpty(o.patch) || File.Exists(o.patch)) latest[o.assembly] = o;
                }
                catch (Exception) { }
            }
            var patches = latest.Values.Where(o => !string.IsNullOrEmpty(o.patch)).ToList();
            if (patches.Count > 0 && Debugger.IsAttached)
            {
                recompileWanted = true;
                return;
            }
            foreach (var o in patches)
            {
                try
                {
                    var inlined = ApplyGuarded(o);
                    if (o.seq > lastSeq) reapplied[o.assembly] = (o.seq, inlined);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[KitWright Hot Reload] Could not re-apply patch {o.seq} after the reload: {e.Message}");
                    recompileWanted = true;
                    SessionState.SetBool(RecompileWantedKey, true);
                }
            }
        }

        private static IEnumerable<(int seq, string path)> OutcomeFiles()
        {
            if (!Directory.Exists(OutDir)) yield break;
            foreach (var path in Directory.GetFiles(OutDir, "outcome-*.json").OrderBy(p => p, StringComparer.Ordinal))
                if (int.TryParse(Path.GetFileNameWithoutExtension(path).Substring("outcome-".Length), out var seq)) yield return (seq, path);
        }

        private static int LatestSeqOnDisk() => OutcomeFiles().Select(f => f.seq).DefaultIfEmpty(0).Max();

        private static string StampOnDisk(string assembly) =>
            File.GetLastWriteTimeUtc(Path.Combine(AssembliesDir, assembly + ".dll")).Ticks.ToString(CultureInfo.InvariantCulture);

        private static string BaselineStamp(string assembly) =>
            assembly != null && loadedStamps.TryGetValue(assembly, out var stamp) ? stamp : "";

        internal static Dictionary<string, string> StampsIn(string dir) => Directory.Exists(dir)
            ? new DirectoryInfo(dir).EnumerateFiles("*.dll").ToDictionary(
                f => Path.GetFileNameWithoutExtension(f.Name), f => f.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>();

        private static void EnsureServer()
        {
            var pid = SessionState.GetInt(ServerPidKey, 0);
            if (pid != 0 && IsAlive(pid)) return;
            if (pid != 0) RecompileIfSavedUnanswered();

            var root = Path.GetFullPath(".");
            var info = new ProcessStartInfo(FindDotnet(EditorApplication.applicationContentsPath), $"\"{ServerPath()}\" serve \"{root}\" {Process.GetCurrentProcess().Id}")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            };
            var key = new byte[32];
            using (var random = System.Security.Cryptography.RandomNumberGenerator.Create()) random.GetBytes(key);
            var pipe = $"kw-edit-{Process.GetCurrentProcess().Id}-{Guid.NewGuid().ToString("N").Substring(0, 8)}";
            info.EnvironmentVariables["KW_SNIPPET_PIPE"] = pipe;
            info.EnvironmentVariables["KW_SNIPPET_KEY"] = Convert.ToBase64String(key);
            SessionState.SetString(SnippetPipeKey, pipe + "|" + Convert.ToBase64String(key));
            SessionState.SetString(ServerStartKey, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
            Process process = null;
            try { process = Process.Start(info); }
            catch (System.ComponentModel.Win32Exception e) { Debug.LogWarning("[KitWright Hot Reload] Cannot start the patch server: " + e.Message); }
            SessionState.SetInt(ServerPidKey, process?.Id ?? 0);
        }

        internal static string FindDotnet(string contents) => new[] { "", Path.Combine("Resources", "Scripting") }
            .Select(dir => Path.Combine(contents, dir, "NetCoreRuntime", Application.platform == RuntimePlatform.WindowsEditor ? "dotnet.exe" : "dotnet"))
            .FirstOrDefault(File.Exists);

        private static string serverPath;

        private static string ServerPath() => serverPath ??= Path.Combine(
            UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(HotReloadEngine).Assembly)?.resolvedPath
                ?? RootAbove(UnityEditor.Compilation.CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName("KitWright.HotReload.Editor")),
            "Server~", "bin", "KitWright.PatchServer.dll");

        internal static string RootAbove(string asmdef) => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(asmdef) ?? "", "..", ".."));

        private static bool IsAlive(int pid, string name = "dotnet")
        {
            if (pid <= 0) return false;
            try
            {
                using (var process = Process.GetProcessById(pid))
                    return !process.HasExited && Path.GetFileName(process.ProcessName).StartsWith(name, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        private static void DisableAutoRefresh()
        {
            if (!EditorPrefs.HasKey(SavedAutoRefreshKey))
                EditorPrefs.SetString(SavedAutoRefreshKey,
                    string.Join(",", AutoRefreshKeys.Select(k => EditorPrefs.HasKey(k) ? EditorPrefs.GetInt(k).ToString() : "-")));
            foreach (var key in AutoRefreshKeys)
                EditorPrefs.SetInt(key, 0);
            Directory.CreateDirectory(HoldersDir);
            File.WriteAllText(HoldFile(HoldersDir), "");
            EditorApplication.quitting -= ReleaseAutoRefresh;
            EditorApplication.quitting += ReleaseAutoRefresh;
        }

        private static void ReleaseAutoRefresh()
        {
            if (Directory.Exists(HoldersDir))
            {
                File.Delete(HoldFile(HoldersDir));
                if (AnotherEditorHolds(HoldersDir))
                {
                    Debug.LogWarning("[KitWright Hot Reload] Auto Refresh stays off while another open Editor patches code; use Assets > Refresh in this one.");
                    return;
                }
            }
            RestoreAutoRefresh();
        }

        internal static string HoldFile(string dir) => Path.Combine(dir, Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));

        internal static bool AnotherEditorHolds(string dir)
        {
            var held = false;
            foreach (var file in Directory.GetFiles(dir))
            {
                if (int.TryParse(Path.GetFileName(file), out var pid) && IsAlive(pid, "Unity")) held = true;
                else File.Delete(file);
            }
            return held;
        }

        private static void RestoreAutoRefresh()
        {
            var saved = EditorPrefs.GetString(SavedAutoRefreshKey, "").Split(',');
            if (saved.Length != AutoRefreshKeys.Length)
                return;
            for (var i = 0; i < saved.Length; i++)
            {
                if (EditorPrefs.GetInt(AutoRefreshKeys[i]) != 0)
                    continue;
                if (saved[i] == "-")
                    EditorPrefs.DeleteKey(AutoRefreshKeys[i]);
                else if (int.TryParse(saved[i], out var value))
                    EditorPrefs.SetInt(AutoRefreshKeys[i], value);
            }
            EditorPrefs.DeleteKey(SavedAutoRefreshKey);
        }

        [Serializable]
        private sealed class HistoryData
        {
            public List<Outcome> items = new List<Outcome>();
        }

        private static void SaveHistory()
        {
            lock (historyLock)
                SessionState.SetString(HistoryKey, JsonUtility.ToJson(new HistoryData { items = history }));
        }

        private static void LoadHistory()
        {
            lock (historyLock)
            {
                history.Clear();
                var json = SessionState.GetString(HistoryKey, "");
                if (string.IsNullOrEmpty(json)) return;
                try { history.AddRange(JsonUtility.FromJson<HistoryData>(json).items); }
                catch (Exception) { }
            }
        }
    }
}
