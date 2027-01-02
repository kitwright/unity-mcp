// Copyright (C) KitWright. Licensed under MIT.
using System.Collections;
using System.IO;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class PortedUnityToolsTests
    {
        private const string Folder = "Assets/__KwPortedToolsTests";

        [SetUp]
        public void SetUp() => Directory.CreateDirectory(Folder);

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.Refresh();
        }

        private static JObject Json(object result) => JObject.FromObject(result);

        private static void AssertError(object result, string code)
        {
            var json = Json(result);
            Assert.IsFalse(json.Value<bool>("success"), json.ToString());
            Assert.AreEqual(code, json.Value<string>("code"));
        }

        private static JObject AssertSuccess(object result)
        {
            var json = Json(result);
            Assert.IsTrue(json.Value<bool>("success"), json.ToString());
            return json;
        }

#if KITWRIGHT_ANIMATION
        private const string ControllerPath = Folder + "/Ctrl.controller";
        private const string ClipPath = Folder + "/Clip.anim";

        [Test]
        public void AddAnimatorLayer_StoresWeightAndBlending_AndRefusesADuplicate()
        {
            AnimationFunctions.CreateAnimatorController("Ctrl", Folder + "/");

            AssertSuccess(AnimationInspectFunctions.AddAnimatorLayer(ControllerPath, "Upper", "Additive", 0.5f));

            var layers = AssetDatabase.LoadAssetAtPath<UnityEditor.Animations.AnimatorController>(ControllerPath).layers;
            Assert.AreEqual(2, layers.Length);
            Assert.AreEqual(UnityEditor.Animations.AnimatorLayerBlendingMode.Additive, layers[1].blendingMode);
            Assert.AreEqual(0.5f, layers[1].defaultWeight, 0.0001f);
            AssertError(AnimationInspectFunctions.AddAnimatorLayer(ControllerPath, "Upper"), "LAYER_EXISTS");
        }

        [Test]
        public void GetAnimatorController_ListsParametersAndStates()
        {
            AnimationFunctions.CreateAnimatorController("Ctrl", Folder + "/");
            AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float", "0.5");
            AnimationFunctions.AddAnimatorState(ControllerPath, "Run");

            var data = AssertSuccess(AnimationInspectFunctions.GetAnimatorController(ControllerPath))["data"];

            Assert.AreEqual("Speed", (string)data["parameters"][0]["name"]);
            Assert.AreEqual("Run", (string)data["layers"][0]["states"][0]["name"]);
        }

        [Test]
        public void RemoveAnimationCurve_NeedsConfirm_ThenRemovesTheBinding()
        {
            AssetDatabase.CreateAsset(new AnimationClip(), ClipPath);
            AssertSuccess(UnityCliAssetFunctions.SetAnimationCurve(ClipPath, "Transform", "m_LocalPosition.x",
                "[{\"time\":0,\"value\":0},{\"time\":1,\"value\":2}]"));
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(ClipPath);
            var binding = EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition.x");

            AssertError(AnimationInspectFunctions.RemoveAnimationCurve(ClipPath, "Transform", "m_LocalPosition.x"), "CONFIRM_REQUIRED");
            Assert.IsNotNull(AnimationUtility.GetEditorCurve(clip, binding));

            var listed = AssertSuccess(AnimationInspectFunctions.GetAnimationClip(ClipPath, true))["data"];
            Assert.AreEqual(1, (int)listed["curveCount"]);
            Assert.AreEqual(2, (int)listed["bindings"][0]["keyCount"]);

            AssertSuccess(AnimationInspectFunctions.RemoveAnimationCurve(ClipPath, "Transform", "m_LocalPosition.x", confirm: true));
            Assert.IsNull(AnimationUtility.GetEditorCurve(clip, binding));
        }
#endif

        [Test]
        public void BakeControl_RefusesUnconfirmedClear_AndCancelWithNothingRunning()
        {
            AssertError(BakeControlFunctions.ClearBakedLighting(), "CONFIRM_REQUIRED");
            AssertError(BakeControlFunctions.ClearOcclusionCulling(), "CONFIRM_REQUIRED");
            AssertError(BakeControlFunctions.CancelLightingBake(), "NO_BAKE_RUNNING");
            AssertError(BakeControlFunctions.CancelOcclusionBake(), "NO_BAKE_RUNNING");
            Assert.AreEqual("idle", (string)AssertSuccess(BakeControlFunctions.OcclusionBakeStatus())["data"]["state"]);
            Assert.IsFalse((bool)AssertSuccess(LightingFunctions.GetLightingSettings())["data"]["is_running"]);
        }

        [Test]
        public void BakeOcclusionCulling_RejectsABackfaceThresholdOutsideItsRange()
        {
            AssertError(BakeControlFunctions.BakeOcclusionCulling(backface_threshold: 500f), "INVALID_PARAM");
        }

        [Test]
        public void ListBuildTargets_FlagsTheActiveTarget()
        {
            var data = AssertSuccess(BuildInfoFunctions.ListBuildTargets())["data"];

            Assert.AreEqual(EditorUserBuildSettings.activeBuildTarget.ToString(), (string)data["active"]);
            Assert.IsTrue(((JArray)data["targets"]).Count > 0);
        }

        [Test]
        public void WaitFor_ForAComponentsMemberOnTheTargetNamesTheComponent()
        {
            var go = new GameObject("KwWaitMember");
            try
            {
                var answer = JObject.FromObject(WaitFunctions.WaitFor("position", "equals", "0", target: "KwWaitMember").Result).ToString();
                StringAssert.Contains("'Transform.position'", answer);

                var nowhere = JObject.FromObject(WaitFunctions.WaitFor("noSuchMember", "equals", "0", target: "KwWaitMember").Result).ToString();
                StringAssert.DoesNotContain("a component has it", nowhere);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void WaitFor_MeetsATimesOutAndFailsOnStaticMembers()
        {
            AssertSuccess(WaitFunctions.WaitFor("UnityEngine.Application.isEditor", "equals", "true").Result);
            AssertError(WaitFunctions.WaitFor("UnityEngine.Application.isEditor", "equals", "false", timeout_seconds: 0).Result, "WAIT_TIMEOUT");
            AssertError(WaitFunctions.WaitFor("UnityEngine.Application.noSuchMember", "equals", "1").Result, "WAIT_FAILED");
            AssertError(WaitFunctions.WaitFor("UnityEngine.Application.noSuchMember", "equals", "1", timeout_seconds: 0, tolerate_missing: true).Result, "WAIT_TIMEOUT");
            AssertError(WaitFunctions.WaitStatus("nope"), "WAIT_NOT_FOUND");
        }

#if !UNITY_EDITOR_WIN
        [Test]
        public void GetEditorDialog_DoesNotReportNoDialogWhereItCannotLook() =>
            AssertError(EditorDialogFunctions.GetEditorDialog(), "PLATFORM_UNSUPPORTED");
#endif

        [UnityTest]
        public IEnumerator WaitFor_EndsWhenPlayModeDoesUnderASceneObject()
        {
            yield return new EnterPlayMode();
            new GameObject("KwWaitInPlay");
            var wait = WaitFunctions.WaitFor("name", "equals", "never", target: "KwWaitInPlay",
                timeout_seconds: 60, tolerate_missing: true);
            yield return null;
            yield return new ExitPlayMode();

            var giveUp = EditorApplication.timeSinceStartup + 10;
            while (!wait.IsCompleted && EditorApplication.timeSinceStartup < giveUp)
                yield return null;

            Assert.IsTrue(wait.IsCompleted, "the wait kept polling after Play Mode had ended");
            AssertError(wait.Result, "WAIT_FAILED");
            StringAssert.Contains("Play Mode ended", Json(wait.Result).ToString());
        }

        [UnityTest]
        public IEnumerator WaitFor_AskedForAfterTheExitWasRequestedStillWaits()
        {
            yield return new EnterPlayMode();
            EditorApplication.isPlaying = false;
            var wait = WaitFunctions.WaitFor("name", "equals", "never", target: "KwWaitNowhere",
                timeout_seconds: 1, tolerate_missing: true);

            var giveUp = EditorApplication.timeSinceStartup + 10;
            while (!wait.IsCompleted && EditorApplication.timeSinceStartup < giveUp)
                yield return null;

            Assert.IsFalse(EditorApplication.isPlaying);
            AssertError(wait.Result, "WAIT_TIMEOUT");
        }

        [Test]
        public void WaitFor_KeepsTheTargetItFoundUntilItStopsBeingThatObject()
        {
            var first = new GameObject("KwWaitTarget");
            GameObject second = null;
            try
            {
                Assert.AreSame(first, WaitFunctions.Retarget(null, "KwWaitTarget"));
                second = new GameObject("KwWaitTarget");
                Assert.AreSame(first, WaitFunctions.Retarget(first, "KwWaitTarget"));

                Object.DestroyImmediate(first);
                Assert.AreSame(second, WaitFunctions.Retarget(first, "KwWaitTarget"));
            }
            finally
            {
                if (first != null)
                    Object.DestroyImmediate(first);
                if (second != null)
                    Object.DestroyImmediate(second);
            }
        }

        [Test]
        public void Build_ValidatesBeforeQueueing_AndNeedsConfirm()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var scenePath = Folder + "/Build.unity";
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, scenePath));

            AssertError(BuildAsyncFunctions.Build(scenes: scenePath, options: "NoSuchOption"), "UNKNOWN_BUILD_OPTION");
            AssertError(BuildAsyncFunctions.Build(target: "nowhere"), "UNKNOWN_TARGET");
            AssertError(BuildAsyncFunctions.Build(scenes: Folder + "/Missing.unity"), "SCENE_NOT_FOUND");
            AssertError(BuildAsyncFunctions.Build(scenes: scenePath, output_path: Path.GetFullPath(".")), "OUTPUT_PATH_REFUSED");
            AssertError(BuildAsyncFunctions.Build(scenes: scenePath), "CONFIRM_REQUIRED");
            AssertSuccess(BuildAsyncFunctions.Build(scenes: scenePath, dry_run: true));
            CollectionAssert.DoesNotContain(new[] { "queued", "building" }, (string)AssertSuccess(BuildAsyncFunctions.BuildStatus())["data"]["status"]);
        }

        [UnityTest]
        [Explicit("Builds a Windows player")]
        [Timeout(660000)]
        public IEnumerator Build_RunsAStandalonePlayerBuildToCompletion()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor ||
                !BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64))
                Assert.Ignore("Needs the Windows Mono build support module on a Windows editor.");

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var scenePath = Folder + "/PlayerBuild.unity";
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, scenePath));
            var output = Path.Combine("Builds", "KwBuildProbe", "Probe.exe");

            try
            {
                AssertSuccess(BuildAsyncFunctions.Build("windows64", output, scenePath, "Development,DetailedBuildReport", confirm: true));
                Assert.AreEqual("queued", (string)AssertSuccess(BuildAsyncFunctions.BuildStatus())["data"]["status"]);

                var deadline = EditorApplication.timeSinceStartup + 600;
                string status;
                do
                {
                    yield return null;
                    status = (string)AssertSuccess(BuildAsyncFunctions.BuildStatus())["data"]["status"];
                }
                while (status != "completed" && EditorApplication.timeSinceStartup < deadline);

                var result = AssertSuccess(BuildAsyncFunctions.BuildStatus())["data"]["result"];
                Assert.AreEqual("completed", status);
                Assert.AreEqual("Succeeded", (string)result["result"], result.ToString());
                Assert.IsTrue(File.Exists(output));
            }
            finally
            {
                if (Directory.Exists("Builds")) Directory.Delete("Builds", true);
            }
        }

        [Test]
        public void ListBuildProfiles_AnswersOnEveryUnityVersion()
        {
            Assert.IsTrue(Json(BuildInfoFunctions.ListBuildProfiles()).ContainsKey("success"));
        }

        [Test]
        public void SaveAll_SkipsAnUntitledSceneInsteadOfOpeningItsSaveDialog()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Dirty");
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            var result = AssertSuccess(EditorUtilityFunctions.SaveAll());

            Assert.AreEqual(1, ((JArray)result["data"]["skippedUntitled"]).Count);
            Assert.AreEqual(0, ((JArray)result["data"]["savedScenes"]).Count);
        }

        [Test]
        public void EditorFocus_AnswersWithoutThrowing_WhateverTheEditorHasForAWindow()
        {
            Assert.IsTrue(Json(EditorUtilityFunctions.EditorFocus()).ContainsKey("success"));
        }

        [Test]
        public void ExecuteCodeFile_RefusesAMissingFile_AndAFileThatIsTooLarge()
        {
            AssertError(EditorUtilityFunctions.ExecuteCodeFile(Folder + "/NoSuchSnippet.cs").Result, "FILE_NOT_FOUND");

            var big = Folder + "/Big.cs";
            File.WriteAllText(big, new string('/', 300 * 1024));
            AssertError(EditorUtilityFunctions.ExecuteCodeFile(big).Result, "FILE_TOO_LARGE");
        }

        [UnityTest]
        public IEnumerator ListTests_ListsTheTestsOfThisProject()
        {
            var task = TestListFunctions.ListTests("editmode", "PortedUnityToolsTests", 5);
            while (!task.IsCompleted)
                yield return null;

            var data = AssertSuccess(task.Result)["data"];
            Assert.Greater((int)data["total"], 0);
            foreach (var row in data["classes"])
                StringAssert.DoesNotEndWith(".dll", (string)row["assembly"], "run_tests matches the bare name");

            var own = data["classes"].Single(row => (string)row["class"] == typeof(PortedUnityToolsTests).FullName);
            Assert.AreEqual(5, own["tests"].Count());
            foreach (var test in own["tests"])
                Assert.IsNotNull(typeof(PortedUnityToolsTests).GetMethod(((string)test).Split('(')[0]), (string)test);
        }

        [TestCase("Ns.Class.Method", "Ns.Class", "Method")]
        [TestCase("Ns.Class.Method(\"a.b\",1.5f)", "Ns.Class", "Method(\"a.b\",1.5f)")]
        [TestCase("Ns.Class(\"a.b)\",1).Method(2)", "Ns.Class(\"a.b)\",1)", "Method(2)")]
        [TestCase("Method", null, "Method")]
        [TestCase("(odd)", null, "(odd)")]
        public void SplitName_KeepsTheWholeName(string fullName, string type, string test)
        {
            Assert.AreEqual((type, test), TestListFunctions.SplitName(fullName));
        }

        [UnityTest]
        public IEnumerator ListTests_AnswersADefaultCallInAFewRows()
        {
            var task = TestListFunctions.ListTests("editmode");
            while (!task.IsCompleted)
                yield return null;

            var data = AssertSuccess(task.Result)["data"];
            Assert.That(data["classes"].Sum(row => row["tests"].Count()), Is.InRange(1, 200));
            foreach (var row in data["classes"])
                StringAssert.DoesNotContain("Uncategorized", row.ToString());
        }

        [TestCase("/Root/Leaf (Light)", "Main/Root/Leaf", "scene", false)]
        [TestCase("Leaf", "Main/Root/Leaf", "scene", true)]
        [TestCase("M.mat", "Assets/M.mat", "asset", true)]
        [TestCase("M.mat", null, "asset", true)]
        public void SearchRow_DropsADescriptionThatRepeatsTheLabel(string label, string description, string provider, bool kept)
        {
            Assert.AreEqual(kept, UnityCliAssetFunctions.SearchRow("1", label, description, provider).ContainsKey("description"));
        }

        [UnityTest]
        public IEnumerator PackageSearch_FindsAPackageInTheLocalCache()
        {
            var task = PackageFunctions.PackageSearch("com.unity.test-framework", true);
            while (!task.IsCompleted)
                yield return null;

            var result = Json(task.Result);
            Assert.IsTrue(result.ContainsKey("success"), result.ToString());
        }

        [UnityTest]
        public IEnumerator WaitCancel_StopsABackgroundWait()
        {
            var started = AssertSuccess(WaitFunctions.WaitFor("UnityEngine.Application.isEditor", "equals", "false", timeout_seconds: 60, background: true).Result);
            var id = (string)started["data"]["wait_id"];

            AssertSuccess(WaitFunctions.WaitCancel(id));

            var deadline = Time.realtimeSinceStartup + 10f;
            string state;
            do
            {
                yield return null;
                state = (string)AssertSuccess(WaitFunctions.WaitStatus(id))["data"]["state"];
            }
            while (state == "waiting" && Time.realtimeSinceStartup < deadline);

            Assert.AreEqual("cancelled", state);
        }

#if KITWRIGHT_AI
        [Test]
        public void NavMeshBakeControl_ReadsTheAgentSettings()
        {
            Assert.GreaterOrEqual(((JArray)AssertSuccess(NavMeshBakeFunctions.GetNavMeshSettings())["data"]["agents"]).Count, 1);
        }
#endif

        [Test]
        public void SwitchBuildTargetStatus_IsIdleUntilASwitchIsRequested_ThenCompletedOnTheActiveTarget()
        {
            SessionState.EraseString("KitWright.Build.SwitchRequest");
            Assert.AreEqual("idle", (string)AssertSuccess(BuildAsyncFunctions.SwitchBuildTargetStatus())["data"]["state"]);

            BuildAsyncFunctions.RecordSwitchRequest(EditorUserBuildSettings.activeBuildTarget);

            Assert.AreEqual("completed", (string)AssertSuccess(BuildAsyncFunctions.SwitchBuildTargetStatus())["data"]["state"]);

            BuildAsyncFunctions.RecordSwitchFailure(EditorUserBuildSettings.activeBuildTarget == BuildTarget.WebGL
                ? BuildTarget.Android : BuildTarget.WebGL);
            Assert.AreEqual("failed", (string)AssertSuccess(BuildAsyncFunctions.SwitchBuildTargetStatus())["data"]["state"]);
            SessionState.EraseString("KitWright.Build.SwitchRequest");
        }

        [Test]
        public void CreateAsset_MakesAMaterialAndAScriptableObject_AndRefusesAComponent()
        {
            var material = Folder + "/Wall.mat";

            AssertSuccess(AssetCreateFunctions.CreateAsset(material, "Material"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(material));
            AssertError(AssetCreateFunctions.CreateAsset(material, "Material"), "ASSET_EXISTS");
            AssertSuccess(AssetCreateFunctions.CreateAsset(Folder + "/Clip.anim", "AnimationClip"));
            AssertError(AssetCreateFunctions.CreateAsset(Folder + "/Nope.asset", "Rigidbody"), "NOT_CREATABLE");
        }

        [Test]
        public void CreateAsset_RefusesAnExtensionUnityKeepsNoNativeAssetIn_AndWritesNothing()
        {
            var kept = Folder + "/kept.txt";
            File.WriteAllText(kept, "user text");
            AssetDatabase.ImportAsset(kept);

            AssertError(AssetCreateFunctions.CreateAsset(kept, "Material", overwrite: true), "INVALID_PATH");
            Assert.AreEqual("user text", File.ReadAllText(kept));

            foreach (var name in new[] { "noext", "a.png", "b.mat.meta", "c.prefab", "d.unity", "e.cs", "f.physicsMaterial" })
            {
                AssertError(AssetCreateFunctions.CreateAsset(Folder + "/" + name, "Material"), "INVALID_PATH");
                Assert.IsFalse(File.Exists(Folder + "/" + name), name);
            }

            AssertError(AssetCreateFunctions.CreateAsset(Folder + "/r.renderTexture", "RenderTexture"), "NOT_CREATABLE");
            AssertError(AssetCreateFunctions.CreateAsset(Folder + "/c.cubemap", "Cubemap"), "NOT_CREATABLE");

            AssertError(AssetCreateFunctions.CreateAsset(Folder + "/Sub/g.txt", "Material"), "INVALID_PATH");
            Assert.IsFalse(Directory.Exists(Folder + "/Sub"), "a refused call must not leave a folder behind");
        }

        [TestCase("Material", ".asset")]
        [TestCase("Material", ".MAT")]
        [TestCase("AnimationClip", ".anim")]
        [TestCase("AnimatorController", ".controller")]
        [TestCase("AnimatorOverrideController", ".overrideController")]
        [TestCase("AvatarMask", ".mask")]
#if UNITY_6000_0_OR_NEWER
        [TestCase("PhysicsMaterial", ".physicMaterial")]
#else
        [TestCase("PhysicMaterial", ".physicMaterial")]
#endif
        [TestCase("PhysicsMaterial2D", ".physicsMaterial2D")]
        [TestCase("LightingSettings", ".lighting")]
        [TestCase("LightmapParameters", ".giparams")]
        [TestCase("GUISkin", ".guiskin")]
        [TestCase("Font", ".fontsettings")]
        [TestCase("Flare", ".flare")]
        [TestCase("ShaderVariantCollection", ".shadervariants")]
        [TestCase("SpriteAtlas", ".spriteatlas")]
        [TestCase("Mesh", ".mesh")]
        [TestCase("TerrainLayer", ".terrainlayer")]
        [TestCase("SceneTemplateAsset", ".scenetemplate")]
        public void CreateAsset_TakesANativeExtension(string type, string extension)
        {
            var path = Folder + "/Native" + extension;

            AssertSuccess(AssetCreateFunctions.CreateAsset(path, type));

            Assert.IsTrue(File.Exists(path));
        }

        [Test]
        public void AuthoringRoot_ResolvesBarePaths_AndConfinesThePathHelpers_UntilItIsReset()
        {
            AssetDatabase.Refresh();
            try
            {
                AssertError(AuthoringRootFunctions.SetAuthoringRoot("Elsewhere"), "INVALID_ROOT");
                AssertError(AuthoringRootFunctions.SetAuthoringRoot("Assets/DoesNotExist"), "ROOT_NOT_FOUND");

                AssertSuccess(AuthoringRootFunctions.SetAuthoringRoot(Folder));

                Assert.IsTrue(AssetFunctions.TryNormalizeAssetPath("x.asset", out var bare));
                Assert.AreEqual(Folder + "/x.asset", bare);
                Assert.IsFalse(AssetFunctions.TryNormalizeAssetPath("Assets/Outside/x.asset", out _));
                Assert.IsFalse(AssetFunctions.TryNormalizeAssetPath("../x.asset", out _));
                Assert.IsTrue((bool)AssertSuccess(AuthoringRootFunctions.GetAuthoringRoot())["data"]["confined"]);
            }
            finally
            {
                AssertSuccess(AuthoringRootFunctions.SetAuthoringRoot("Assets"));
            }

            Assert.IsFalse(AssetFunctions.TryNormalizeAssetPath("x.asset", out _));
            Assert.IsTrue(AssetFunctions.TryNormalizeAssetPath("Assets/Outside/x.asset", out _));
        }

        [Test]
        public void ReportEvals_AggregatesWhateverTheSessionHasRun()
        {
            Assert.IsTrue(Json(EvalReportFunctions.ReportEvals(10)).Value<bool>("success"));
        }

        [Test]
        public void PackageResolve_StartsAndPackageStatusTracksIt()
        {
            AssertSuccess(PackageFunctions.PackageResolve());

            Assert.Contains((string)AssertSuccess(PackageFunctions.PackageStatus())["data"]["status"], new[] { "in_progress", "completed" });
        }

        [Test]
        public void ReloadFile_RefusesAPathOutsideTheProject_AndAnUnusableFileWithoutThrowingAway()
        {
            Assert.Throws<KitWright.Editor.Tools.Helpers.PathOutsideProjectException>(() => CodeReloadFunctions.ReloadFile("../../outside.cs"));
            AssertError(CodeReloadFunctions.ReloadFile(" "), "INVALID_PARAM");

            var installed = System.AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Unity.Pipeline");
            foreach (var answer in new[]
            {
                CodeReloadFunctions.ReloadFile(Folder + "/NoSuchFile.cs"),
                CodeReloadFunctions.ReloadFileEditorInterpreter(Folder + "/NoSuchFile.cs"),
                CodeReloadFunctions.ReloadFilePlayerInterpreter(Folder + "/NoSuchFile.cs"),
            })
            {
                Assert.IsFalse(Json(answer).Value<bool>("success"));
                Assert.AreEqual(!installed, Json(answer).Value<string>("code") == "PACKAGE_NOT_INSTALLED");
            }
        }

        [Test]
        public void SetAutotick_SignalsWhileTheEditorThreadIsBusy()
        {
            AssertSuccess(EditorTickFunctions.SetAutotick(true, 5, false));
            try
            {
                var before = EditorTickFunctions.Signalled;
                Assert.IsTrue(System.Threading.SpinWait.SpinUntil(() => EditorTickFunctions.Signalled > before + 1, 5000),
                    "ticks must not depend on the update they are there to speed up");
            }
            finally
            {
                EditorTickFunctions.SetAutotick(false, 16, false);
            }

            System.Threading.Thread.Sleep(50);
            var stopped = EditorTickFunctions.Signalled;
            System.Threading.Thread.Sleep(50);
            Assert.AreEqual(stopped, EditorTickFunctions.Signalled, "off stops the signals");
        }

        [Test]
        public void SetAutotick_RefusesAnIntervalOutOfRange_AndTurnsOffAgain()
        {
            AssertError(EditorTickFunctions.SetAutotick(true, -1), "INVALID_PARAM");

            Assert.IsTrue((bool)AssertSuccess(EditorTickFunctions.SetAutotick(true, 50, false))["data"]["enabled"]);
            Assert.IsFalse((bool)AssertSuccess(EditorTickFunctions.SetAutotick(false, 16, false))["data"]["enabled"]);
        }

        [Test]
        public void ImportAsset_CopiesTheFile_AndRefusesToReplaceItWithoutConfirm()
        {
            var source = Path.Combine(Path.GetTempPath(), "kw_import_source.txt");
            File.WriteAllText(source, "hello");
            try
            {
                var destination = Folder + "/imported.txt";

                AssertSuccess(EditorUtilityFunctions.ImportAsset(source, destination));
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<TextAsset>(destination));
                AssertError(EditorUtilityFunctions.ImportAsset(source, destination), "ASSET_EXISTS");
                AssertSuccess(EditorUtilityFunctions.ImportAsset(source, destination, confirm: true));
            }
            finally
            {
                File.Delete(source);
            }
        }

        [Test]
        public void ImportAsset_OfAReadOnlySource_LeavesAnAssetThatCanBeReplaced_ButNeverReplacesAReadOnlyOne()
        {
            var source = Path.Combine(Path.GetTempPath(), "kw_import_readonly_source.txt");
            var destination = Folder + "/from_readonly.txt";
            if (File.Exists(source)) File.SetAttributes(source, FileAttributes.Normal);
            File.WriteAllText(source, "first");
            File.SetAttributes(source, FileAttributes.ReadOnly);
            try
            {
                AssertSuccess(EditorUtilityFunctions.ImportAsset(source, destination));
                Assert.AreEqual((FileAttributes)0, File.GetAttributes(destination) & FileAttributes.ReadOnly);

                File.SetAttributes(source, FileAttributes.Normal);
                File.WriteAllText(source, "second");
                File.SetAttributes(source, FileAttributes.ReadOnly);
                AssertSuccess(EditorUtilityFunctions.ImportAsset(source, destination, confirm: true));
                Assert.AreEqual("second", File.ReadAllText(destination));

                if (Application.platform != RuntimePlatform.WindowsEditor) return;

                File.SetAttributes(destination, FileAttributes.ReadOnly);
                Assert.Throws<System.UnauthorizedAccessException>(
                    () => EditorUtilityFunctions.ImportAsset(source, destination, confirm: true));
                Assert.AreNotEqual((FileAttributes)0, File.GetAttributes(destination) & FileAttributes.ReadOnly);
            }
            finally
            {
                if (File.Exists(destination)) File.SetAttributes(destination, FileAttributes.Normal);
                File.SetAttributes(source, FileAttributes.Normal);
                File.Delete(source);
            }
        }
    }
}
