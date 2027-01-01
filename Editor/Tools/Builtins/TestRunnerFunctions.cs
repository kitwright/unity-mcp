// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    /// <summary>
    /// Unity Test Runner integration with an async job pattern: run_tests starts a run and
    /// returns a job id immediately (test runs can take minutes and PlayMode runs trigger
    /// domain reloads, so a synchronous MCP call would time out); get_test_job reports
    /// status/results, waiting a while for the run to end first. Job state lives in
    /// SessionState so it survives the domain reloads that PlayMode test runs cause; the
    /// results callback is re-registered on every domain load via [InitializeOnLoad].
    /// </summary>
    [ToolProvider("Testing")]
    internal static class TestRunnerFunctions
    {
        private const string ActiveJobKey = "KitWright.TestRunner.ActiveJob";

        [Description("Start a Unity Test Runner run from Edit Mode; returns job_id, then call get_test_job (it waits). One run at " +
                     "a time. PlayMode runs reload the domain. Open scenes with changes are saved first.")]
        public static async Task<object> RunTests(
            [ToolParam("EditMode (default) or PlayMode.", Required = false)] string mode = "EditMode",
            [ToolParam("Comma-separated full names.", Required = false)] string test_names = null,
            [ToolParam("Comma-separated NUnit categories.", Required = false)] string category_names = null,
            [ToolParam("Comma-separated test assemblies.", Required = false)] string assembly_names = null,
            [ToolParam("Default true.", Required = false)] bool save_first = true,
            [ToolParam("Discard scene changes instead of saving. Default false.", Required = false)] bool discard_unsaved = false)
        {
            TestMode testMode;
            switch ((mode ?? "EditMode").Trim().ToLowerInvariant())
            {
                case "editmode": testMode = TestMode.EditMode; break;
                case "playmode": testMode = TestMode.PlayMode; break;
                default:
                    return Response.Error("INVALID_MODE", new { mode, accepted = new[] { "EditMode", "PlayMode" } });
            }

            // Awaited before the job check, so nothing else can start a run between that check and Execute.
            var staleCode = Interop.KitWrightEngine.IsEnabled && !EditorApplication.isPlayingOrWillChangePlaymode
                ? await CompilationFunctions.WaitForCodeBeforeRunAsync()
                : null;

            var active = LoadJob();
            if (active != null && active.Value<string>("status") == "running")
            {
                return Response.Error("TESTS_ALREADY_RUNNING", new
                {
                    job_id = active.Value<string>("jobId"),
                    hint = "Call get_test_job to wait for it. If the run is stuck, cancel_test_run ends it " +
                           "(set_tool_profile lists it when the current profile does not)."
                });
            }

            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return Response.Error("EDIT_MODE_REQUIRED", hint: "Call exit_play_mode first, then run_tests.");

            // A patched script stays newer than its dll until Unity compiles, so only the compile errors count then.
            var patching = Interop.KitWrightEngine.IsEnabled || Interop.HotReload.IsPatching;
            var refused = CompileRefusal(
                CompilationService.IsActuallyCompiling,
                EditorUtility.scriptCompilationFailed,
                patching ? null : EditorRefreshPipeline.CaptureScriptChangeState(true, IsUnimported));
            refused = refused ?? SceneFunctions.EngineRefusal(staleCode, "run_tests");
            if (refused != null)
                return refused;

            var blocked = SceneFunctions.UnsavedChangesError(discard_unsaved, save_first);
            if (blocked != null)
                return blocked;

            var filter = new Filter { testMode = testMode };
            if (!string.IsNullOrWhiteSpace(test_names)) filter.testNames = SplitList(test_names);
            if (!string.IsNullOrWhiteSpace(category_names)) filter.categoryNames = SplitList(category_names);
            if (!string.IsNullOrWhiteSpace(assembly_names))
                filter.assemblyNames = Array.ConvertAll(SplitList(assembly_names), BareAssemblyName);
            var hasFilters =
                (filter.testNames != null && filter.testNames.Length > 0) ||
                (filter.categoryNames != null && filter.categoryNames.Length > 0) ||
                (filter.assemblyNames != null && filter.assemblyNames.Length > 0);

            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            string guid;
            try
            {
                guid = api.Execute(new ExecutionSettings(filter));
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }

            var now = FormatTimestamp(DateTime.Now);
            var job = new JObject
            {
                ["jobId"] = guid,
                ["status"] = "running",
                ["mode"] = testMode.ToString(),
                ["startedAt"] = now,
                ["lastActivityAt"] = now,
                ["testsCompleted"] = 0,
                ["hasFilters"] = hasFilters
            };
            if (hasFilters)
                job["filters"] = new JObject
                {
                    ["testNames"] = FilterEcho(filter.testNames),
                    ["categoryNames"] = FilterEcho(filter.categoryNames),
                    ["assemblyNames"] = FilterEcho(filter.assemblyNames)
                };
            if (staleCode != null)
                job["stale_code"] = staleCode;
            SaveJob(job);

            object started = Response.Success(
                $"Test run started ({testMode}). Call get_test_job with this job_id: it waits up to 20s for the run to finish, " +
                "so call it again only while it still reports running. PlayMode runs may take a while and reload the domain.",
                new { job_id = guid, mode = testMode.ToString() });
            return staleCode == null ? started : ScriptExecutionFunctions.WithStaleCode(started, staleCode);
        }

        // The Test Framework runs whatever was compiled last and reports it as the result of the files on disk.
        // A null state means a patch engine owns the newer files.
        internal static object CompileRefusal(bool compiling, bool compileFailed, ScriptChangeState state)
        {
            if (compiling)
                return Response.Error("COMPILATION_IN_PROGRESS", hint:
                    "Unity is compiling scripts, and the reload that follows would end the run half way. Call " +
                    "wait_for_compilation, then run_tests.");

            if (compileFailed)
                return Response.Error("COMPILATION_FAILED", hint:
                    "The scripts do not compile, so the tests would run on the last good assemblies. Read " +
                    "get_compilation_errors, fix them, call request_recompile, then run_tests.");

            return state == null ? null : CompilationFunctions.ScriptsNewerThanCompilationError(state);
        }

        // An imported script no assembly claims (excluded by platform or define) stays newer than every dll
        // and no compile clears it, so only a file Unity has not seen yet counts as pending.
        private static bool IsUnimported(string fullPath) =>
            string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(
                FileUtil.GetProjectRelativePath(fullPath), AssetPathToGUIDOptions.OnlyExistingAssets));

        [Description("Get a run_tests run: progress, or pass/fail/skip counts and failed-test details. " +
                     "possiblyStuck=true means the runner has been silent too long.")]
        [ReadOnlyTool]
        [ReplaySafeTool]
        public static async Task<object> GetTestJob(
            [ToolParam("From run_tests. Default: the latest run.", Required = false)] string job_id = null,
            [ToolParam("Wait for a running job: 0-25 seconds, default 20.", Required = false)] int wait_seconds = 20)
        {
            var job = LoadJob();
            if (job == null)
                return Response.Error("NO_TEST_JOB", new { hint = "Call run_tests first. Job state is cleared when the editor quits." });

            var storedId = job.Value<string>("jobId");
            if (!string.IsNullOrEmpty(job_id) && !string.Equals(job_id, storedId, StringComparison.Ordinal))
                return Response.Error("JOB_NOT_FOUND", new { job_id, activeJobId = storedId, hint = "Only the most recent run is tracked." });

            var waited = System.Diagnostics.Stopwatch.StartNew();
            job = await WaitWhileRunningAsync(job, Mathf.Clamp(wait_seconds, 0, 25), LoadJob);
            while (IsLeavingPlayMode(job, EditorApplication.isPlayingOrWillChangePlaymode || IsRunnerActive()))
            {
                if (waited.Elapsed.TotalSeconds >= Mathf.Clamp(wait_seconds, 0, 25))
                {
                    job["status"] = "running";
                    break;
                }

                await Task.Delay(100);
                job = LoadJob() ?? job;
            }

            job.Remove("leavingPlayMode");
            AnnotateIfPossiblyStuck(job);
            // A filter that matches nothing still finishes as Passed, which reads as a green run to
            // anything that only looks at resultState - a misspelt name or the wrong list separator
            // would silently test nothing at all.
            if (MatchedNothing(job))
                return Response.Error("NO_TESTS_MATCHED", job, job.Value<bool?>("hasFilters") == true
                    ? "The filter matched no tests, so nothing ran. Test names must be fully qualified " +
                      "(Namespace.Class.Method, with the arguments of a parameterised case); list_tests (extended profile) shows them."
                    : "There are no tests in this mode, so nothing ran. list_tests (extended profile) shows each mode's tests.");

            return Response.Success($"Test job {job.Value<string>("status")}.", job);
        }

        // Only ever touched on the editor thread, so a waiter's status check and a RunFinished
        // cannot interleave and strand it on a source nothing will complete. Continuations run
        // inline on purpose: posted from beforeAssemblyReload, they would never run at all.
        private static TaskCompletionSource<bool> _jobWaiters = new TaskCompletionSource<bool>();

        /// <summary>Answers every waiting get_test_job with the job as it stands. Called when a run
        /// ends or is cancelled, and before a domain reload, where a waiter left parked would vanish
        /// with the domain instead of answering.</summary>
        internal static void WakeJobWaiters() => _jobWaiters.TrySetResult(true);

        // No ConfigureAwait(false): reload reads SessionState, which is editor-thread only.
        internal static async Task<JObject> WaitWhileRunningAsync(JObject job, int waitSeconds, Func<JObject> reload)
        {
            if (waitSeconds <= 0 || job.Value<string>("status") != "running")
                return job;

            if (_jobWaiters.Task.IsCompleted)
                _jobWaiters = new TaskCompletionSource<bool>();

            await Task.WhenAny(_jobWaiters.Task, Task.Delay(TimeSpan.FromSeconds(waitSeconds)));
            return reload() ?? job;
        }

        // Unity's Test Runner only supports one active run at a time, engine-wide, and this
        // package has no way to see runs started by other tools/sessions/processes against the
        // same Editor -- a concurrent caller (or a stale run left over from one) can silently
        // occupy the engine with no exception and no error surfaced here, leaving a run stuck at
        // "running" forever. Rather than reflect into Unity's private, version-fragile internal
        // run-tracking singleton to detect that directly, use a much simpler and more robust
        // signal we already own: if no ICallbacks activity (RunStarted/TestStarted/TestFinished)
        // has touched this job in a while, something has stopped progressing.
        internal const int RunnerStuckThresholdSeconds = 30;
        internal const int ActiveTestStuckThresholdSeconds = 120;

        internal static void AnnotateIfPossiblyStuck(JObject job, DateTime? now = null)
        {
            job?.Remove("possiblyStuck");
            job?.Remove("stuckPhase");
            job?.Remove("secondsSinceActivity");
            job?.Remove("stuckHint");
            if (job == null || job.Value<string>("status") != "running") return;

            var referenceTime = job.Value<string>("lastActivityAt") ?? job.Value<string>("startedAt");
            if (!TryParseTimestamp(referenceTime, out var reference))
                return;

            var currentTime = now ?? DateTime.Now;
            var currentTest = job.Value<string>("currentTest");
            var assessment = AssessStuckState(reference, currentTest, currentTime);
            if (assessment == null) return;

            job["possiblyStuck"] = true;
            job["stuckPhase"] = assessment.Phase;
            job["secondsSinceActivity"] = assessment.SecondsSinceActivity;
            job["stuckHint"] = assessment.Hint;
        }

        internal static TestRunnerStuckAssessment AssessStuckState(
            DateTime lastActivity,
            string currentTest,
            DateTime now)
        {
            var elapsedSeconds = Math.Max(0, (int)(now - lastActivity).TotalSeconds);
            var hasCurrentTest = !string.IsNullOrWhiteSpace(currentTest);
            var threshold = hasCurrentTest ? ActiveTestStuckThresholdSeconds : RunnerStuckThresholdSeconds;
            if (elapsedSeconds < threshold)
                return null;

            var phase = hasCurrentTest ? "test_execution" : "runner_start_or_transition";
            var hint = hasCurrentTest
                ? $"Test '{currentTest}' has produced no completion callback for {elapsedSeconds}s. It may be a legitimate long-running test, so inspect the Editor and Console before cancelling. If its expected duration is shorter, cancel and retry once the Editor is idle."
                : $"No test-runner callback has fired for {elapsedSeconds}s before or between tests. Unity supports one active run engine-wide; another caller or a stale run may be occupying it. Check get_editor_state and get_console_logs, then cancel and retry only after the Editor is idle.";
            return new TestRunnerStuckAssessment(phase, elapsedSeconds, hint);
        }

        internal static string FormatTimestamp(DateTime value)
        {
            return value.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static bool TryParseTimestamp(string value, out DateTime timestamp)
        {
            return DateTime.TryParseExact(
                value,
                "yyyy-MM-dd HH:mm:ss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out timestamp);
        }

        [Description("Cancel a running test run. Use when a run appears stuck (e.g. a PlayMode run that never finishes).")]
        public static object CancelTestRun(
            [ToolParam("Job id returned by run_tests. Omit to cancel the most recent run.", Required = false)] string job_id = null)
        {
            var job = LoadJob();
            if (job == null)
                return Response.Error("NO_TEST_JOB");

            var guid = string.IsNullOrEmpty(job_id) ? job.Value<string>("jobId") : job_id;

            // CancelTestRun only exists in com.unity.test-framework 1.3+. Resolve it by reflection
            // so this file still compiles against the 1.1.x that Unity 2022.3 bundles by default,
            // and degrade with a clear error there instead of failing the whole package.
            var cancelMethod = typeof(TestRunnerApi).GetMethod("CancelTestRun",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (cancelMethod == null)
                return Response.Error("CANCEL_NOT_SUPPORTED", new
                {
                    hint = "TestRunnerApi.CancelTestRun requires com.unity.test-framework 1.3 or newer. " +
                           "Upgrade the Test Framework package, or wait for the run to finish."
                });

            bool cancelled;
            try
            {
                cancelled = (bool)cancelMethod.Invoke(null, new object[] { guid });
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }

            var isTrackedJob = job.Value<string>("jobId") == guid;
            if (isTrackedJob)
            {
                job["status"] = "cancelled";
                job.Remove("currentTest");
                job.Remove("currentTestStartedAt");
                SaveJob(job);
                WakeJobWaiters();
            }

            if (cancelled)
                return Response.Success($"Test run {guid} cancelled.");

            // A false here means Unity has no such run, so a record still marked running is
            // stale -- most often a run whose runner never started. Leaving it would block
            // every later run_tests with TESTS_ALREADY_RUNNING for the rest of the session.
            return isTrackedJob
                ? Response.Success($"No active Unity run for {guid}. Cleared the stale job record; run_tests will start a new run.")
                : (object)Response.Error("CANCEL_FAILED", new { job_id = guid, hint = "No run with that id, and it is not the tracked job. Call cancel_test_run without job_id to clear the tracked one." });
        }

        // -------- Job persistence (survives domain reloads, cleared on editor quit) --------

        internal static JObject LoadJob()
        {
            var raw = SessionState.GetString(ActiveJobKey, null);
            if (string.IsNullOrEmpty(raw)) return null;
            try { return JObject.Parse(raw); }
            catch { return null; }
        }

        internal static void SaveJob(JObject job)
        {
            SessionState.SetString(ActiveJobKey, job.ToString(Newtonsoft.Json.Formatting.None));
        }

        // A run that dies in the runner (a prebuild setup that throws) never reaches RunFinished.
        internal static void MarkFailed(JObject job, string message)
        {
            job["status"] = "failed";
            job["error"] = message;
            job["hint"] = "The test run itself failed. get_console_logs has the cause.";
            job["finishedAt"] = FormatTimestamp(DateTime.Now);
            job.Remove("currentTest");
            job.Remove("currentTestStartedAt");
        }

        // False when the suite only repeats that its tests failed (NUnit's wording) or what one of them
        // already says, as after a OneTimeSetUp that threw. `from` skips the other suites' entries.
        internal static bool IsSuiteOwnFailure(string message, JArray failures, int from = 0)
        {
            if (string.IsNullOrEmpty(message) || message == "One or more child tests had errors")
                return false;

            var head = message.Length > 200 ? message.Substring(0, 200) : message;
            for (var i = from; i < failures.Count; i++)
            {
                if (failures[i].Value<string>("message")?.Contains(head) == true)
                    return false;
            }

            return true;
        }

        // RunFinished fires before the runner has left Play Mode and restored the open scenes. A run started
        // in between takes the runner's temporary scene for the user's and leaves the Editor in it.
        internal static bool IsLeavingPlayMode(JObject job, bool busy) =>
            busy && job.Value<bool?>("leavingPlayMode") == true;

        // Missing before com.unity.test-framework 1.3 or so, where only Play Mode itself is waited for.
        private static readonly System.Reflection.MethodInfo IsRunActive = typeof(TestRunnerApi).GetMethod(
            "IsRunActive", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        internal static bool IsRunnerActive() => IsRunActive != null && (bool)IsRunActive.Invoke(null, null);

        internal static bool MatchedNothing(JObject job) =>
            job.Value<string>("status") == "finished" &&
            (job.Value<int?>("totalTests") ?? 0) == 0;

        // Every get_test_job answer carries the job, so a long list of names is echoed by its head only.
        internal static JToken FilterEcho(string[] values) =>
            values == null || values.Length == 0 ? JValue.CreateNull()
            : values.Length <= 3 ? new JArray(values)
            : (JToken)new JArray(values[0], values[1], values[2], $"... (+{values.Length - 3} more)");

        // NUnit names an assembly node after its file; the Test Framework filter wants it without the extension.
        internal static string BareAssemblyName(string name) =>
            name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;

        // A parameterised test name has commas of its own: Add(1,2), Parse("a,b"), Fixture<int,string>.
        internal static string[] SplitList(string csv)
        {
            var text = csv.Trim();
            var list = new List<string>();

            void Add(string item)
            {
                item = item.Trim();
                if (item.Length > 0) list.Add(item);
            }

            if (text.StartsWith("[", StringComparison.Ordinal))
            {
                try
                {
                    foreach (var item in JArray.Parse(text))
                        Add(item.ToString());
                    return list.ToArray();
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    list.Clear();
                }
            }

            int depth = 0, start = 0;
            var quote = '\0';
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\\')
                    i++;
                else if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                }
                else if (c == '(' || c == '<')
                    depth++;
                else if ((c == ')' || c == '>') && depth > 0)
                    depth--;
                // Only inside arguments: an apostrophe in a custom test name must not swallow the list.
                else if (depth > 0 && (c == '"' || c == '\''))
                    quote = c;
                else if (depth == 0 && c == ',')
                {
                    Add(text.Substring(start, i - start));
                    start = i + 1;
                }
            }

            Add(text.Substring(start));
            return list.ToArray();
        }

        internal sealed class TestRunnerStuckAssessment
        {
            public TestRunnerStuckAssessment(string phase, int secondsSinceActivity, string hint)
            {
                Phase = phase;
                SecondsSinceActivity = secondsSinceActivity;
                Hint = hint;
            }

            public string Phase { get; }
            public int SecondsSinceActivity { get; }
            public string Hint { get; }
        }
    }

    /// <summary>
    /// Global Test Runner callback that keeps the active job's SessionState entry up to date.
    /// Re-registered on every domain load so PlayMode test runs (which reload the domain
    /// mid-run) still report completion. Unity only allows one test run at a time, so a
    /// single active-job slot is sufficient.
    /// </summary>
    [InitializeOnLoad]
    internal static class TestRunnerJobTracker
    {
        // Instance-based RegisterCallbacks (available since test-framework 1.1, which Unity 2022.3
        // bundles by default) instead of the static RegisterTestCallback added in 1.3+. Callbacks
        // are held in the test framework's global holder, so registering on any instance is
        // equivalent; the instance is kept alive in a static field for safety.
        private static readonly TestRunnerApi Api;

        static TestRunnerJobTracker()
        {
            Api = ScriptableObject.CreateInstance<TestRunnerApi>();
            Api.hideFlags = HideFlags.HideAndDontSave;
            Api.RegisterCallbacks(new Callbacks());
            AssemblyReloadEvents.beforeAssemblyReload += TestRunnerFunctions.WakeJobWaiters;
            EditorApplication.playModeStateChanged += ForgetLeavingPlayMode;
        }

        // Cleared once out, so a Play Mode entered later does not turn the finished job back into a running one.
        private static void ForgetLeavingPlayMode(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.EnteredEditMode)
                EditorApplication.update += ForgetWhenRunnerIsDone;
        }

        private static void ForgetWhenRunnerIsDone()
        {
            if (TestRunnerFunctions.IsRunnerActive()) return;
            EditorApplication.update -= ForgetWhenRunnerIsDone;
            var job = TestRunnerFunctions.LoadJob();
            if (job != null && job.Remove("leavingPlayMode"))
                TestRunnerFunctions.SaveJob(job);
        }

        private sealed class Callbacks : IErrorCallbacks
        {
            public void OnError(string message)
            {
                var job = TestRunnerFunctions.LoadJob();
                if (job == null || job.Value<string>("status") != "running") return;
                TestRunnerFunctions.MarkFailed(job, message);
                TestRunnerFunctions.SaveJob(job);
                TestRunnerFunctions.WakeJobWaiters();
            }

            public void RunStarted(ITestAdaptor testsToRun)
            {
                var job = TestRunnerFunctions.LoadJob();
                if (job == null || job.Value<string>("status") != "running") return;
                if (job.Value<bool?>("hasFilters") == true)
                {
                    // Unity's callback tree can include unfiltered tests even when ExecutionSettings
                    // applies test/category/assembly filters, so avoid exposing a misleading total.
                    job.Remove("totalTests");
                }
                else
                {
                    job["totalTests"] = CountLeafTests(testsToRun);
                }
                job["lastActivityAt"] = TestRunnerFunctions.FormatTimestamp(DateTime.Now);
                job.Remove("currentTest");
                job.Remove("currentTestStartedAt");
                TestRunnerFunctions.SaveJob(job);
            }

            public void TestStarted(ITestAdaptor test)
            {
                if (test == null || test.IsSuite) return;
                var job = TestRunnerFunctions.LoadJob();
                if (job == null || job.Value<string>("status") != "running") return;
                var now = TestRunnerFunctions.FormatTimestamp(DateTime.Now);
                job["lastActivityAt"] = now;
                job["currentTestStartedAt"] = now;
                job["currentTest"] = test.FullName;
                TestRunnerFunctions.SaveJob(job);
            }

            public void TestFinished(ITestResultAdaptor result)
            {
                if (result.Test.IsSuite) return;
                var job = TestRunnerFunctions.LoadJob();
                if (job == null || job.Value<string>("status") != "running") return;
                job["testsCompleted"] = (job.Value<int?>("testsCompleted") ?? 0) + 1;
                job["lastActivityAt"] = TestRunnerFunctions.FormatTimestamp(DateTime.Now);
                job.Remove("currentTest");
                job.Remove("currentTestStartedAt");
                TestRunnerFunctions.SaveJob(job);
            }

            public void RunFinished(ITestResultAdaptor result)
            {
                var job = TestRunnerFunctions.LoadJob();
                if (job == null || job.Value<string>("status") != "running") return;

                var failures = new JArray();
                CollectFailures(result, failures, maxFailures: 20);

                job["status"] = "finished";
                if (job.Value<string>("mode") == nameof(TestMode.PlayMode))
                    job["leavingPlayMode"] = true;
                job["finishedAt"] = TestRunnerFunctions.FormatTimestamp(DateTime.Now);
                job["lastActivityAt"] = job["finishedAt"];
                job.Remove("currentTest");
                job.Remove("currentTestStartedAt");
                job["resultState"] = result.ResultState;
                job["passCount"] = result.PassCount;
                job["failCount"] = result.FailCount;
                job["skipCount"] = result.SkipCount;
                job["inconclusiveCount"] = result.InconclusiveCount;
                var finalTotal = result.PassCount + result.FailCount + result.SkipCount + result.InconclusiveCount;
                job["testsCompleted"] = finalTotal;
                job["totalTests"] = finalTotal;
                job["durationSeconds"] = Math.Round(result.Duration, 2);
                job["failures"] = failures;
                TestRunnerFunctions.SaveJob(job);
                TestRunnerFunctions.WakeJobWaiters();
            }

            private static int CountLeafTests(ITestAdaptor test)
            {
                if (!test.IsSuite) return 1;
                int count = 0;
                foreach (var child in test.Children)
                    count += CountLeafTests(child);
                return count;
            }

            private static void CollectFailures(ITestResultAdaptor result, JArray failures, int maxFailures)
            {
                if (failures.Count >= maxFailures) return;

                if (!result.Test.IsSuite)
                {
                    if (result.TestStatus == TestStatus.Failed)
                    {
                        failures.Add(new JObject
                        {
                            ["test"] = result.FullName,
                            ["message"] = Truncate(result.Message, 500),
                            ["stackTrace"] = Truncate(result.StackTrace, 500)
                        });
                    }
                    return;
                }

                var first = failures.Count;
                if (result.Children != null)
                {
                    foreach (var child in result.Children)
                    {
                        CollectFailures(child, failures, maxFailures);
                        if (failures.Count >= maxFailures) return;
                    }
                }

                // A throwing OneTimeTearDown fails the fixture and none of its tests.
                if (result.TestStatus == TestStatus.Failed && TestRunnerFunctions.IsSuiteOwnFailure(result.Message, failures, first))
                {
                    failures.Add(new JObject
                    {
                        ["test"] = result.FullName,
                        ["message"] = Truncate(result.Message, 500),
                        ["stackTrace"] = Truncate(result.StackTrace, 500)
                    });
                }
            }

            private static string Truncate(string s, int max)
            {
                if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
                return s.Substring(0, max) + $"... (+{s.Length - max} chars)";
            }
        }
    }
}
