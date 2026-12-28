// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using System.Linq;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services.UnityLogs;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class UnityLogsRepositoryTests
    {
        private static long LatestSeq(string header) =>
            long.Parse(System.Text.RegularExpressions.Regex.Match(header, @"latest_seq: (\d+)").Groups[1].Value);

        private static int SessionErrors(string header) =>
            int.Parse(System.Text.RegularExpressions.Regex.Match(header, @"this session: (\d+) error").Groups[1].Value);

        // The case the benchmark hit: an error, then enough spam to push it out of the cache. The
        // session total still has it, and a reader following since_seq is told what it missed.
        [Test]
        public void AnErrorPushedOutOfTheCache_IsStillCounted_AndTheGapIsReported()
        {
            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                Debug.Log("KitWrightSeqStart");
                var before = repository.GetRecentLogs(count: 1);
                var cursor = LatestSeq(before);
                var errorsBefore = SessionErrors(before);

                UnityEngine.TestTools.LogAssert.Expect(LogType.Error, "KitWrightSeqError");
                Debug.LogError("KitWrightSeqError");
                for (var i = 0; i < UnityLogsRepository.MaxLogs + 200; i++)
                    Debug.Log("KitWrightSeqSpam " + i);

                var after = repository.GetRecentLogs(count: 5, sinceSeq: cursor);
                Assert.AreEqual(errorsBefore + 1, SessionErrors(after), after);
                StringAssert.Contains("dropped:", after);
                // A follow read goes oldest unread first, so nothing between two reads is skipped.
                StringAssert.Contains("KitWrightSeqSpam 200", after);
                StringAssert.DoesNotContain("KitWrightSeqSpam 1199", after);
                StringAssert.Contains("newer entries left", after);

                var next = repository.GetRecentLogs(count: 5, sinceSeq: LatestSeq(after));
                StringAssert.Contains("KitWrightSeqSpam 205", next);
                StringAssert.DoesNotContain("KitWrightSeqSpam 204", next);
            }
        }

        [Test]
        public void ASinceSeqFromAnotherSession_ReadsFromTheStart()
        {
            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                Debug.Log("KitWrightSeqReset");

                StringAssert.Contains("reset: true", repository.GetRecentLogs(count: 1, sinceSeq: 1));
            }
        }

        [Test]
        public void NewErrors_AreReportedOnce_AndSurviveAReloadWithoutReplaying()
        {
            using (var first = new UnityLogsRepository())
            using (var second = new UnityLogsRepository())
            {
                first.StartListening();
                LogAssert.Expect(LogType.Error, "KitWrightErrorBeforeTheFirstCall");
                Debug.LogError("KitWrightErrorBeforeTheFirstCall");
                first.WatchErrors();
                Assert.IsNull(first.TakeNewErrors());

                LogAssert.Expect(LogType.Error, "[MCP] KitWrightAgentWrote");
                Debug.LogError("[MCP] KitWrightAgentWrote");
                Assert.IsNull(first.TakeNewErrors());

                LogAssert.Expect(LogType.Error, "KitWrightShownByRead");
                Debug.LogError("KitWrightShownByRead");
                first.GetRecentLogs(logType: "error", filterText: "KitWrightShownByRead");
                Assert.IsNull(first.TakeNewErrors());

                LogAssert.Expect(LogType.Error, "KitWrightNewOne\nsecond line");
                Debug.LogError("KitWrightNewOne\nsecond line");
                var envelope = MCPExecutionBridge.AppendConsoleErrors("{\"success\":true,\"message\":\"ok\"}", first);
                StringAssert.StartsWith("{\"success\":true,\"console_errors\":\"1 new Console error since", envelope);
                StringAssert.Contains("first: KitWrightNewOne (get_console_logs", envelope);
                Assert.IsNull(first.TakeNewErrors());

                LogAssert.Expect(LogType.Error, "KitWrightAcrossReload");
                Debug.LogError("KitWrightAcrossReload");
                first.StopListening();
                second.Restore(first.Snapshot());
                second.WatchErrors();
                var image = MCPExecutionBridge.AppendConsoleErrors("data:image/png;note=a;base64,AAAA", second);
                StringAssert.StartsWith("data:image/png;note=a%201%20new%20Console%20error", image);
                StringAssert.EndsWith(";base64,AAAA", image);
                Assert.IsNull(second.TakeNewErrors());
            }
        }

        [Test]
        public void CompileErrors_AreNotReportedTwice_NorAfterTheNextCompile()
        {
            using (var repository = new UnityLogsRepository())
            {
                var receive = typeof(UnityLogsRepository).GetMethod("OnLogReceived",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                void Log(string message) => receive.Invoke(repository, new object[] { message, string.Empty, LogType.Error });

                repository.WatchErrors();
                Log("Assets\\Kw (1)\\Foo.cs(12,5): error CS0246: The type 'A' could not be found");
                Log("Assets\\Kw (1)\\Bar.cs(1,2): error CS0117: 'B' has no 'c'");
                repository.AbsorbCompileErrorsIn("{\"issues\":\"- [Error] Assets\\\\Kw (1)\\\\Foo.cs(12,5): error CS0246: The type\"}");
                StringAssert.Contains("1 new Console error since your previous call, first: Assets\\Kw (1)\\Bar.cs", repository.TakeNewErrors());

                Log("Assets\\Kw (1)\\Foo.cs(12,5): error CS0246: The type 'A' could not be found");
                Log("Game: Foo(1,2): something else");
                repository.DropCompileErrors();
                StringAssert.Contains("1 new Console error since your previous call, first: Game: Foo", repository.TakeNewErrors());

                var left = repository.GetRecentLogs(count: 10);
                StringAssert.DoesNotContain("error CS", left);
                Assert.AreEqual(1, SessionErrors(left), left);
            }
        }

        [Test]
        public void ConsoleRead_CountsAsShowingErrors_OnlyWhenItListsThem()
        {
            var console = new Dictionary<string, string> { ["source"] = "console" };
            bool Showed(Dictionary<string, string> parameters, string result) =>
                MCPExecutionBridge.ConsoleReadShowedErrors("get_console_logs", parameters, result);

            Assert.IsTrue(Showed(console, "[ERROR] boom"));
            Assert.IsFalse(Showed(console, "[WARN] careful"));
            Assert.IsFalse(Showed(new Dictionary<string, string>(), "[ERROR] boom"));
            console["filter_text"] = "boom";
            Assert.IsFalse(Showed(console, "[ERROR] boom"));
        }

        // A domain reload hands the cache over through Snapshot/Restore; seqs must keep rising after
        // it, or a reader's cursor would skip everything logged since.
        [Test]
        public void AfterARestore_NewEntriesComeAfterTheOldCursor()
        {
            using (var first = new UnityLogsRepository())
            using (var second = new UnityLogsRepository())
            {
                first.StartListening();
                Debug.Log("KitWrightSeqBeforeReload");
                var cursor = LatestSeq(first.GetRecentLogs(count: 1));
                first.StopListening();

                second.StartListening();
                second.Restore(first.Snapshot());
                Debug.Log("KitWrightSeqAfterReload");

                var read = second.GetRecentLogs(count: 10, sinceSeq: cursor);
                StringAssert.Contains("KitWrightSeqAfterReload", read);
                StringAssert.DoesNotContain("KitWrightSeqBeforeReload", read);
                Assert.Greater(LatestSeq(read), cursor);
            }
        }

        // A non-empty "nothing matched" sentence made source "auto" stop at the cache, so the
        // console fallback was dead as soon as one log was cached.
        [Test]
        public void GetRecentLogs_ReturnsNullWhenTheCacheHoldsNoMatch()
        {
            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                Debug.Log("KitWrightNoMatchProbe_" + System.Guid.NewGuid().ToString("N"));

                Assert.IsNull(repository.GetRecentLogs(
                    logType: null,
                    count: 10,
                    sinceSeconds: 0,
                    filterText: "NoSuchTextAnywhere_" + System.Guid.NewGuid().ToString("N"),
                    groupDuplicates: false));
            }
        }

        // The repository drops the plugin's own chatter by prefix. log_message used to borrow that
        // prefix, so a line an agent asked the editor to log could never be read back.
        [Test]
        public void GetRecentLogs_KeepsAgentLoggedLinesAndStillDropsPluginChatter()
        {
            var token = "KitWrightPrefix_" + System.Guid.NewGuid().ToString("N");

            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                Debug.Log("[MCP] " + token + " kept");
                Debug.Log("[KitWright] " + token + " chatter");
                Debug.Log("[KitWright MCP Server] " + token + " chatter");

                var logs = repository.GetRecentLogs(
                    logType: null,
                    count: 20,
                    sinceSeconds: 0,
                    filterText: token,
                    groupDuplicates: false);

                Assert.That(logs, Does.Contain("[MCP] " + token + " kept"),
                    "what log_message writes has to be readable through get_console_logs");
                Assert.That(logs, Does.Not.Contain("[KitWright] " + token));
                Assert.That(logs, Does.Not.Contain("[KitWright MCP Server] " + token));
            }
        }

        [Test]
        public void GetRecentLogs_FiltersGroupsAndTruncatesCachedEntries()
        {
            var token = "KitWrightConsoleGrouping_" + System.Guid.NewGuid().ToString("N");
            var longPayload = new string('x', 360);

            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                Debug.Log(token + " duplicate");
                Debug.Log(token + " duplicate");
                Debug.Log(token + " unique");
                Debug.Log(token + " " + longPayload);

                var grouped = repository.GetRecentLogs(
                    logType: "log",
                    count: 10,
                    sinceSeconds: 0,
                    filterText: token,
                    groupDuplicates: true);

                Assert.That(grouped, Does.Contain("Console logs (4 entries, 3 unique, filter: log, source: cache"));
                Assert.That(grouped, Does.Contain("[LOG] " + token + " duplicate (x2)"));
                Assert.That(grouped, Does.Contain("[LOG] " + token + " unique"));
                Assert.That(grouped, Does.Contain("... (+"));
                Assert.That(grouped.Length, Is.LessThan(1400));

                var filtered = repository.GetRecentLogs(
                    logType: "log",
                    count: 10,
                    sinceSeconds: 0,
                    filterText: token + " unique",
                    groupDuplicates: true);

                Assert.That(filtered, Does.Contain("Console logs (1 entries, filter: log, source: cache"));
                Assert.That(filtered, Does.Contain("[LOG] " + token + " unique"));
                Assert.That(filtered, Does.Not.Contain("duplicate"));

                var ungrouped = repository.GetRecentLogs(
                    logType: "log",
                    count: 10,
                    sinceSeconds: 0,
                    filterText: token + " duplicate",
                    groupDuplicates: false);

                Assert.That(ungrouped, Does.Contain("Console logs (2 entries, filter: log, source: cache"));
                Assert.That(ungrouped, Does.Not.Contain("(x2)"));
            }
        }

        [Test]
        public void LogRaisedOffTheMainThread_IsCapturedWithoutTheMainThreadTicking()
        {
            var token = "KitWrightThreadedLog_" + System.Guid.NewGuid().ToString("N");

            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                // This test body owns the main thread for its whole duration, exactly as a modal
                // dialog does. A main-thread-only subscription cannot deliver anything here.
                System.Threading.Tasks.Task.Run(() => Debug.Log(token)).Wait(5000);

                var logs = repository.GetRecentLogs(logType: "log", count: 10, filterText: token);
                Assert.That(logs, Does.Contain(token));
            }
        }

        [Test]
        public void GetRecentLogs_KeepsMultiLineBodyAndMatchesFilterBelowTheFirstLine()
        {
            var token = "KitWrightMultiLine_" + System.Guid.NewGuid().ToString("N");

            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                Debug.Log(token + " header\nsecond line " + token + "-below");

                var result = repository.GetRecentLogs(
                    logType: "log",
                    count: 10,
                    sinceSeconds: 0,
                    filterText: token + "-below");

                Assert.That(result, Does.Contain(token + " header"));
                Assert.That(result, Does.Contain("second line " + token + "-below"));
            }
        }

        [Test]
        public void SplitMessageAndStackTrace_SplitsAtTheFirstStackFrameAndKeepsMultiLineBodies()
        {
            UnityLogsRepository.SplitMessageAndStackTrace(
                "Gradle build failed:\n> Task :app:compile FAILED\nUnityEngine.Debug:LogError (object)",
                out var body, out var stack);

            Assert.AreEqual("Gradle build failed:\n> Task :app:compile FAILED", body);
            Assert.AreEqual("UnityEngine.Debug:LogError (object)", stack);

            UnityLogsRepository.SplitMessageAndStackTrace("first\nsecond", out body, out stack);
            Assert.AreEqual("first\nsecond", body);
            Assert.IsNull(stack);

            UnityLogsRepository.SplitMessageAndStackTrace(
                "boom\n  at Foo.Bar () (at Assets/Foo.cs:12)", out body, out stack);
            Assert.AreEqual("boom", body);
            Assert.That(stack, Does.Contain("Assets/Foo.cs:12"));
        }

        [Test]
        public void HelperMethods_HandleEmptyTextAndLongLines()
        {
            Assert.IsTrue(UnityLogsRepository.MatchesTextFilter("Hello Console", "console"));
            Assert.IsFalse(UnityLogsRepository.MatchesTextFilter("Hello Console", "missing"));
            Assert.IsTrue(UnityLogsRepository.MatchesTextFilter(null, null));
            Assert.IsFalse(UnityLogsRepository.MatchesTextFilter(null, "missing"));

            var line = new string('a', 305);
            var truncated = UnityLogsRepository.TruncateLine(line);

            Assert.That(truncated, Does.StartWith(new string('a', 300)));
            Assert.That(truncated, Does.EndWith("... (+5 chars)"));
        }

        [Test]
        public void StripRichText_RemovesUnityMarkupButKeepsOtherAngleBrackets()
        {
            Assert.AreEqual(
                "fail: TestResultCollector missing request id",
                UnityLogsRepository.StripRichText(
                    "<color=#ff6b6b>fail:</color> <color=#58D68D><b>TestResultCollector</b></color> missing request id"));

            Assert.AreEqual("done", UnityLogsRepository.StripRichText("<size=20><i>done</i></size>"));

            Assert.AreEqual("List<int> has 3 items", UnityLogsRepository.StripRichText("List<int> has 3 items"));
            Assert.AreEqual("<node id=\"7\" />", UnityLogsRepository.StripRichText("<node id=\"7\" />"));

            Assert.AreEqual("plain", UnityLogsRepository.StripRichText("plain"));
            Assert.IsNull(UnityLogsRepository.StripRichText(null));
        }

        [Test]
        public void GetRecentLogs_StampsEntriesWithoutBreakingDuplicateGrouping()
        {
            var token = "KitWrightConsoleStamp_" + System.Guid.NewGuid().ToString("N");

            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                Debug.Log(token + " <b>duplicate</b>");
                Debug.Log(token + " <b>duplicate</b>");

                var stamped = repository.GetRecentLogs(
                    logType: "log",
                    count: 10,
                    sinceSeconds: 0,
                    filterText: token,
                    groupDuplicates: true,
                    includeStackTrace: false,
                    includeTimestamps: true);

                Assert.That(stamped, Does.Not.Contain("<b>"));
                Assert.That(stamped, Does.Contain("Console logs (2 entries, 1 unique, filter: log, source: cache"));
                Assert.That(stamped, Does.Match(@"\n\d{2}:\d{2}:\d{2} \[LOG\] " + token + @" duplicate \(x2\)"));

                var unstamped = repository.GetRecentLogs(
                    logType: "log",
                    count: 10,
                    sinceSeconds: 0,
                    filterText: token,
                    groupDuplicates: true);

                Assert.That(unstamped, Does.Contain("[LOG] " + token + " duplicate (x2)"));
                Assert.That(unstamped, Does.Not.Match(@"\n\d{2}:\d{2}:\d{2} \["));
            }
        }

        [Test]
        public void GetRecentLogs_ShowsWhereAnErrorWasRaisedWithoutTheWholeTrace()
        {
            var token = "KitWrightErrorFrame_" + System.Guid.NewGuid().ToString("N");

            using (var repository = new UnityLogsRepository())
            {
                // Handed in directly: a real error log would fail the test that raised it.
                var receive = typeof(UnityLogsRepository).GetMethod("OnLogReceived",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                const string trace = "UnityEngine.Debug:LogError (object)\n" +
                                     "Pkg.Log:Error () (at Packages/com.x/Log.cs:3)\n" +
                                     "Foo.Bar () (at Assets/Foo.cs:12)\n" +
                                     "Foo.Update () (at Assets/Foo.cs:30)\n";
                receive.Invoke(repository, new object[] { token + " error", trace, LogType.Exception });
                receive.Invoke(repository, new object[] { token + " info", trace, LogType.Log });

                var logs = repository.GetRecentLogs(count: 10, filterText: token);

                Assert.That(logs, Does.Contain(token + " error\n    Foo.Bar () (at Assets/Foo.cs:12)"));
                Assert.That(logs, Does.Not.Contain("Foo.cs:30"), "one frame, not the trace");
                Assert.That(logs, Does.Contain(token + " info"));
                Assert.That(logs.Split(new[] { "Foo.cs:12" }, System.StringSplitOptions.None).Length, Is.EqualTo(2),
                    "an ordinary log gains nothing");
            }
        }

        [Test]
        public void Snapshot_CarriesEntriesAcrossADomainReload()
        {
            var token = "KitWrightReload_" + System.Guid.NewGuid().ToString("N");

            using (var before = new UnityLogsRepository())
            using (var after = new UnityLogsRepository())
            {
                var receive = typeof(UnityLogsRepository).GetMethod("OnLogReceived",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                receive.Invoke(before, new object[] { token, "Foo.Bar () (at Assets/Foo.cs:12)\n", LogType.Exception });
                after.Restore(before.Snapshot());

                var logs = after.GetRecentLogs(count: 10, filterText: token, includeTimestamps: true);

                Assert.That(logs, Is.EqualTo(before.GetRecentLogs(count: 10, filterText: token, includeTimestamps: true)));
                Assert.That(logs, Does.Contain("Foo.cs:12"));
            }
        }

        [Test]
        public void PlayModeErrors_ListARepeatedErrorOnce()
        {
            using (var repository = new UnityLogsRepository())
            {
                var receive = typeof(UnityLogsRepository).GetMethod("OnLogReceived",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                for (var i = 0; i < 3; i++)
                    receive.Invoke(repository, new object[] { "KitWrightPerFrame", "Foo.Update () (at Assets/Foo.cs:12)\n", LogType.Exception });

                var errors = Tools.Builtins.CompilationFunctions.ReadPlayModeErrors(repository);

                Assert.AreEqual(errors.IndexOf("KitWrightPerFrame"), errors.LastIndexOf("KitWrightPerFrame"), errors);
                StringAssert.Contains("x3", errors);
            }
        }

        [Test]
        public void FormatStackTrace_NormalizesLineEndingsAndCapsLength()
        {
            var normalized = UnityLogsRepository.FormatStackTrace("First\r\nSecond\rThird\n");

            Assert.AreEqual("\n    First\n    Second\n    Third", normalized);
            Assert.That(normalized, Does.Not.Contain("\r"));

            var longTrace = new string('s', 2105);
            var truncated = UnityLogsRepository.FormatStackTrace(longTrace);
            Assert.That(truncated, Does.StartWith("\n    " + new string('s', 2000)));
            Assert.That(truncated, Does.EndWith("... (+105 chars)"));
        }

        [Test]
        public void FormatStackTrace_DropsLogCallFramesAndAssemblyHashes()
        {
            var formatted = UnityLogsRepository.FormatStackTrace(
                "UnityEngine.Debug:LogError (object)\r\n" +
                "System.Foo.Bar () (at <0123456789abcdef0123456789abcdef>:0)\r\n" +
                "Game.Run () (at Assets/Game.cs:7)\n");

            Assert.AreEqual("\n    System.Foo.Bar ()\n    Game.Run () (at Assets/Game.cs:7)", formatted);
            Assert.IsEmpty(UnityLogsRepository.FormatStackTrace("UnityEngine.Debug:Log (object)\n"));
        }

        // Values of UnityEditor.ConsoleWindow.Mode.
        [TestCase(1 << 0, "ERROR")]
        [TestCase(1 << 1, "ERROR")]
        [TestCase(1 << 2, "LOG")]
        [TestCase(1 << 4, "ERROR")]
        [TestCase(1 << 6, "ERROR")]
        [TestCase(1 << 7, "WARN")]
        [TestCase(1 << 8, "ERROR")]
        [TestCase(1 << 9, "WARN")]
        [TestCase(1 << 10, "LOG")]
        [TestCase(1 << 11, "ERROR")]
        [TestCase(1 << 12, "WARN")]
        [TestCase(1 << 17, "ERROR")]
        [TestCase(1 << 20, "ERROR")]
        [TestCase(1 << 21, "ERROR")]
        [TestCase(1 << 22, "LOG")]
        [TestCase(1 << 9 | 1 << 17, "ERROR")]
        public void ConsoleModeLabel_FollowsTheConsoleWindow(int mode, string label)
        {
            Assert.AreEqual(label, Tools.Builtins.VisualFeedbackFunctions.ConsoleModeLabel(mode));
        }

        [Test]
        public void ConsoleRead_ListsExceptionsAndAssertionsAsErrors()
        {
            var token = "KitWrightModes_" + System.Guid.NewGuid().ToString("N");
            LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex(token));
            Debug.LogException(new System.Exception(token + " exception"));
            LogAssert.Expect(LogType.Assert, token + " assert");
            Debug.LogAssertion(token + " assert");

            var errors = Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs("error", source: "console", filter_text: token);

            Assert.That(errors, Does.Contain(token + " exception"));
            Assert.That(errors, Does.Contain(token + " assert"));
        }

        [Test]
        public void ConsoleRead_SeesPastTheSearchBox_AndPutsItsTextBack()
        {
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var entries = System.Type.GetType("UnityEditor.LogEntries, UnityEditor");
            var set = entries.GetMethod("SetFilteringText", any);
            var get = entries.GetMethod("GetFilteringText", any);
            var token = "KitWrightSearch_" + System.Guid.NewGuid().ToString("N");
            var before = (string)get.Invoke(null, null);
            LogAssert.Expect(LogType.Error, token);
            Debug.LogError(token);
            try
            {
                set.Invoke(null, new object[] { "matches nothing " + token });

                var errors = Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs("error", source: "console", filter_text: token);

                Assert.That(errors, Does.Contain("[ERROR] " + token));
                Assert.AreEqual("matches nothing " + token, get.Invoke(null, null));
            }
            finally
            {
                set.Invoke(null, new object[] { before ?? string.Empty });
            }
        }

        [Test]
        public void MissingConsoleLevelBits_ReportsTheLevelsTheConsoleWindowIsHiding()
        {
            // 7682 = a reported consoleFlags value: LogLevelError (1<<9) on, Log (1<<7) and Warning (1<<8) off.
            Assert.AreEqual(new[] { 1 << 7, 1 << 8 }, Tools.Builtins.VisualFeedbackFunctions.MissingConsoleLevelBits(7682));
            Assert.IsEmpty(Tools.Builtins.VisualFeedbackFunctions.MissingConsoleLevelBits(7682 | (1 << 7) | (1 << 8)));
        }

        // The cache is read newest-first, so the cursor walks backwards in time.
        [Test]
        public void GetRecentLogs_CursorWalksOlderEntriesWithoutRepeatingThePageBefore()
        {
            var token = "KitWrightConsolePaging_" + System.Guid.NewGuid().ToString("N");

            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                Debug.Log(token + " oldest");
                Debug.Log(token + " middle");
                Debug.Log(token + " newest");

                var first = repository.GetRecentLogs(logType: "log", count: 1, filterText: token);
                Assert.That(first, Does.Contain("newest"));
                Assert.That(first, Does.Contain("Showing 1-1 of 3; pass cursor=1"));

                var second = repository.GetRecentLogs(logType: "log", count: 1, filterText: token, cursor: 1);
                Assert.That(second, Does.Contain("middle"));
                Assert.That(second, Does.Not.Contain("newest"));
                Assert.That(second, Does.Contain("pass cursor=2"));

                var last = repository.GetRecentLogs(logType: "log", count: 1, filterText: token, cursor: 2);
                Assert.That(last, Does.Contain("oldest"));
                Assert.That(last, Does.Contain("end of the list"));

                // Not null: null falls through to the Editor console and its own page one.
                var past = repository.GetRecentLogs(logType: "log", count: 1, filterText: token, cursor: 9);
                Assert.That(past, Does.Contain("cursor=9 is past the end"));
            }
        }

        // Timestamps ride in a list parallel to the lines.
        [Test]
        public void GetRecentLogs_CursorKeepsTimestampsLinedUpWithTheirEntries()
        {
            var token = "KitWrightConsoleStampPaging_" + System.Guid.NewGuid().ToString("N");

            using (var repository = new UnityLogsRepository())
            {
                repository.StartListening();
                repository.Clear();

                Debug.Log(token + " older");
                Debug.Log(token + " newer");

                var page = repository.GetRecentLogs(
                    logType: "log", count: 1, filterText: token, includeTimestamps: true, cursor: 1);

                var line = page.Split('\n').Single(l => l.Contains("[LOG] " + token));
                StringAssert.IsMatch(@"^\d\d:\d\d:\d\d \[LOG\] " + token + " older", line.Trim());
            }
        }

        // A separate hop from the repository the two tests above drive directly.
        [Test]
        public void GetConsoleLogs_PassesTheCursorThroughToTheCache()
        {
            var token = "KitWrightConsoleToolPaging_" + System.Guid.NewGuid().ToString("N");
            var repository = KitWright.Editor.DI.RootScopeServices.Services?.GetService(
                typeof(UnityLogsRepository)) as UnityLogsRepository;
            if (repository == null)
                Assert.Ignore("The tool reads the repository off the root scope, which is not up here.");

            repository.StartListening();
            Debug.Log(token + " older");
            Debug.Log(token + " newer");

            var first = Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs(
                log_type: "log", count: 1, source: "cache", filter_text: token);
            Assert.That(first, Does.Contain("newer"));

            var second = Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs(
                log_type: "log", count: 1, source: "cache", filter_text: token, cursor: 1);
            Assert.That(second, Does.Contain("older"));
            Assert.That(second, Does.Not.Contain("newer"),
                "The tool ignored cursor and handed back the newest entry again.");
        }

        [Test]
        public void GetConsoleLogs_ARefusedCallLeavesTheCacheAlone()
        {
            var token = "KitWrightConsoleToolRefusal_" + System.Guid.NewGuid().ToString("N");
            var repository = KitWright.Editor.DI.RootScopeServices.Services?.GetService(
                typeof(UnityLogsRepository)) as UnityLogsRepository;
            if (repository == null)
                Assert.Ignore("The tool reads the repository off the root scope, which is not up here.");

            repository.StartListening();
            Debug.Log(token);

            Assert.That(Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs(source: "consle", clear_cache: true),
                Does.Contain("INVALID_SOURCE"));
            Assert.That(Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs(source: "console", cursor: 1, clear_cache: true),
                Does.Contain("INVALID_PARAM"));
            Assert.That(Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs(source: "cache", filter_text: token),
                Does.Contain("[LOG] " + token));
        }

        [Test]
        public void GetConsoleLogs_SinceSecondsInAutoModeWithNoMatchIsAnEmptyAnswerNotAUsageError()
        {
            var result = Tools.Builtins.VisualFeedbackFunctions.GetConsoleLogs(
                filter_text: "KitWrightNoEntryCarriesThis_" + System.Guid.NewGuid().ToString("N"), since_seconds: 30);

            Assert.That(result, Does.Not.Contain("INVALID_SINCE_SECONDS"));
            Assert.That(result, Does.Contain("from the last 30 second(s)"));
        }
    }
}
