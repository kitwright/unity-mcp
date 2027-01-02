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

        internal static string SetEnabled(bool on) => HotReloadEngine.SetEnabled(on);

        internal static JObject GetStatus() => DescribeStatus(JObject.Parse(HotReloadEngine.Status()));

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

        internal static PatchResult Classify(JArray outcomes, IEnumerable<string> staleAssemblies = null)
        {
            if (outcomes.Any(o => (string)o["verdict"] == "compile_error"))
                return PatchResult.CompileError;
            var unseen = staleAssemblies != null && staleAssemblies.Any(assembly =>
                !outcomes.Any(o => string.Equals((string)o["assembly"], assembly, StringComparison.OrdinalIgnoreCase)));
            return unseen || outcomes.Any(NeedsRecompile) ? PatchResult.NeedsRecompile : PatchResult.Patched;
        }

        private static bool NeedsRecompile(JToken outcome)
        {
            var verdict = (string)outcome["verdict"];
            return verdict != "applied" && verdict != "no_change" && verdict != HotReloadEngine.SameText && ((bool?)outcome["needs_recompile"] ?? true);
        }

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

        internal static JArray OutcomesSince(DateTime sinceUtc) =>
            ParseOutcomes(HotReloadEngine.OutcomesSince(sinceUtc.ToString("O")));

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

        internal static JArray ParseOutcomes(string json) => json == null ? null : JObject.Parse(json)["items"] as JArray;

        internal static (List<string> Verdicts, List<string> Details) Summarize(JArray outcomes) => (
            outcomes.Select(o => (string)o["verdict"]).Where(v => v != HotReloadEngine.SameText).ToList(),
            outcomes.SelectMany(o => (o["details"] as JArray ?? new JArray()).Select(d => (string)d)).Take(20).ToList());

        internal static bool ServerIdle() => IsIdle(HotReloadEngine.ServerState()) && !HotReloadEngine.OutcomePending();

        internal static string SnippetServer() => IsEnabled ? HotReloadEngine.SnippetServer() : null;

        internal static int ScriptListStamp() => AssetChanges.ScriptListStamp();

        internal static bool IsUnseen(string script) => AssetChanges.IsUnseen(script);

        internal static bool CompileNow(bool unseenScript) => HotReloadEngine.CompileNow(unseenScript);

        internal static bool CompilesNewScriptsOnly() => IsEnabled && HotReloadEngine.CompilesNewScriptsOnly();

        internal static bool ServerRuns() => !string.IsNullOrEmpty(HotReloadEngine.ServerState());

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
