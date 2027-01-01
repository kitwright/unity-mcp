// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Interop;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    // The engine's namespace KitWright.HotReload would otherwise win over the core's HotReload class.
    using HotReload = KitWright.Editor.Interop.HotReload;

    public sealed class HotReloadInteropTests
    {
        [Test]
        public void Suppression_NeedsThePluginLoaded()
        {
            Assert.IsFalse(HotReload.ResolveSuppression(false, true, true));
        }

        // The case that used to be wrong: the server is up but the user left
        // disableCompilingFromEditorScripts off, so nothing is detoured and Unity still compiles.
        [Test]
        public void Suppression_FollowsTheDetourNotTheServerHealth()
        {
            Assert.IsFalse(HotReload.ResolveSuppression(true, false, true));
            Assert.IsTrue(HotReload.ResolveSuppression(true, true, false));
        }

        [Test]
        public void Suppression_FallsBackToServerHealthWhenTheDetourIsUnreadable()
        {
            Assert.IsTrue(HotReload.ResolveSuppression(true, null, true));
            Assert.IsFalse(HotReload.ResolveSuppression(true, null, false));
            Assert.IsTrue(HotReload.ResolveSuppression(true, null, null));
        }

        private static readonly DateTime Edit = new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);

        private static HotReload.TimelineEntry Entry(string type, int secondsAfterEdit, string role = "Parent", string error = null) =>
            new HotReload.TimelineEntry { Type = type, Role = role, Error = error, CreatedAtUtc = Edit.AddSeconds(secondsAfterEdit) };

        [TestCase("PatchApplied", "applied")]
        [TestCase("PartiallySupportedChange", "partial")]
        [TestCase("Failure", "not_applied")]
        [TestCase("UndetectedChange", "no_change")]
        [TestCase("InlinedMethod", "inlined")]
        public void Outcome_IsTheNewestParentEntryAfterTheEdit(string type, string verdict)
        {
            var newestFirst = new[] { Entry(type, 2), Entry("PatchApplied", -30) };

            Assert.AreEqual(verdict, HotReload.ClassifyOutcome(newestFirst, Edit));
        }

        [Test]
        public void Outcome_IgnoresEntriesFromBeforeTheEdit_AndWaitsForOne()
        {
            Assert.IsNull(HotReload.ClassifyOutcome(new[] { Entry("PatchApplied", -1) }, Edit));
            Assert.IsNull(HotReload.ClassifyOutcome(new HotReload.TimelineEntry[0], Edit));
        }

        // A failed patch writes Child details under a Parent outcome; the details must not decide it.
        [Test]
        public void Outcome_SkipsChildDetails()
        {
            var newestFirst = new[] { Entry("Failure", 3, role: "Child"), Entry("PartiallySupportedChange", 2) };

            Assert.AreEqual("partial", HotReload.ClassifyOutcome(newestFirst, Edit));
        }

        // A compile error gets Error entries and no outcome entry; an Error without "error CS" is an unsupported change.
        [Test]
        public void Outcome_IsACompileErrorOnlyWhenAnErrorQuotesCsc()
        {
            var compileError = new[] { Entry("Error", 1, role: "Standalone", error: "Assets/A.cs(3,1): error CS1002: ; expected") };
            var unsupported = new[] { Entry("Error", 1, role: "Child", error: "Adding a field is not supported"), Entry("Failure", 1) };

            Assert.AreEqual("compile_error", HotReload.ClassifyOutcome(compileError, Edit));
            Assert.AreEqual("not_applied", HotReload.ClassifyOutcome(unsupported, Edit));
        }

        [Test]
        public void PersistedEntries_NameTheEnumsThePluginWritesAsNumbers()
        {
            var entries = HotReload.ParsePersistedEntries(
                "{\"alertDatas\":[{\"alertEntryType\":3,\"entryType\":2,\"createdAt\":\"2026-11-10T09:00:05Z\",\"patchedMembersDisplayNames\":[\"Player.Jump\"]}," +
                "{\"alertEntryType\":1,\"entryType\":1,\"errorString\":\"boom\",\"methodName\":\"Player.Run\"}]}");

            Assert.AreEqual("PatchApplied", entries[0].Type);
            Assert.AreEqual("Standalone", entries[0].Role);
            Assert.AreEqual(Edit.AddSeconds(5), entries[0].CreatedAtUtc);
            Assert.AreEqual("Player.Jump", entries[0].PatchedMembers.Single());
            Assert.AreEqual("Failure", entries[1].Type);
            Assert.AreEqual("Child", entries[1].Role);
            Assert.AreEqual("Player.Run", entries[1].Method);
            Assert.AreEqual("applied", HotReload.ClassifyOutcome(entries, Edit));
        }

        [Test]
        public void ScriptChangeState_KeepsTheNewestPendingWriteTime()
        {
            var state = new ScriptChangeState();
            Assert.IsNull(state.NewestChangeUtc);

            state.AddOutOfDateSource("Assets/A.cs", Edit);
            state.AddOutOfDateSource("Assets/B.cs", null);
            state.AddUnknownProjectScript("Assets/C.cs", Edit.AddSeconds(-5));

            Assert.AreEqual(Edit, state.NewestChangeUtc);
        }

        // A source with no built output used to carry no write time, so Play Mode answered "no script changed".
        [Test]
        public void ScriptChangeState_SourceWithNoBuiltOutput_KeepsItsWriteTime()
        {
            var temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                var source = Path.Combine(temp, "Example.cs");
                File.WriteAllText(source, "class Example {}");
                File.SetLastWriteTimeUtc(source, Edit);

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(Path.Combine(temp, "Missing.dll"), new[] { source }) },
                    Array.Empty<string>(),
                    TimeSpan.FromSeconds(1));

                Assert.AreEqual(1, state.OutOfDateSourceCount);
                CollectionAssert.AreEqual(new[] { "Missing" }, state.StaleAssemblies.Keys);
                Assert.AreEqual(Edit, state.NewestChangeUtc);
            }
            finally
            {
                Directory.Delete(temp, true);
            }
        }

        [Test]
        public void EngineVerdicts_SettleOnlyOnTheVersionOfEveryScriptThatIsOnDisk()
        {
            var temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Assets")).FullName;
            try
            {
                var a = Path.Combine(temp, "A.cs");
                var b = Path.Combine(temp, "B.cs");
                File.WriteAllText(a, "class A {}");
                File.WriteAllText(b, "class B {}");
                string Read(string path) => $"{new FileInfo(path).LastWriteTimeUtc.Ticks}\t{new FileInfo(path).Length}\tAssets/{Path.GetFileName(path)}";
                JArray Said(params string[] read) => new JArray(new JObject { ["verdict"] = "applied", ["read"] = new JArray(read) });
                var both = Said(Read(a), Read(b));

                Assert.IsTrue(KitWrightEngine.HasRead(both, new[] { a, b }));
                Assert.IsFalse(KitWrightEngine.HasRead(Said(Read(a)), new[] { a, b }), "one of the two has no outcome yet");
                Assert.IsFalse(KitWrightEngine.HasRead(new JArray(new JObject { ["verdict"] = "applied" }), new[] { a }), "an older server says nothing");
                Assert.IsFalse(KitWrightEngine.HasRead(null, new[] { a }));

                File.SetLastWriteTimeUtc(a, File.GetLastWriteTimeUtc(a).AddSeconds(1));
                Assert.IsFalse(KitWrightEngine.HasRead(both, new[] { a, b }), "saved again, the same text too");
                Assert.IsTrue(KitWrightEngine.HasRead(new JArray(both.Concat(Said(Read(a)))), new[] { a, b }), "the last read counts");
                File.Delete(b);
                Assert.IsFalse(KitWrightEngine.HasRead(both, new[] { b }));
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(temp), true);
            }
        }

        [Test]
        public void ScriptChangeState_ListsEveryPendingScriptWhateverItsWriteTime()
        {
            var state = new ScriptChangeState();
            state.AddOutOfDateSource("Assets/Old.cs", Edit.AddMinutes(-1));
            state.AddOutOfDateSource("Assets/NoTime.cs", null);
            state.AddUnknownProjectScript("Assets/New.cs", Edit);

            CollectionAssert.AreEquivalent(new[] { "Assets/Old.cs", "Assets/NoTime.cs", "Assets/New.cs" }, state.PendingScripts);
        }

        // Canary: the detour flag is a private field of a third-party package, so a plugin update
        // that renames it silently drops us back to guessing from server health.
        [Test]
        public void DetourFieldIsStillWhereWeReflectOnIt()
        {
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, HotReload.EditorAssembly, StringComparison.OrdinalIgnoreCase))
                ?.GetType(HotReload.DetourerType, false);

            if (type == null)
                Assert.Ignore("SingularityGroup Hot Reload is not installed in this project.");

            var field = type.GetField(HotReload.DetourField, BindingFlags.NonPublic | BindingFlags.Static);

            Assert.IsNotNull(field, $"{HotReload.DetourerType}.{HotReload.DetourField} is gone — HotReload.IsSuppressingCompilation is back to guessing.");
            Assert.AreEqual(typeof(bool), field.FieldType);
        }

        [Test]
        public void EnginePatches_ShowInRecentActivityWithTheirSeverity()
        {
            Assert.AreEqual(MCPToolCallStatus.Success, KitWrightEngine.StatusOf("applied"));
            Assert.AreEqual(MCPToolCallStatus.Success, KitWrightEngine.StatusOf("no_change"));
            Assert.AreEqual(MCPToolCallStatus.Interrupted, KitWrightEngine.StatusOf("partial"));
            Assert.AreEqual(MCPToolCallStatus.Interrupted, KitWrightEngine.StatusOf("inlined"));
            Assert.AreEqual(MCPToolCallStatus.Error, KitWrightEngine.StatusOf("compile_error"));
            Assert.AreEqual(MCPToolCallStatus.Error, KitWrightEngine.StatusOf("not_applied"));
        }

        [Test]
        public void EngineVerdicts_PatchedOnlyWhenEveryOneIsInTheRunningCode()
        {
            JArray Verdicts(params string[] verdicts) => new JArray(verdicts.Select(v => new JObject { ["verdict"] = v }));

            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(Verdicts("applied", "no_change")));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(Verdicts("applied", "not_applied")));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(Verdicts("partial")));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(Verdicts("inlined")));
            Assert.AreEqual(KitWrightEngine.PatchResult.CompileError, KitWrightEngine.Classify(Verdicts("not_applied", "compile_error")));
        }

        // The engine itself does not recompile for a partial patch that only misses calls already running.
        [Test]
        public void EngineVerdicts_APartialPatchTheEngineIsSatisfiedWithCountsAsPatched()
        {
            JArray Partial(bool needsRecompile) => new JArray(new JObject { ["verdict"] = "partial", ["needs_recompile"] = needsRecompile });

            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(Partial(false)));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(Partial(true)));
        }

        private static JArray Outcomes(params (string Assembly, string Verdict, int SecondsAfterEdit)[] outcomes) =>
            KitWrightEngine.ParseOutcomes(new JObject
            {
                ["items"] = new JArray(outcomes.Select(o => new JObject
                {
                    ["assembly"] = o.Assembly, ["verdict"] = o.Verdict, ["created_at"] = Edit.AddSeconds(o.SecondsAfterEdit).ToString("O"),
                })),
            }.ToString());

        // A.cs was saved with an error, then a file of another assembly was edited and patched: asking about the newest
        // edit alone answered "the running code matches the file".
        [Test]
        public void EngineOutcomes_AnErrorLeftInAnotherAssemblyStillCounts()
        {
            var stale = new Dictionary<string, DateTime> { ["A"] = Edit.AddSeconds(-60), ["B"] = Edit.AddSeconds(-60) };
            var current = KitWrightEngine.Current(Outcomes(("A", "compile_error", -30), ("B", "applied", 1)), Edit, stale);

            Assert.AreEqual(KitWrightEngine.PatchResult.CompileError, KitWrightEngine.Classify(current));

            var repaired = KitWrightEngine.Current(Outcomes(("A", "compile_error", -30), ("A", "applied", 1)), Edit, stale);
            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(repaired), "the last patch of an assembly holds all its edits");
        }

        [Test]
        public void EngineOutcomes_ASaveOfTheSameTextAnswersWithoutAVerdictOfItsOwn()
        {
            var nothingStale = new Dictionary<string, DateTime>();
            var alone = KitWrightEngine.Current(Outcomes(("A", "same", 1)), Edit, nothingStale);

            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(alone, new[] { "A" }));
            CollectionAssert.IsEmpty(KitWrightEngine.Summarize(alone).Verdicts);

            var after = KitWrightEngine.Current(Outcomes(("A", "partial", 1), ("A", "same", 2)), Edit, nothingStale);
            CollectionAssert.AreEqual(new[] { "partial" }, KitWrightEngine.Summarize(after).Verdicts);
        }

        // The server never sees a file: package: its pending script must not ride on another assembly's patch.
        [Test]
        public void EngineOutcomes_APendingAssemblyWithNoVerdictIsNotPatched()
        {
            var patched = Outcomes(("A", "applied", 1));

            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(patched, new[] { "a" }));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(patched, new[] { "A", "Unseen" }));
        }

        [TestCase(true, "applied")]
        [TestCase(true, "partial")]
        [TestCase(true, "inlined")]
        [TestCase(false, "compile_error", TestName = "IsPatched_NotByAnEditThatNeverCompiled")]
        [TestCase(false, "not_applied")]
        [TestCase(false, "applied", "no_change", TestName = "IsPatched_NotAfterTheUndoWasTaken")]
        [TestCase(true, "no_change", "applied", TestName = "IsPatched_ByAnEditAfterAnUndo")]
        [TestCase(true, "applied", "compile_error", TestName = "IsPatched_ByTheEditBeforeTheOneThatDoesNotCompile")]
        public void IsPatched_ReadsTheVerdictsOnThatScript(bool expected, params string[] verdicts)
        {
            var outcomes = new JArray(verdicts.Select(v => new JObject { ["verdict"] = v, ["files"] = new JArray("Assets/Game/Fish.cs") }));

            Assert.AreEqual(expected, KitWrightEngine.IsPatched(outcomes, "C:/Project/Assets/Game/Fish.cs"));
            Assert.AreEqual(expected, KitWrightEngine.IsPatched(outcomes, "c:/project/assets/game/fish.cs"));
            Assert.IsFalse(KitWrightEngine.IsPatched(outcomes, "C:/Project/Assets/Game/BigFish.cs"));
        }

        [Test]
        public void PatchedCheck_ReadsTheHistoryOncePerBuildTime()
        {
            var reads = new System.Collections.Generic.List<DateTime>();
            var outcomes = new JArray(new JObject { ["verdict"] = "applied", ["files"] = new JArray("Assets/Game/Fish.cs") });
            var patched = KitWrightEngine.PatchedCheck(builtUtc =>
            {
                reads.Add(builtUtc);
                return outcomes;
            });
            var first = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            Assert.IsTrue(patched("C:/Project/Assets/Game/Fish.cs", first));
            Assert.IsFalse(patched("C:/Project/Assets/Game/BigFish.cs", first));
            Assert.IsTrue(patched("C:/Project/Assets/Game/Fish.cs", first.AddHours(1)));

            CollectionAssert.AreEqual(new[] { first, first.AddHours(1) }, reads);
        }

        [Test]
        public void IsPatched_NeedsAVerdictThatNamesItsFiles()
        {
            Assert.IsFalse(KitWrightEngine.IsPatched((JArray)null, "C:/Project/Assets/Fish.cs"));
            Assert.IsFalse(KitWrightEngine.IsPatched(Outcomes(("A", "applied", 1)), "C:/Project/Assets/Fish.cs"));
        }

        [Test]
        public void EngineOutcomes_AnOldPendingSourceDoesNotAskForAVerdict()
        {
            var old = Path.GetTempFileName();
            var recent = Path.GetTempFileName();
            try
            {
                var now = DateTime.UtcNow;
                File.SetLastWriteTimeUtc(old, now.AddHours(-1));
                File.SetLastWriteTimeUtc(recent, now);

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(new[]
                {
                    new ScriptCompilationArtifact("Old.dll", new[] { old }, now.AddHours(-2)),
                    new ScriptCompilationArtifact("Recent.dll", new[] { recent }, now.AddHours(-2)),
                }, null, TimeSpan.FromSeconds(1));

                CollectionAssert.AreEqual(new[] { "Recent" }, state.AssembliesEditedSince(now.AddMinutes(-10)));
            }
            finally
            {
                File.Delete(old);
                File.Delete(recent);
            }
        }

        [Test]
        public void EngineOutcomes_FromBeforeUnityCompiledTheAssemblyDoNotCount()
        {
            var stale = new Dictionary<string, DateTime> { ["A"] = Edit.AddSeconds(-20) };
            var outcomes = Outcomes(("A", "compile_error", -30), ("Compiled", "not_applied", -10), ("A", "applied", 1));

            var current = KitWrightEngine.Current(outcomes, Edit, stale);

            CollectionAssert.AreEqual(new[] { "applied" }, KitWrightEngine.Summarize(current).Verdicts);
        }

        // Canary for what request_recompile's verdict reads: a renamed member turns every verdict into
        // HOT_RELOAD_NO_OUTCOME, or stops the full recompile it falls back to.
        [Test]
        public void VerdictMembersAreStillWhereWeReflectOnThem()
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, HotReload.EditorAssembly, StringComparison.OrdinalIgnoreCase));
            if (assembly == null)
                Assert.Ignore("SingularityGroup Hot Reload is not installed in this project.");

            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            Type Find(string name) => assembly.GetType("SingularityGroup.HotReload.Editor." + name, false);

            Assert.IsNotNull(Find("HotReloadTimelineHelper")?.GetProperty("EventsTimeline", any), "HotReloadTimelineHelper.EventsTimeline");
            Assert.IsNotNull(Find("AlertEntry")?.GetField("alertData", any), "AlertEntry.alertData");
            foreach (var field in new[] { "alertEntryType", "entryType", "createdAt", "errorString", "methodName", "patchedMembersDisplayNames" })
                Assert.IsNotNull(Find("AlertData")?.GetField(field, any), "AlertData." + field);
            Assert.IsNotNull(Find("EditorCodePatcher")?.GetField("patchStatus", any), "EditorCodePatcher.patchStatus");
            Assert.IsNotNull(Find("EditorCodePatcher")?.GetField("config", any), "EditorCodePatcher.config");
            Assert.IsNotNull(Find("Config")?.GetField("patchEditModeOnlyOnEditorFocus", any), "Config.patchEditModeOnlyOnEditorFocus");
            Assert.IsNotNull(Find("HotReloadRunTab")?.GetMethod("Recompile", any, null, Type.EmptyTypes, null), "HotReloadRunTab.Recompile()");
        }

        // What unity-mcp-pro's HotReloadEngine.OutcomesSince writes (JsonUtility of its history).
        private const string EngineOutcomes =
            "{\"items\":[" +
            "{\"seq\":1,\"verdict\":\"applied\",\"message\":\"\",\"assembly\":\"Assembly-CSharp\",\"created_at\":\"2026-11-10T09:00:05.1234567Z\",\"details\":[]}," +
            "{\"seq\":2,\"verdict\":\"compile_error\",\"message\":\"\",\"assembly\":\"Assembly-CSharp\",\"created_at\":\"2026-11-10T09:00:06.0000000Z\",\"details\":[\"Assets/A.cs(3,1): error CS1002: ; expected\"]}]}";

        [Test]
        public void EngineOutcomes_ReadVerdictsAndDetailsFromTheItemsItWrites()
        {
            var outcomes = KitWrightEngine.ParseOutcomes(EngineOutcomes);
            var (verdicts, details) = KitWrightEngine.Summarize(outcomes);

            CollectionAssert.AreEqual(new[] { "applied", "compile_error" }, verdicts);
            CollectionAssert.AreEqual(new[] { "Assets/A.cs(3,1): error CS1002: ; expected" }, details);
            Assert.AreEqual(KitWrightEngine.PatchResult.CompileError, KitWrightEngine.Classify(outcomes));
        }

        [Test]
        public void StaleCodeNote_OnlyWhenTheRunningCodeIsNotTheFile()
        {
            var error = KitWrightEngine.ParseOutcomes(EngineOutcomes);

            Assert.IsNull(CompilationFunctions.DescribeStaleCode(new JArray()));
            Assert.IsNull(CompilationFunctions.DescribeStaleCode(Outcomes(("A", "applied", 1))));
            StringAssert.Contains("request_recompile", CompilationFunctions.DescribeStaleCode(Outcomes(("A", "not_applied", 1))));
            StringAssert.Contains("error CS1002", CompilationFunctions.DescribeStaleCode(error));

            Assert.IsNull(CompilationFunctions.DescribeStaleCode(Outcomes(("A", "applied", 1)), new[] { "A" }));
            StringAssert.Contains("request_recompile", CompilationFunctions.DescribeStaleCode(Outcomes(("A", "applied", 1)), new[] { "A", "FilePackage" }),
                "the server does not see a file: package, so an edit there is not in the running code");
        }

        [Test]
        public void CompileReport_IsOutOfDateOnlyForEditsTheEngineDidNotTake()
        {
            const string clean = "No compilation errors detected.";
            string Report(JArray outcomes, string report, params string[] edited) =>
                CompilationFunctions.ReportOfPatches(outcomes, edited, report, DateTime.UtcNow);

            Assert.AreEqual(clean, Report(Outcomes(("A", "applied", 1)), clean, "A"));
            Assert.IsNull(Report(Outcomes(("A", "applied", 1)), clean, "A", "FilePackage"));
            Assert.IsNull(Report(Outcomes(("A", "not_applied", 1)), clean, "A"));
            Assert.IsNull(Report(Outcomes(("A", "applied", 1)), "Compilation issues (1 total):\n- [Error] A.cs(1,1): error CS1002: ; expected", "A"),
                "the edit may have mended that error");
        }

        [Test]
        public void CompileReport_ListsTheErrorsTheEngineFound()
        {
            var outcomes = JArray.Parse(
                "[{\"verdict\":\"partial\",\"assembly\":\"B\",\"details\":[\"AddMethodWithAttributes: B::Run()\"]}," +
                "{\"verdict\":\"compile_error\",\"assembly\":\"A\",\"details\":[\"Assets/A.cs(3,1): error CS1002: ; expected\",\"Assets/A.cs(4,1): error CS1513: } expected\"]}]");

            Assert.AreEqual(
                "Compilation issues (2 total):\n- [Error] Assets/A.cs(3,1): error CS1002: ; expected\n- [Error] Assets/A.cs(4,1): error CS1513: } expected",
                CompilationFunctions.ReportOfPatches(outcomes, new[] { "A", "B" }, "No compilation errors detected.", DateTime.UtcNow));
        }

        [TestCase("C:/P/Assets/A.cs", null)]
        [TestCase("C:/P/Assets/UI/a.shader", "Assets/UI/a.shader")]
        [TestCase("C:/P/Packages/x/package.json", "Packages/x/package.json")]
        [TestCase("C:/P/docs/a.md", null)]
        [TestCase("C:/Other/Assets/a.txt", null)]
        public void WrittenFile_IsImportedUnlessItIsAScriptTheEnginePatches(string path, string expected)
        {
            var drive = Application.platform == RuntimePlatform.WindowsEditor ? "C:/" : "/";

            Assert.AreEqual(expected, EditorRefreshPipeline.EngineImportPath(path.Replace("C:/", drive), drive + "P"));
        }

        [Test]
        public void EngineOutcomes_NoneYetIsNull_AndAnItemWithoutDetailsHasNone()
        {
            Assert.IsNull(KitWrightEngine.ParseOutcomes(null));

            var outcomes = KitWrightEngine.ParseOutcomes("{\"items\":[{\"verdict\":\"no_change\"}]}");
            var (verdicts, details) = KitWrightEngine.Summarize(outcomes);

            CollectionAssert.AreEqual(new[] { "no_change" }, verdicts);
            Assert.IsEmpty(details);
            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(outcomes));
        }

        [Test]
        public void EngineServer_IsIdleOnlyWhenItsStateFileSaysReady()
        {
            Assert.IsTrue(KitWrightEngine.IsIdle("{\"state\":\"ready\",\"pid\":4242,\"at\":\"2026-11-10T09:00:00.0000000Z\"}"));
            Assert.IsFalse(KitWrightEngine.IsIdle("{\"state\":\"busy\",\"pid\":4242}"));
            Assert.IsFalse(KitWrightEngine.IsIdle("{\"state\":\"starting\",\"pid\":4242}"));
            Assert.IsTrue(KitWrightEngine.IsIdle(null));
            Assert.IsTrue(KitWrightEngine.IsIdle(""));
            Assert.IsFalse(KitWrightEngine.IsIdle("{\"state\":\"bu"), "read while the server was writing it");
        }

        [Test]
        public void EngineStatus_CarriesTheKeysOfAHotReloadEntry_AndIsSuppressingOnlyWhileOn()
        {
            var on = KitWrightEngine.DescribeStatus(JObject.Parse(
                "{\"status\":\"patched\",\"why_off\":\"\",\"server\":\"ready\",\"last_verdict\":\"applied\",\"last_message\":\"\",\"last_at\":\"\"}"));
            var off = KitWrightEngine.DescribeStatus(JObject.Parse("{\"status\":\"off\",\"why_off\":\"EditorPrefs KitWright.HotReload.Off is set.\"}"));
            var hotReload = JObject.FromObject(HotReload.GetStatus());

            foreach (var key in new[] { "id", "display_name", "loaded", "suppresses_compilation" })
            {
                Assert.IsNotNull(on[key], "engine " + key);
                Assert.IsNotNull(hotReload[key], "hot reload " + key);
            }

            Assert.AreEqual("patched", (string)on["status"]);
            Assert.IsTrue((bool)on["loaded"]);
            Assert.IsTrue((bool)on["suppresses_compilation"]);
            Assert.IsFalse((bool)off["suppresses_compilation"]);
        }

        [Test]
        public void EngineCallsAnswerAndStatusKeepsItsKeys()
        {
            var status = KitWrightEngine.GetStatus();
            foreach (var key in new[] { "status", "why_off", "server", "last_verdict" })
                Assert.IsNotNull(status[key], "Status() key " + key);

            Assert.DoesNotThrow(() => KitWrightEngine.ServerIdle());
            Assert.IsNull(KitWrightEngine.OutcomesSince(DateTime.UtcNow.AddYears(1)));
        }

        [TestCase(1, true, true)]
        [TestCase(60, true, false)]
        [TestCase(60, false, true)]
        public void NoVerdict_CountsForAFreshEditAndForAServerThatIsGone(int minutesAgo, bool serverRuns, bool expected) =>
            Assert.AreEqual(expected, CompilationFunctions.LacksVerdict(TimeSpan.FromMinutes(minutesAgo), serverRuns));
    }
}
