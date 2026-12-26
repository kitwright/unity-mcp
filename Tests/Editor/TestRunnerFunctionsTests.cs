// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class TestRunnerFunctionsTests
    {
        private static readonly DateTime Now = new DateTime(2026, 7, 13, 12, 0, 0);

        [Test]
        public void StuckAssessment_FlagsRunnerStartAtThirtySeconds()
        {
            Assert.IsNull(TestRunnerFunctions.AssessStuckState(Now.AddSeconds(-29), null, Now));

            var assessment = TestRunnerFunctions.AssessStuckState(Now.AddSeconds(-30), null, Now);

            Assert.IsNotNull(assessment);
            Assert.AreEqual("runner_start_or_transition", assessment.Phase);
            Assert.AreEqual(30, assessment.SecondsSinceActivity);
            StringAssert.Contains("another caller", assessment.Hint);
        }

        [Test]
        public void StuckAssessment_GivesKnownTestLongerThreshold()
        {
            const string testName = "Game.Tests.LoadsLargeScene";
            Assert.IsNull(TestRunnerFunctions.AssessStuckState(Now.AddSeconds(-60), testName, Now));
            Assert.IsNull(TestRunnerFunctions.AssessStuckState(Now.AddSeconds(-119), testName, Now));

            var assessment = TestRunnerFunctions.AssessStuckState(Now.AddSeconds(-120), testName, Now);

            Assert.IsNotNull(assessment);
            Assert.AreEqual("test_execution", assessment.Phase);
            Assert.AreEqual(120, assessment.SecondsSinceActivity);
            StringAssert.Contains(testName, assessment.Hint);
            StringAssert.Contains("legitimate long-running test", assessment.Hint);
        }

        [Test]
        public void StuckAssessment_IgnoresFutureActivity()
        {
            Assert.IsNull(TestRunnerFunctions.AssessStuckState(Now.AddSeconds(60), null, Now));
        }

        private static string Code(object refused) => (string)Newtonsoft.Json.Linq.JObject.Parse(
            refused as string ?? Newtonsoft.Json.JsonConvert.SerializeObject(refused))["code"];

        [Test]
        public void RunTestsIsRefusedWhileTheAssembliesAreNotTheFilesOnDisk()
        {
            var stale = new ScriptChangeState();
            stale.AddOutOfDateSource("Assets/Health.cs");

            Assert.AreEqual("COMPILATION_FAILED", Code(TestRunnerFunctions.CompileRefusal(false, true, null)));
            Assert.AreEqual("SCRIPT_CHANGES_NOT_COMPILED", Code(TestRunnerFunctions.CompileRefusal(false, false, stale)));
            Assert.IsNull(TestRunnerFunctions.CompileRefusal(false, false, new ScriptChangeState()));
            Assert.IsNull(TestRunnerFunctions.CompileRefusal(false, false, null), "a patch engine owns the newer files");
        }

        [Test]
        public void RunTestsIsRefusedWhileUnityCompiles_WhateverTheLastCompileSaid()
        {
            foreach (var lastFailed in new[] { false, true })
                Assert.AreEqual("COMPILATION_IN_PROGRESS",
                    Code(TestRunnerFunctions.CompileRefusal(true, lastFailed, new ScriptChangeState())),
                    "the reload after the compile ends the run, and Unity's flag still describes the compile before");
        }

        [Test]
        public void ARunThatDiesInTheRunnerStopsBeingRunning()
        {
            var callbacks = typeof(TestRunnerJobTracker).GetNestedType("Callbacks", System.Reflection.BindingFlags.NonPublic);
            Assert.IsTrue(typeof(UnityEditor.TestTools.TestRunner.Api.IErrorCallbacks).IsAssignableFrom(callbacks),
                "only IErrorCallbacks hears about a run that failed");

            var job = Job("running", hasFilters: false, totalTests: 0);
            TestRunnerFunctions.MarkFailed(job, "boom");

            Assert.AreEqual("failed", (string)job["status"]);
            Assert.AreEqual("boom", (string)job["error"]);
        }

        [Test]
        public void ACommaInsideATestsArgumentsDoesNotSplitItsName()
        {
            CollectionAssert.AreEqual(new[] { "A.Add(1,2)", "B.Parse(\"x),y\")", "C<int,string>.Run", "D.Plain" },
                TestRunnerFunctions.SplitList("A.Add(1,2), B.Parse(\"x),y\"),C<int,string>.Run, D.Plain,"));
            CollectionAssert.AreEqual(new[] { "don't", "other" }, TestRunnerFunctions.SplitList("don't, other"));
            CollectionAssert.AreEqual(new[] { "A.Add(1,2)", "B" },
                TestRunnerFunctions.SplitList("[\"A.Add(1,2)\", \"B\"]"));
        }

        [Test]
        public void ALongFilterIsEchoedByItsHead()
        {
            Assert.AreEqual("[\"a\",\"b\",\"c\"]",
                TestRunnerFunctions.FilterEcho(new[] { "a", "b", "c" }).ToString(Newtonsoft.Json.Formatting.None));
            Assert.AreEqual("[\"a\",\"b\",\"c\",\"... (+2 more)\"]",
                TestRunnerFunctions.FilterEcho(new[] { "a", "b", "c", "d", "e" }).ToString(Newtonsoft.Json.Formatting.None));
            Assert.AreEqual("null", TestRunnerFunctions.FilterEcho(null).ToString(Newtonsoft.Json.Formatting.None));
        }

        [Test]
        public void AScriptThatIsNotPendingIsNotCountedAsUnknown()
        {
            var path = System.IO.Path.GetTempFileName();
            try
            {
                var none = new ScriptCompilationArtifact[0];
                Assert.AreEqual(1, EditorRefreshPipeline.AnalyzeScriptChangeState(
                    none, new[] { path }, TimeSpan.Zero, null, _ => true).UnknownProjectScriptCount);
                Assert.AreEqual(0, EditorRefreshPipeline.AnalyzeScriptChangeState(
                    none, new[] { path }, TimeSpan.Zero, null, _ => false).UnknownProjectScriptCount);
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }

        private static Newtonsoft.Json.Linq.JObject Job(string status, bool hasFilters, int totalTests) =>
            new Newtonsoft.Json.Linq.JObject
            {
                ["status"] = status,
                ["hasFilters"] = hasFilters,
                ["totalTests"] = totalTests
            };

        [Test]
        public void AFilteredRunThatMatchedNothingIsNotAPass()
        {
            // NUnit finishes an empty run as Passed, so a misspelt name or the wrong separator would
            // otherwise report a green run that tested nothing.
            Assert.IsTrue(TestRunnerFunctions.MatchedNothing(Job("finished", hasFilters: true, totalTests: 0)));

            Assert.IsFalse(TestRunnerFunctions.MatchedNothing(Job("finished", hasFilters: true, totalTests: 1)));
            Assert.IsFalse(TestRunnerFunctions.MatchedNothing(Job("running", hasFilters: true, totalTests: 0)),
                "A filtered run reports no total until it finishes.");
        }

        [Test]
        public void AnUnfilteredRunThatExecutedNothingIsNotAPassEither()
        {
            Assert.IsTrue(TestRunnerFunctions.MatchedNothing(Job("finished", hasFilters: false, totalTests: 0)));
            Assert.IsFalse(TestRunnerFunctions.MatchedNothing(Job("finished", hasFilters: false, totalTests: 1)));
            Assert.IsFalse(TestRunnerFunctions.MatchedNothing(Job("running", hasFilters: false, totalTests: 0)));
        }

        [Test]
        public void AFixtureThatFailedOnItsOwnIsListed()
        {
            var none = new Newtonsoft.Json.Linq.JArray();
            Assert.IsTrue(TestRunnerFunctions.IsSuiteOwnFailure("TearDown : System.Exception : boom", none));
            Assert.IsTrue(TestRunnerFunctions.IsSuiteOwnFailure(
                "One or more child tests had errors\nTearDown : System.Exception : boom", none));
            Assert.IsFalse(TestRunnerFunctions.IsSuiteOwnFailure("One or more child tests had errors", none));
            Assert.IsFalse(TestRunnerFunctions.IsSuiteOwnFailure(null, none));

            var setUp = new Newtonsoft.Json.Linq.JArray(new Newtonsoft.Json.Linq.JObject
            {
                ["message"] = "OneTimeSetUp: System.Exception : boom"
            });
            Assert.IsFalse(TestRunnerFunctions.IsSuiteOwnFailure("System.Exception : boom", setUp), "its tests say it");
            Assert.IsTrue(TestRunnerFunctions.IsSuiteOwnFailure("TearDown : System.Exception : other", setUp));
            Assert.IsTrue(TestRunnerFunctions.IsSuiteOwnFailure("System.Exception : boom", setUp, setUp.Count),
                "another fixture with the same message is still its own failure");
        }

        // This test runs inside a run, so the runner has to say so wherever it can be asked.
        [Test]
        public void TheRunnerIsSeenAsActiveDuringARun()
        {
            var canAsk = typeof(UnityEditor.TestTools.TestRunner.Api.TestRunnerApi).GetMethod("IsRunActive",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static) != null;

            Assert.AreEqual(canAsk, TestRunnerFunctions.IsRunnerActive());
        }

        [Test]
        public void APlayModeRunIsNotOverUntilPlayModeIsLeft()
        {
            var job = Job("finished", hasFilters: false, totalTests: 1);
            Assert.IsFalse(TestRunnerFunctions.IsLeavingPlayMode(job, true), "an EditMode job, or one already left");

            job["leavingPlayMode"] = true;
            Assert.IsTrue(TestRunnerFunctions.IsLeavingPlayMode(job, true));
            Assert.IsFalse(TestRunnerFunctions.IsLeavingPlayMode(job, false));
        }

        // get_test_job answered "running" at once, so agents polled it about twice per run. It waits
        // for the run now - and has to answer the moment the run ends, not when its wait runs out.
        // The jobs are handed in rather than saved: the real job slot belongs to whatever run is
        // executing this test, and an agent waiting on it must not be woken into a fake result.
        [UnityTest]
        public IEnumerator AWaitingGetTestJobAnswersAsSoonAsTheRunEnds()
        {
            var finished = Job("finished", hasFilters: false, totalTests: 3);
            var pending = TestRunnerFunctions.WaitWhileRunningAsync(
                Job("running", hasFilters: false, totalTests: 0), 25, () => finished);
            Assert.IsFalse(pending.IsCompleted, "a running job was not waited on");

            TestRunnerFunctions.WakeJobWaiters();
            var startedAt = Time.realtimeSinceStartup;
            while (!pending.IsCompleted && Time.realtimeSinceStartup - startedAt < 5f)
                yield return null;

            Assert.IsTrue(pending.IsCompleted, "the end of the run did not wake the waiting call");
            Assert.AreSame(finished, pending.Result, "the waiter must answer with the job as it is now");
        }

        [Test]
        public void GetTestJobAnswersAtOnceWhenThereIsNothingToWaitFor()
        {
            var running = Job("running", hasFilters: false, totalTests: 0);
            var noWait = TestRunnerFunctions.WaitWhileRunningAsync(running, 0, () => null);
            Assert.IsTrue(noWait.IsCompleted, "wait_seconds=0 must answer at once");
            Assert.AreSame(running, noWait.Result);

            var finished = Job("finished", hasFilters: false, totalTests: 1);
            var done = TestRunnerFunctions.WaitWhileRunningAsync(finished, 25, () => null);
            Assert.IsTrue(done.IsCompleted, "a finished job has nothing to wait for");
            Assert.AreSame(finished, done.Result);
        }
    }
}
