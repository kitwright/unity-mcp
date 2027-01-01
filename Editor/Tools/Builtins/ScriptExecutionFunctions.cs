// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using KitWright.Editor.DI;
using KitWright.Editor.Services;
using KitWright.Editor.Settings;
using KitWright.Editor.Tools.Helpers;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("ExecuteCode")]
    internal static class ScriptExecutionFunctions
    {
        private const string HistorySessionKey = "KitWright.MCP.ExecuteCode.History";
        private const int HistoryMaxEntries = 50;
        private const int HistoryMaxCodeChars = 32 * 1024;
        private const string KitWrightScriptingNamespace = "KitWright.Editor.Tools.Scripting";
        private const string RefreshDidNotStartCompilationCode = "REFRESH_DID_NOT_START_COMPILATION";
        private const int WarmUpWaitMilliseconds = 5000;

        [Description("Run a C# snippet in the Editor (compiled in memory, on the main thread); use it when no dedicated " +
                     "tool does it. Write one of:\n" +
                     "1) a bare method body: may use `await` and open with `using` lines; common usings (UnityEngine, UnityEditor, " +
                     "System.Linq, SceneManagement...) are added. `return x` is the answer (collections and objects as JSON, " +
                     "1000 items max; a returned task is awaited).\n" +
                     "2) for edits, a class implementing IKitWrightCommand, `void Execute(ExecutionContext ctx)`: set ctx.ReturnValue " +
                     "to answer; ctx.Log/LogWarning/LogError; ctx.RegisterObjectCreation / RegisterObjectModification / " +
                     "DestroyObject (Undo, tracked). Call RegisterObjectModification(obj) BEFORE changing an object; SetDirty " +
                     "alone gives no Ctrl+Z.\n" +
                     "3) a class with `public static` Run().\n" +
                     "A using left out is added when only one namespace fits (answer: added_usings). Saved file edits are imported " +
                     "and compiled first, except in Play Mode, where the code already loaded runs. Cut off after ~170 s; the " +
                     "Editor works on (see timeout_seconds).")]
        public static async Task<object> ExecuteCode(
            [ToolParam("Method body, or full class (IKitWrightCommand or static Run()).")] string code,
            [ToolParam("Reject dangerous code (file deletes, System.IO writes, absolute or traversal paths, Process.Start, DeleteAsset, " +
                       "while(true)...). An accident guard, not a sandbox. Default: the MCP Settings value (on). Only the user decides " +
                       "to pass false.", Required = false)] bool? safety_checks = null,
            [ToolParam("Skip the asset refresh and compile wait, for read-only snippets; file edits since the last compile are then " +
                       "not picked up. Default false.", Required = false)] bool skip_refresh = false,
            [ToolParam("For long work: seconds the snippet may run, up to 1680. Also delays stopping a runaway loop (normally 20 s). " +
                       "Default 0 = normal limits.", Required = false)] int timeout_seconds = 0)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var cancellation = MCP.Server.RequestCancellation.EntryToken;
            var callKey = MCP.Server.RequestCancellation.EntryCallKey;
            var effectiveSafetyChecks = safety_checks ?? ResolveSafetyChecksDefault();
            if (effectiveSafetyChecks)
            {
                if (ExecuteCodeSafetyPolicy.TryFindViolation(code, strictFilesystemChecks: true, out var pattern, out var reason, out var alternative))
                {
                    var blocked = Response.Error("SAFETY_CHECK_BLOCKED",
                        new
                        {
                            pattern,
                            reason,
                            alternative,
                            hint = "Rewrite the snippet to avoid the pattern. If the alternative names a tool that answers TOOL_NOT_EXPOSED, its error names the profile that exposes it. safety_checks=false lifts this, but that is the user's call to make — do not retry with it on your own."
                        });
                    AppendHistory(code, false, $"Blocked: {reason}");
                    return blocked;
                }
            }

            // The awaits below are the only places a reload can cut this call short: the run itself is synchronous. The
            // broker's redelivery then runs it from the start; a client connected without the broker reads the progress.
            State.DomainReloadHandler.SetWaiting(callKey, true);
            RecordProgress("The snippet had not run: the reload came first, so call it again.");

            // The refresh can trigger an import and a domain reload, which tears down Play Mode
            // and never returns to the caller. The parameter doc has always promised this is
            // skipped while playing; only the check was missing.
            string[] reloaded = null;
            string staleCode = null;
            var besideCompile = !OutlivesTheCall.IsMatch(code ?? string.Empty);
            if (!skip_refresh && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                var refusal = OpenFileSync.Sync(out reloaded);
                if (refusal != null)
                {
                    AppendHistory(code, false, "Blocked: an open file changed on disk");
                    return refusal;
                }

                try
                {
                    if (!CompilationService.IsActuallyCompiling || CompilationFunctions.MustWaitForCompile(besideCompile))
                        staleCode = await EditorRefreshPipeline.RefreshAndWaitForReadyAsync(TimeSpan.FromSeconds(120));
                }
                catch (TimeoutException)
                {
                    AppendHistory(code, false, "EDITOR_BUSY");
                    return Response.Error("EDITOR_BUSY",
                        new { hint = "Unity is still compiling/importing. Retry in a moment, or pass skip_refresh=true if you know the editor is up to date." });
                }
                catch (EditorRefreshDidNotStartCompilationException ex)
                {
                    AppendHistory(code, false, RefreshDidNotStartCompilationCode);
                    return RefreshDidNotStartCompilationError(ex);
                }
            }

            if (!skip_refresh && Interop.KitWrightEngine.IsEnabled)
                staleCode = await CompilationFunctions.WaitForCodeBeforeSnippetAsync(besideCompile);
            staleCode = WithCompileFailure(staleCode,
                EditorUtility.scriptCompilationFailed && !Services.CompilationService.IsActuallyCompiling);

            if (!await RoslynServerScriptCompiler.ReadyAsync())
            {
                // csc, which compiles until Roslyn is warm, takes longer than the rest of the warm-up and holds the editor meanwhile.
                var warmUp = InProcessRoslynScriptCompiler.WarmUp();
                if (!warmUp.IsCompleted)
                    await Task.WhenAny(warmUp, Task.Delay(WarmUpWaitMilliseconds));
            }

            // Named by its text, so the same snippet is the same source and its compiled bytes are found again.
            var className = "TempScript_" + Hash128.Compute(code ?? string.Empty).ToString().Substring(0, 8);
            var fullCode = BuildCodeForCompilation(
                code,
                className,
                ResolveProjectNamespaceInjection(),
                out var actualClassName);

            // The client was told at the cancel that a call still waiting did not run.
            if (cancellation.IsCancellationRequested)
                return Response.Error("CANCELLED", hint: "The call was given up on while it waited for the compile, so the snippet did not run.");

            State.DomainReloadHandler.SetWaiting(callKey, false);
            RecordProgress("The snippet had been started: check what it changed before calling it again.");

            try
            {
                var loopBudget = LoopBudgetFor(timeout_seconds);
                var result = RunInSingleUndoGroup(UndoGroupName(code),
                    () => CompileAndExecute(fullCode, actualClassName, effectiveSafetyChecks, SnippetPlacement.Of(code, fullCode),
                        loopBudget, cancellation));
                if (result is PendingRun pending)
                    result = await FinishAsync(pending, TaskLimitFor(timeout_seconds, clock.Elapsed), loopBudget, cancellation);
                AppendHistory(code, IsSuccess(result), SummarizeResult(result));
                if (RoslynServerScriptCompiler.MissedPatches != null)
                    staleCode = staleCode ?? "The snippet was compiled against the last Unity compile, not the script edits patched since: it has the old " +
                        "value of an edited constant, and a new member is unknown to it. " + RoslynServerScriptCompiler.MissedPatches;
                if (reloaded != null)
                    result = WithField(result, "reloaded_scenes", new JArray(reloaded));
                if (!skip_refresh && CompilationService.IsActuallyCompiling)
                    result = WithField(result, "reload_pending", "Unity is compiling and reloads the domain when it is done: static state set here is lost then, and so is an asset saved with an instance of a type just added.");
                return staleCode == null ? result : WithStaleCode(result, staleCode);
            }
            catch (Exception ex)
            {
                var root = UnwrapTargetInvocationException(ex);
                Debug.LogWarning($"[KitWright] ExecuteCode failed: {root.GetType().FullName}: {root.Message}\n{root.StackTrace}");
                AppendHistory(code, false, $"{root.GetType().Name}: {root.Message}");
                return Response.Error("EXECUTE_CODE_FAILED", new
                {
                    message = root.Message,
                    exception_type = root.GetType().FullName,
                    stack = root.StackTrace,
                    outer_exception_type = ReferenceEquals(root, ex) ? null : ex.GetType().FullName,
                    outer_message = ReferenceEquals(root, ex) ? null : ex.Message
                });
            }
            finally
            {
                // Assets that depend on it are reimported by the next refresh, with no file changed.
                if (code.Contains("RegisterCustomDependency"))
                    UnchangedGate.Moved();
            }
        }

        // What a reload a moment later would cut short, or Unity refuses while it compiles: such a snippet waits for the compile.
        // shortcut: told by name, so a task from a method not called ...Async is missed; its type is known only once it ran.
        internal static readonly Regex OutlivesTheCall = new Regex(
            @"\b(await|async|\w*(?<!String)Build\w*|delayCall|update|isCompiling|isUpdating|isPlaying|TestRunnerApi|ExecuteMenuItem|ContinueWith|Awaitable|Thread|Timer|" +
            @"\w*(Async|Task|Play[Mm]ode|Reload|ScriptCompilation|Coroutine|Callback)\w*)\b", RegexOptions.CultureInvariant);

        private static void RecordProgress(string progress) =>
            State.DomainReloadHandler.SetPendingProgress(progress, "execute_code", ToolRegistry.ReplayExecuteCodeToolName);

        internal static string WithCompileFailure(string staleCode, bool compileFailed) =>
            staleCode ?? (compileFailed
                ? "Scripts have compile errors: the snippet is compiled and run against the last build that compiled, " +
                  "without the edits since. request_recompile lists the errors."
                : null);

        internal static object WithStaleCode(object result, string staleCode) => WithField(result, "stale_code", staleCode);

        private static object WithField(object result, string name, JToken value)
        {
            try
            {
                var response = ServerJson.ObjectFrom(result);
                response[name] = value;
                return response;
            }
            catch (JsonException)
            {
                // A return value Json.NET cannot walk is described by the invoker; the note is not worth losing it.
                return result;
            }
        }

        internal static Exception UnwrapTargetInvocationException(Exception exception)
        {
            while (exception is TargetInvocationException invocationException &&
                   invocationException.InnerException != null)
            {
                exception = invocationException.InnerException;
            }

            return exception;
        }

        // message is the outermost exception's only; the cause is often the one that says what to fix.
        private static string ExceptionChain(Exception exception)
        {
            var chain = exception.GetType().Name;
            for (var cause = exception.InnerException; cause != null; cause = cause.InnerException)
                chain += $" <- {cause.GetType().Name}: {cause.Message}";
            return chain;
        }

        // The frames under the snippet's last one are how it was started, hundreds of bytes of nothing.
        internal static string CutBelowSnippet(string stack, IEnumerable<string> snippetTypes)
        {
            if (stack == null)
                return null;

            var frames = snippetTypes.Select(type => "at " + type).ToList();
            var lines = stack.Split('\n');
            var last = Array.FindLastIndex(lines, line =>
            {
                var at = line.TrimStart();
                return frames.Any(frame => at.Length > frame.Length && at.StartsWith(frame, StringComparison.Ordinal) &&
                                           ".+[".IndexOf(at[frame.Length]) >= 0);
            });
            if (last >= 0)
                return JoinFrames(lines.Take(last + 1).ToList());

            // A returned task can fault without one snippet frame; what is left then is how its result was read.
            var own = Array.FindIndex(lines, line => line.Contains("System.Reflection.RuntimeMethodInfo.InternalInvoke") ||
                                                     line.Contains("KitWright.Editor.Tools.Builtins.ScriptExecutionFunctions"));
            if (own < 0)
                return stack;
            return own == 0 ? null : string.Join("\n", lines.Take(own)).TrimEnd();
        }

        // A recursion's thousands of frames all say the same.
        private static string JoinFrames(List<string> lines)
        {
            const int head = 20, tail = 10;
            if (lines.Count > head + tail + 1)
            {
                var cut = lines.Count - head - tail;
                lines.RemoveRange(head, cut);
                lines.Insert(head, $"  ... {cut} more frames ...");
            }

            return string.Join("\n", lines).TrimEnd();
        }

        private static string SnippetStack(Exception exception, Assembly snippet) =>
            CutBelowSnippet(exception.StackTrace, GetLoadableTypes(snippet).Where(t => !t.IsNested).Select(t => t.FullName));

        // The code request_recompile and wait_for_compilation already answer for the same condition.
        internal static object RefreshDidNotStartCompilationError(EditorRefreshDidNotStartCompilationException exception)
        {
            return Response.Error(RefreshDidNotStartCompilationCode, new
            {
                refresh = exception.RefreshResult?.ToResponseData(),
                hint = "Unity did not start compiling script files that are newer than the compiled assemblies, so the snippet was not run. " +
                       "Pass skip_refresh=true to run it against what is already compiled, or get the edit compiled first " +
                       "(a hot-reload or auto-refresh interception plugin may be swallowing the compile request)."
            });
        }

        [Description("Return the most recent execute_code invocations (success or failure) from the current Editor session. " +
                     "Each entry has an id that never changes and is never reused, not even after the Editor restarts; pass it to " +
                     "replay_execute_code to re-run that entry. History survives domain reloads but is cleared " +
                     "when the Editor closes (uses SessionState). Cap is 50 entries; older entries are dropped.")]
        [ReadOnlyTool]
        public static object GetExecuteCodeHistory(
            [ToolParam("Number of most-recent entries to return (1-50). Default 10.", Required = false)] int limit = 10)
        {
            var entries = LoadHistory().entries;
            limit = Mathf.Clamp(limit, 1, HistoryMaxEntries);
            var slice = entries.Skip(Math.Max(0, entries.Count - limit)).ToList();
            var view = new List<object>(slice.Count);
            for (int i = slice.Count - 1; i >= 0; i--)
            {
                var entry = slice[i];
                view.Add(new
                {
                    id = entry.id,
                    timestamp = entry.timestamp,
                    success = entry.success,
                    summary = entry.summary,
                    code_preview = Preview(entry.code, 240),
                    code_length = entry.code?.Length ?? 0
                });
            }
            return Response.Success($"Returned {view.Count} of {entries.Count} history entries.",
                new { total = entries.Count, returned = view.Count, entries = view });
        }

        [Description("Re-run a past execute_code invocation by its history id (use get_execute_code_history to discover ids). " +
                     "The original code is re-compiled and executed; this also appends a new history entry. " +
                     "An id that has left the history (it keeps the latest 50) is refused rather than matched to another entry. " +
                     "Pass safety_checks to override the MCP Settings window default. " +
                     "Like execute_code, the AssetDatabase is refreshed before compiling unless skip_refresh=true (use it to replay a read-only snippet " +
                     "without risking an import or domain reload); timeout_seconds raises the budget for the snippet's loops.")]
        public static async Task<object> ReplayExecuteCode(
            [ToolParam("History entry id to replay: the `id` field returned by get_execute_code_history. It is an id, not a list position.")] int index,
            [ToolParam("As for execute_code; only the user decides to pass false.", Required = false)] bool? safety_checks = null,
            [ToolParam("If true, skip the pre-compile AssetDatabase.Refresh + wait-for-ready, as for execute_code. Use only when the editor is already up to date, e.g. replaying a read-only inspection snippet: the default refresh can trigger an import/domain reload on a shared editor.", Required = false)] bool skip_refresh = false,
            [ToolParam("Seconds the snippet may run, as for execute_code (up to 1680): raises the budget for the snippet's loops from 20 s to this. 0 (default) keeps the ordinary limit; a value never narrows it.", Required = false)] int timeout_seconds = 0)
        {
            var refusal = ResolveReplayEntry(LoadHistory(), index, out var entry);
            if (refusal != null)
                return refusal;

            return await ExecuteCode(entry.code, safety_checks, skip_refresh, timeout_seconds);
        }

        internal static object ResolveReplayEntry(HistoryBox box, int id, out HistoryEntry entry)
        {
            entry = box.entries.FirstOrDefault(candidate => candidate.id == id);
            if (entry == null)
                return Response.Error("HISTORY_ENTRY_NOT_FOUND",
                    new
                    {
                        provided = id,
                        oldest_id = box.entries.Count > 0 ? (int?)box.entries[0].id : null,
                        newest_id = box.entries.Count > 0 ? (int?)box.entries[box.entries.Count - 1].id : null
                    },
                    "No entry has that id: it was dropped from the history (the latest 50 are kept), cleared, or never existed. " +
                    "Ids are not reused, so nothing else answers to it. get_execute_code_history lists the current ids.");

            if (string.IsNullOrEmpty(entry.code))
                return Response.Error("HISTORY_ENTRY_EMPTY", new { id = entry.id });

            return null;
        }

        [Description("Erase the entire execute_code history for the current Editor session. " +
                     "Useful when you want a clean slate before a fresh experiment or before sharing a session recording.")]
        public static object ClearExecuteCodeHistory()
        {
            var index = ReadHistoryIndex();
            var before = index.ids.Count;
            foreach (var id in index.ids)
                SessionState.EraseString(HistoryEntryKey(id));
            // lastId stays, so an id handed out before the clear is never given to a new entry.
            index.ids.Clear();
            SessionState.SetString(HistorySessionKey, ServerJson.Serialize(index));
            return Response.Success($"Cleared {before} history entr{(before == 1 ? "y" : "ies")}.",
                new { cleared = before });
        }

        // ---- History helpers ----------------------------------------------------

        private static bool ResolveSafetyChecksDefault()
        {
            var settings = RootScopeServices.Services?.GetService(typeof(SettingsController)) as SettingsController;
            return settings?.ExecuteCodeSafetyChecksEnabled ?? true;
        }

        private static bool ResolveProjectNamespaceInjection()
        {
            var settings = RootScopeServices.Services?.GetService(typeof(SettingsController)) as SettingsController;
            return settings?.ExecuteCodeProjectNamespaceInjectionEnabled ?? false;
        }

        [Serializable]
        internal class HistoryEntry
        {
            public int id;
            public string timestamp;
            public string code;
            public bool success;
            public string summary;
        }

        [Serializable]
        internal class HistoryBox
        {
            public List<HistoryEntry> entries = new List<HistoryEntry>();
            public int lastId;
        }

        // HistorySessionKey holds the ids and each entry has a key of its own: one string of all 50, up to 1.6 MB of
        // code, was copied in and out of SessionState on every call.
        [Serializable]
        internal class HistoryIndex
        {
            public List<int> ids = new List<int>();
            public int lastId;
            // Only in what the version before wrote: all of it under the one key.
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<HistoryEntry> entries;
        }

        private static string HistoryEntryKey(int id) => HistorySessionKey + "." + id.ToString(CultureInfo.InvariantCulture);

        // 2026-01-01 UTC. A new history starts numbering from the clock, so an id a client kept from
        // before an Editor restart (or from a history that could not be read back) matches nothing.
        private const long HistoryIdEpochSeconds = 1767225600L;

        private static HistoryBox NewHistoryBox() =>
            new HistoryBox { lastId = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - HistoryIdEpochSeconds) };

        private static HistoryIndex ReadHistoryIndex()
        {
            var raw = SessionState.GetString(HistorySessionKey, null);
            if (!string.IsNullOrEmpty(raw))
            {
                try
                {
                    var index = ServerJson.Deserialize<HistoryIndex>(raw);
                    if (index?.entries != null)
                    {
                        foreach (var entry in index.entries)
                        {
                            // Entries written before ids existed all read as 0, which would make them share one id.
                            if (entry.id <= 0)
                                entry.id = ++index.lastId;
                            SessionState.SetString(HistoryEntryKey(entry.id), ServerJson.Serialize(entry));
                            index.ids.Add(entry.id);
                        }

                        index.entries = null;
                    }

                    if (index != null)
                        return index;
                }
                catch
                {
                }
            }

            return new HistoryIndex { lastId = NewHistoryBox().lastId };
        }

        internal static HistoryBox LoadHistory()
        {
            var index = ReadHistoryIndex();
            var box = new HistoryBox { lastId = index.lastId };
            foreach (var id in index.ids)
            {
                try
                {
                    var entry = ServerJson.Deserialize<HistoryEntry>(SessionState.GetString(HistoryEntryKey(id), ""));
                    if (entry != null)
                        box.entries.Add(entry);
                }
                catch (JsonException)
                {
                }
            }

            return box;
        }

        internal static HistoryEntry AddHistoryEntry(HistoryBox box, string code, bool success, string summary)
        {
            var entry = new HistoryEntry
            {
                id = ++box.lastId,
                timestamp = DateTime.UtcNow.ToString("o"),
                // SessionState holds up to 50 of these, so a generated 200 KB snippet is not kept. Too large to keep
                // means too large to replay, which the replay tool already answers for an empty entry.
                code = code != null && code.Length <= HistoryMaxCodeChars ? code : string.Empty,
                success = success,
                summary = Preview(summary, 200)
            };
            box.entries.Add(entry);
            if (box.entries.Count > HistoryMaxEntries)
                box.entries.RemoveRange(0, box.entries.Count - HistoryMaxEntries);
            return entry;
        }

        internal static void AppendHistory(string code, bool success, string summary)
        {
            try
            {
                var index = ReadHistoryIndex();
                var box = new HistoryBox { lastId = index.lastId };
                box.entries.AddRange(index.ids.Select(id => new HistoryEntry { id = id }));
                var entry = AddHistoryEntry(box, code, success, summary);

                SessionState.SetString(HistoryEntryKey(entry.id), ServerJson.Serialize(entry));
                var ids = box.entries.Select(kept => kept.id).ToList();
                foreach (var dropped in index.ids.Except(ids))
                    SessionState.EraseString(HistoryEntryKey(dropped));
                SessionState.SetString(HistorySessionKey,
                    ServerJson.Serialize(new HistoryIndex { ids = ids, lastId = box.lastId }));
            }
            catch (Exception ex)
            {
                // Swallow — history is best-effort, must never break real execution.
                Debug.LogWarning($"[KitWright] Failed to append execute_code history: {ex.Message}");
            }
        }

        private static bool IsSuccess(object result)
        {
            if (result == null) return false;
            var prop = result.GetType().GetProperty("success");
            return prop?.GetValue(result) is bool b && b;
        }

        private static string SummarizeResult(object result)
        {
            if (result == null) return "null";
            var t = result.GetType();
            var success = t.GetProperty("success")?.GetValue(result) as bool? ?? false;
            if (success)
                return (t.GetProperty("message")?.GetValue(result) as string) ?? "OK";
            var code = t.GetProperty("code")?.GetValue(result) as string;
            var error = t.GetProperty("error")?.GetValue(result) as string;
            return code ?? error ?? "ERROR";
        }

        private static string Preview(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? string.Empty;
            return s.Substring(0, max) + "…";
        }

        // One snippet has to be one Ctrl+Z: a snippet that touches ten objects otherwise registers ten
        // undo entries, so the first undo leaves the project reverted by a tenth. Incrementing first keeps
        // unrelated earlier edits out of the group, and no undo record means no entry, so a read-only
        // snippet still leaves nothing behind.
        internal static object RunInSingleUndoGroup(string groupName, Func<object> execute)
        {
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            // A record still pending when the snippet saves its scene marks it dirty again when flushed later.
            UnityEditor.SceneManagement.EditorSceneManager.SceneSavingCallback flush = (_, __) => Undo.FlushUndoRecordObjects();
            UnityEditor.SceneManagement.EditorSceneManager.sceneSaving += flush;
            try
            {
                return execute();
            }
            finally
            {
                // RecordObject entries are finalized at end of frame, so without the flush every
                // component mutation the snippet made lands in a group created after the collapse.
                UnityEditor.SceneManagement.EditorSceneManager.sceneSaving -= flush;
                Undo.FlushUndoRecordObjects();
                NameUndoGroup(groupName);
                Undo.CollapseUndoOperations(group);
            }
        }

        private static readonly System.Reflection.MethodInfo UndoRecords = typeof(Undo).GetMethod("GetRecords",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, null,
            new[] { typeof(List<string>), typeof(List<string>) }, null);

        // Naming a group that recorded nothing still empties the redo stack. A group that did record has emptied it already,
        // so a redo stack with entries means there is nothing to name.
        internal static void NameUndoGroup(string name)
        {
            var redo = new List<string>();
            UndoRecords?.Invoke(null, new object[] { new List<string>(), redo });
            if (redo.Count == 0)
                Undo.SetCurrentGroupName(name);
        }

        internal static string UndoGroupName(string code)
        {
            var declaredClass = DeclaredClassName(code);
            if (declaredClass != null)
                return "execute_code: " + declaredClass;

            var firstLine = (code ?? string.Empty).Split('\n')
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0);
            return "execute_code: " + Preview(firstLine, 60);
        }

        // The first class the snippet declares; null for a bare body, also one that only mentions the word.
        internal static string DeclaredClassName(string code)
        {
            var match = Regex.Match(CSharpMemberEditor.Mask(code ?? string.Empty), @"\bclass\s+(\w+)");
            return match.Success ? match.Groups[1].Value : null;
        }

        private const int MaxReturnedItems = 1000;
        private const int MaxReturnedValues = 10000;
        private const int MaxReturnedDepth = 8;

        // What a bare body without a return hands back, told apart from a null the snippet returned.
        private const string NothingSource = "global::System.Reflection.Missing.Value";
        private static readonly object Nothing = System.Reflection.Missing.Value;

        /// <summary>
        /// What a snippet returned, as something to read: a collection or a plain data object would otherwise come back
        /// as its type name. Everything with a text of its own, Unity objects included, stays that text.
        /// </summary>
        internal static object DescribeReturnValue(object value)
        {
            if (value == Nothing)
                return "OK";
            if (value == null)
                return JValue.CreateNull();

            var token = new ReturnValueReader(ownTextFirst: true).Read(value);
            return token is JContainer ? token : (object)TextOf(value);
        }

        // ctx.ReturnValue has always come back as JSON, so a snippet's own type keeps its members even when it overrides ToString.
        internal static object DescribeCommandValue(object value) =>
            value == Nothing ? null
            : value == null || value is string || value.GetType().IsPrimitive
                ? value
                : new ReturnValueReader(ownTextFirst: false).Read(value);

        // Invariant: on a comma-decimal system 1.5 otherwise reads "1,5".
        private static string TextOf(object value)
        {
            if (value is UnityEngine.Object obj && obj != null)
            {
                // A TextAsset (a MonoScript is one) prints its whole file.
                var text = obj is TextAsset ? $"{obj.name} ({obj.GetType().FullName})" : obj.ToString();
                return $"{text} instanceId={ObjectIdCodec.GetSerializableId(obj)}";
            }

            return value is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : value.ToString();
        }

        /// <summary>
        /// Reads a returned object into JSON. Not Json.NET's own walk: that one follows a Unity object into the whole
        /// scene, blocks the editor on the Result of an unfinished task, and gives up on the first getter that throws.
        /// </summary>
        private sealed class ReturnValueReader
        {
            private readonly bool _ownTextFirst;
            private readonly List<object> _parents = new List<object>();
            private int _values;

            public ReturnValueReader(bool ownTextFirst)
            {
                _ownTextFirst = ownTextFirst;
            }

            public JToken Read(object value)
            {
                _values++;
                if (value == null)
                    return JValue.CreateNull();
                if (value is JToken json)
                    return json is JProperty ? new JObject(json) : json;

                var type = value.GetType();
                if (value is string || value is decimal || (type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)))
                    return new JValue(value);
                if (value is UnityEngine.Object || value is SerializedProperty || value is Delegate || value is Task || type.IsEnum ||
                    _parents.Count > MaxReturnedDepth || _parents.Any(parent => ReferenceEquals(parent, value)))
                    return TextOf(value);

                _parents.Add(value);
                try
                {
                    if (value is IDictionary map)
                        return ReadMap(map);
                    if (value is ITuple tuple)
                        return ReadItems(Enumerable.Range(0, tuple.Length).Select(i => tuple[i]));
                    if (value is IEnumerable items)
                        return ReadItems(items);
                    if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                        return ReadItems(new[] { type.GetProperty("Key").GetValue(value), type.GetProperty("Value").GetValue(value) });

                    return HasOwnText(value, type) ? TextOf(value) : ReadMembers(value, type);
                }
                finally
                {
                    _parents.RemoveAt(_parents.Count - 1);
                }
            }

            private JToken ReadMap(IDictionary map)
            {
                var result = new JObject();
                foreach (DictionaryEntry entry in map)
                {
                    if (result.Count == MaxReturnedItems || _values >= MaxReturnedValues)
                    {
                        result["…"] = $"{map.Count - result.Count} more";
                        break;
                    }

                    // Two keys can print alike (same-named objects), and setting one again would drop an entry.
                    var text = TextOf(entry.Key);
                    var key = text;
                    for (var n = 2; result.Property(key) != null; n++)
                        key = $"{text} #{n}";
                    result[key] = Read(entry.Value);
                }

                return result;
            }

            private JToken ReadItems(IEnumerable items)
            {
                var result = new JArray();
                foreach (var item in items)
                {
                    if (result.Count == MaxReturnedItems || _values >= MaxReturnedValues)
                    {
                        result.Add($"… cut at {result.Count} items");
                        break;
                    }

                    result.Add(Read(item));
                }

                return result;
            }

            private bool HasOwnText(object value, Type type)
            {
                // The generated ToString of an anonymous type prints the type names of the lists in it.
                if (type.Name.Contains("Anon") && type.IsDefined(typeof(CompilerGeneratedAttribute), false))
                    return false;

                var ns = type.Namespace ?? string.Empty;
                return (_ownTextFirst || ns.StartsWith("System", StringComparison.Ordinal) || ns.StartsWith("Unity", StringComparison.Ordinal)) &&
                       TextOf(value) != type.ToString();
            }

            private JToken ReadMembers(object value, Type type)
            {
                var result = new JObject();
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                    ReadMember(result, field, () => field.GetValue(value));
                foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (property.GetGetMethod() != null && property.GetIndexParameters().Length == 0)
                        ReadMember(result, property, () => property.GetValue(value));
                }

                if (_values >= MaxReturnedValues)
                    result["…"] = $"cut at {MaxReturnedValues} values";
                return result.Count > 0 ? result : (JToken)TextOf(value);
            }

            private void ReadMember(JObject result, MemberInfo member, Func<object> read)
            {
                if (_values >= MaxReturnedValues || member.IsDefined(typeof(ObsoleteAttribute), true))
                    return;

                try
                {
                    result[member.Name] = Read(read());
                }
                catch (Exception ex)
                {
                    var root = UnwrapTargetInvocationException(ex);
                    result[member.Name] = $"<{root.GetType().Name}: {root.Message}>";
                }
            }
        }

        internal static TimeSpan LoopBudgetFor(int timeoutSeconds)
        {
            var requested = TimeSpan.FromSeconds(ToolRegistry.ClampExecuteCodeTimeout(timeoutSeconds));
            return requested > LoopBudgetGuard.DefaultBudget ? requested : LoopBudgetGuard.DefaultBudget;
        }

        private static object CompileAndExecute(string code, string className, bool safetyChecks,
            SnippetPlacement placement = default, TimeSpan? loopBudget = null,
            System.Threading.CancellationToken cancellation = default)
        {
            var source = "";
            var unplaced = placement;
            ScriptCompilationResult compilation = null;
            List<string> addedUsings = null;
            foreach (var attempt in LoopGuardInjector.CompileOrder(LoopGuardInjector.Inject(code)))
            {
                source = attempt;
                placement = unplaced;
                compilation = CompileAddingUsings(ref source, ref placement, out addedUsings);
                if (compilation.Status == ScriptCompilationStatus.Success)
                    break;
            }
            if (compilation.Status == ScriptCompilationStatus.CompilationFailed)
            {
                var data = new Dictionary<string, object>
                {
                    ["compiler"] = compilation.CompilerName,
                    ["errors"] = compilation.Errors.Select(placement.ToSnippet).ToList()
                };
                if (addedUsings.Count > 0)
                    data["added_usings"] = addedUsings;
                // The attempts only say something when one compiler failed over to another; a lone
                // Roslyn attempt repeated what "compiler" already says, on every compile error.
                if (compilation.Attempts.Count > 1)
                    data["compiler_attempts"] = compilation.Attempts;
                return Response.Error("COMPILATION_FAILED", data,
                    WithCscTimeout(CompileErrorHelp.Hint(source, compilation.Errors), compilation.Attempts));
            }

            if (compilation.Status != ScriptCompilationStatus.Success || compilation.Assembly == null)
            {
                return Response.Error("COMPILATION_BACKEND_UNAVAILABLE", new
                {
                    compiler = compilation.CompilerName,
                    message = compilation.Message,
                    compiler_attempts = compilation.Attempts
                });
            }

            if (safetyChecks &&
                CompiledCodeGuard.TryFindViolation(compilation.Assembly, strict: true, out var reference, out var guardReason))
            {
                // A modal call is a liveness hazard, not a safety preference: retrying it with
                // safety_checks=false freezes the editor and hangs the very request that would
                // report the freeze, so that escape hatch is not advertised for those.
                var modal = CompiledCodeGuard.IsModalMember(reference);
                return Response.Error("SAFETY_CHECK_BLOCKED", new
                {
                    reference,
                    reason = guardReason,
                    stage = "compiled",
                    hint = modal
                        ? "Do not retry with safety_checks=false: this call blocks the editor's message loop, so the request would hang instead of failing."
                        : "Detected in the compiled assembly's metadata, so aliasing or building the name at runtime does not get around it. safety_checks=false lifts the guard, but that is the user's call to make — do not retry with it on your own."
                });
            }

            LoopBudgetGuard.Begin(loopBudget ?? LoopBudgetGuard.DefaultBudget, cancellation);
            try
            {
                return ExecuteCompiledAssembly(className, new CompiledSnippet
                {
                    Assembly = compilation.Assembly,
                    Placement = placement,
                    Compiler = compilation.CompilerName,
                    AddedUsings = addedUsings,
                    Warnings = compilation.Warnings.Select(placement.ToSnippet).Where(placement.IsInSnippet).ToList()
                });
            }
            finally
            {
                LoopBudgetGuard.End();
            }
        }

        internal static string WithCscTimeout(string hint, List<ScriptCompilerAttempt> attempts) =>
            attempts?.Any(a => a.message != null && a.message.StartsWith(RoslynCscScriptCompiler.TimedOut, StringComparison.Ordinal)) == true
                ? "csc, which knows the newest C#, timed out and these errors are from an older compiler: retry before changing the code. " + hint
                : hint;

        private const int MaxUsingRounds = 3;

        // A name with one possible namespace does not cost the caller a round trip. More than one round because a name is
        // looked for in the members of a type only once that type is found.
        private static ScriptCompilationResult CompileAddingUsings(
            ref string source, ref SnippetPlacement placement, out List<string> added)
        {
            added = new List<string>();
            var compilation = ScriptCompilerPipeline.Compile(source);
            var returning = ReturnNothing(source, compilation.Errors);
            if (returning != source)
                compilation = ScriptCompilerPipeline.Compile(source = returning);
            for (var round = 0; round < MaxUsingRounds && compilation.Status == ScriptCompilationStatus.CompilationFailed; round++)
            {
                var missing = CompileErrorHelp.MissingNamespaces(source, compilation.Errors);
                if (missing.Count == 0)
                    break;

                var namespaces = missing.Select(found => found.Namespace).Distinct().ToList();
                var usings = string.Concat(namespaces.Select(ns => $"using {ns};\n"));
                if (NeedsObjectAlias(usings + source))
                    usings = "using Object = UnityEngine.Object;\n" + usings;
                var retry = ScriptCompilerPipeline.Compile(usings + source);

                // An added using can make a name the snippet already had ambiguous (Debug, Random): keep the one it meant.
                var aliases = string.Concat(retry.Errors.Select(e => AliasFor(e, namespaces)).Where(alias => alias != null).Distinct());
                if (aliases.Length > 0)
                {
                    usings = aliases + usings;
                    retry = ScriptCompilerPipeline.Compile(usings + source);
                }

                var lines = usings.Count(c => c == '\n');
                bool IsStillThere(ScriptCompilationError error) => retry.Errors.Any(e =>
                    e.code == error.code && e.line == error.line + lines && e.column == error.column);
                if (retry.Status != ScriptCompilationStatus.Success &&
                    (retry.Status != ScriptCompilationStatus.CompilationFailed || missing.All(found => IsStillThere(found.Error))))
                    break;

                compilation = retry;
                source = usings + source;
                placement = placement.Below(lines);
                added.AddRange(namespaces);
            }

            return compilation;
        }

        // A guard clause's bare `return;` does not compile in the wrapper's Run(), which returns object.
        private static string ReturnNothing(string source, IEnumerable<ScriptCompilationError> errors)
        {
            var lines = source.Split('\n');
            // Only where object is wanted: in an int function the added value would replace the error with a wrong one.
            foreach (var error in errors.Where(e => e.code == "CS0126" && e.text.Contains("object'")).OrderByDescending(e => e.column))
            {
                if (error.line < 1 || error.line > lines.Length || error.column < 1 || error.column > lines[error.line - 1].Length)
                    continue;
                var line = lines[error.line - 1];
                var bare = new Regex(@"\Greturn(?=\s*;)").Match(line, error.column - 1);
                if (bare.Success)
                    lines[error.line - 1] = line.Insert(bare.Index + bare.Length, " " + NothingSource);
            }

            return string.Join("\n", lines);
        }

        private static string AliasFor(ScriptCompilationError error, List<string> addedNamespaces)
        {
            if (error.code != "CS0104")
                return null;

            var clash = Regex.Match(error.text, @"'(\w+)' is an ambiguous reference between '([\w.]+)' and '([\w.]+)'");
            if (!clash.Success)
                return null;

            bool IsAdded(string type) => addedNamespaces.Any(ns => type == $"{ns}.{clash.Groups[1].Value}");
            var first = clash.Groups[2].Value;
            var second = clash.Groups[3].Value;
            if (IsAdded(first) == IsAdded(second))
                return null;

            return $"using {clash.Groups[1].Value} = {(IsAdded(first) ? second : first)};\n";
        }

        private sealed class CompiledSnippet
        {
            public Assembly Assembly;
            public SnippetPlacement Placement;
            public string Compiler;
            public List<string> AddedUsings;
            public List<ScriptCompilationError> Warnings;

            // Only what has something to say: a clean command's answer carried seven empty fields on every call.
            // A JToken is what the snippet returned, where an empty list is an answer.
            public Dictionary<string, object> Data(params (string, object)[] fields)
            {
                var data = new Dictionary<string, object>();
                foreach (var (name, value) in fields.Concat(new (string, object)[]
                {
                    ("compiler", Compiler),
                    ("added_usings", AddedUsings),
                    ("warnings", Capped(Warnings)),
                    ("warning_count", Warnings.Count > MaxWarnings ? (object)Warnings.Count : null)
                }))
                {
                    if (value is JToken || (value != null && !(value is ICollection items && items.Count == 0)))
                        data[name] = value;
                }

                return data;
            }
        }

        private static object ExecuteCompiledAssembly(string className, CompiledSnippet snippet)
        {
            // Prefer IKitWrightCommand path: any class in the compiled assembly that implements it
            Type commandType = null;
            try
            {
                commandType = snippet.Assembly.GetTypes()
                    .FirstOrDefault(t => typeof(IKitWrightCommand).IsAssignableFrom(t)
                                         && !t.IsInterface && !t.IsAbstract);
            }
            catch (ReflectionTypeLoadException)
            {
                // Fall through to legacy Run() path
            }
            if (commandType != null)
                return ExecuteAsCommand(commandType, snippet);

            // Legacy path: class with `static Run()`. The first class may be a helper, with Run() in a later one or in a namespace.
            var method = GetLoadableTypes(snippet.Assembly).Prepend(snippet.Assembly.GetType(className))
                .Select(t => t?.GetMethod("Run", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null))
                .FirstOrDefault(m => m != null && !m.ContainsGenericParameters);
            if (method == null)
                return Response.Error("RUN_METHOD_NOT_FOUND",
                    snippet.Data(("available", GetLoadableTypes(snippet.Assembly).Select(t => t.FullName).ToList())),
                    "Send a bare method body, a class with `public static object Run()`, or one that implements IKitWrightCommand.");

            object Answer(object returned) =>
                Response.Success("Executed (legacy Run()).", snippet.Data(("result", DescribeReturnValue(returned))));

            object Fail(Exception ex)
            {
                var inner = UnwrapTargetInvocationException(ex);
                return Response.Error("RUNTIME_ERROR", snippet.Data(("message", inner.Message), ("exception", ExceptionChain(inner)), ("stack", snippet.Placement.ToSnippetStack(SnippetStack(inner, snippet.Assembly)))));
            }

            // Answering is inside the try too: a returned LINQ query runs the snippet's code when it is read.
            try
            {
                var returned = method.Invoke(null, null);
                return AnswerOrWait(method.ReturnType == typeof(void) ? Nothing : returned, Answer, Fail);
            }
            catch (Exception ex)
            {
                return Fail(ex);
            }
        }

        /// <summary>A snippet whose work goes on after it returned: what to wait for, and how to answer then.</summary>
        internal sealed class PendingRun
        {
            public Task<object> Work;
            public Func<object, object> Answer;
            public Func<Exception, object> Fail;
        }

        private static object AnswerOrWait(object returned, Func<object, object> answer, Func<Exception, object> fail)
        {
            var work = AsTask(returned);
            return work == null ? answer(returned) : new PendingRun { Work = work, Answer = answer, Fail = fail };
        }

        // Task, ValueTask, Awaitable and UniTask are all awaited through this shape; null for anything else.
        private static Task<object> AsTask(object returned)
        {
            var awaiter = returned?.GetType().GetMethod("GetAwaiter", Type.EmptyTypes)?.Invoke(returned, null);
            if (!(awaiter is INotifyCompletion notifier))
                return null;

            var completion = new TaskCompletionSource<object>();
            void Complete()
            {
                try
                {
                    var getResult = awaiter.GetType().GetMethod("GetResult", Type.EmptyTypes);
                    var result = getResult.Invoke(awaiter, null);
                    // VoidTaskResult is what an `async Task` method hands back through its Task<VoidTaskResult>.
                    completion.TrySetResult(getResult.ReturnType == typeof(void) || result?.GetType().Name == "VoidTaskResult"
                        ? Nothing
                        : result);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(UnwrapTargetInvocationException(ex));
                }
            }

            if ((bool)awaiter.GetType().GetProperty("IsCompleted").GetValue(awaiter))
                Complete();
            else
                notifier.OnCompleted(Complete);
            return completion.Task;
        }

        // Awaited, never read: the task's own continuations need the main thread that reading its Result would hold.
        internal static async Task<object> FinishAsync(PendingRun run, TimeSpan limit, TimeSpan loopBudget,
            System.Threading.CancellationToken cancellation)
        {
            // Again on every editor update: a loop that awaits may go on, one that holds the editor still runs into its budget.
            void RenewLoopBudget() => LoopBudgetGuard.Begin(loopBudget, cancellation);
            RenewLoopBudget();
            EditorApplication.update += RenewLoopBudget;
            Task unfinished = null;
            try
            {
                // Not linked to the client's cancel: the call's end frees the edit gate, and the snippet may still be running.
                using (var timer = new System.Threading.CancellationTokenSource())
                {
                    var timeout = Task.Delay(limit, timer.Token);
                    try
                    {
                        object value = null;
                        // `return F();` in a body that awaits hands over F's task, not its result.
                        for (var work = run.Work; work != null; work = AsTask(value))
                        {
                            if (await Task.WhenAny(work, timeout) != work)
                            {
                                unfinished = work;
                                return Response.Error("RUN_TIMEOUT", new { waited_seconds = (int)limit.TotalSeconds },
                                    "The snippet's task has not finished and goes on in the editor. Pass timeout_seconds for work that takes longer.");
                            }

                            value = await work;
                        }

                        return run.Answer(value);
                    }
                    finally
                    {
                        timer.Cancel();
                    }
                }
            }
            catch (Exception ex)
            {
                return run.Fail(ex);
            }
            finally
            {
                EditorApplication.update -= RenewLoopBudget;
                EndLoopGuard(unfinished, loopBudget);
            }
        }

        // A task answered as timed out goes on in the editor, so its loops stay guarded until it ends. Not by the call's
        // cancel: the guard is shared, and a task that never ends would stop every later loop as cancelled.
        // shortcut: one guard for all runs, so this budget also covers an execute_code_file entry's later awaits; per-run state if that bites.
        internal static void EndLoopGuard(Task unfinished, TimeSpan loopBudget)
        {
            LoopBudgetGuard.End();
            if (unfinished == null)
                return;

            long armed = 0;
            void Renew()
            {
                if (!unfinished.IsCompleted)
                {
                    LoopBudgetGuard.Begin(loopBudget);
                    armed = LoopBudgetGuard.Deadline;
                    return;
                }

                EditorApplication.update -= Renew;
                // Armed again since by a later run: that one's to end.
                if (LoopBudgetGuard.Deadline == armed)
                    LoopBudgetGuard.End();
            }

            Renew();
            EditorApplication.update += Renew;
        }

        // Up to the call ceiling but not over it, so the caller hears that the task goes on instead of a bare timeout.
        internal static TimeSpan TaskLimitFor(int timeoutSeconds, TimeSpan elapsed)
        {
            var left = MCP.Server.MCPServerService.ToolCallTimeoutMs / 1000 - 10 - elapsed.TotalSeconds;
            return TimeSpan.FromSeconds(Math.Max(1, Math.Max(left, ToolRegistry.ClampExecuteCodeTimeout(timeoutSeconds))));
        }

        private static object ExecuteAsCommand(Type commandType, CompiledSnippet snippet)
        {
            IKitWrightCommand instance;
            try { instance = (IKitWrightCommand)Activator.CreateInstance(commandType); }
            catch (Exception ex)
            {
                return Response.Error("COMMAND_INSTANTIATION_FAILED",
                    snippet.Data(("type", commandType.FullName), ("error", UnwrapTargetInvocationException(ex).Message)));
            }

            var ctx = new ExecutionContext();

            Dictionary<string, object> Data(params (string, object)[] fields) => snippet.Data(fields.Concat(new (string, object)[]
            {
                ("logs", ctx.Logs),
                ("created", ctx.CreatedInstanceIds),
                ("modified", ctx.ModifiedInstanceIds),
                ("destroyed", ctx.DestroyedInstanceIds)
            }).ToArray());

            object Answer(object returned)
            {
                var data = Data(("returnValue", DescribeCommandValue(returned)));
                return Response.Success(DescribeCommandOutcome(ctx.Logs, out _, out _), data);
            }

            object Fail(Exception ex)
            {
                var inner = UnwrapTargetInvocationException(ex);
                return Response.Error("COMMAND_RUNTIME_ERROR", Data(("message", inner.Message), ("exception", ExceptionChain(inner)), ("stack", snippet.Placement.ToSnippetStack(SnippetStack(inner, snippet.Assembly)))));
            }

            try
            {
                instance.Execute(ctx);
                return AnswerOrWait(ctx.ReturnValue, Answer, Fail);
            }
            catch (Exception ex)
            {
                return Fail(ex);
            }
        }

        private const int MaxWarnings = 20;

        internal static List<ScriptCompilationError> Capped(List<ScriptCompilationError> warnings) =>
            warnings.Count > MaxWarnings ? warnings.GetRange(0, MaxWarnings) : warnings;

        // A snippet that only logs errors still ran, so success stays true — but the message has to
        // say so up front, or the caller reads "Command executed." and assumes a clean run.
        internal static string DescribeCommandOutcome(
            IReadOnlyList<ExecutionContext.LogEntry> logs, out int errorCount, out string firstError)
        {
            errorCount = 0;
            firstError = null;

            if (logs != null)
            {
                foreach (var entry in logs)
                {
                    if (entry == null || entry.Level != "error")
                        continue;
                    errorCount++;
                    if (firstError == null)
                        firstError = entry.Message;
                }
            }

            return errorCount == 0
                ? "Command executed."
                : $"[{errorCount} logged error{(errorCount == 1 ? "" : "s")}] Command executed. First error: {firstError}";
        }

        internal static string BuildCodeForCompilation(
            string code,
            string className,
            bool injectProjectNamespaces,
            out string actualClassName)
        {
            actualClassName = className;
            var projectUsings = injectProjectNamespaces ? GetReachableProjectNamespaceUsings() : string.Empty;

            var declaredClass = DeclaredClassName(code);
            if (declaredClass != null)
            {
                actualClassName = declaredClass;
                var requiredUsings = GetRequiredSnippetUsings(code);
                var withUsings = PrependMissingUsings(code, requiredUsings + projectUsings);
                return NeedsObjectAlias(code) ? "using Object = UnityEngine.Object;\n" + withUsings : withUsings;
            }

            return WrapCode(code, className, projectUsings);
        }

        /// <summary>
        /// Where the caller's snippet sits in the source that was compiled. The compiler reports lines
        /// of that source: a bare body starts on line 18, under the usings and the wrapper class, and
        /// its first line is indented 8. Reported as-is, an error on the snippet's line 3 read as line
        /// 19, and the agent spent a round trip finding the line it had written.
        /// </summary>
        internal readonly struct SnippetPlacement
        {
            private readonly int _linesBefore;
            private readonly int _firstLineIndent;
            private readonly int _snippetLines;

            private SnippetPlacement(int linesBefore, int firstLineIndent, int snippetLines)
            {
                _linesBefore = linesBefore;
                _firstLineIndent = firstLineIndent;
                _snippetLines = snippetLines;
            }

            internal static SnippetPlacement Of(string snippet, string compiled)
            {
                var at = string.IsNullOrEmpty(snippet) ? -1 : compiled.IndexOf(snippet, StringComparison.Ordinal);
                if (at < 0 && !string.IsNullOrEmpty(snippet))
                    at = compiled.IndexOf(WithoutLeadingUsings(snippet, out _), StringComparison.Ordinal);
                if (at < 0)
                    return default;

                var lineStart = at == 0 ? 0 : compiled.LastIndexOf('\n', at - 1) + 1;
                var linesBefore = 0;
                for (var i = 0; i < at; i++)
                    if (compiled[i] == '\n')
                        linesBefore++;
                var snippetLines = snippet.TrimEnd('\r', '\n').Count(c => c == '\n') + 1;
                return new SnippetPlacement(linesBefore, at - lineStart, snippetLines);
            }

            internal SnippetPlacement Below(int lines) => new SnippetPlacement(_linesBefore + lines, _firstLineIndent, _snippetLines);

            // The wrapper adds code after a bare body too (its trailing return is unreachable behind the
            // snippet's own return, CS0162), so a mapped line past the snippet is not the caller's either.
            internal bool IsInSnippet(ScriptCompilationError mapped) =>
                mapped.line >= 1 && (_snippetLines == 0 || mapped.line <= _snippetLines);

            // A stack names lines of the compiled source, which starts above the snippet with the wrapper and its usings.
            internal string ToSnippetStack(string stack)
            {
                if (stack == null || _snippetLines == 0)
                    return stack;

                var linesBefore = _linesBefore;
                var snippetLines = _snippetLines;
                // In-process Roslyn names the source "snippet"; csc names the file it read.
                return Regex.Replace(stack, @" in (?:snippet|[^\r\n]*?[\\/]KwExec[\\/]\w+[\\/]Snippet\.cs):(\d+)", match =>
                {
                    var line = int.Parse(match.Groups[1].Value) - linesBefore;
                    return line >= 1 && line <= snippetLines ? $" in snippet:{line}" : string.Empty;
                });
            }

            // Lines inside the generated wrapper come back as 0: there is no snippet line to point at.
            internal ScriptCompilationError ToSnippet(ScriptCompilationError error)
            {
                var line = error.line - _linesBefore;
                return new ScriptCompilationError
                {
                    line = Math.Max(0, line),
                    column = line == 1 ? Math.Max(1, error.column - _firstLineIndent) : error.column,
                    text = error.text,
                    code = error.code
                };
            }
        }

        private static readonly Regex LeadingUsings = new Regex(
            @"\A(?:\s+|//[^\n]*|/\*.*?\*/|(?<directive>using\s+(?:static\s+[\w.:]+|\w+\s*=\s*[^;(]+|[\w.:]+)\s*;))*", RegexOptions.Singleline);

        // A bare body may open with using directives, as a script does. Inside the wrapper's method they do not compile, so
        // they move above its class; spaces take their place, which leaves every line and column where the caller wrote it.
        internal static string WithoutLeadingUsings(string body, out List<string> directives)
        {
            directives = new List<string>();
            var rest = new StringBuilder(body);
            foreach (Capture directive in LeadingUsings.Match(body).Groups["directive"].Captures)
            {
                directives.Add(Regex.Replace(directive.Value, @"\s+", " "));
                for (var i = directive.Index; i < directive.Index + directive.Length; i++)
                {
                    if (rest[i] != '\n' && rest[i] != '\r')
                        rest[i] = ' ';
                }
            }

            return rest.ToString();
        }

        private static string WrapCode(string code, string className, string projectUsings)
        {
            code = WithoutLeadingUsings(code ?? string.Empty, out var directives);
            projectUsings += string.Join("\n", directives);
            var objectAlias = directives.Any(directive => Regex.IsMatch(directive, @"^using Object\s*="))
                ? string.Empty
                : "using Object = UnityEngine.Object;";
            // The mask blanks the holes of an interpolated string with its text; a false hit only makes Run async for nothing.
            var awaits = Regex.IsMatch(CSharpMemberEditor.Mask(code), @"\bawait\b") ||
                         Regex.IsMatch(code, @"\$@?""[^""\n]*\{[^{}""\n]*\bawait\b");
            return $@"{string.Join("\n", CompileErrorHelp.CommonNamespaces.Select(ns => $"using {ns};"))}
{objectAlias}
using {KitWrightScriptingNamespace};
{projectUsings}
public static class {className}
{{
    public static {(awaits ? "async System.Threading.Tasks.Task<object>" : "object")} Run()
    {{
        {code}
        return {NothingSource};
    }}
}}";
        }

        // Project script assemblies only change with a domain reload, which also clears this.
        private static string s_projectNamespaceUsings;

        internal static string GetReachableProjectNamespaceUsings()
        {
            return s_projectNamespaceUsings ?? (s_projectNamespaceUsings = GetReachableProjectNamespaceUsings(
                AppDomain.CurrentDomain.GetAssemblies(), ApplicationPaths.ProjectRoot));
        }

        internal static string GetReachableProjectNamespaceUsings(IEnumerable<Assembly> assemblies, string projectRoot)
        {
            if (assemblies == null || string.IsNullOrEmpty(projectRoot))
                return string.Empty;

            var namespaces = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assembly in assemblies)
            {
                if (!IsProjectScriptAssembly(assembly, projectRoot))
                    continue;

                foreach (var type in GetLoadableTypes(assembly))
                {
                    if (!string.IsNullOrEmpty(type.Namespace) && IsValidNamespace(type.Namespace))
                        namespaces.Add(type.Namespace);
                }
            }

            if (namespaces.Count == 0)
                return string.Empty;

            var sb = new StringBuilder();
            foreach (var ns in namespaces.OrderBy(value => value, StringComparer.Ordinal))
                sb.AppendLine($"using {ns};");
            return sb.ToString();
        }

        private static bool IsProjectScriptAssembly(Assembly assembly, string projectRoot)
        {
            if (assembly == null || assembly.IsDynamic)
                return false;

            try
            {
                var location = assembly.Location;
                if (string.IsNullOrEmpty(location) || !File.Exists(location))
                    return false;

                return IsProjectScriptAssemblyPath(location, projectRoot);
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsProjectScriptAssemblyPath(string location, string projectRoot)
        {
            if (string.IsNullOrEmpty(location) || string.IsNullOrEmpty(projectRoot))
                return false;

            var normalizedLocation = NormalizePath(location);
            var normalizedProjectRoot = NormalizePath(projectRoot);
            return normalizedLocation.StartsWith(normalizedProjectRoot + "/", StringComparison.OrdinalIgnoreCase) &&
                   normalizedLocation.IndexOf("/Library/ScriptAssemblies/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(type => type != null);
            }
            catch
            {
                return Array.Empty<Type>();
            }
        }

        private static bool IsValidNamespace(string ns)
        {
            return Regex.IsMatch(ns, @"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)*$");
        }

        private static string NormalizePath(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace('\\', '/');
        }

        private static string PrependMissingUsings(string code, string projectUsings)
        {
            if (string.IsNullOrEmpty(projectUsings))
                return code;

            var existing = new HashSet<string>();
            var matches = Regex.Matches(code, @"^\s*using\s+([\w.]+)\s*;", RegexOptions.Multiline);
            foreach (Match match in matches)
                existing.Add(match.Groups[1].Value);

            var missing = new StringBuilder();
            foreach (var line in projectUsings.Split('\n'))
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                var nsMatch = Regex.Match(trimmed, @"using\s+([\w.]+)\s*;");
                if (nsMatch.Success && !existing.Contains(nsMatch.Groups[1].Value))
                    missing.AppendLine(trimmed);
            }

            return missing.Length == 0 ? code : missing + code;
        }

        private static string GetRequiredSnippetUsings(string code)
        {
            if (!UsesUnqualifiedIKitWrightCommand(code))
                return string.Empty;

            return $"using {KitWrightScriptingNamespace};\n";
        }

        // Only the exact case that would otherwise be CS0104, so a snippet that means System.Object
        // without importing UnityEngine keeps its meaning.
        internal static bool NeedsObjectAlias(string code)
        {
            return Regex.IsMatch(code, @"(?<![\w.])Object(?!\w)") &&
                   Regex.IsMatch(code, @"^\s*using\s+System\s*;", RegexOptions.Multiline) &&
                   Regex.IsMatch(code, @"^\s*using\s+UnityEngine\s*;", RegexOptions.Multiline) &&
                   !Regex.IsMatch(code, @"^\s*using\s+Object\s*=", RegexOptions.Multiline);
        }

        internal static bool UsesUnqualifiedIKitWrightCommand(string code)
        {
            if (string.IsNullOrEmpty(code))
                return false;

            return Regex.IsMatch(code, @"(?<![\w.])IKitWrightCommand(?!\w)");
        }
    }
}
