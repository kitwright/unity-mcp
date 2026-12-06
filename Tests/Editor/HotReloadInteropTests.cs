// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Interop;
using KitWright.Editor.MCP.Server;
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
                Assert.AreEqual(Edit, state.NewestChangeUtc);
            }
            finally
            {
                Directory.Delete(temp, true);
            }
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
            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(new[] { "applied", "no_change" }));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(new[] { "applied", "not_applied" }));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(new[] { "partial" }));
            Assert.AreEqual(KitWrightEngine.PatchResult.NeedsRecompile, KitWrightEngine.Classify(new[] { "inlined" }));
            Assert.AreEqual(KitWrightEngine.PatchResult.CompileError, KitWrightEngine.Classify(new[] { "not_applied", "compile_error" }));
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
            var (verdicts, details) = KitWrightEngine.Summarize(KitWrightEngine.ParseOutcomes(EngineOutcomes));

            CollectionAssert.AreEqual(new[] { "applied", "compile_error" }, verdicts);
            CollectionAssert.AreEqual(new[] { "Assets/A.cs(3,1): error CS1002: ; expected" }, details);
            Assert.AreEqual(KitWrightEngine.PatchResult.CompileError, KitWrightEngine.Classify(verdicts));
        }

        [Test]
        public void EngineOutcomes_NoneYetIsNull_AndAnItemWithoutDetailsHasNone()
        {
            Assert.IsNull(KitWrightEngine.ParseOutcomes(null));

            var (verdicts, details) = KitWrightEngine.Summarize(KitWrightEngine.ParseOutcomes("{\"items\":[{\"verdict\":\"no_change\"}]}"));

            CollectionAssert.AreEqual(new[] { "no_change" }, verdicts);
            Assert.IsEmpty(details);
            Assert.AreEqual(KitWrightEngine.PatchResult.Patched, KitWrightEngine.Classify(verdicts));
        }

        [Test]
        public void EngineServer_IsIdleOnlyWhenItsStateFileSaysReady()
        {
            Assert.IsTrue(KitWrightEngine.IsIdle("{\"state\":\"ready\",\"pid\":4242,\"at\":\"2026-11-10T09:00:00.0000000Z\"}"));
            Assert.IsFalse(KitWrightEngine.IsIdle("{\"state\":\"busy\",\"pid\":4242}"));
            Assert.IsFalse(KitWrightEngine.IsIdle("{\"state\":\"starting\",\"pid\":4242}"));
            Assert.IsTrue(KitWrightEngine.IsIdle(null));
            Assert.IsTrue(KitWrightEngine.IsIdle(""));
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
        public void EngineFailure_IsLoggedOnlyOnce()
        {
            var warnings = 0;
            void Count(string message, string stackTrace, LogType type)
            {
                if (type == LogType.Warning && message.Contains("KitWright patch engine's OutcomesSince"))
                    warnings++;
            }

            var wasLogged = KitWrightEngine.FailureLogged;
            KitWrightEngine.FailureLogged = false;
            Application.logMessageReceived += Count;
            try
            {
                KitWrightEngine.LogFailureOnce("OutcomesSince", new InvalidOperationException("boom"));
                KitWrightEngine.LogFailureOnce("OutcomesSince", new InvalidOperationException("boom"));
            }
            finally
            {
                Application.logMessageReceived -= Count;
                KitWrightEngine.FailureLogged = wasLogged;
            }

            Assert.AreEqual(1, warnings);
        }

        // Canary for unity-mcp-pro: every member KitWrightEngine finds by name, with the signature it calls it with.
        // A rename there turns every verdict into HOT_RELOAD_NO_OUTCOME without any error here.
        [Test]
        public void EngineMembersAreStillWhereWeReflectOnThem()
        {
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == KitWrightEngine.EngineAssembly)
                ?.GetType(KitWrightEngine.EngineType, false);
            if (type == null)
                Assert.Ignore("The KitWright patch engine (unity-mcp-pro) is not installed in this project.");

            const BindingFlags publicStatic = BindingFlags.Public | BindingFlags.Static;
            var enabled = type.GetProperty("Enabled", publicStatic);
            Assert.IsNotNull(enabled, "HotReloadEngine.Enabled");
            Assert.AreEqual(typeof(bool), enabled.PropertyType);

            var recorded = type.GetEvent("OutcomeRecorded", publicStatic);
            Assert.IsNotNull(recorded, "HotReloadEngine.OutcomeRecorded");
            Assert.AreEqual(typeof(Action<string, string, string>), recorded.EventHandlerType);

            void AssertStringMethod(string name, params Type[] parameters)
            {
                Assert.AreEqual(1, type.GetMethods(publicStatic).Count(m => m.Name == name), $"HotReloadEngine.{name} is looked up by name, so it needs one overload");
                var method = type.GetMethod(name, publicStatic, null, parameters, null);
                Assert.IsNotNull(method, $"HotReloadEngine.{name}({string.Join(", ", parameters.Select(p => p.Name))})");
                Assert.AreEqual(typeof(string), method.ReturnType, $"HotReloadEngine.{name} returns JSON");
            }

            AssertStringMethod("Status");
            AssertStringMethod("ServerState");
            AssertStringMethod("OutcomesSince", typeof(string));
        }

        [Test]
        public void EngineCallsAnswerWithoutFailingAndStatusKeepsItsKeys()
        {
            if (KitWrightEngine.GetStatus() == null)
                Assert.Ignore("The KitWright patch engine (unity-mcp-pro) is not installed in this project.");

            var wasLogged = KitWrightEngine.FailureLogged;
            KitWrightEngine.FailureLogged = false;
            try
            {
                var status = KitWrightEngine.GetStatus();
                _ = KitWrightEngine.IsEnabled;
                _ = KitWrightEngine.ServerIdle();
                KitWrightEngine.OutcomesSince(DateTime.UtcNow.AddYears(1));

                Assert.IsNotNull(status);
                foreach (var key in new[] { "status", "why_off", "server", "last_verdict" })
                    Assert.IsNotNull(status[key], "Status() key " + key);
                Assert.IsFalse(KitWrightEngine.FailureLogged, "a reflection call into HotReloadEngine threw");
            }
            finally
            {
                KitWrightEngine.FailureLogged = wasLogged;
            }
        }
    }
}
