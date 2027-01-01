// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.DI;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using KitWright.Editor.Services.UnityLogs;
using KitWright.Editor.State;
using KitWright.Editor.Tools.Helpers;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Compilation")]
    internal static class CompilationFunctions
    {
        private const string ExternalSyncPendingKey = "KitWright_ExternalSync_Pending";
        internal const string ExternalSyncStartedAtKey = "KitWright_ExternalSync_StartedAt";
        private const double ExternalSyncRecoveryMaxAgeSeconds = 120;
        private const int PlayModeErrorCount = 10;
        internal const string PlayModeErrorsKey = "KitWright_ExternalSync_PlayModeErrors";

        private const string PlayModeCompileStarted =
            "Unity started compiling the script changes while playing (Script Changes While Playing recompiles them). " +
            "Call wait_for_compilation before using new types. " +
            "If this request is interrupted, call get_reload_recovery_status for the final outcome.";

        [Description("Refresh and wait for script compilation; returns its errors or success. Use after editing scripts, " +
                     "before Play Mode.")]
        [ReplaySafeTool]
        public static async Task<string> WaitForCompilation(
            [ToolParam("Refresh assets first. Default true.", Required = false)] bool force_refresh = true,
            [ToolParam("5-120, default 30.", Required = false)] int timeout_seconds = 30)
        {
            try
            {
                timeout_seconds = Mathf.Clamp(timeout_seconds, 5, 120);

                var compilationService = GetCompilationService();
                if (compilationService == null)
                    return ToolResultFormatter.Error("COMPILATION_SERVICE_UNAVAILABLE");

                string[] reloaded = null;
                var refusal = force_refresh ? OpenFileSync.Sync(out reloaded) : null;
                if (refusal != null)
                    return refusal;

                var startTime = DateTime.UtcNow;
                bool completed = await compilationService
                    .WaitForCompilationAsync(force_refresh, timeout_seconds);

                if (!completed)
                {
                    if (compilationService.LastRefreshResult?.ScriptChangesStillPending == true)
                    {
                        return ToolResultFormatter.Error("REFRESH_DID_NOT_START_COMPILATION",
                            new
                            {
                                timeout_seconds,
                                refresh = compilationService.LastRefreshResult.ToResponseData(),
                                hint = "Unity did not begin script compilation after refresh. If a hot-reload or auto-refresh interception plugin is active, trigger a normal Unity script compilation or disable that interception for this operation."
                            });
                    }

                    return ToolResultFormatter.Error("COMPILATION_TIMEOUT", new { timeout_seconds });
                }

                var failure = CompileFailure(compilationService);
                if (failure != null)
                    return failure;

                double elapsed = (DateTime.UtcNow - startTime).TotalSeconds;
                var writtenOnLoad = force_refresh ? compilationService.LastRefreshResult?.WrittenOnLoad : null;
                var done = (writtenOnLoad == null ? ScriptsNewerThanCompilationError() : null) ??
                           FormattableString.Invariant($"Compilation complete ({elapsed:F1}s). No errors detected. {writtenOnLoad}").TrimEnd();
                return reloaded == null ? done : AttachData(done, "reloaded_scenes", new JArray(reloaded));
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
        }

        [Description("Import external file changes and compile them. Call this after editing project files outside Unity, before " +
                     "tests, Play Mode or anything that needs the new code. Pass wait=true to get the compile result in the same " +
                     "call. With hot reload active, Play Mode included, it answers whether the edit is running (patched) or needs " +
                     "a recompile.")]
        public static async Task<string> RequestRecompile(
            [ToolParam("Max wait, 5-120. Default 30.", Required = false)] int timeout_seconds = 30,
            [ToolParam("Wait for the compile (survives the domain reload in broker mode). Without a broker leave false, then " +
                       "wait_for_compilation. Default false.", Required = false)] bool wait = false,
            [ToolParam("In Play Mode: exit first, keeping the latest errors in the answer. Default false: answers PLAY_MODE_ACTIVE " +
                       "unless hot reload is active.", Required = false)] bool exit_play_mode = false)
        {
            timeout_seconds = Mathf.Clamp(timeout_seconds, 5, 120);

            string playModeErrors = null;
            if (EditorApplication.isPlaying)
            {
                // The plugin patches the running game, so a Play Mode edit gets its verdict rather than a refusal.
                if (!exit_play_mode && Interop.HotReload.IsPatching)
                    return await AwaitHotReloadPatchAsync(timeout_seconds, inPlayMode: true) ?? PlayModeCompileStarted;

                if (!exit_play_mode && Interop.KitWrightEngine.IsEnabled)
                    return await AwaitEnginePatchAsync(timeout_seconds, inPlayMode: true) ?? PlayModeCompileStarted;

                if (!exit_play_mode)
                {
                    return ToolResultFormatter.Error("PLAY_MODE_ACTIVE", new
                    {
                        hint = "Unity does not process script recompilation or domain reloads while playing. Call exit_play_mode first, then retry request_recompile, or pass exit_play_mode=true."
                    });
                }

                playModeErrors = ReadPlayModeErrors(
                    RootScopeServices.Services?.GetService(typeof(UnityLogsRepository)) as UnityLogsRepository);
                if (playModeErrors != null)
                    SessionState.SetString(PlayModeErrorsKey, playModeErrors);

                MarkExternalSyncPending();
                EditorApplication.isPlaying = false;
                // isPlayingOrWillChangePlaymode only reports a pending switch INTO Play Mode, so it is
                // already false while the exit is still queued and isPlaying has to be waited on.
                Func<bool> inEditMode = () => !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode;
                if (!await WaitForHotReloadOutcomeAsync(inEditMode, TimeSpan.FromSeconds(timeout_seconds)))
                {
                    ClearExternalSyncPending();
                    SessionState.EraseString(PlayModeErrorsKey);
                    return AttachPlayModeErrors(
                        ToolResultFormatter.Error("PLAY_MODE_EXIT_TIMEOUT", new { timeout_seconds }), playModeErrors);
                }
            }

            var result = await RecompileAsync(timeout_seconds, wait);
            SessionState.EraseString(PlayModeErrorsKey);
            return AttachPlayModeErrors(result, playModeErrors);
        }

        private static async Task<string> RecompileAsync(int timeout_seconds, bool wait)
        {
            var refusal = OpenFileSync.Sync(out var reloaded);
            if (refusal != null)
                return refusal;

            var result = await CompileAsync(timeout_seconds, wait);
            return reloaded == null ? result : AttachData(result, "reloaded_scenes", new JArray(reloaded));
        }

        private static async Task<string> CompileAsync(int timeout_seconds, bool wait)
        {
            // With no script pending the engine has nothing to say, and the refresh need not look for one again.
            ScriptChangeState unchanged = null;
            if (Interop.KitWrightEngine.IsEnabled)
            {
                var edits = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
                // A refresh would start the running compile over for an edit saved since. Behind the reload, where the broker
                // sends this call in again, that edit is patched like any other. Asked after the capture, in the middle of which
                // the compile may replace the dlls.
                var callKey = RequestCancellation.EntryCallKey;
                if (wait && callKey != null && MustWaitForCompile(besideCompile: true) &&
                    SessionState.GetString(PlayModeErrorsKey, string.Empty).Length == 0 && DomainReloadHandler.MayCompileAgain(callKey))
                {
                    DomainReloadHandler.SetWaiting(callKey, true);
                    var ended = await CompileEndedAsync(TimeSpan.FromSeconds(timeout_seconds));
                    DomainReloadHandler.SetWaiting(callKey, false);
                    if (!ended)
                        return $"Unity is still compiling after {timeout_seconds} s. Call request_recompile again to go on waiting.";
                    edits = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
                }

                if (IsUnchanged(edits))
                    unchanged = edits;
                else if (edits.NewestChangeUtc != null && await AwaitEnginePatchAsync(timeout_seconds, inPlayMode: false, edits) is string patched)
                    return patched;
            }

            MarkExternalSyncPending();

            var refreshResult = await EditorRefreshPipeline.RefreshAndRequestCompilationAsync(
                    forceUpdate: true,
                    verifyScriptChanges: true,
                    compileOverPatches: true,
                    stateBefore: unchanged);

            if (refreshResult.KnownHotReloadDetected && !refreshResult.CompilationOrImportStarted)
            {
                var hotReloadAnswer = await AwaitHotReloadPatchAsync(timeout_seconds, inPlayMode: false);
                if (hotReloadAnswer != null)
                {
                    ClearExternalSyncPending();
                    return hotReloadAnswer;
                }
                // A real compile started: fall through to the normal wait path.
            }

            if (refreshResult.ScriptChangesStillPending)
            {
                ClearExternalSyncPending();
                return ToolResultFormatter.Error("REFRESH_DID_NOT_START_COMPILATION",
                    new
                    {
                        refresh = refreshResult.ToResponseData(),
                        hint = "Unity did not begin script compilation after importing external changes. A hot-reload or auto-refresh interception plugin may be swallowing refresh/compile requests."
                    });
            }

            if (!wait && (EditorApplication.isCompiling || refreshResult.CompilationOrImportStarted))
            {
                ExternalSyncRecoveryTracker.TryCompletePendingRecovery();
                return "External changes imported. Unity started importing or recompiling and may reload the domain. " +
                       $"Refresh strategy: {refreshResult.BuildStrategySummary()}. " +
                       "Call wait_for_compilation before using new types. " +
                       "If this request is interrupted, call get_reload_recovery_status for the final outcome.";
            }

            var compilationService = GetCompilationService();
            if (compilationService == null)
            {
                ClearExternalSyncPending();
                return "External changes imported. Compilation service is unavailable, so compilation status could not be checked.";
            }

            bool completed = wait && refreshResult.CompilationOrImportStarted
                ? await compilationService.WaitAfterRefreshAsync(timeout_seconds)
                : await compilationService.WaitForCompilationAsync(forceRefresh: false, timeoutSeconds: timeout_seconds);

            if (!completed)
            {
                ExternalSyncRecoveryTracker.TryCompletePendingRecovery();
                return "External changes imported. Unity is still compiling in the background. " +
                       "Call get_reload_recovery_status or get_compilation_errors after it finishes.";
            }

            ClearExternalSyncPending();

            return CompileFailure(compilationService) ?? ScriptsNewerThanCompilationError() ?? (refreshResult.CompilationOrImportStarted
                ? "External changes imported. No compilation errors detected."
                : "No external changes to import. No compilation errors detected.");
        }

        // Errors only: a compile that left warnings succeeded.
        internal static string CompileFailure(CompilationService compilationService)
        {
            var issues = compilationService.GetCompilationErrors();
            return string.Equals(issues, "No compilation errors detected.", StringComparison.Ordinal)
                ? null
                : ToolResultFormatter.Error("COMPILATION_FAILED", new { issues });
        }

        // A compile that never ran leaves an empty error list, which would read as success.
        internal static string ScriptsNewerThanCompilationError(ScriptChangeState state = null)
        {
            var pending = PendingScriptFileCount(state);
            if (pending == 0)
                return null;

            return ToolResultFormatter.Error("SCRIPT_CHANGES_NOT_COMPILED", new
            {
                pending_script_files = pending,
                hint = EditorApplication.isPlaying
                    ? "Unity does not compile while playing. Call exit_play_mode, then request_recompile."
                    : "These files are newer than the last compilation. Call request_recompile, then wait_for_compilation(force_refresh=false)."
            });
        }

        internal static int PendingScriptFileCount(ScriptChangeState state = null)
        {
            state = state ?? EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            return state.OutOfDateSourceCount + state.UnknownProjectScriptCount;
        }

        internal const string NotCompiledCode = "SCRIPT_CHANGES_NOT_COMPILED";

        internal static bool IsNotCompiledOutcome(string summary) =>
            summary != null && summary.StartsWith(NotCompiledCode, StringComparison.Ordinal);

        // Written after a domain reload, when the error list is empty whether or not a compile ran:
        // leaving Play Mode reloads before RecompileAsync starts, and that is not a finished compile.
        internal static (string Summary, MCPToolCallStatus Status) DescribeRecoveredCompile(string issues, int pendingScriptFiles)
        {
            var hasIssues = !string.Equals(issues, "No compilation errors detected.", StringComparison.Ordinal);

            if (hasIssues)
                return ("External changes were imported, but compilation reported issues.\n" + issues, MCPToolCallStatus.Error);

            if (pendingScriptFiles > 0)
            {
                return (NotCompiledCode + ": the call was cut short by a domain reload before the recompile ran, " +
                        $"and {pendingScriptFiles} script file(s) on disk are still newer than the last compilation. " +
                        "Call request_recompile again.", MCPToolCallStatus.Error);
            }

            return ("External changes were imported and script compilation finished successfully after domain reload.", MCPToolCallStatus.Success);
        }

        [Description("Get the errors of the latest script compilation. If a domain reload interrupts the call, the compile " +
                     "finished: call again. A cut page reports next_cursor.")]
        [ReadOnlyTool]
        [ReplaySafeTool]
        public static async Task<string> GetCompilationErrors(
            [ToolParam("Page size. Default 50.", Required = false)] int max_entries = 50,
            [ToolParam("Default false.", Required = false)] bool include_warnings = false,
            [ToolParam(Paging.CursorParam, Required = false)] int cursor = 0,
            [ToolParam("Wait for a running compile: 0-30 seconds, default 20.", Required = false)] int wait_seconds = 20)
        {
            var compilationService = GetCompilationService();
            if (compilationService == null)
                return ToolResultFormatter.Error("COMPILATION_SERVICE_UNAVAILABLE");

            wait_seconds = Mathf.Clamp(wait_seconds, 0, 30);
            if (compilationService.IsCompiling)
            {
                var startedAt = DateTime.UtcNow;
                // No ConfigureAwait(false): CaptureScriptChangeState below needs the editor thread back.
                if (wait_seconds == 0 ||
                    !await compilationService.WaitForCompilationAsync(forceRefresh: false, timeoutSeconds: wait_seconds))
                {
                    return "Currently compiling... Please wait and try again. " +
                           $"Waited {(DateTime.UtcNow - startedAt).TotalSeconds:F1}s for it to finish.";
                }
            }

            ScriptChangeState unchanged = null;
            if (Interop.KitWrightEngine.IsEnabled)
            {
                var edits = EditsSinceLastCompile();
                if (IsUnchanged(edits))
                    unchanged = edits;
                else
                    await SettledVerdictsAsync(edits, TimeSpan.FromSeconds(wait_seconds));
            }

            return CurrentReport(compilationService, max_entries, include_warnings, cursor, unchanged);
        }

        // A check that failed found no change either, and is not one to answer from.
        internal static bool IsUnchanged(ScriptChangeState state) => state.NewestChangeUtc == null && state.AnalysisError == null;

        private static ScriptChangeState EditsSinceLastCompile() =>
            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false, failedArePending: false);

        /// <summary>
        /// The errors of the scripts as they are on disk: the last compile's, or the patch engine's when it answered for the
        /// edits since. A note says so when neither did. Waits for nothing.
        /// </summary>
        internal static string CurrentReport(
            CompilationService compilationService, int maxEntries = 50, bool includeWarnings = false, int cursor = 0,
            ScriptChangeState state = null)
        {
            state = state ?? EditsSinceLastCompile();
            var report = compilationService.GetCompilationErrors(maxEntries, includeWarnings, cursor);
            var patched = state.NewestChangeUtc is DateTime edited && Interop.KitWrightEngine.IsEnabled &&
                          Interop.KitWrightEngine.OutcomesSince(edited) != null
                ? ReportOfPatches(VerdictsOn(state), EditedLately(state), report, edited)
                : null;
            return patched ?? EditorRefreshPipeline.AnnotatePendingScriptChanges(state, report);
        }

        /// <summary>
        /// The compile errors when the patch engine took the edits Unity has not compiled: its own, or
        /// <paramref name="report"/> when all of them run. Null when it did not take them all, which leaves the report out of date.
        /// </summary>
        internal static string ReportOfPatches(JArray outcomes, IEnumerable<string> edited, string report, DateTime editedUtc)
        {
            switch (Interop.KitWrightEngine.Classify(outcomes, edited))
            {
                case Interop.KitWrightEngine.PatchResult.Patched:
                    // An error in there is older than the edits, which may have mended it.
                    return report.Contains("- [Error] ") ? null : report;
                case Interop.KitWrightEngine.PatchResult.CompileError:
                    var errors = Interop.KitWrightEngine.Summarize(
                        new JArray(outcomes.Where(outcome => (string)outcome["verdict"] == "compile_error"))).Details;
                    return $"Compilation issues ({errors.Count} total):\n" +
                           CompileErrorHelp.WithSource(errors.Select(error => "- [Error] " + error), editedUtc);
                default:
                    return null;
            }
        }

        [Description("Get the latest domain reload recovery event, if any. Useful after Unity recompiles scripts and an MCP request gets interrupted.")]
        [ReadOnlyTool]
        [ReplaySafeTool]
        public static string GetReloadRecoveryStatus(
            [ToolParam("Consume and clear the stored recovery event after reading", Required = false)] bool consume = false)
        {
            var info = DomainReloadHandler.GetLastRecoveryInfo(consume);
            if (info == null)
                return "No reload recovery event recorded.";

            return $"Recovery event:\n" +
                   $"- Tool: {info.ToolName}\n" +
                   $"- Status: {info.Status}\n" +
                   $"- Time: {info.Timestamp:O}\n" +
                   $"- Summary: {info.Summary}";
        }

        internal static string ReadPlayModeErrors(UnityLogsRepository repository) =>
            repository?.GetRecentLogs("error", PlayModeErrorCount, groupDuplicates: true, includeStackTrace: true);

        internal static string AttachPlayModeErrors(string result, string playModeErrors)
        {
            return string.IsNullOrEmpty(playModeErrors)
                ? result
                : AttachData(result, "play_mode_console_errors", playModeErrors);
        }

        private static string AttachData(string result, string name, JToken value)
        {
            if (!ToolResultFormatter.IsError(result))
                return ToolResultFormatter.Success(result, new JObject { [name] = value });

            var response = JObject.Parse(result);
            var data = response["data"] as JObject;
            if (data == null)
            {
                data = new JObject();
                response["data"] = data;
            }

            data[name] = value;
            return response.ToString(Formatting.None);
        }

        private static CompilationService GetCompilationService()
        {
            return RootScopeServices.Services?.GetService(typeof(CompilationService)) as CompilationService
                   ?? CompilationService.Instance;
        }

        private static readonly TimeSpan EngineIdleGrace = TimeSpan.FromSeconds(2);
        private const int VerdictPollMs = 15;
        // The newest edit a call already waited out, so that a snippet right behind request_recompile does not again.
        private static DateTime _settledEdit;

        /// <summary>
        /// The KitWright patch engine's verdict on the newest script edit. Null in Edit Mode means a full compile is
        /// the way to a matching state (the engine could not patch it, never saw it, or there is no script edit to
        /// patch), which the caller then runs.
        /// </summary>
        private static async Task<string> AwaitEnginePatchAsync(int timeoutSeconds, bool inPlayMode, ScriptChangeState state = null)
        {
            // A reload in the meantime is of a compile that began before this edit: the broker sends the call in again.
            var callKey = RequestCancellation.EntryCallKey;
            DomainReloadHandler.SetWaiting(callKey, true);
            try
            {
                return await EnginePatchAsync(timeoutSeconds, inPlayMode, state);
            }
            finally
            {
                DomainReloadHandler.SetWaiting(callKey, false);
            }
        }

        private static async Task<string> EnginePatchAsync(int timeoutSeconds, bool inPlayMode, ScriptChangeState state)
        {
            state = state ?? EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            var since = state.NewestChangeUtc;
            if (since == null)
            {
                return inPlayMode
                    ? ToolResultFormatter.Success("The KitWright patch engine is running, and no script changed since the last compilation, so there is nothing to patch.")
                    : null;
            }

            var changedAt = since.Value.ToString("O");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
            var start = DateTime.UtcNow;
            JArray outcomes = null;
            while (DateTime.UtcNow < deadline)
            {
                if (MustWaitForCompile(true))
                    return null;
                outcomes = Interop.KitWrightEngine.OutcomesSince(since.Value);
                // The server finished its batch and recorded nothing: it never saw this edit.
                if (outcomes != null || (DateTime.UtcNow - start > EngineIdleGrace && Interop.KitWrightEngine.ServerIdle()))
                    break;
                await Task.Delay(VerdictPollMs);
            }

            if (outcomes != null)
            {
                // A batch touching several assemblies records one verdict each.
                while (!Interop.KitWrightEngine.ServerIdle() && DateTime.UtcNow < deadline)
                    await Task.Delay(VerdictPollMs);
                await SettleAsync(state);
                _settledEdit = since.Value;
                var oldest = state.StaleAssemblies.Values.Append(since.Value).Min();
                outcomes = Interop.KitWrightEngine.Current(
                    Interop.KitWrightEngine.OutcomesSince(oldest) ?? outcomes, since.Value, state.StaleAssemblies);
            }

            if (outcomes == null)
            {
                return inPlayMode
                    ? ToolResultFormatter.Error("HOT_RELOAD_NO_OUTCOME", new { changed_at = changedAt },
                        "The KitWright patch engine gave no result for the script change made at " + changedAt + ". " +
                        "The running game may not match the file: call request_recompile with exit_play_mode=true to compile it.")
                    : null;
            }

            var (verdicts, details) = Interop.KitWrightEngine.Summarize(outcomes);
            switch (Interop.KitWrightEngine.Classify(outcomes, EditedLately(state)))
            {
                case Interop.KitWrightEngine.PatchResult.Patched:
                    return ToolResultFormatter.Success(
                        "The KitWright patch engine patched the change: the running code matches the file. Unity did not recompile." +
                        (CompilationService.IsActuallyCompiling ? " A compile for a new script is under way, and its reload follows." : "") +
                        (verdicts.Contains("partial") ? " Async calls and coroutines already running, and some lambdas already handed out, keep the old code; new ones run the edit." : ""),
                        new { verdicts, changed_at = changedAt },
                        "The engine imports other assets edited outside the Editor (prefabs, shaders, textures) about 0.3 s after the last save, and asks Unity to recompile for a new or removed script, an asmdef or a plugin. " +
                        "Scenes are not imported: Assets > Refresh imports them, and compiles the scripts over the patch.");
                case Interop.KitWrightEngine.PatchResult.CompileError:
                    return ToolResultFormatter.Error("COMPILATION_FAILED",
                        new { verdicts, issues = CompileErrorHelp.WithSource(details, since.Value), changed_at = changedAt });
                default:
                    return inPlayMode
                        ? ToolResultFormatter.Error("HOT_RELOAD_NEEDS_RECOMPILE", new { verdicts, reasons = details, changed_at = changedAt },
                            "The KitWright patch engine could not fully apply the change, so the running code does not match the file. " +
                            "A full recompile ends Play Mode: call request_recompile with exit_play_mode=true.")
                        : null;
            }
        }

        // The server may look idle while the event of a file saved beside this one has not reached it: it gets 300 ms,
        // unless it has answered for every pending script as that now stands on disk. A script saved again with the same
        // text gets no answer and stays pending, so it keeps the 300 ms.
        private static async Task SettleAsync(ScriptChangeState state)
        {
            var until = DateTime.UtcNow.AddMilliseconds(300);
            while (DateTime.UtcNow < until && !IsSettled(state))
                await Task.Delay(VerdictPollMs);
        }

        private static bool IsSettled(ScriptChangeState state) =>
            Interop.KitWrightEngine.ServerIdle() && Interop.KitWrightEngine.HasRead(
                Interop.KitWrightEngine.OutcomesSince(DateTime.MinValue), state.PendingScripts);

        // A file rewritten with the same text stays pending with no verdict for good, so only edits made near the newest count.
        private static IEnumerable<string> EditedLately(ScriptChangeState state) =>
            state.AssembliesEditedSince(state.NewestChangeUtc.Value.AddMinutes(-10));

        private static readonly TimeSpan SnippetPatchWait = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan CompileWait = TimeSpan.FromSeconds(120);
        // The script list last found to hold no file that Unity has not compiled.
        private static int _knownScriptList;

        /// <summary>
        /// For a snippet about to run while the KitWright patch engine is on: waits for the patch of an edit just saved, or
        /// for Unity's compile when the edit could not be patched at all, and returns what the snippet will not see. Null
        /// when the running code matches the files. The reload after a compile ends the call, and the broker sends it in again.
        /// <paramref name="besideCompile"/>: the snippet need not wait for a compile of what the patches already run.
        /// </summary>
        internal static async Task<string> WaitForCodeBeforeSnippetAsync(bool besideCompile)
        {
            var callKey = RequestCancellation.EntryCallKey;
            var (stale, unpatched) = await SettledCodeAsync(besideCompile);
            return unpatched && await CompileNowAsync(callKey) ? (await SettledCodeAsync()).Stale : stale;
        }

        /// <summary>
        /// The same for what goes on after the call, a test run or Play Mode. A compile the engine is about to ask for would
        /// cut a run short or wait for the end of Play Mode, and only what Unity compiled is in its lists of tests, components
        /// and menus, so that compile comes first whatever the patches hold.
        /// </summary>
        internal static async Task<string> WaitForCodeBeforeRunAsync()
        {
            var callKey = RequestCancellation.EntryCallKey;
            DomainReloadHandler.SetWaiting(callKey, true);
            var (stale, _) = await SettledCodeAsync();
            if (stale?.StartsWith(DoesNotCompile, StringComparison.Ordinal) != true && await CompileNowAsync(callKey))
                stale = (await SettledCodeAsync()).Stale;
            DomainReloadHandler.SetWaiting(callKey, false);
            return stale;
        }

        internal static bool MustWaitForCompile(bool besideCompile) =>
            CompilationService.IsActuallyCompiling && !(besideCompile && Interop.KitWrightEngine.CompilesNewScriptsOnly());

        private static async Task<(string Stale, bool Unpatched)> SettledCodeAsync(bool besideCompile = false)
        {
            var state = CaptureEdits();
            var (outcomes, missing) = await SettledVerdictsAsync(state, SnippetPatchWait, besideCompile);
            besideCompile &= missing == null && outcomes != null &&
                             Interop.KitWrightEngine.Classify(outcomes, EditedLately(state)) == Interop.KitWrightEngine.PatchResult.Patched;
            if (MustWaitForCompile(besideCompile) && !await CompileEndedAsync())
                return ("Unity was still compiling after 120 s, so this ran on the code from before that compile.", false);
            return (missing ?? (outcomes == null ? null : DescribeStaleCode(outcomes, EditedLately(state))),
                outcomes != null && outcomes.Any(outcome => (string)outcome["verdict"] == "not_applied"));
        }

        // False when there was nothing to compile, or Unity may not now. Nor without a key: no one sends that call in again
        // after the reload, and in a batch the commands behind it would go with it.
        private static async Task<bool> CompileNowAsync(string callKey) =>
            callKey != null && DomainReloadHandler.MayCompileAgain(callKey) &&
            Interop.KitWrightEngine.CompileNow(CaptureEdits().HasUnseenScript) &&
            await EditorRefreshPipeline.WaitForEditorBusyAsync(TimeSpan.FromSeconds(2)) &&
            await CompileEndedAsync();

        private static async Task<bool> CompileEndedAsync(TimeSpan? limit = null)
        {
            try
            {
                await EditorRefreshPipeline.WaitForEditorReadyAsync(limit ?? CompileWait);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        // Listing every script is only worth it when one may have come or gone.
        private static ScriptChangeState CaptureEdits()
        {
            var list = Interop.KitWrightEngine.ScriptListStamp();
            var state = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: list != _knownScriptList);
            if (!state.HasUnseenScript && state.AnalysisError == null)
                _knownScriptList = list;
            return state;
        }

        /// <summary>
        /// The patch engine's verdicts on the pending edits once the one on the newest is in, or what keeps it from coming.
        /// Neither when nothing is pending or Unity compiles.
        /// </summary>
        private static async Task<(JArray Outcomes, string Missing)> SettledVerdictsAsync(
            ScriptChangeState state, TimeSpan wait, bool besideCompile = false)
        {
            if (state.NewestChangeUtc == null)
                return (null, null);

            // An edit stays newer than its dll until Unity compiles, so a patch made minutes ago must cost nothing here.
            var since = state.NewestChangeUtc.Value;
            bool Recent() => since != _settledEdit && DateTime.UtcNow - since < EngineIdleGrace;
            var deadline = DateTime.UtcNow + wait;
            var outcomes = Interop.KitWrightEngine.OutcomesSince(since);
            do
            {
                // A verdict may be the one of a file saved just before the newest, whose own patch is still being built.
                while ((outcomes == null && Recent()) || !Interop.KitWrightEngine.ServerIdle())
                {
                    if (MustWaitForCompile(besideCompile))
                        return (null, null);
                    if (DateTime.UtcNow >= deadline)
                        return (null, "The patch of the script saved last was not ready after 15 s, so this ran without that edit.");
                    await Task.Delay(VerdictPollMs);
                    outcomes = Interop.KitWrightEngine.OutcomesSince(since);
                }

                if (!Recent())
                    break;
                await SettleAsync(state);
            } while (!Interop.KitWrightEngine.ServerIdle());
            _settledEdit = since;

            if (Interop.KitWrightEngine.OutcomesSince(since) == null &&
                LacksVerdict(DateTime.UtcNow - since, Interop.KitWrightEngine.ServerRuns()))
                return (null, "The patch engine gave no verdict on the script saved last, so this may have run without that edit; " +
                              "call request_recompile first to run it on the new one.");

            return (VerdictsOn(state), null);
        }

        private static JArray VerdictsOn(ScriptChangeState state)
        {
            var newest = state.NewestChangeUtc.Value;
            var oldest = state.StaleAssemblies.Values.Append(newest).Min();
            return Interop.KitWrightEngine.Current(
                Interop.KitWrightEngine.OutcomesSince(oldest) ?? new JArray(), newest, state.StaleAssemblies);
        }

        // A file whose text did not change (a branch switched and back) stays newer than its dll with no verdict for
        // good, so with a server running only an edit of the last minutes counts.
        internal static bool LacksVerdict(TimeSpan sinceEdit, bool serverRuns) =>
            !serverRuns || sinceEdit < TimeSpan.FromMinutes(10);

        internal const string DoesNotCompile = "A script on disk does not compile";

        internal static string DescribeStaleCode(JArray outcomes, IEnumerable<string> edited = null)
        {
            var details = string.Join(" | ", Interop.KitWrightEngine.Summarize(outcomes).Details.Take(3));
            switch (Interop.KitWrightEngine.Classify(outcomes, edited))
            {
                case Interop.KitWrightEngine.PatchResult.Patched:
                    return null;
                case Interop.KitWrightEngine.PatchResult.CompileError:
                    return DoesNotCompile + ", so this ran on the code from before that edit: " + details;
                default:
                    return "The last script edits are not all in the running code, so this ran on the older version of them; " +
                           "call request_recompile first to run it on the new one. " + details;
            }
        }

        // How long the plugin may stay idle with no verdict before the edit counts as one it never saw.
        private static readonly TimeSpan HotReloadQuietGrace = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan HotReloadInlineCheck = TimeSpan.FromSeconds(1.2);

        /// <summary>
        /// Hot Reload's verdict on the newest script edit. Null means Unity started a full compile (the plugin
        /// escalated, or this asked it to outside Play Mode), which the caller then waits for.
        /// </summary>
        private static async Task<string> AwaitHotReloadPatchAsync(int timeoutSeconds, bool inPlayMode)
        {
            // The newest pending script's write time, not this call's: the plugin may have patched it already.
            var since = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true).NewestChangeUtc;
            if (since == null)
            {
                return ToolResultFormatter.Success(
                    $"{Interop.HotReload.DisplayName} is patching code, and no script changed since the last compilation, so there is nothing to patch.",
                    new { patch_status = Interop.HotReload.GetStatus() });
            }

            var changedAt = since.Value.ToString("O");
            var paused = Interop.HotReload.PausedReason();
            if (paused != null && Interop.HotReload.OutcomeSince(since.Value) == null)
            {
                if (!inPlayMode && Interop.HotReload.TryRequestFullRecompile() &&
                    await WaitForHotReloadOutcomeAsync(() => EditorApplication.isCompiling, HotReloadQuietGrace))
                    return null;
                return ToolResultFormatter.Error("HOT_RELOAD_PAUSED",
                    new { reason = paused, changed_at = changedAt, patch_status = Interop.HotReload.GetStatus() },
                    inPlayMode
                        ? $"{Interop.HotReload.DisplayName} is not patching because {paused}, so the running game still runs the old code. " +
                          "A full recompile ends Play Mode: call request_recompile with exit_play_mode=true."
                        : $"{Interop.HotReload.DisplayName} is not patching because {paused}, and Unity did not start a compile. " +
                          "Use Recompile in the Hot Reload window, then call request_recompile again.");
            }

            string verdict = null;
            var start = DateTime.UtcNow;
            while (DateTime.UtcNow - start < TimeSpan.FromSeconds(timeoutSeconds))
            {
                if (EditorApplication.isCompiling)
                    return null;
                verdict = Interop.HotReload.OutcomeSince(since.Value);
                if (verdict != null)
                    break;
                if (DateTime.UtcNow - start > HotReloadQuietGrace && Interop.HotReload.TryGetBusy() == false)
                    break;
                await Task.Delay(250);
            }

            // The plugin checks for inlined methods on its next 500 ms tick and counts one as a failed patch,
            // so an applied verdict is read again once that tick has passed.
            if (verdict == Interop.HotReload.Applied)
            {
                await Task.Delay(HotReloadInlineCheck);
                verdict = Interop.HotReload.OutcomeSince(since.Value) ?? verdict;
            }

            if (verdict == null)
            {
                return ToolResultFormatter.Error("HOT_RELOAD_NO_OUTCOME",
                    new { changed_at = changedAt, patch_status = Interop.HotReload.GetStatus() },
                    $"{Interop.HotReload.DisplayName} gave no result for the script change made at {changedAt}. Check its window; " +
                    "the running code may not match the file until it patches or Unity recompiles.");
            }

            if (verdict == Interop.HotReload.Applied)
            {
                return ToolResultFormatter.Success(
                    $"{Interop.HotReload.DisplayName} patched the change: the running code matches the file. Unity did not recompile.",
                    new { verdict, changed_at = changedAt, patch_status = Interop.HotReload.GetStatus() });
            }

            if (verdict == Interop.HotReload.NoChange)
            {
                return ToolResultFormatter.Success(
                    $"{Interop.HotReload.DisplayName} found no code change to patch (a comment or formatting edit, or code put back to what was already patched). Unity did not recompile.",
                    new { verdict, changed_at = changedAt, patch_status = Interop.HotReload.GetStatus() });
            }

            if (verdict == Interop.HotReload.CompileError)
            {
                return ToolResultFormatter.Error("COMPILATION_FAILED",
                    new { verdict, issues = Interop.HotReload.ErrorsSince(since.Value, compileErrorsOnly: true), patch_status = Interop.HotReload.GetStatus() });
            }

            // The running code does not match the file. The plugin may recompile on its own; give it a moment.
            if (await WaitForHotReloadOutcomeAsync(() => EditorApplication.isCompiling, TimeSpan.FromSeconds(2)))
                return null;
            if (!inPlayMode && Interop.HotReload.TryRequestFullRecompile() &&
                await WaitForHotReloadOutcomeAsync(() => EditorApplication.isCompiling, HotReloadQuietGrace))
                return null;

            var why = verdict == "inlined"
                ? "patched the methods, but Unity had inlined them into their callers (Release code optimization), so those calls still run the old body; " +
                  "Debug code optimization (the bug icon in the status bar) avoids this"
                : $"could not fully apply the change ({verdict}), so the running code does not match the file";
            // The reasons can name a file someone else changed at the same moment, which the agent should not chase.
            var reasons = Interop.HotReload.ErrorsSince(since.Value, compileErrorsOnly: false);
            return ToolResultFormatter.Error("HOT_RELOAD_NEEDS_RECOMPILE",
                new { verdict, reasons, changed_at = changedAt, patch_status = Interop.HotReload.GetStatus() },
                inPlayMode
                    ? $"{Interop.HotReload.DisplayName} {why}. A full recompile ends Play Mode: call request_recompile with exit_play_mode=true."
                    : $"{Interop.HotReload.DisplayName} {why}, and Unity did not start a compile. " +
                      "Use Recompile in the Hot Reload window, or stop Hot Reload, then call request_recompile again.");
        }

        internal static async Task<bool> WaitForHotReloadOutcomeAsync(Func<bool> compilationStarted, TimeSpan grace)
        {
            var deadline = DateTime.UtcNow + grace;
            while (DateTime.UtcNow < deadline)
            {
                if (compilationStarted())
                    return true;
                await Task.Delay(250);
            }
            return compilationStarted();
        }

        internal static void MarkExternalSyncPending()
        {
            SessionState.SetBool(ExternalSyncPendingKey, true);
            SessionState.SetString(ExternalSyncStartedAtKey, DateTime.UtcNow.ToString("O"));
        }

        internal static void ClearExternalSyncPending()
        {
            SessionState.EraseBool(ExternalSyncPendingKey);
            SessionState.EraseString(ExternalSyncStartedAtKey);
        }

        internal static bool HasPendingExternalSync()
        {
            if (!SessionState.GetBool(ExternalSyncPendingKey, false))
                return false;

            if (IsExternalSyncStillPending(SessionState.GetString(ExternalSyncStartedAtKey, ""), DateTime.UtcNow))
                return true;

            ClearExternalSyncPending();
            return false;
        }

        // An unreadable stamp counts as expired: it used to read as pending for good, and nothing ever cleared it.
        internal static bool IsExternalSyncStillPending(string startedAtText, DateTime nowUtc) =>
            DomainReloadHandler.TryParseUtc(startedAtText, out var startedAt) &&
            (nowUtc - startedAt).TotalSeconds <= ExternalSyncRecoveryMaxAgeSeconds;
    }

    [InitializeOnLoad]
    internal static class ExternalSyncRecoveryTracker
    {
        internal const double NotCompiledGraceSeconds = 25;
        private const double PendingScanIntervalSeconds = 1;
        private const string CleanReport = "No compilation errors detected.";

        private static DateTime _waitStartedAt;
        private static DateTime _nextPendingScanAt;
        private static int _pendingScriptFiles;
        private static bool _compileSeen;
        private static bool _waiting;

        internal static bool IsWaiting => _waiting;

        static ExternalSyncRecoveryTracker()
        {
            TryCompletePendingRecovery();
        }

        internal enum RecoveryStep { Wait, RecordOutcome, RecordNotCompiled }

        internal static void TryCompletePendingRecovery()
        {
            if (!CompilationFunctions.HasPendingExternalSync())
                return;

            _waitStartedAt = DateTime.UtcNow;
            if (!_waiting)
            {
                _compileSeen = false;
                _nextPendingScanAt = DateTime.MinValue;
            }

            if (TryRecord())
            {
                StopWaiting();
                return;
            }

            if (_waiting)
                return;

            _waiting = true;
            EditorApplication.update += WaitForCompileOutcome;
        }

        /// <summary>Recovery gate, extracted so it is testable: while a compile is in flight the
        /// outcome is not known yet, so recovery info must wait instead of being written early.</summary>
        internal static bool ShouldWaitForCompilation()
        {
            return CompilationService.IsActuallyCompiling;
        }

        // Leaving Play Mode reloads the domain before Unity's own compile starts, so stale scripts with
        // no compile seen yet is not an outcome: the recompile is still to come.
        internal static RecoveryStep DecideRecovery(bool compiling, bool compileSeen, int pendingScriptFiles, double waitedSeconds)
        {
            if (compiling)
                return RecoveryStep.Wait;

            if (compileSeen || pendingScriptFiles == 0)
                return RecoveryStep.RecordOutcome;

            return waitedSeconds < NotCompiledGraceSeconds ? RecoveryStep.Wait : RecoveryStep.RecordNotCompiled;
        }

        private static void WaitForCompileOutcome()
        {
            if (!CompilationFunctions.HasPendingExternalSync() || TryRecord())
                StopWaiting();
        }

        private static void StopWaiting()
        {
            _waiting = false;
            EditorApplication.update -= WaitForCompileOutcome;
        }

        private static bool TryRecord()
        {
            var compiling = ShouldWaitForCompilation();
            _compileSeen |= compiling;

            var now = DateTime.UtcNow;
            if (!compiling && !_compileSeen && now >= _nextPendingScanAt)
            {
                _pendingScriptFiles = CompilationFunctions.PendingScriptFileCount();
                _nextPendingScanAt = now.AddSeconds(PendingScanIntervalSeconds);
            }

            switch (DecideRecovery(compiling, _compileSeen, _pendingScriptFiles, (now - _waitStartedAt).TotalSeconds))
            {
                case RecoveryStep.Wait:
                    return false;
                case RecoveryStep.RecordNotCompiled:
                    CompleteRecovery(compileRan: false);
                    return true;
                default:
                    CompleteRecovery(compileRan: true);
                    return true;
            }
        }

        private static void CompleteRecovery(bool compileRan)
        {
            if (!CompilationFunctions.HasPendingExternalSync())
                return;

            CompilationFunctions.ClearExternalSyncPending();

            var playModeErrors = SessionState.GetString(CompilationFunctions.PlayModeErrorsKey, string.Empty);
            SessionState.EraseString(CompilationFunctions.PlayModeErrorsKey);
            var playModeNote = playModeErrors.Length == 0
                ? string.Empty
                : "\n\nPlay Mode console errors before it was exited:\n" + playModeErrors;

            var compilationService = RootScopeServices.Services?.GetService(typeof(CompilationService)) as CompilationService
                                     ?? CompilationService.Instance;
            if (compilationService == null)
            {
                DomainReloadHandler.StoreRecoveryInfo(
                    "request_recompile",
                    MCPToolCallStatus.Error.ToString(),
                    "External changes were imported, but compilation service was unavailable after domain reload." + playModeNote);
                return;
            }

            var outcome = CompilationFunctions.DescribeRecoveredCompile(
                compileRan ? compilationService.GetCompilationErrors() : CleanReport,
                CompilationFunctions.PendingScriptFileCount());
            DomainReloadHandler.StoreRecoveryInfo("request_recompile", outcome.Status.ToString(), outcome.Summary + playModeNote);
        }
    }
}
