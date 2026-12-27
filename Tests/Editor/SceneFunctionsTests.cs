// Copyright (C) KitWright. Licensed under MIT.

using System.IO;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tests
{
    public sealed class SceneFunctionsTests
    {
        // Under Temp/ rather than Assets/: the occupancy refusal happens before any scene API runs,
        // so the probe never has to be a real scene asset, and nothing here can be imported.
        private const string TestFolder = "Temp/__KitWrightSceneTests";
        private const string OccupiedPath = TestFolder + "/Occupied.unity";

        [SetUp]
        public void SetUp()
        {
            Directory.CreateDirectory(TestFolder);
            File.WriteAllText(OccupiedPath, "%YAML 1.1\n");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(TestFolder))
                Directory.Delete(TestFolder, true);
        }

        internal const string DiskFolder = "Assets/__KitWrightDiskTests";

        // Written by hand: NewScene cannot add beside the untitled scene a batch run starts with.
        private static void WriteScene(string path, string objectName)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path,
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &1\nGameObject:\n  serializedVersion: 6\n" +
                "  m_Component:\n  - component: {fileID: 2}\n  m_Name: " + objectName + "\n  m_IsActive: 1\n" +
                "--- !u!4 &2\nTransform:\n  m_GameObject: {fileID: 1}\n");
        }

        internal static Scene OpenFromDisk(string path)
        {
            WriteScene(path, "Before");
            AssetDatabase.ImportAsset(path);
            return EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
        }

        internal static void CloseAndDelete(string path)
        {
            var scene = SceneManager.GetSceneByPath(path);
            if (scene.IsValid())
                EditorSceneManager.CloseScene(scene, true);
            AssetDatabase.DeleteAsset(DiskFolder);
        }

        [Test]
        public void Sync_CleanSceneChangedOnDisk_IsReadAgain_OnlyOnce()
        {
            var path = DiskFolder + "/Sub/Clean.unity";
            OpenFromDisk(path);
            try
            {
                Assert.IsNull(OpenFileSync.Sync(out var none));
                Assert.IsNull(none);

                WriteScene(path, "AfterOutsideEdit");
                Assert.IsNull(OpenFileSync.Sync(out var reloaded));

                CollectionAssert.AreEqual(new[] { path }, reloaded);
                Assert.AreEqual("AfterOutsideEdit", SceneManager.GetSceneByPath(path).GetRootGameObjects()[0].name);
                Assert.IsFalse(OpenFileSync.Blocked());
            }
            finally { CloseAndDelete(path); }
        }

        [Test]
        public void Sync_ModifiedSceneChangedOnDisk_IsRefusedAndKept()
        {
            var path = DiskFolder + "/Dirty.unity";
            var scene = OpenFromDisk(path);
            try
            {
                scene.GetRootGameObjects()[0].name = "Unsaved";
                EditorSceneManager.MarkSceneDirty(scene);
                WriteScene(path, "AfterOutsideEdit");

                var refusal = OpenFileSync.Sync(out var reloaded);
                StringAssert.Contains("SCENE_CHANGED_ON_DISK", refusal);
                // The test runner's scene is open too, and save_scene only reaches the active one.
                StringAssert.Contains("set_active_scene", refusal);

                Assert.IsNull(reloaded);
                Assert.IsTrue(OpenFileSync.Blocked());
                Assert.AreEqual("Unsaved", scene.GetRootGameObjects()[0].name);

                EditorSceneManager.SaveScene(scene);
                Assert.IsNull(OpenFileSync.Sync(out _), "saving over the file settles it");
            }
            finally { CloseAndDelete(path); }
        }

        [Test]
        public void Sync_CleanSceneChangedOnDisk_WaitsForTheUnsavedEditsOfPrefabMode()
        {
            var path = DiskFolder + "/Clean.unity";
            OpenFromDisk(path);
            var source = new GameObject("Staged");
            PrefabUtility.SaveAsPrefabAsset(source, DiskFolder + "/Staged.prefab");
            Object.DestroyImmediate(source);
            var stage = PrefabStageUtility.OpenPrefab(DiskFolder + "/Staged.prefab");
            try
            {
                EditorSceneManager.MarkSceneDirty(stage.scene);
                WriteScene(path, "AfterOutsideEdit");

                var refusal = OpenFileSync.Sync(out var reloaded);

                StringAssert.Contains("PREFAB_STAGE_DIRTY", refusal);
                Assert.IsNull(reloaded);
                Assert.AreEqual(stage, PrefabStageUtility.GetCurrentPrefabStage());

                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
                Assert.IsNull(OpenFileSync.Sync(out reloaded));
                CollectionAssert.AreEqual(new[] { path }, reloaded);
            }
            finally
            {
                if (stage != null) stage.ClearDirtiness();
                StageUtility.GoToMainStage();
                CloseAndDelete(path);
            }
        }

        [Test]
        public void AssetsRefreshMenuItem_IsRefusedWhileAModifiedSceneChangedOnDisk()
        {
            var path = DiskFolder + "/Dirty.unity";
            var scene = OpenFromDisk(path);
            try
            {
                EditorSceneManager.MarkSceneDirty(scene);
                WriteScene(path, "AfterOutsideEdit");

                StringAssert.Contains("SCENE_CHANGED_ON_DISK", MenuItemFunctions.ExecuteMenuItem("assets/refresh") as string);
            }
            finally { CloseAndDelete(path); }
        }

        [Test]
        public void SavingFirst_DoesNotWriteOverAFileChangedOnDisk_UntilTheSceneIsSavedOnPurpose()
        {
            var path = DiskFolder + "/Pulled.unity";
            var scene = OpenFromDisk(path);
            var active = SceneManager.GetActiveScene();
            try
            {
                scene.GetRootGameObjects()[0].name = "Unsaved";
                EditorSceneManager.MarkSceneDirty(scene);
                WriteScene(path, "Pulled");

                StringAssert.Contains("SCENE_CHANGED_ON_DISK", SceneFunctions.UnsavedChangesError(discardUnsaved: false, saveFirst: true));
                StringAssert.Contains("SCENE_CHANGED_ON_DISK", SceneFunctions.CloseScene(path));
                StringAssert.Contains("Pulled", File.ReadAllText(path));
                Assert.IsTrue(scene.isLoaded && scene.isDirty);

                // What the refusal says to do for the editor's version, with several scenes open.
                SceneFunctions.SetActiveScene(path);
                SceneFunctions.SaveScene();

                StringAssert.Contains("Unsaved", File.ReadAllText(path));
                StringAssert.StartsWith("Closed scene", SceneFunctions.CloseScene(path));
            }
            finally
            {
                SceneManager.SetActiveScene(active);
                CloseAndDelete(path);
            }
        }

        [Test]
        public void CloseScene_DiscardingAModifiedSceneChangedOnDisk_KeepsTheFile()
        {
            var path = DiskFolder + "/Pulled.unity";
            var scene = OpenFromDisk(path);
            try
            {
                EditorSceneManager.MarkSceneDirty(scene);
                WriteScene(path, "Pulled");

                StringAssert.StartsWith("Closed scene", SceneFunctions.CloseScene(path, discard_unsaved: true));
                StringAssert.Contains("Pulled", File.ReadAllText(path));
            }
            finally { CloseAndDelete(path); }
        }

        [Test]
        public void Sync_DirtyPrefabStageChangedOnDisk_IsRefused_ButNotAfterItsOwnSave()
        {
            var path = DiskFolder + "/Staged.prefab";
            Directory.CreateDirectory(DiskFolder);
            AssetDatabase.Refresh();
            var source = new GameObject("Staged");
            PrefabUtility.SaveAsPrefabAsset(source, path);
            Object.DestroyImmediate(source);
            var stage = PrefabStageUtility.OpenPrefab(path);
            try
            {
                new GameObject("Kid").transform.SetParent(stage.prefabContentsRoot.transform);
                EditorSceneManager.MarkSceneDirty(stage.scene);
                PrefabFunctions.SavePrefabStage();
                EditorSceneManager.MarkSceneDirty(stage.scene);
                Assert.IsNull(OpenFileSync.Sync(out _));

                File.AppendAllText(path, "\n");

                StringAssert.Contains("PREFAB_STAGE_DIRTY", OpenFileSync.Sync(out _));
            }
            finally
            {
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
                AssetDatabase.DeleteAsset(DiskFolder);
            }
        }

        [Test]
        public void UnsavedChanges_StagedPrefabWhoseFileIsGone_IsNotBlamedOnAWriteFailure()
        {
            var path = DiskFolder + "/Gone.prefab";
            Directory.CreateDirectory(DiskFolder);
            AssetDatabase.Refresh();
            var source = new GameObject("Gone");
            PrefabUtility.SaveAsPrefabAsset(source, path);
            Object.DestroyImmediate(source);
            // Before the stage: opening a scene over a modified stage raises a dialog.
            var other = OpenFromDisk(DiskFolder + "/Other.unity");
            var stage = PrefabStageUtility.OpenPrefab(path);
            try
            {
                EditorSceneManager.MarkSceneDirty(stage.scene);
                File.Delete(path);

                var refusal = SceneFunctions.UnsavedChangesError(discardUnsaved: false, saveFirst: true, stageOnly: true);

                StringAssert.Contains("file is gone", refusal);
                StringAssert.Contains("discard_unsaved", refusal);

                // discard_unsaved would drop the other scene's changes too, so it must not be the advice then.
                EditorSceneManager.MarkSceneDirty(other);
                refusal = SceneFunctions.UnsavedChangesError(discardUnsaved: false, saveFirst: false);
                StringAssert.DoesNotContain("file is gone", refusal);
            }
            finally
            {
                // Unity 6000.3 logs its own NullReferenceException on closing a stage whose file is gone.
                UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
                EditorSceneManager.CloseScene(other, true);
                AssetDatabase.DeleteAsset(DiskFolder);
                UnityEngine.TestTools.LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void CreateNewScene_PathAlreadyOccupied_RefusesWithoutTouchingTheFile()
        {
            var before = new FileInfo(OccupiedPath);
            var length = before.Length;
            var lastWrite = before.LastWriteTimeUtc;

            var result = SceneFunctions.CreateNewScene("Occupied", TestFolder + "/");

            StringAssert.Contains("SCENE_EXISTS", result.ToString());
            var after = new FileInfo(OccupiedPath);
            Assert.AreEqual(length, after.Length);
            Assert.AreEqual(lastWrite, after.LastWriteTimeUtc);
        }

        [Test]
        public void SaveScene_OfAnUnsavedSceneRefusesToOverwriteAFile()
        {
            // Replacing a modified scene raises Unity's save prompt, which blocks the editor loop.
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                if (SceneManager.GetSceneAt(i).isDirty)
                    Assert.Ignore("A loaded scene has unsaved changes.");
            }

            var setup = EditorSceneManager.GetSceneManagerSetup();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                // Without the refusal Unity opens a file picker, which blocks the Editor.
                StringAssert.Contains("SCENE_HAS_NO_PATH", SceneFunctions.SaveScene());
                var result = SceneFunctions.SaveScene(OccupiedPath);

                StringAssert.Contains("SCENE_EXISTS", result);
                Assert.AreEqual("%YAML 1.1\n", File.ReadAllText(OccupiedPath));
            }
            finally
            {
                if (setup.Any(s => s.isLoaded) && setup.All(s => !string.IsNullOrEmpty(s.path)))
                    EditorSceneManager.RestoreSceneManagerSetup(setup);
            }
        }

        [Test]
        public void CreateNewScene_SavePathWithoutTrailingSlash_StaysInsideTheFolder()
        {
            // Plain concatenation turned "Temp/X" + "Occupied.unity" into "Temp/XOccupied.unity",
            // which missed the occupancy check and then failed to save while reporting success.
            StringAssert.Contains("SCENE_EXISTS", SceneFunctions.CreateNewScene("Occupied", TestFolder).ToString());
        }

        [TestCase("a?b", "Assets/")]
        [TestCase("", "Assets/")]
        [TestCase("KwNever", "Temp/__KitWrightSceneTests")]
        [TestCase("KwNever", "Assets/../Temp")]
        [TestCase("KwNever/", "Assets/")]
        [TestCase("KwNever", "Packages/com.kitwright.nope")]
        public void CreateNewScene_APathThatCannotBeSaved_LeavesTheOpenSceneAlone(string name, string folder)
        {
            var open = SceneManager.GetActiveScene();

            // save_first=false: without the fix an unsaved scene stops the call before it is replaced.
            var result = SceneFunctions.CreateNewScene(name, folder, save_first: false);

            StringAssert.Contains("INVALID_PATH", result);
            Assert.AreEqual(open, SceneManager.GetActiveScene());
        }

        [TestCase("Level", "Assets/Scenes/Level.unity")]
        [TestCase("Sub/Level", "Assets/Scenes/Sub/Level.unity")]
        public void CanSaveSceneAt_TakesANameThatAddsFolders(string name, string path)
        {
            Assert.IsTrue(SceneFunctions.CanSaveSceneAt(name, path, Path.GetFullPath(path)));
        }

        // OpenScene throws on such a file, after the open scenes were saved or lost their unsaved changes.
        [Test]
        public void OpenScene_OfAFileThatIsNoSceneIsRefusedFirst()
        {
            StringAssert.Contains("NOT_A_SCENE", SceneFunctions.OpenScene("Packages/manifest.json", save_first: false));
        }

        [Test]
        public void CreateNewScene_UnknownTemplate_IsRefusedBeforeAnySceneIsMade()
        {
            var result = SceneFunctions.CreateNewScene("KwNeverMade", TestFolder, additive: true, template: "fancy");

            StringAssert.Contains("INVALID_PARAM", result);
            Assert.IsFalse(File.Exists(TestFolder + "/KwNeverMade.unity"));
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator StepFrames_TakesOneStepPerEditorUpdate()
        {
            var steps = 0;
            var task = SceneFunctions.StepFrames(3, () => true, () => steps++, default);
            Assert.AreEqual(1, steps, "one step at once, the rest on later updates");

            for (var i = 0; i < 1000 && !task.IsCompleted; i++)
                yield return null;

            Assert.AreEqual(3, steps);
            Assert.AreEqual(3, task.Result);
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator StepFrames_StopsWhenPlayModeEndsOrTheCallIsCancelled()
        {
            var steps = 0;
            var ended = SceneFunctions.StepFrames(5, () => steps < 2, () => steps++, default);
            for (var i = 0; i < 1000 && !ended.IsCompleted; i++)
                yield return null;
            Assert.AreEqual(2, ended.Result);

            using (var cancel = new System.Threading.CancellationTokenSource())
            {
                var cancelled = SceneFunctions.StepFrames(5, () => true, () => { }, cancel.Token);
                cancel.Cancel();
                for (var i = 0; i < 1000 && !cancelled.IsCompleted; i++)
                    yield return null;
                Assert.AreEqual(1, cancelled.Result);
            }
        }

        [Test]
        public void StepFrame_RefusesAFrameCountOutOfRange()
        {
            StringAssert.Contains("INVALID_PARAM", SceneFunctions.StepFrame(0).Result);
            StringAssert.Contains("INVALID_PARAM", SceneFunctions.StepFrame(101).Result);
            StringAssert.Contains("PLAY_MODE_REQUIRED", SceneFunctions.StepFrame(100).Result);
        }
    }
}
