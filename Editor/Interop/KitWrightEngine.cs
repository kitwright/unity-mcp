// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using KitWright.Editor.DI;
using KitWright.Editor.MCP.Server;
using KitWright.HotReload.Editor;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Interop
{
    /// <summary>
    /// What the tools ask of the KitWright patch engine (Editor/HotReload).
    /// While the engine is enabled it patches saved edits itself: an asset refresh would only import the
    /// script and compile it over the patch.
    /// </summary>
    [InitializeOnLoad]
    internal static class KitWrightEngine
    {
        internal const string OffKey = HotReloadEngine.OffKey;
        private const string ActivityName = "Hot Reload";
        private const string DisplayName = "KitWright patch engine";

        private static readonly ConcurrentQueue<(DateTime Time, string Verdict, string Text)> Pending =
            new ConcurrentQueue<(DateTime, string, string)>();

        static KitWrightEngine()
        {
            HotReloadEngine.OutcomeRecorded += OnOutcome;
            EditorApplication.update += Drain;
        }

        public static bool IsEnabled => HotReloadEngine.Enabled;

        /// <summary>Turns the engine on or off now. Returns why it stays off; null when it runs.</summary>
        internal static string SetEnabled(bool on) => HotReloadEngine.SetEnabled(on);

        /// <summary>The engine's own status (status, why_off, server, last_verdict...).</summary>
        internal static JObject GetStatus() => DescribeStatus(JObject.Parse(HotReloadEngine.Status()));

        // The same keys as a SingularityGroup entry in get_code_patching_status; the engine is the one that is off or on.
        internal static JObject DescribeStatus(JObject status)
        {
            status["id"] = "kitwright-engine";
            status["display_name"] = DisplayName;
            status["loaded"] = true;
            status["suppresses_compilation"] = status.Value<string>("status") is string state && state != "off";
            status["plugin"] = "KitWright";
            return status;
        }

        internal enum PatchResult
        {
            Patched,
            CompileError,
            NeedsRecompile,
        }

        // Anything the engine could not put into the running code means the code and the file differ until Unity compiles.
        internal static PatchResult Classify(JArray outcomes, IEnumerable<string> staleAssemblies = null)
        {
            if (outcomes.Any(o => (string)o["verdict"] == "compile_error"))
                return PatchResult.CompileError;
            // The server does not see every folder (a file: package, a linked one): an assembly with a pending script
            // and no verdict is not patched, whatever the verdicts of the others say.
            var unseen = staleAssemblies != null && staleAssemblies.Any(assembly =>
                !outcomes.Any(o => string.Equals((string)o["assembly"], assembly, StringComparison.OrdinalIgnoreCase)));
            return unseen || outcomes.Any(NeedsRecompile) ? PatchResult.NeedsRecompile : PatchResult.Patched;
        }

        // The engine knows which partial patches only miss async calls and coroutines already running.
        private static bool NeedsRecompile(JToken outcome)
        {
            var verdict = (string)outcome["verdict"];
            return verdict != "applied" && verdict != "no_change" && verdict != HotReloadEngine.SameText && ((bool?)outcome["needs_recompile"] ?? true);
        }

        /// <summary>
        /// The outcomes that describe the running code: the last one of each assembly, since a patch holds every edit
        /// made to its assembly since Unity compiled it. An assembly still waiting for a compile counts from that
        /// compile on, or an edit elsewhere would hide the error it was left with; any other from the newest change on.
        /// </summary>
        internal static JArray Current(JArray outcomes, DateTime newestChangeUtc, IReadOnlyDictionary<string, DateTime> staleAssemblies)
        {
            var last = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase);
            var unnamed = 0;
            foreach (var outcome in outcomes)
            {
                var assembly = (string)outcome["assembly"] ?? string.Empty;
                var since = staleAssemblies.TryGetValue(assembly, out var compiledAt) && compiledAt < newestChangeUtc ? compiledAt : newestChangeUtc;
                if (CreatedAtUtc(outcome) >= since)
                {
                    var key = assembly.Length > 0 ? assembly : "#" + unnamed++;
                    if ((string)outcome["verdict"] != HotReloadEngine.SameText || !last.ContainsKey(key))
                        last[key] = outcome;
                }
            }

            return new JArray(last.Values);
        }

        private static DateTime CreatedAtUtc(JToken outcome) =>
            outcome["created_at"]?.Type == JTokenType.Date
                ? outcome.Value<DateTime>("created_at").ToUniversalTime()
                : DateTime.MinValue;

        /// <summary>Every verdict the engine recorded at or after <paramref name="sinceUtc"/>, oldest first; null while none.</summary>
        internal static JArray OutcomesSince(DateTime sinceUtc) =>
            ParseOutcomes(HotReloadEngine.OutcomesSince(sinceUtc.ToString("O")));

        // Undoing a patched edit gives the script the text Unity compiled, but the patch runs on until the verdict on the undo.
        // A capture asks about every stale script, and reading the history serializes it all: once per build time, and
        // nothing kept past the capture.
        internal static Func<string, DateTime, bool> PatchedCheck() =>
            PatchedCheck(builtUtc => IsEnabled ? OutcomesSince(builtUtc) : null);

        internal static Func<string, DateTime, bool> PatchedCheck(Func<DateTime, JArray> outcomesSince)
        {
            var checks = new Dictionary<DateTime, Func<string, bool>>();
            return (source, builtUtc) =>
            {
                if (!checks.TryGetValue(builtUtc, out var check))
                    checks[builtUtc] = check = PatchedIn(outcomesSince(builtUtc));
                return check(source);
            };
        }

        internal static bool IsPatched(JArray outcomes, string source) => PatchedIn(outcomes)(source);

        // The latest verdict that tells decides, for each file the history names.
        private static Func<string, bool> PatchedIn(JArray outcomes)
        {
            var latest = new Dictionary<string, (int Age, bool Patched)>(StringComparer.OrdinalIgnoreCase);
            var age = 0;
            foreach (var outcome in (outcomes ?? new JArray()).Reverse())
            {
                age++;
                var verdict = (string)outcome["verdict"];
                if (verdict != "no_change" && verdict != "applied" && verdict != "partial" && verdict != "inlined")
                    continue;
                foreach (var file in outcome["files"] as JArray ?? new JArray())
                    if (!latest.ContainsKey((string)file))
                        latest[(string)file] = (age, verdict != "no_change");
            }

            return source =>
            {
                var best = (Age: int.MaxValue, Patched: false);
                for (var slash = source.IndexOf('/'); latest.Count > 0 && slash >= 0; slash = source.IndexOf('/', slash + 1))
                    if (latest.TryGetValue(source.Substring(slash + 1), out var found) && found.Age < best.Age)
                        best = found;
                return best.Patched;
            };
        }

        // Whether the last thing the server read of each script is what the disk holds now, by write time and length.
        // False for a script rewritten with the same text or without a baseline, and for a server that says nothing of it.
        internal static bool HasRead(JArray outcomes, IEnumerable<string> sources)
        {
            var read = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in (outcomes ?? new JArray()).SelectMany(o => o["read"] as JArray ?? new JArray()).Select(e => (string)e))
                read["/" + entry.Substring(entry.LastIndexOf('\t') + 1)] = entry;
            return read.Count > 0 && sources.All(source =>
            {
                var path = "/" + source.Replace('\\', '/');
                var entry = read.FirstOrDefault(r => path.EndsWith(r.Key, StringComparison.OrdinalIgnoreCase));
                var file = new FileInfo(source);
                return entry.Value != null && file.Exists &&
                       entry.Value.StartsWith($"{file.LastWriteTimeUtc.Ticks}\t{file.Length}\t", StringComparison.Ordinal);
            });
        }

        // The engine writes {"items":[{verdict, details[], created_at, ...}]}.
        internal static JArray ParseOutcomes(string json) => json == null ? null : JObject.Parse(json)["items"] as JArray;

        internal static (List<string> Verdicts, List<string> Details) Summarize(JArray outcomes) => (
            outcomes.Select(o => (string)o["verdict"]).Where(v => v != HotReloadEngine.SameText).ToList(),
            outcomes.SelectMany(o => (o["details"] as JArray ?? new JArray()).Select(d => (string)d)).Take(20).ToList());

        /// <summary>False while the patch server builds baselines or compiles a batch of edits, and until its answer is taken in.</summary>
        // In this order: the server writes its outcomes before it says "ready".
        internal static bool ServerIdle() => IsIdle(HotReloadEngine.ServerState()) && !HotReloadEngine.OutcomePending();

        internal static string SnippetServer() => IsEnabled ? HotReloadEngine.SnippetServer() : null;

        internal static int ScriptListStamp() => AssetChanges.ScriptListStamp();

        internal static bool IsUnseen(string script) => AssetChanges.IsUnseen(script);

        internal static bool CompileNow(bool unseenScript) => HotReloadEngine.CompileNow(unseenScript);

        internal static bool CompilesNewScriptsOnly() => IsEnabled && HotReloadEngine.CompilesNewScriptsOnly();

        /// <summary>Whether a patch server is there to answer for an edit.</summary>
        internal static bool ServerRuns() => !string.IsNullOrEmpty(HotReloadEngine.ServerState());

        // An older server rewrote its state file in place, so a read that met the write saw it empty or cut short.
        internal static bool IsIdle(string serverJson)
        {
            if (string.IsNullOrEmpty(serverJson))
                return true;

            try { return (string)JObject.Parse(serverJson)["state"] == "ready"; }
            catch (Newtonsoft.Json.JsonException) { return false; }
        }

        internal static MCPToolCallStatus StatusOf(string verdict)
        {
            switch (verdict)
            {
                case "applied":
                case "no_change":
                    return MCPToolCallStatus.Success;
                case "partial":
                case "inlined":
                    return MCPToolCallStatus.Interrupted;
                default:
                    return MCPToolCallStatus.Error;
            }
        }

        // The engine may apply a patch from a background thread while the Editor sleeps, and the log is the main thread's.
        private static void OnOutcome(string verdict, string text, string createdAtUtc)
        {
            var time = DateTime.TryParse(createdAtUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
                ? utc.ToLocalTime()
                : DateTime.Now;
            Pending.Enqueue((time, verdict, text));
        }

        private static void Drain()
        {
            if (Pending.IsEmpty)
                return;

            var log = (RootScopeServices.Services?.GetService(typeof(MCPServerService)) as MCPServerService)?.InteractionLog;
            if (log == null)
                return;

            while (Pending.TryDequeue(out var entry))
                log.Add(ActivityName, StatusOf(entry.Verdict), entry.Text, entry.Time);
        }
    }
}
