// Copyright (C) KitWright. Licensed under MIT.

using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using KitWright.Editor.State;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor.Compilation;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class CompilationServiceTests
    {
        [TearDown]
        public void ClearCompilingOverride()
        {
            CompilationService.IsCompilingOverride = null;
        }

        [Test]
        public void ResolveIsCompiling_IgnoresRawFlagWhileNoPipelineCompileIsRunning()
        {
            Assert.IsFalse(CompilationService.ResolveIsCompiling(true, false),
                "A deferred reload (LockReloadAssemblies) leaves the raw flag true with nothing compiling.");
            Assert.IsTrue(CompilationService.ResolveIsCompiling(true, true));
            Assert.IsFalse(CompilationService.ResolveIsCompiling(false, true));
        }

        // get_editor_state is what agents poll to decide whether to wait, so it has to report the
        // resolved flag rather than EditorApplication.isCompiling.
        [Test]
        public void GetEditorState_ReportsTheResolvedCompilingFlag()
        {
            var expected = CompilationService.IsActuallyCompiling;
            var response = JObject.FromObject(EditorStateFunctions.GetEditorState());

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(expected, response["data"].Value<bool>("isCompiling"));
            Assert.IsFalse(expected, "Tests only run once compilation finished, so nothing should be compiling.");
        }

        [Test]
        public void GetCompilationErrors_ReportsTotalAndShownCountsWhenTruncated()
        {
            var field = typeof(CompilationService).GetField("LatestMessages",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(field, "LatestMessages was renamed; update this test.");

            var messages = (List<CompilerMessage>)field.GetValue(null);
            var backup = messages.ToList();

            try
            {
                messages.Clear();
                for (var i = 0; i < 3; i++)
                {
                    messages.Add(new CompilerMessage
                    {
                        message = "error " + i,
                        file = "Assets/Fake.cs",
                        line = i + 1,
                        type = CompilerMessageType.Error
                    });
                }

                var truncated = CompilationService.Instance.GetCompilationErrors(maxEntries: 1);
                StringAssert.Contains("3 total", truncated);
                StringAssert.Contains("Showing 1-1 of 3; pass cursor=1", truncated);
                Assert.That(truncated.Split('\n').Count(line => line.StartsWith("- [")), Is.EqualTo(1));

                var second = CompilationService.Instance.GetCompilationErrors(maxEntries: 1, cursor: 1);
                StringAssert.Contains("error 1", second);
                Assert.That(second, Does.Not.Contain("error 0"));
                StringAssert.Contains("pass cursor=2", second);

                var past = CompilationService.Instance.GetCompilationErrors(maxEntries: 1, cursor: 3);
                StringAssert.Contains("cursor=3 is past the end", past);

                var complete = CompilationService.Instance.GetCompilationErrors(maxEntries: 10);
                StringAssert.Contains("3 total", complete);
                Assert.That(complete, Does.Not.Contain("cursor"));
                Assert.That(complete.Split('\n').Count(line => line.StartsWith("- [")), Is.EqualTo(3));

                // A separate hop from the service tested above.
                var viaTool = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors(max_entries: 1, cursor: 1));
                StringAssert.Contains("error 1", viaTool);
                Assert.That(viaTool, Does.Not.Contain("error 0"));
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
            }
        }

        [Test]
        public void CompileFailure_FailsOnErrorsAndNotOnWarnings()
        {
            var messages = (List<CompilerMessage>)typeof(CompilationService)
                .GetField("LatestMessages", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var backup = messages.ToList();

            try
            {
                messages.Clear();
                messages.Add(new CompilerMessage { message = "unused variable", type = CompilerMessageType.Warning });
                Assert.IsNull(CompilationFunctions.CompileFailure(CompilationService.Instance));

                messages.Add(new CompilerMessage
                {
                    message = "Assets/Fake.cs(7,3): error CS1002: ; expected", file = "Assets/Fake.cs", line = 7, type = CompilerMessageType.Error
                });
                var failure = CompilationFunctions.CompileFailure(CompilationService.Instance);
                StringAssert.Contains("COMPILATION_FAILED", failure);
                StringAssert.Contains("Assets/Fake.cs(7,3): error CS1002: ; expected", failure);
                Assert.AreEqual(2, failure.Split(new[] { "Assets/Fake.cs" }, System.StringSplitOptions.None).Length, "the location is said once");
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
            }
        }

        [Test]
        public void Warnings_SurviveTheDomainReloadThatFollowsACompile()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            var backup = messages.ToList();

            try
            {
                messages.Clear();
                messages.Add(new CompilerMessage
                {
                    message = "unused variable", file = "Assets/Fake.cs", line = 7, type = CompilerMessageType.Warning
                });
                finished.Invoke(null, new object[] { null });

                messages.Clear(); // what the reload does to the static list
                CompilationService.RestoreWarnings();

                StringAssert.Contains("unused variable (Assets/Fake.cs:7)",
                    CompilationService.Instance.GetCompilationErrors(includeWarnings: true));
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
                finished.Invoke(null, new object[] { null });
            }
        }

        [Test]
        public void SavedWarnings_AreReadOnceAndDroppedByTheNextCompile()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var started = typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            var backup = messages.ToList();
            string Errors() => CompilationService.Instance.GetCompilationErrors(includeWarnings: true);
            void Reload()
            {
                messages.Clear();
                messages.Add(new CompilerMessage { message = "kw old warning", type = CompilerMessageType.Warning });
                finished.Invoke(null, new object[] { null });
                messages.Clear();
                CompilationService.RestoreWarnings();
            }

            try
            {
                Reload();
                Errors();
                Assert.AreEqual(2, Errors().Split(new[] { "kw old warning" }, System.StringSplitOptions.None).Length, Errors());

                // A compile that starts before anyone asked: what was saved belongs to the old code.
                Reload();
                started.Invoke(null, new object[] { null });
                finished.Invoke(null, new object[] { null });
                StringAssert.DoesNotContain("kw old warning", Errors());
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
                finished.Invoke(null, new object[] { null });
            }
        }

        [UnityTest]
        public IEnumerator Recovery_RunsAtOnceWhenNothingCompilesAndOtherwiseOnceTheCompileEnds()
        {
            var runs = 0;
            CompilationService.IsCompilingOverride = false;
            MCPServerService.WaitForCompilationThen(() => runs++);
            Assert.AreEqual(1, runs, "a redelivered call reads the record right after the start");

            CompilationService.IsCompilingOverride = true;
            MCPServerService.WaitForCompilationThen(() => runs++);
            for (var i = 0; i < 3; i++)
                yield return null;
            Assert.AreEqual(1, runs);

            CompilationService.IsCompilingOverride = false;
            for (var i = 0; i < 5; i++)
                yield return null;
            Assert.AreEqual(2, runs);
        }

        // Blocking on a task that is still waiting would deadlock the editor thread it resumes on.
        private static string AnsweredAtOnce(Task<string> pending)
        {
            Assert.IsTrue(pending.IsCompleted, "get_compilation_errors waited although nothing asked it to.");
            return pending.Result;
        }

        // get_compilation_errors used to answer "try again" while compiling, and agents polled it
        // back to back until the compile ended. It waits now, which wait_seconds=0 turns back off.
        [TestCase(0)]
        [TestCase(-5)]
        public void GetCompilationErrors_WithoutAWaitAnswersTryAgainWhileCompiling(int waitSeconds)
        {
            CompilationService.IsCompilingOverride = true;

            var answer = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors(wait_seconds: waitSeconds));

            StringAssert.StartsWith("Currently compiling... Please wait and try again.", answer);
        }

        // The resolved flag says compiling while the raw one Unity waits on is already clear, which
        // is how a compile that ends mid-wait looks from here: the wait returns and the errors follow.
        [Test]
        public void GetCompilationErrors_AnswersWithTheErrorsOnceTheCompileIsOver()
        {
            CompilationService.IsCompilingOverride = true;

            var answer = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors());

            Assert.That(answer, Does.Not.Contain("Currently compiling"));
        }

        [Test]
        public void GetCompilationErrors_AnswersAtOnceWhenNothingIsCompiling()
        {
            CompilationService.IsCompilingOverride = false;

            var answer = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors(wait_seconds: 30));

            Assert.That(answer, Does.Not.Contain("Currently compiling"));
        }

        // The four gates below only change behaviour while compiling, which no test can reach for
        // real, so each one is driven through CompilationService.IsCompilingOverride.
        [Test]
        public void PostReloadRestart_WaitsWhileCompiling()
        {
            CompilationService.IsCompilingOverride = true;
            Assert.IsTrue(MCPServerDomainReloadHandler.ShouldWaitForCompilationBeforeRestart(),
                "Restarting mid-compile binds the port right before the next domain reload orphans it.");

            CompilationService.IsCompilingOverride = false;
            Assert.IsFalse(MCPServerDomainReloadHandler.ShouldWaitForCompilationBeforeRestart());
        }

        [Test]
        public void PendingCompletion_IsDeferredWhileCompiling()
        {
            CompilationService.IsCompilingOverride = true;
            Assert.IsTrue(DomainReloadHandler.ShouldDeferPendingCompletion(),
                "Returning to the previous state mid-compile loses the pending function on the reload.");

            CompilationService.IsCompilingOverride = false;
            Assert.IsFalse(DomainReloadHandler.ShouldDeferPendingCompletion());
        }

        [Test]
        public void ExternalSyncRecovery_WaitsWhileCompiling()
        {
            CompilationService.IsCompilingOverride = true;
            Assert.IsTrue(ExternalSyncRecoveryTracker.ShouldWaitForCompilation(),
                "The compile outcome is not known yet, so recovery info must not be written early.");

            CompilationService.IsCompilingOverride = false;
            Assert.IsFalse(ExternalSyncRecoveryTracker.ShouldWaitForCompilation());
        }

        // A waiter enters while the raw flag is already true and holds whatever source is current,
        // which can be a tick or two before compilationStarted fires. Only the source live when
        // compilationFinished fires is completed, so replacing it there strands that waiter on a
        // compile that in fact finished.
        [Test]
        public void CompilationStarted_KeepsTheSourceAWaiterIsAlreadyHolding()
        {
            var field = typeof(CompilationService).GetField("_compilationFinishedTcs",
                BindingFlags.NonPublic | BindingFlags.Static);
            var started = typeof(CompilationService).GetMethod("HandleCompilationStarted",
                BindingFlags.NonPublic | BindingFlags.Static);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(field, "_compilationFinishedTcs was renamed; update this test.");
            Assert.IsNotNull(started, "HandleCompilationStarted was renamed; update this test.");
            Assert.IsNotNull(finished, "HandleCompilationFinished was renamed; update this test.");

            var backup = field.GetValue(null);
            try
            {
                var held = new TaskCompletionSource<bool>();
                field.SetValue(null, held);

                started.Invoke(null, new object[] { null });
                Assert.AreSame(held, field.GetValue(null));

                finished.Invoke(null, new object[] { null });
                Assert.IsTrue(held.Task.IsCompletedSuccessfully, "The waiter would have timed out instead.");

                // A source nobody is waiting on any more is stale, so the next compile does get a fresh one.
                started.Invoke(null, new object[] { null });
                Assert.AreNotSame(held, field.GetValue(null));
                finished.Invoke(null, new object[] { null });
            }
            finally
            {
                field.SetValue(null, backup);
            }
        }
    }
}
