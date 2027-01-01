// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace KitWright.PatchServer
{
    // Watches the project's scripts and writes one outcome (plus a patch assembly when there is one) per batch of edits
    // into Library/KitWright/HotReload. The Editor polls that folder. Unity's own compile of an assembly rebuilds its
    // baseline, so a patch is always relative to the code the Editor has loaded.
    internal sealed class PatchServer
    {
        private readonly string root;
        private readonly string outDir;
        private readonly Dictionary<string, Watched> assemblies = new Dictionary<string, Watched>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<string> changes = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<string> compiled = new ConcurrentQueue<string>();
        private const int KeptOutcomes = 100;
        private const int PruneEvery = 50;
        // Events this close together are one save of several files.
        private const int QuietMs = 50;
        private const int MaxQuietWaitMs = 1000;
        // The build starts this soon after an event, inside the quiet time: the files of one "save all" arrive closer together.
        private const int GraceMs = 10;
        private long lastEvent;
        // The first event since the files were last read; 0 while there is none.
        private long nextEvent;
        // When the edits not answered for yet began; 0 when there are none.
        internal long burstStart;
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private int seq;
        // Set by an internal error: what Edited holds may never have been answered for, so a repeat stays unanswered.
        private bool faulted;
        // Write time and length of each file as last dealt with: Windows reports one write more than once.
        private readonly Dictionary<string, string> answered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private int prunedAt;
        private volatile bool rescan;
        private TextWriter log;

        // The assemblies whose running code is ahead of their dll. Replaced as a whole, never changed: the threads that compile snippets read it.
        private volatile IReadOnlyDictionary<string, EditedAssembly> edited = new Dictionary<string, EditedAssembly>();

        private void SetEdited(string assembly, EditedAssembly now)
        {
            var next = edited.Where(e => e.Key != assembly).ToDictionary(e => e.Key, e => e.Value);
            if (now != null) next[assembly] = now;
            edited = next;
        }

        // The Editor names a pipe when it starts the server, and asks on it for the snippets it runs while patches are in.
        private void ListenForSnippets()
        {
            var pipe = Environment.GetEnvironmentVariable("KW_SNIPPET_PIPE");
            if (string.IsNullOrEmpty(pipe)) return;
            var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("KW_SNIPPET_KEY") ?? "");
            new Thread(() =>
            {
                // Without it those snippets fail as they do without a patch server, which is no reason to stop patching.
                try { SnippetServer.Listen(pipe, key, () => edited); }
                catch (Exception e) { Log("no snippets: " + e.Message); }
            }) { IsBackground = true }.Start();
        }

        private sealed class Watched
        {
            public string Name;
            public AssemblyBuild Build;
            public Image Baseline;
            public string BaselineStamp;
            public HashSet<string> Sources;
            public List<string> Stale;
            public readonly Dictionary<string, string> Edited = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // What each edited file held when the baseline was built, so an edit put back does not count as one.
            public readonly Dictionary<string, string> Original = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // The latest texts each edited file had since then: a compile took one of them, and not always the last.
            public readonly Dictionary<string, List<string>> Texts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            public bool HasEdits => Edited.Any(e => e.Value != (Original.TryGetValue(e.Key, out var text) ? text : null));

            // Read on the first edit: an assembly nobody edits never pays for it.
            public BaselineModule BaselineModule;

            // Counts the edits, so that a result built from an older state can be told from the current one.
            public int EditStamp;
            // The static initializers (`Type::field`) sent to the Editor since this baseline: one that is back at the
            // baseline's code is sent again, for the Editor to run.
            public readonly HashSet<string> InitFields = new HashSet<string>();
            // The new types the patches sent since this baseline declared, by full name: the Editor has their assemblies loaded.
            public readonly Dictionary<string, EarlierType> EarlierTypes = new Dictionary<string, EarlierType>();
            // The patch built from the edits as they stood at LastResultStamp: assemblies that depend on this one call into it.
            public PatchResult LastResult;
            public int LastResultStamp;
            public List<string> LastFiles = new List<string>();
            // Set when Unity's compile gave the assembly a new baseline: nothing built from this one is of use any more.
            public volatile bool Replaced;

            public List<string> EditedFiles() =>
                Edited.Where(e => e.Value != null && e.Value != (Original.TryGetValue(e.Key, out var text) ? text : null)).Select(e => e.Key).ToList();

            public bool HasDeletedFile => Edited.Any(e => e.Value == null && Original.TryGetValue(e.Key, out var text) && text != null);
        }

        // Switches for testing the slim build: an environment variable, or an empty file in the output folder (the Editor
        // starts the server with its own environment, so a file is the way to flip one without restarting it).
        private bool SlimDisabled => Environment.GetEnvironmentVariable("KW_NO_SLIM") == "1" || File.Exists(Path.Combine(outDir, "no-slim"));
        private bool VerifySlim => Environment.GetEnvironmentVariable("KW_VERIFY_SLIM") == "1" || File.Exists(Path.Combine(outDir, "verify-slim"));

        public PatchServer(string projectRoot)
        {
            root = Path.GetFullPath(projectRoot);
            outDir = Path.Combine(root, "Library", "KitWright", "HotReload");
        }

        private int editorPid;

        public int Run(int unityPid)
        {
            editorPid = unityPid;
            Directory.CreateDirectory(outDir);
            // The verification thread writes to the log too.
            log = TextWriter.Synchronized(new StreamWriter(Path.Combine(outDir, "server.log"), append: true) { AutoFlush = true });
            try { return Serve(unityPid); }
            catch (Exception e) { Log("fatal: " + e); return 1; }
            finally { log.Dispose(); }
        }

        private int Serve(int unityPid)
        {
            Log($"start pid {Environment.ProcessId}, unity {unityPid}, roslyn {RoslynLoader.LoadedVersion}");
            // The Editor remembers the last outcome it read across server restarts, so numbering carries on.
            seq = Directory.GetFiles(outDir, "outcome-*.json")
                .Select(f => int.TryParse(Path.GetFileNameWithoutExtension(f).Substring("outcome-".Length), out var n) ? n : 0)
                .DefaultIfEmpty(0).Max();
            PruneOutcomes(outDir, KeptOutcomes);
            prunedAt = seq;
            WriteStatus("starting");
            ListenForSnippets();

            using var sources = Watch("Assets");
            using var embeddedPackages = Watch("Packages");

            var scriptAssemblies = Path.Combine(root, "Library", "ScriptAssemblies");
            Directory.CreateDirectory(scriptAssemblies);
            using var dlls = new FileSystemWatcher(scriptAssemblies, "*.dll") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            dlls.Changed += (_, e) => compiled.Enqueue(Path.GetFileNameWithoutExtension(e.Name));
            dlls.Created += (_, e) => compiled.Enqueue(Path.GetFileNameWithoutExtension(e.Name));
            dlls.Renamed += (_, e) => compiled.Enqueue(Path.GetFileNameWithoutExtension(e.Name));
            dlls.EnableRaisingEvents = true;

            // Watchers first: an edit saved while the baselines build is processed after them, not lost.
            // The assemblies of Assets are the ones edited all day: they come first and the server is ready after them.
            // The rest (package assemblies, dozens on a big project) are built while it waits for edits.
            var discovered = DiscoverAssemblies();
            foreach (var name in discovered.Where(HasAssetsSources)) Rebase(name);
            foreach (var name in discovered.Where(n => !assemblies.ContainsKey(n))) QueueBaseline(name);
            warmUp = assemblies.Values.OrderByDescending(w => w.Sources.Count).FirstOrDefault();
            WriteStatus("ready");
            FreeBaselineGarbage();

            while (true)
            {
                if (unityPid > 0 && !IsAlive(unityPid)) { Log("unity exited"); return 0; }
                var worked = false;
                // A disk or sharing error in any step must cost that step, not the server.
                try { worked = Step(); }
                catch (Exception e)
                {
                    Log("server loop: " + e);
                    Thread.Sleep(500);
                }
                if (!worked) wake.WaitOne(50);
            }
        }

        // One pass of the loop; true when it built something that a baseline build behind it should not wait for.
        private bool Step()
        {
            if (!compiled.IsEmpty)
            {
                // What was answered so far is about the code from before this compile.
                WriteStatus("busy");
                Thread.Sleep(1000);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (compiled.TryDequeue(out var n)) names.Add(n);
                foreach (var n in names.Where(n => assemblies.ContainsKey(n) || IsProjectAssembly(n))) Rebase(n);
                foreach (var w in assemblies.Values)
                {
                    try
                    {
                        if (!w.Build.ReloadReferences()) continue;
                        CancelVerification(w);
                        w.BaselineModule = null;
                    }
                    catch (Exception e) { Log($"cannot reread the references of {w.Name}: {e.Message}"); }
                }
                WriteStatus("ready");
                FreeBaselineGarbage();
                // A new baseline is as cold as the first one: the next edit would pay for reading it.
                warmUp = assemblies.Values.Where(w => names.Contains(w.Name)).OrderByDescending(w => w.Sources.Count).FirstOrDefault() ?? warmUp;
            }
            if (rebaseRetries.Count > 0)
            {
                var now = Environment.TickCount64;
                var due = rebaseRetries.Where(r => r.Value.due <= now).Select(r => r.Key).ToList();
                foreach (var name in due) Rebase(name);
                if (due.Count > 0) WriteStatus("ready");
            }
            if (rescan)
            {
                rescan = false;
                RescanAll();
            }
            if (!corrections.IsEmpty) ApplyCorrections();
            if (unwrittenStatus != null) WriteStatus(unwrittenStatus);
            if (!changes.IsEmpty)
            {
                if (burstStart == 0) burstStart = Stopwatch.GetTimestamp();
                // Before the wait: an Editor that reads "ready" may take it that no saved file is left to answer for.
                WriteStatus("busy");
                WaitForQuiet(wake, GraceMs, MaxQuietWaitMs);
                // A script that is gone or empty even so is being written: there is nothing to get a head start on.
                if (changes.Any(Unfinished)) WaitForQuiet(wake, QuietMs - GraceMs, MaxQuietWaitMs);
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (changes.TryDequeue(out var path)) paths.Add(path);
                try
                {
                    // Held: the status stays "busy", and the same paths are in the queue again.
                    if (!Process(paths)) return true;
                }
                catch (Exception e) { faulted = true; Log("process failed: " + e); WriteOutcome(new Dictionary<string, object> { ["verdict"] = "not_applied", ["message"] = "Patch server error: " + e.Message, ["details"] = new[] { e.ToString() } }); }
                burstStart = 0;
                if (changes.IsEmpty) WriteStatus("ready");
                return false;
            }
            if (warmUp != null)
            {
                WarmUp();
                return true;
            }
            if (compiled.IsEmpty && pendingBaselines.Count > 0)
            {
                BuildNextBaseline();
                return true;
            }
            if (seq - prunedAt >= PruneEvery)
            {
                prunedAt = seq;
                PruneOutcomes(outDir, KeptOutcomes);
            }
            return false;
        }

        internal static void WaitForQuiet(WaitHandle wake, int quietMs, int maxMs)
        {
            var waited = Stopwatch.StartNew();
            while (wake.WaitOne(quietMs) && waited.ElapsedMilliseconds < maxMs) { }
        }

        private static bool Unfinished(string path)
        {
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
            var file = new FileInfo(path);
            return !file.Exists || file.Length == 0;
        }

        // Marks the start of a read, for Settled. Returns the last event before it.
        internal long BeginRead()
        {
            Interlocked.Exchange(ref nextEvent, 0);
            return Interlocked.Read(ref lastEvent);
        }

        // Nothing goes out, and nothing dearer than the edited files is compiled, on what may be half a save. What was read
        // stands when no event came within QuietMs of the one before it, or when the files still hold it once they are quiet.
        internal bool Settled(Dictionary<string, string> read, long lastSeen)
        {
            var quiet = QuietMs * Stopwatch.Frequency / 1000;
            var deadline = burstStart + MaxQuietWaitMs * Stopwatch.Frequency / 1000;
            long now, next, until;
            while (true)
            {
                now = Stopwatch.GetTimestamp();
                next = Interlocked.Read(ref nextEvent);
                until = next == 0 ? lastSeen + quiet : Math.Min(Interlocked.Read(ref lastEvent) + quiet, deadline);
                if (now >= until) break;
                wake.WaitOne((int)((until - now) * 1000 / Stopwatch.Frequency) + 1);
            }
            if ((next == 0 ? now : next) - lastSeen >= quiet) return true;
            // A writer that never stops is answered after MaxQuietWaitMs all the same.
            return now - Interlocked.Read(ref lastEvent) < quiet || Unchanged(read);
        }

        internal bool Unchanged(Dictionary<string, string> read)
        {
            while (changes.TryDequeue(out var path))
                if (!read.ContainsKey(Path.GetFullPath(path)))
                {
                    changes.Enqueue(path);
                    return false;
                }
            return read.All(r => (File.Exists(r.Key) ? ReadShared(r.Key) : null) == r.Value);
        }

        private Watched warmUp;

        // The first patch of a server pays for reading the baseline with Cecil and for compiling the patch path, so
        // the assembly edited all day runs it once on an edit that is never written while nothing waits.
        private void WarmUp()
        {
            var w = warmUp;
            warmUp = null;
            if (SlimDisabled || w.Replaced || w.Sources.Count == 0) return;
            var sw = Stopwatch.StartNew();
            try
            {
                var (path, edit) = w.Build.WarmUpEdit();
                var text = w.Build.CurrentText(path);
                if (edit != null) w.Build.SetSource(path, edit);
                try
                {
                    var image = w.Build.EmitSlim(new[] { path }, w.Baseline.Pe, out _);
                    if (image == null) return;
                    w.BaselineModule ??= new BaselineModule(w.Baseline, w.Build.CecilResolver(false));
                    PatchBuilder.BuildSlim(w.BaselineModule, image, w.Name, 0, w.Build.CecilResolver(false), UsedByOthers(w.Name));
                }
                finally
                {
                    if (edit != null) w.Build.SetSource(path, text);
                }
                w.BaselineModule.CallersOf(0);
                w.BaselineModule.InBurstCode(0);
                w.BaselineModule.LoadedToken(w.BaselineModule.Types.Values.First(t => t.HasMethods).Methods[0]);
                Log($"warmed up {w.Name} in {sw.ElapsedMilliseconds} ms");
            }
            catch (Exception e) { Log($"warm up of {w.Name} failed: {e.Message}"); }
        }

        private readonly Queue<string> pendingBaselines = new Queue<string>();
        private readonly Dictionary<string, string> pendingSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private bool HasAssetsSources(string name)
        {
            var rsp = Rsp.FindEditorRsp(root, name);
            return rsp != null && File.ReadLines(rsp).Any(l => l.StartsWith("\"Assets/", StringComparison.Ordinal));
        }

        private void QueueBaseline(string name)
        {
            try
            {
                var rsp = Rsp.Read(root, Rsp.FindEditorRsp(root, name));
                foreach (var source in rsp.Sources) pendingSources[rsp.Resolve(source)] = name;
                pendingBaselines.Enqueue(name);
            }
            catch (Exception e)
            {
                Log($"cannot queue {name}: {e.Message}");
            }
        }

        private void BuildNextBaseline()
        {
            var name = pendingBaselines.Dequeue();
            if (!assemblies.ContainsKey(name) && !rebaseRetries.ContainsKey(name)) Rebase(name);
            if (pendingBaselines.Count == 0) { pendingSources.Clear(); Log("every baseline is built"); }
            WriteStatus("ready");
            FreeBaselineGarbage();
        }

        // The server then idles for minutes, and an idle process never collects what building the baselines left behind.
        private void FreeBaselineGarbage()
        {
            if (pendingBaselines.Count > 0) return;
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect();
        }

        private FileSystemWatcher Watch(string folder)
        {
            var path = Path.Combine(root, folder);
            if (!Directory.Exists(path)) return null;
            var watcher = new FileSystemWatcher(path, "*.cs")
            {
                IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            FileSystemEventHandler onChange = (_, e) => Changed(e.FullPath);
            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += (_, e) => Changed(e.OldFullPath, e.FullPath);
            // A full buffer drops events without saying which, so every file is compared with the text the build holds.
            watcher.Error += (_, e) => { Log("watcher error: " + e.GetException().Message); rescan = true; };
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        internal void Changed(params string[] paths)
        {
            var now = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref lastEvent, now);
            Interlocked.CompareExchange(ref nextEvent, now, 0);
            foreach (var path in paths) changes.Enqueue(path);
            wake.Set();
            // The loop may be seconds into a baseline or the warm-up, and "ready" would say this file is answered for.
            // Off this thread: a late next event would look like a finished save to Settled.
            ThreadPool.QueueUserWorkItem(_ => MarkBusy());
        }

        private void RescanAll()
        {
            foreach (var w in assemblies.Values)
                foreach (var path in w.Sources.Concat(w.Edited.Keys).Distinct())
                {
                    var text = File.Exists(path) ? ReadShared(path) : null;
                    if (text != w.Build.CurrentText(path)) changes.Enqueue(path);
                }
        }

        // Every launch and reload reads all outcome files, so a long-lived project must not pile them up. Older than the
        // last `keep`, these stay: what each assembly is patched to now, and every patch that a kept one requires.
        internal static void PruneOutcomes(string outDir, int keep)
        {
            var files = Directory.GetFiles(outDir, "outcome-*.json").OrderBy(f => f, StringComparer.Ordinal).ToList();
            var outcomes = new List<(string File, string Assembly, bool Decides, string Patch, List<string> Requires)>();
            foreach (var file in files)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var o = doc.RootElement;
                    string Text(string name) => o.TryGetProperty(name, out var v) ? v.GetString() : null;
                    var verdict = Text("verdict");
                    outcomes.Add((file, Text("assembly"),
                        // As HotReloadEngine.ReapplyAfterReload reads them: a failure decides only when it takes a patch back.
                        Text("mode") == "corrected" || (verdict != "compile_error" && verdict != "not_applied" && verdict != "same"),
                        Text("patch") is string patch ? Path.GetFullPath(patch) : null,
                        o.TryGetProperty("requires", out var r) ? r.EnumerateArray().Select(x => x.GetString()).Select(x => Path.GetFullPath(x.Substring(x.IndexOf('\t') + 1))).ToList() : new List<string>()));
                }
                catch (Exception) { }
            }

            var kept = new HashSet<string>(files.TakeLast(keep));
            kept.UnionWith(outcomes.Where(o => o.Decides && o.Assembly != null).GroupBy(o => o.Assembly).Select(g => g.Last().File));
            // Newest first: a patch requires only earlier ones.
            var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var patches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in Enumerable.Reverse(outcomes))
            {
                if (!kept.Contains(o.File) && !(o.Patch != null && required.Contains(o.Patch))) continue;
                kept.Add(o.File);
                if (o.Patch != null) patches.Add(o.Patch);
                patches.UnionWith(o.Requires);
                required.UnionWith(o.Requires);
            }

            foreach (var file in files.Where(f => !kept.Contains(f))) TryDelete(file);
            foreach (var patch in Directory.GetFiles(outDir, "patch-*"))
                if (!patches.Contains(Path.GetFullPath(Path.ChangeExtension(patch, ".dll")))) TryDelete(patch);
        }

        private IEnumerable<string> DiscoverAssemblies()
        {
            var artifacts = Path.Combine(root, "Library", "Bee", "artifacts");
            if (!Directory.Exists(artifacts)) return Enumerable.Empty<string>();
            return Directory.GetDirectories(artifacts, "*E.dag")
                .SelectMany(d => Directory.GetFiles(d, "*.rsp"))
                .Where(f => !f.EndsWith(".mvfrm.rsp", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileNameWithoutExtension)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .AsParallel().AsOrdered()
                .Where(IsProjectAssembly)
                .ToList();
        }

        // The verification thread asks too.
        private readonly ConcurrentDictionary<string, (long at, List<string> names)> referrers = new ConcurrentDictionary<string, (long, List<string>)>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (DateTime written, HashSet<string> members)> membersUsed = new ConcurrentDictionary<string, (DateTime, HashSet<string>)>(StringComparer.OrdinalIgnoreCase);

        // Whether code a patch of this assembly does not reach may use a member (a PatchBuilder.UseKey): another assembly
        // of the project, as Unity compiled it or as a patch left it. Read when the first member is asked about.
        // A bare name is a constant's, which leaves no reference in the code that copied it: only the sources name it.
        internal Func<string, bool> UsedByOthers(string name)
        {
            var used = UsesOf(name);
            return member => !member.Contains("::") ? NamedByOthers(name, member) : used.Value == null || used.Value.Any(members => members.Contains(member));
        }

        // Carried.ClosedElsewhere.
        internal Func<string, IEnumerable<string>> ClosedByOthers(string name)
        {
            var used = UsesOf(name);
            return of => (used.Value ?? new List<HashSet<string>>()).SelectMany(members => members.Where(m => m.StartsWith(of + "\t", StringComparison.Ordinal))).Select(m => m.Substring(of.Length + 1)).Distinct();
        }

        private Lazy<List<HashSet<string>>> UsesOf(string name) =>
            new Lazy<List<HashSet<string>>>(() =>
            {
                try
                {
                    var others = Referrers(name);
                    var patches = others.Count == 0 ? new string[0] : Directory.GetFiles(outDir, "patch-*.dll");
                    return others.Select(o => Path.Combine(root, "Library", "ScriptAssemblies", o + ".dll"))
                        .Concat(patches.Where(f => others.Any(o => IsPatchOf(o, f)))).AsParallel().Select(MembersUsedBy).ToList();
                }
                catch (Exception e)
                {
                    Log($"cannot tell what other assemblies use of {name}: {e.Message}");
                    return null;
                }
            });

        private bool NamedByOthers(string name, string word)
        {
            try
            {
                var pattern = new Regex(@"\b" + Regex.Escape(word) + @"\b");
                return Referrers(name).Select(o => Rsp.FindEditorRsp(root, o)).Where(rsp => rsp != null).Select(rsp => Rsp.Read(root, rsp))
                    .SelectMany(rsp => rsp.Sources.Select(rsp.Resolve)).AsParallel().Any(f => File.Exists(f) && File.ReadAllText(f) is var text && text.Contains(word, StringComparison.Ordinal) && pattern.IsMatch(text));
            }
            catch (Exception e)
            {
                Log($"cannot tell whether other assemblies name {word}: {e.Message}");
                return true;
            }
        }

        // The names of the members of other assemblies a dll refers to, and the versions of generic code it runs. Bee keeps the response file of an assembly that is
        // gone: no dll, nothing loaded. What an earlier copy used still counts: a compile that failed elsewhere leaves that copy loaded.
        private HashSet<string> MembersUsedBy(string dll)
        {
            membersUsed.TryGetValue(dll, out var known);
            if (!File.Exists(dll)) return known.members ?? new HashSet<string>();
            var written = File.GetLastWriteTimeUtc(dll);
            if (known.members != null && known.written == written) return known.members;
            using var module = PatchBuilder.ReadModule(new Image { Pe = File.ReadAllBytes(dll) }, null);
            var members = module.GetMemberReferences().Select(PatchBuilder.UseKey).Concat(PatchBuilder.ClosedGenerics(module)).ToHashSet();
            if (known.members != null) members.UnionWith(known.members);
            membersUsed[dll] = (written, members);
            return members;
        }

        // The other assemblies of the project that reference this one, read from their response files and remembered for a short while.
        internal List<string> Referrers(string name)
        {
            var now = Environment.TickCount64;
            if (referrers.TryGetValue(name, out var known) && now - known.at < 30000) return known.names;
            var artifacts = Path.Combine(root, "Library", "Bee", "artifacts");
            var names = !Directory.Exists(artifacts) ? new List<string>() : Directory.GetDirectories(artifacts, "*E.dag").Concat(Directory.GetDirectories(artifacts, "*EDbg.dag"))
                .SelectMany(d => Directory.GetFiles(d, "*.rsp")).Where(f => !f.EndsWith(".mvfrm.rsp", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(o => !o.Equals(name, StringComparison.OrdinalIgnoreCase)).AsParallel()
                .Where(o => Rsp.FindEditorRsp(root, o) is { } rsp && Rsp.Read(root, rsp).References.Any(r => StripRef(Path.GetFileNameWithoutExtension(r)).Equals(name, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            referrers[name] = (now, names);
            return names;
        }

        private bool IsProjectAssembly(string name)
        {
            var rsp = Rsp.FindEditorRsp(root, name);
            if (rsp == null) return false;
            return File.ReadLines(rsp).Any(l => l.StartsWith("\"Assets/", StringComparison.Ordinal) || l.StartsWith("\"Packages/", StringComparison.Ordinal));
        }

        private readonly Dictionary<string, (int tried, long due)> rebaseRetries = new Dictionary<string, (int, long)>(StringComparer.OrdinalIgnoreCase);
        private static readonly int[] RebaseRetrySeconds = { 2, 5, 10 };

        // Bee may be mid-write; a failed rebase must not take the server down, and is tried again a few times.
        private void Rebase(string name)
        {
            var built = false;
            try { built = RebaseOrThrow(name); }
            catch (Exception e)
            {
                Log($"baseline {name} failed: {e}");
                assemblies.Remove(name);
            }
            if (built) { rebaseRetries.Remove(name); return; }
            rebaseRetries.TryGetValue(name, out var retry);
            if (retry.tried >= RebaseRetrySeconds.Length)
            {
                rebaseRetries.Remove(name);
                Log($"baseline {name}: giving up after {retry.tried} retries");
                return;
            }
            rebaseRetries[name] = (retry.tried + 1, Environment.TickCount64 + RebaseRetrySeconds[retry.tried] * 1000L);
        }

        // False when the baseline could not be built, so that it is worth trying again.
        private bool RebaseOrThrow(string name)
        {
            SetEdited(name, null);
            var sw = Stopwatch.StartNew();
            var rspPath = Rsp.FindEditorRsp(root, name);
            if (rspPath == null) { assemblies.Remove(name); return true; }
            var rsp = Rsp.Read(root, rspPath);
            var build = new AssemblyBuild(rsp);
            build.Load();
            var dll = Path.Combine(root, "Library", "ScriptAssemblies", name + ".dll");
            var late = File.Exists(dll) ? AssemblyBuild.NotIn(dll, rsp.Sources.Select(rsp.Resolve).Where(File.Exists)) : new List<string>();
            var restored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (assemblies.TryGetValue(name, out var previous))
            {
                // With the text the dll does hold, a file saved while Unity compiled is an edit like any other, not a reason to compile again.
                foreach (var file in late)
                {
                    var texts = previous.Texts.TryGetValue(file, out var earlier) ? earlier : new List<string>();
                    if (AssemblyBuild.TextIn(dll, file, texts.Append(previous.Build.CurrentText(file))) is { } text) restored[file] = text;
                }
                // All or none: old and new files together need not compile, and one unknown text refuses the assembly anyway.
                if (restored.Count < late.Count) restored.Clear();
                foreach (var (file, text) in restored) build.SetSource(file, text);
                // Not in the dll: what was answered for them went with the old code.
                foreach (var file in late.Concat(previous.Edited.Keys.Except(rsp.Sources.Select(rsp.Resolve), StringComparer.OrdinalIgnoreCase)))
                    changes.Enqueue(file);
            }
            build.RunGenerators();
            List<string> errors = null;
            var image = build.UnityBaseline(restored.Keys) ?? Emit(build, out errors);
            if (image == null) { Log($"baseline {name} failed: {errors.FirstOrDefault()}"); assemblies.Remove(name); return false; }
            if (previous != null)
            {
                previous.Replaced = true;
                CancelVerification(previous);
            }
            assemblies[name] = new Watched
            {
                Name = name, Build = build, Baseline = image,
                BaselineStamp = File.Exists(dll) ? File.GetLastWriteTimeUtc(dll).Ticks.ToString() : "",
                Sources = new HashSet<string>(rsp.Sources.Select(rsp.Resolve), StringComparer.OrdinalIgnoreCase),
                // A source edited after Unity wrote the dll is not in the loaded code; a patch against it would be wrong.
                Stale = restored.Count > 0 ? new List<string>() : late,
            };
            // The first baseline of a server may be a restart inside an Editor session that still holds those patches.
            if (previous != null) foreach (var f in Directory.GetFiles(outDir, "patch-*").Where(f => IsPatchOf(name, f))) TryDelete(f);
            Log($"baseline {name}: {rsp.Sources.Count} files in {sw.ElapsedMilliseconds} ms");
            return true;
        }

        // "patch-Assembly-CSharp-*" would also take the patches of Assembly-CSharp-Editor.
        private static bool IsPatchOf(string name, string file)
        {
            var prefix = $"patch-{name}-";
            var own = Path.GetFileNameWithoutExtension(file);
            return own.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(own.Substring(prefix.Length), out _);
        }

        private static Image Emit(AssemblyBuild build, out List<string> errors)
        {
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var r = build.Emit(pe, pdb);
            errors = r.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(Format).ToList();
            return r.Success ? new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() } : null;
        }

        private static string Format(Diagnostic d)
        {
            var span = d.Location.GetMappedLineSpan();
            return span.IsValid
                ? $"{span.Path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): {d.Severity.ToString().ToLowerInvariant()} {d.Id}: {d.GetMessage()}"
                : $"{d.Severity.ToString().ToLowerInvariant()} {d.Id}: {d.GetMessage()}";
        }

        // The text, and the write time and length the file had while it was read: a save that lands in between is read again.
        private static (string text, string stamp) ReadStamped(string path)
        {
            static string Stamp(FileInfo file) => file.Exists ? $"{file.LastWriteTimeUtc.Ticks}\t{file.Length}" : null;
            var before = Stamp(new FileInfo(path));
            for (var i = 0; ; i++)
            {
                var text = before == null ? null : ReadShared(path);
                var after = Stamp(new FileInfo(path));
                // Never still: no stamp, so nothing is taken for answered.
                if (after == before || i == 3) return (text, after == before ? after : null);
                before = after;
            }
        }

        // False when nothing was sent out because a save was still going on.
        private bool Process(HashSet<string> paths)
        {
            var touched = new List<Watched>();
            var files = new List<string>();
            // Write time and length of each file, taken before its text is read: the Editor compares them with the disk.
            var stamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var undo = new Stack<Action>();
            var read = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var unbuiltAssemblies = new HashSet<string>();
            var unchanged = new List<(Watched Owner, string Path)>();
            var settled = false;
            var lastSeen = BeginRead();
            bool Settle() => settled || (settled = Settled(read, lastSeen));
            // As if the pass had not been: an edit taken back before the next one then answers to nothing.
            bool Hold()
            {
                while (undo.Count > 0) undo.Pop()();
                foreach (var path in read.Keys) changes.Enqueue(path);
                return false;
            }

            foreach (var path in paths)
            {
                var full = Path.GetFullPath(path);
                var (text, stamp) = ReadStamped(full);
                read[full] = text;
                if (stamp != null) stamps[full] = $"{stamp}\t{Path.GetRelativePath(root, full).Replace('\\', '/')}";
                var owner = assemblies.Values.FirstOrDefault(w => w.Sources.Contains(full) || w.Edited.ContainsKey(full));
                if (owner == null && pendingSources.TryGetValue(full, out var unbuilt) && !assemblies.ContainsKey(unbuilt))
                {
                    // The baseline would be built from this very file, edit included, so nothing could be diffed against.
                    unbuiltAssemblies.Add(unbuilt);
                    files.Add(Path.GetRelativePath(root, full).Replace('\\', '/'));
                    continue;
                }
                if (owner == null)
                {
                    if (!File.Exists(full)) continue;
                    owner = OwnerForNewFile(full, out var ownerName);
                    if (owner == null)
                    {
                        // Auto-refresh is off, so an edit nobody answers for is never compiled.
                        if (ownerName != null && IsProjectAssembly(ownerName))
                        {
                            unbuiltAssemblies.Add(ownerName);
                            files.Add(Path.GetRelativePath(root, full).Replace('\\', '/'));
                        }
                        continue;
                    }
                }
                // A file saved after Unity's compile but before the baseline was read is already the baseline's text: Unity
                // still has to compile it, so a stale one is not "unchanged".
                if (owner.Edited.TryGetValue(full, out var previous)
                        ? previous == text
                        : text != null && owner.Sources.Contains(full) && owner.Build.CurrentText(full) == text && !owner.Stale.Contains(full))
                {
                    if (stamp == null || !answered.TryGetValue(full, out var known) || known != stamps[full]) unchanged.Add((owner, full));
                    continue;
                }
                if (!owner.Original.ContainsKey(full)) owner.Original[full] = owner.Build.CurrentText(full);
                if (!owner.Texts.TryGetValue(full, out var texts)) owner.Texts[full] = texts = new List<string>();
                if (texts.LastOrDefault() != owner.Build.CurrentText(full)) texts.Add(owner.Build.CurrentText(full));
                if (texts.Count > 8) texts.RemoveAt(0);
                var had = owner.Edited.ContainsKey(full);
                var (changed, before, edits, unverified) = (owner, owner.Build.CurrentText(full), owner.EditStamp, CancelVerification(owner));
                undo.Push(() =>
                {
                    if (had) changed.Edited[full] = previous;
                    else changed.Edited.Remove(full);
                    if (!had && before == null) changed.Build.Unadd(full);
                    else changed.Build.SetSource(full, before);
                    changed.EditStamp = edits;
                    if (unverified != null) ScheduleVerification(changed, unverified.Summary, unverified.Carried);
                });
                owner.Edited[full] = text;
                owner.Build.SetSource(full, text);
                owner.EditStamp++;
                if (!touched.Contains(owner)) touched.Add(owner);
                files.Add(Path.GetRelativePath(root, full).Replace('\\', '/'));
            }
            if (unbuiltAssemblies.Count > 0 && !Settle()) return Hold();
            foreach (var name in unbuiltAssemblies)
                WriteOutcome(new Dictionary<string, object>
                {
                    ["verdict"] = "not_applied", ["assembly"] = name, ["files"] = files,
                    ["message"] = $"{name} has no baseline yet, so this edit cannot be patched; Unity will compile it",
                    ["details"] = new[] { "The patch server builds the baselines of package assemblies in the background, and edits made before then (or after a baseline failed, see server.log) go through Unity's compile." },
                });
            // The text already answered for, saved again: without a stamp of it the Editor waits for an answer for good.
            if (!faulted && unchanged.Count > 0)
            {
                if (!Settle()) return Hold();
                foreach (var group in unchanged.GroupBy(u => u.Owner).Where(g => !touched.Contains(g.Key)))
                    WriteOutcome(new Dictionary<string, object>
                    {
                        ["verdict"] = "same", ["assembly"] = group.Key.Name, ["message"] = "The same text saved again",
                        ["files"] = group.Select(u => Path.GetRelativePath(root, u.Path).Replace('\\', '/')).ToList(),
                        ["read"] = group.Where(u => stamps.ContainsKey(u.Path)).Select(u => stamps[u.Path]).ToList(),
                    });
            }
            // Only its own files: another assembly's are answered for by that one's outcome.
            List<string> Read(Watched w) => stamps.Where(s => w.Edited.ContainsKey(s.Key) || unchanged.Contains((w, s.Key))).Select(s => s.Value).ToList();
            bool Done()
            {
                foreach (var pair in stamps) answered[pair.Key] = pair.Value;
                return true;
            }
            if (touched.Count == 0) return Done();
            files = files.Distinct().ToList();

            // An assembly that depends on an edited one is built after it: its patch may call what the other one gained.
            touched = touched.OrderBy(w => EditedDependencies(w).Any(touched.Contains) ? 1 : 0).ToList();
            foreach (var w in touched)
            {
                if (w.Stale.Count > 0)
                {
                    if (!Settle()) return Hold();
                    WriteOutcome(new Dictionary<string, object>
                    {
                        ["verdict"] = "not_applied", ["assembly"] = w.Name, ["files"] = files, ["baseline"] = w.BaselineStamp,
                        ["message"] = $"{w.Name} was compiled before {w.Stale.Count} of its files were last saved; recompile it in Unity first",
                        ["details"] = w.Stale.Take(10).Select(f => Path.GetRelativePath(root, f)).ToList(), ["read"] = Read(w),
                    });
                    continue;
                }
                var sw = Stopwatch.StartNew();
                var next = seq + 1;
                var mode = "full";
                string note = null;
                List<string> errors = null;
                var carried = new Carried(w.InitFields, w.EarlierTypes) { ClosedElsewhere = ClosedByOthers(w.Name) };
                var result = SlimDisabled ? null : TrySlim(w, next, carried, out note);
                // The whole assembly costs seconds: not on what may be half a save.
                if ((result == null || VerifySlim) && !Settle()) return Hold();
                if (result != null && VerifySlim)
                {
                    var whole = BuildFull(w, next, carried, out errors);
                    LogSlimMismatch(w, result, whole);
                    result = whole;
                    mode = "verified";
                }
                else if (result != null) mode = "slim";
                else result = BuildFull(w, next, carried, out errors);
                if (result == null && errors != null)
                {
                    result = BuildAgainstDependencies(w, next, carried);
                    if (result != null) mode = "dependency";
                }
                if (note != null) Log($"slim fallback in {w.Name}: {note}");
                if (!Settle()) return Hold();
                if (result == null)
                {
                    WriteFailure(w, files, errors, mode, Read(w));
                    continue;
                }

                w.LastFiles = files;
                WriteResult(w, result, files, mode, sw.ElapsedMilliseconds, Read(w));
                if (mode == "slim" && w.EditedFiles().Count > 0) ScheduleVerification(w, result.Summary(), carried);
            }
            return Done();
        }

        // The Editor takes a fast patch back only for a "corrected" failure, and reports a verdict only while its baseline
        // is the loaded one, so a failure carries both like any other outcome.
        private void WriteFailure(Watched w, List<string> files, List<string> errors, string mode, List<string> read = null)
        {
            if (mode == "corrected") SetEdited(w.Name, null);
            // The errors may come from the other assembly's new members, which this one is still compiled against the old of.
            var dependency = EditedDependency(w);
            WriteOutcome(dependency != null
                ? new Dictionary<string, object>
                {
                    ["verdict"] = "not_applied", ["assembly"] = w.Name, ["files"] = files, ["baseline"] = w.BaselineStamp, ["mode"] = mode,
                    ["message"] = $"{w.Name} does not compile against the loaded {dependency}, which has edits Unity has not compiled yet; recompile it in Unity", ["read"] = read,
                    ["details"] = errors.Take(20).ToList(),
                }
                : new Dictionary<string, object>
                {
                    ["verdict"] = "compile_error", ["assembly"] = w.Name, ["files"] = files, ["baseline"] = w.BaselineStamp, ["mode"] = mode,
                    ["message"] = $"{errors.Count} compile error(s)", ["details"] = errors.Take(20).ToList(), ["read"] = read,
                });
        }

        private void WriteResult(Watched w, PatchResult result, List<string> files, string mode, long ms, List<string> read = null)
        {
            var n = Interlocked.Increment(ref seq);
            w.LastResult = result.Dll != null && (result.Verdict == "applied" || result.Verdict == "partial") ? result : null;
            w.LastResultStamp = w.EditStamp;
            var outcome = new Dictionary<string, object>
            {
                ["verdict"] = result.Verdict, ["assembly"] = w.Name, ["files"] = files, ["baseline"] = w.BaselineStamp,
                ["members"] = result.Members, ["partial"] = result.Partial, ["details"] = result.Unsupported.Concat(result.Partial).ToList(),
                ["compile_ms"] = ms, ["mode"] = mode, ["seq"] = n, ["read"] = read,
            };
            if (result.Dll != null)
            {
                var dll = Path.Combine(outDir, $"patch-{w.Name}-{n}.dll");
                File.WriteAllBytes(dll, result.Dll);
                if (result.Pdb != null) File.WriteAllBytes(Path.ChangeExtension(dll, ".pdb"), result.Pdb);
                outcome["patch"] = dll;
                outcome["requires"] = result.Requires.Select(pair => pair.Key + "\t" + pair.Value).ToList();
                foreach (var pair in result.NewTypes)
                    w.EarlierTypes[pair.Key] = new EarlierType { Digest = pair.Value, Assembly = result.PatchAssembly, Version = result.PatchVersion, Path = dll };
                outcome["holder"] = result.HolderType;
                outcome["static_inits"] = result.StaticInits;
                foreach (var init in result.StaticInits) w.InitFields.Add(init.Substring(0, init.IndexOf('\t')));
                outcome["field_defaults"] = result.FieldDefaults;
                outcome["field_initializers"] = result.FieldInitializers;
                outcome["field_carry_overs"] = result.FieldCarryOvers;
                outcome["unity_messages"] = result.UnityMessages;
                outcome["new_methods"] = result.NewMethodHolders.Select(pair => pair.Key + "\t" + pair.Value).ToList();
                outcome["detours"] = result.Detours.Select(d => new Dictionary<string, object> { ["token"] = d.Token, ["original"] = d.Original, ["holder"] = d.HolderMethod, ["instantiations"] = d.Instantiations, ["callers"] = d.Callers, ["reads"] = d.Reads }).ToList();
            }
            // Before the outcome: the Editor runs the next snippet as soon as it has that. A failure leaves the patch before it in
            // the Editor, unless it corrects that one. An edit without a patch counts too: a constant is copied into the snippet.
            if (result.Verdict == "applied" || result.Verdict == "partial" || result.Verdict == "no_change")
                SetEdited(w.Name, w.HasEdits ? new EditedAssembly(w.Build.Source, result.Dll == null ? null : result, w.EarlierTypes) : null);
            else if (mode == "corrected") SetEdited(w.Name, null);
            WriteOutcome(outcome);
            Log($"#{n} {w.Name} {result.Verdict} in {ms} ms ({mode}): {string.Join("; ", result.Members.Concat(result.Unsupported).Concat(result.Partial).Take(8))}");
        }

        // The slim build is trusted for speed and checked afterwards: the whole assembly is built on another thread from
        // a snapshot of the same edits, and only a different answer is written, as the next outcome, which replaces the slim one.
        private sealed class Verification
        {
            public Watched W;
            public int Stamp;
            public string Summary;
            // What the slim build it checks knew of the patches sent before it.
            public Carried Carried;
            public (Microsoft.CodeAnalysis.Compilation compilation, Microsoft.CodeAnalysis.GeneratorDriver driver) Snapshot;
            public List<string> Files;
            public DateTime Due;
            public readonly CancellationTokenSource Cancel = new CancellationTokenSource();
        }

        private sealed class Correction
        {
            public Verification Of;
            public PatchResult Result;
            public List<string> Errors;
            public long Ms;
        }

        private static readonly TimeSpan VerifyDelay = TimeSpan.FromMilliseconds(1500);
        private readonly object verifyGate = new object();
        private readonly Dictionary<Watched, Verification> verifications = new Dictionary<Watched, Verification>();
        private Verification verifying;
        private readonly ConcurrentQueue<Correction> corrections = new ConcurrentQueue<Correction>();
        private readonly ManualResetEventSlim verifyWake = new ManualResetEventSlim(false);
        // Holder names of a verification build must not meet the ones of the outcomes the server numbers itself.
        // A restarted server must not hand out the number of a verification build the Editor already loaded.
        private int reservedSeq = 1000000 + (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond % 1000000000);
        private Thread verifier;

        private bool VerificationOff => Environment.GetEnvironmentVariable("KW_NO_VERIFY") == "1" || File.Exists(Path.Combine(outDir, "no-verify"));

        private void ScheduleVerification(Watched w, string summary, Carried carried)
        {
            if (VerificationOff) return;
            var entry = new Verification
            {
                W = w, Stamp = w.EditStamp, Summary = summary, Snapshot = w.Build.Snapshot(), Files = w.LastFiles, Due = DateTime.UtcNow + VerifyDelay, Carried = carried,
            };
            lock (verifyGate) verifications[w] = entry;
            if (verifier == null)
            {
                verifier = new Thread(VerifyLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
                verifier.Start();
            }
            verifyWake.Set();
        }

        // An answer about edits that are no longer the current ones is thrown away, and building it takes seconds of
        // every core from the build of the new ones.
        // Returns the one dropped, waiting or running, for a pass that is undone to schedule it again.
        private Verification CancelVerification(Watched w)
        {
            lock (verifyGate)
            {
                verifications.Remove(w, out var dropped);
                if (verifying?.W != w || verifying.Cancel.IsCancellationRequested) return dropped;
                verifying.Cancel.Cancel();
                return dropped ?? verifying;
            }
        }

        private void VerifyLoop()
        {
            while (true)
            {
                Verification next;
                lock (verifyGate)
                {
                    var now = DateTime.UtcNow;
                    next = verifications.Values.Where(v => v.Due <= now).OrderBy(v => v.Due).FirstOrDefault();
                    if (next != null) verifications.Remove(next.W);
                    verifying = next;
                }
                if (next == null)
                {
                    verifyWake.Wait(250);
                    verifyWake.Reset();
                    continue;
                }
                try { Verify(next); }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    try { Log("verification failed: " + e); }
                    catch (Exception) { }
                }
            }
        }

        private void Verify(Verification v)
        {
            if (v.W.Replaced) return;
            var sw = Stopwatch.StartNew();
            var image = v.W.Build.EmitSnapshot(v.Snapshot, v.Cancel.Token, out var diagnostics);
            v.Cancel.Token.ThrowIfCancellationRequested();
            if (image == null)
            {
                corrections.Enqueue(new Correction { Of = v, Errors = diagnostics.Select(Format).ToList(), Ms = sw.ElapsedMilliseconds });
                return;
            }
            var whole = PatchBuilder.Build(v.W.Baseline, image, v.W.Name, Interlocked.Increment(ref reservedSeq), v.W.Build.CecilResolver(true), UsedByOthers(v.W.Name), carried: v.Carried);
            var theirs = whole.Summary();
            if (theirs == v.Summary)
            {
                Log($"slim verified in {v.W.Name} ({sw.ElapsedMilliseconds} ms)");
                return;
            }
            Log($"slim differs in {v.W.Name}, the whole assembly's patch follows:\n  slim: {v.Summary}\n  full: {theirs}");
            corrections.Enqueue(new Correction { Of = v, Result = whole, Ms = sw.ElapsedMilliseconds });
        }

        private void ApplyCorrections()
        {
            while (corrections.TryDequeue(out var c))
            {
                var w = c.Of.W;
                // Edited again since, or rebuilt by Unity's compile: that state has an outcome of its own.
                if (!assemblies.TryGetValue(w.Name, out var current) || current != w || w.EditStamp != c.Of.Stamp) continue;
                WriteStatus("busy");
                if (c.Result == null) WriteFailure(w, c.Of.Files, c.Errors, "corrected");
                else WriteResult(w, c.Result, c.Of.Files, "corrected", c.Ms);
                WriteStatus("ready");
            }
        }

        private PatchResult BuildFull(Watched w, int n, Carried carried, out List<string> errors)
        {
            w.Build.RunGenerators();
            var image = Emit(w.Build, out errors);
            return image == null ? null : PatchBuilder.Build(w.Baseline, image, w.Name, n, w.Build.CecilResolver(false), UsedByOthers(w.Name), carried: carried);
        }

        // Builds the patch from the edited files alone. Null when that is not enough: a compile error (the whole
        // assembly gives the authoritative one), or a change whose effect reaches files that were not compiled.
        private PatchResult TrySlim(Watched w, int n, Carried carried, out string note)
        {
            note = null;
            try
            {
                var edited = w.EditedFiles();
                if (w.HasDeletedFile && (edited.Count == 0 || w.Build.UsesDeletedType(w.Baseline.Pe))) { note = "a file was deleted"; return null; }
                // A file that is back at the baseline counts too: an initializer an earlier patch changed has to be set back.
                if (carried.RanInits.Count > 0) edited = edited.Union(w.Edited.Where(e => e.Value != null).Select(e => e.Key)).ToList();
                if (edited.Count == 0) return new PatchResult { Verdict = "no_change" };
                return SlimPatch(w.Build, edited, w.Baseline, () => w.BaselineModule ??= new BaselineModule(w.Baseline, w.Build.CecilResolver(false)),
                    w.Name, n, UsedByOthers(w.Name), carried, out note);
            }
            catch (Exception e)
            {
                note = "failed: " + e.Message;
                return null;
            }
        }

        internal static PatchResult SlimPatch(AssemblyBuild build, ICollection<string> edited, Image baseline, Func<BaselineModule> module, string name, int n,
            Func<string, bool> usedByOthers, Carried carried, out string note)
        {
            for (var round = 0; ; round++)
            {
                var image = build.EmitSlim(edited, baseline.Pe, out var errors);
                if (image == null) { note = "compile: " + errors.FirstOrDefault(); return null; }
                var result = PatchBuilder.BuildSlim(module(), image, name, n, build.CecilResolver(false), usedByOthers, carried, build.Covered);
                if (!result.NeedsFull) { note = null; return result; }
                if (round == 2 || !build.Cover(result.Reaches)) { note = "reaches other files: " + result.FullReason; return null; }
            }
        }

        private void LogSlimMismatch(Watched w, PatchResult slim, PatchResult whole)
        {
            if (whole == null) { Log($"slim mismatch in {w.Name}: slim built a patch, the whole assembly does not compile"); return; }
            var a = slim.Summary();
            var b = whole.Summary();
            if (a != b) Log($"slim mismatch in {w.Name}:\n  slim: {a}\n  full: {b}");
            else Log($"slim matches in {w.Name}: {slim.Verdict}");
        }

        // Bee's response files reference an assembly's reference-only copy, X.ref.dll.
        private static string StripRef(string name) =>
            name.EndsWith(".ref", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;

        private List<Watched> EditedDependencies(Watched w) =>
            w.Build.Rsp.References
                .Select(r => Path.GetFileNameWithoutExtension(r))
                .Select(StripRef)
                .Where(n => !string.Equals(n, w.Name, StringComparison.OrdinalIgnoreCase))
                .Select(n => assemblies.TryGetValue(n, out var dep) && dep.HasEdits ? dep : null)
                .Where(dep => dep != null)
                .ToList();

        private string EditedDependency(Watched w) => EditedDependencies(w).FirstOrDefault()?.Name;

        // The edit calls something an assembly it depends on gained: compile against that assembly's source, and let the
        // patch reach the new members through the patch that assembly got.
        private PatchResult BuildAgainstDependencies(Watched w, int n, Carried carried)
        {
            var dependencies = EditedDependencies(w);
            if (dependencies.Count == 0 || dependencies.Any(d => d.LastResult == null || d.LastResultStamp != d.EditStamp)) return null;
            w.Build.RunGenerators();
            var image = w.Build.EmitAgainst(dependencies.Select(d => d.Build), out _);
            if (image == null) return null;
            return PatchBuilder.Build(w.Baseline, image, w.Name, n, w.Build.CecilResolver(false), UsedByOthers(w.Name),
                dependencies.ToDictionary(d => d.Name, d => d.LastResult), carried);
        }

        // Unity's own rule: the nearest asmdef above the file, else one of the predefined assemblies (Assets only).
        // `assembly` is the name Unity gives the file, set even when the server holds no baseline for it.
        private Watched OwnerForNewFile(string full, out string assembly)
        {
            assembly = null;
            var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
            if (relative.Split('/').Any(s => s.EndsWith("~") || s.StartsWith("."))) return null;

            var dir = Path.GetDirectoryName(full);
            var sibling = assemblies.Values.FirstOrDefault(w => w.Sources.Any(s => string.Equals(Path.GetDirectoryName(s), dir, StringComparison.OrdinalIgnoreCase)));
            if (sibling != null) { assembly = sibling.Name; return sibling; }

            for (; dir != null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
            {
                var asmdef = Directory.GetFiles(dir, "*.asmdef").FirstOrDefault();
                if (asmdef == null) continue;
                var name = AsmdefName(asmdef);
                assembly = name;
                return name != null && assemblies.TryGetValue(name, out var owner) ? owner : null;
            }

            if (!relative.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return null;
            var path = "/" + relative + "/";
            bool Under(string folder) => path.IndexOf("/" + folder + "/", StringComparison.OrdinalIgnoreCase) >= 0;
            var predefined = "Assembly-CSharp" + (Under("Editor") ? "-Editor" : "") +
                             (Under("Plugins") || Under("Standard Assets") || Under("Pro Standard Assets") ? "-firstpass" : "");
            assembly = predefined;
            return assemblies.TryGetValue(predefined, out var main) ? main : null;
        }

        private static string AsmdefName(string path)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return doc.RootElement.GetProperty("name").GetString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ReadShared(string path)
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var r = new StreamReader(s, Encoding.UTF8);
                    return r.ReadToEnd();
                }
                catch (IOException) when (i < 10) { Thread.Sleep(30); }
            }
        }

        private void WriteOutcome(Dictionary<string, object> outcome)
        {
            // WriteResult numbers its patch file before the outcome is written; counting again would skip a number and make the file and the outcome disagree.
            var n = outcome.TryGetValue("seq", out var given) ? (int)given
                : outcome.TryGetValue("verdict", out _) ? Interlocked.Increment(ref seq) : seq;
            outcome["seq"] = n;
            outcome["created_at"] = DateTime.UtcNow.ToString("O");
            var path = Path.Combine(outDir, $"outcome-{n:D6}.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(outcome));
            File.Move(path + ".tmp", path, overwrite: true);
            Signal();
        }

        // The Editor's waiting thread sleeps on this; only Windows has events that two processes can name.
        private void Signal()
        {
            if (!OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting("KitWrightHotReload-" + editorPid, out var written)) return;
            using (written) written.Set();
        }

        private string unwrittenStatus;
        private readonly object statusGate = new object();
        private string statedState;
        private Dictionary<string, string> statedAssemblies = new Dictionary<string, string>();

        internal void WriteStatus(string state)
        {
            var built = assemblies.Values.ToDictionary(w => w.Name, w => w.BaselineStamp);
            lock (statusGate)
            {
                statedAssemblies = built;
                // "ready" tells the Editor that no saved file is left to answer for.
                if (state == "ready" && !changes.IsEmpty) state = "busy";
                unwrittenStatus = PutStatus(state) ? null : state;
            }
        }

        private void MarkBusy()
        {
            try
            {
                lock (statusGate)
                    if (statedState == "ready" && !changes.IsEmpty) PutStatus("busy");
            }
            // Unhandled on a pool thread it would take the server down; the loop says "busy" itself when it gets there.
            catch (Exception e) { Log("could not mark busy: " + e.Message); }
        }

        // Under statusGate. False when server.json could not be replaced.
        private bool PutStatus(string state)
        {
            var path = Path.Combine(outDir, "server.json");
            var status = new Dictionary<string, object>
            {
                ["state"] = state, ["pid"] = Environment.ProcessId, ["at"] = DateTime.UtcNow.ToString("O"),
                ["assemblies"] = statedAssemblies,
            };
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(status));
            // The Editor may be reading server.json right now; Windows then refuses the swap.
            for (var i = 0; ; i++)
            {
                try { File.Move(path + ".tmp", path, overwrite: true); statedState = state; return true; }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // Left at "busy" nobody would ever see it ready, so the loop tries again.
                    if (i == 9)
                    {
                        if (unwrittenStatus != state) Log("could not update server.json: " + e.Message);
                        return false;
                    }
                    Thread.Sleep(20);
                }
            }
        }

        private void Log(string line) => log?.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {line}");

        private static bool IsAlive(int pid)
        {
            try { return !System.Diagnostics.Process.GetProcessById(pid).HasExited; }
            catch { return false; }
        }

        private static void TryDelete(string path) { try { File.Delete(path); } catch { } }
    }
}
