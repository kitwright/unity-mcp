// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Linq;
using KitWright.Editor.Services;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tests
{
    public sealed class PrefabFunctionsTests
    {
        [Test]
        public void PrefabStageTools_SaveDiscardAndProtectDirtyStage()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("Skipping prefab-stage tool test because a Prefab Stage is already open in the interactive editor.");

            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabStageTests";
            var prefabPath = tempFolder + "/Primary_" + suffix + ".prefab";
            var otherPrefabPath = tempFolder + "/Other_" + suffix + ".prefab";
            var savedChildName = "SavedChild_" + suffix;
            var discardedChildName = "DiscardedChild_" + suffix;

            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(prefabPath, "PrimaryRoot_" + suffix);
                CreatePrefabAsset(otherPrefabPath, "OtherRoot_" + suffix);

                Assert.That(Json(PrefabFunctions.OpenPrefabStage(tempFolder + "/Missing.prefab")), Does.Contain("PREFAB_NOT_FOUND"));

                Assert.That(Json(PrefabFunctions.OpenPrefabStage(prefabPath)), Does.Contain("Prefab stage opened"));
                AddChildToCurrentStage(savedChildName);

                Assert.That(Json(PrefabFunctions.OpenPrefabStage(prefabPath)), Does.Contain("Prefab stage already open"));
                Assert.That(CurrentStageRoot().transform.Find(savedChildName), Is.Not.Null);

                Assert.That(Json(PrefabFunctions.OpenPrefabStage(otherPrefabPath)), Does.Contain("ANOTHER_STAGE_DIRTY"));

                Assert.That(Json(PrefabFunctions.SavePrefabStage()), Does.Contain("Prefab stage saved"));
                Assert.That(Json(PrefabFunctions.ClosePrefabStage(save: true)), Does.Contain("Prefab stage closed"));

                var savedPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.That(savedPrefab.transform.Find(savedChildName), Is.Not.Null);

                Assert.That(Json(PrefabFunctions.OpenPrefabStage(prefabPath)), Does.Contain("Prefab stage opened"));
                AddChildToCurrentStage(discardedChildName);
                Assert.That(Json(PrefabFunctions.ClosePrefabStage(save: false)), Does.Contain("edits discarded"));

                savedPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                Assert.That(savedPrefab.transform.Find(savedChildName), Is.Not.Null);
                Assert.That(savedPrefab.transform.Find(discardedChildName), Is.Null);
                Assert.That(Json(PrefabFunctions.SavePrefabStage()), Does.Contain("NO_PREFAB_STAGE_OPEN"));
            }
            finally
            {
                CloseAnyPrefabStageDiscardingChanges();
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void ByPath_InAUiPrefabStage_ResolvesTheReturnedPathAndThePrefabRootedOne()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            var tempFolder = "Assets/__KitWrightMcpUiStagePathTests";
            var prefabPath = tempFolder + "/KwUiStageRoot.prefab";
            var source = new GameObject("KwUiStageRoot", typeof(RectTransform));
            // A CanvasRenderer is what makes Prefab Mode add its canvas above the prefab.
            new GameObject("KwUiStageKid", typeof(RectTransform), typeof(CanvasRenderer)).transform.SetParent(source.transform, false);

            try
            {
                EnsureFolder(tempFolder);
                PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                UnityEngine.Object.DestroyImmediate(source);
                PrefabFunctions.OpenPrefabStage(prefabPath);
                var kid = CurrentStageRoot().transform.GetChild(0).gameObject;
                Assert.IsNotNull(kid.transform.parent.parent, "no environment canvas, the returned path is not the case under test");

                Assert.AreSame(kid, ObjectsHelper.FindObject(ObjectsHelper.GetGameObjectPath(kid), ObjectsHelper.MethodByPath));
                Assert.AreSame(kid, ObjectsHelper.FindObject("KwUiStageRoot/KwUiStageKid", ObjectsHelper.MethodByPath));

                var hierarchy = HierarchyFunctions.GetHierarchy();
                StringAssert.Contains("Prefab Mode: " + prefabPath, hierarchy);
                StringAssert.Contains("KwUiStageKid", hierarchy);
            }
            finally
            {
                if (source != null)
                    UnityEngine.Object.DestroyImmediate(source);
                CloseAnyPrefabStageDiscardingChanges();
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void CreateImage_InAPrefabStage_DoesNotParentIntoTheSceneBehind()
        {
            if (ToolRegistry.GetMethod("create_image") == null)
                Assert.Ignore("uGUI is not installed.");
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            var tempFolder = "Assets/__KitWrightMcpStageParentTests";
            var prefabPath = tempFolder + "/KwStageParent.prefab";
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            var behind = new GameObject("KwBehind_" + Guid.NewGuid().ToString("N"), typeof(Canvas));
            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(prefabPath, "KwStageParent");
                PrefabFunctions.OpenPrefabStage(prefabPath);

                Assert.AreEqual("PARENT_NOT_FOUND", ToolCall.Code("create_image", "name", "KwImage", "parent_name", behind.name));
                Assert.AreEqual(0, behind.transform.childCount);
            }
            finally
            {
                CloseAnyPrefabStageDiscardingChanges();
                UnityEngine.Object.DestroyImmediate(behind);
                if (!wasDirty && scene.IsValid())
                    HierarchyFunctionsTests.ClearSceneDirtiness(scene);
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void FindGameObjects_InAPrefabStage_HidesInactiveOnesButStillSeesThemAsNamesakes()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            var tempFolder = "Assets/__KitWrightMcpStageInactiveTests";
            var prefabPath = tempFolder + "/KwStageInactive.prefab";
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            var name = "KwStageHidden_" + Guid.NewGuid().ToString("N");
            var source = new GameObject("KwStageInactive");
            GameObject namesake = null;
            try
            {
                var hidden = new GameObject(name);
                hidden.transform.SetParent(source.transform);
                hidden.SetActive(false);
                EnsureFolder(tempFolder);
                PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                UnityEngine.Object.DestroyImmediate(source);
                PrefabFunctions.OpenPrefabStage(prefabPath);

                Assert.AreEqual(0, ((JArray)ToolCall.Ok("find_game_objects", "query", name)["data"]).Count);
                Assert.AreEqual(1, ((JArray)ToolCall.Ok("find_game_objects", "query", name, "include_inactive", "true")["data"]).Count);

                namesake = new GameObject(name);
                SceneManager.MoveGameObjectToScene(namesake, scene);
                Assert.AreEqual("AMBIGUOUS_TARGET", ToolCall.Code("delete_game_object", "target", name));
            }
            finally
            {
                CloseAnyPrefabStageDiscardingChanges();
                if (source != null)
                    UnityEngine.Object.DestroyImmediate(source);
                if (namesake != null)
                    UnityEngine.Object.DestroyImmediate(namesake);
                if (!wasDirty && scene.IsValid())
                    HierarchyFunctionsTests.ClearSceneDirtiness(scene);
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void ClosePrefabStage_SavesAnEditThatNeverDirtiedTheStage()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            var tempFolder = "Assets/__KitWrightMcpStageUndirtiedTests";
            var prefabPath = tempFolder + "/KwUndirtied.prefab";
            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(prefabPath, "KwUndirtied");
                PrefabFunctions.OpenPrefabStage(prefabPath);
                CurrentStageRoot().transform.localScale = new Vector3(2f, 2f, 2f);

                Assert.That(Json(PrefabFunctions.ClosePrefabStage()), Does.Contain("asset rewritten"));
                Assert.AreEqual(new Vector3(2f, 2f, 2f),
                    AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).transform.localScale);
            }
            finally
            {
                CloseAnyPrefabStageDiscardingChanges();
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void OpenPrefabStage_SavesTheStageItReplaces()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            var tempFolder = "Assets/__KitWrightMcpStageSwitchTests";
            var firstPath = tempFolder + "/KwFirst.prefab";
            var secondPath = tempFolder + "/KwSecond.prefab";
            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(firstPath, "KwFirst");
                CreatePrefabAsset(secondPath, "KwSecond");
                PrefabFunctions.OpenPrefabStage(firstPath);
                CurrentStageRoot().transform.localScale = new Vector3(2f, 2f, 2f);

                Assert.That(Json(PrefabFunctions.OpenPrefabStage(secondPath)), Does.Contain("asset rewritten: " + firstPath));
                Assert.AreEqual(secondPath, PrefabStageUtility.GetCurrentPrefabStage().assetPath);
                Assert.AreEqual(new Vector3(2f, 2f, 2f),
                    AssetDatabase.LoadAssetAtPath<GameObject>(firstPath).transform.localScale);
            }
            finally
            {
                CloseAnyPrefabStageDiscardingChanges();
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void ClosePrefabStage_OnAnUntouchedPackagePrefab_ClosesWithoutWritingIt()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            var path = AssetDatabase.FindAssets("t:Prefab", new[] { "Packages" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .FirstOrDefault(p => AssetDatabase.LoadAssetAtPath<GameObject>(p) is { } asset
                                     && PrefabUtility.IsPartOfImmutablePrefab(asset));
            if (path == null)
                Assert.Ignore("No package in this project ships a read-only prefab.");

            try
            {
                PrefabFunctions.OpenPrefabStage(path);
                PrefabStageUtility.GetCurrentPrefabStage().ClearDirtiness();

                Assert.That(Json(PrefabFunctions.ClosePrefabStage()), Does.Contain("read-only prefab, nothing written"));
                Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            }
            finally
            {
                CloseAnyPrefabStageDiscardingChanges();
            }
        }

        [Test]
        public void CreatePrefabVariant_ProducesVariantOfBase()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabVariantTests";
            var basePath = tempFolder + "/Base_" + suffix + ".prefab";
            var variantPath = tempFolder + "/Variant_" + suffix + ".prefab";

            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(basePath, "BaseRoot_" + suffix);

                var result = PrefabFunctions.CreatePrefabVariant(basePath, variantPath);
                Assert.That(Json(result), Does.Contain("Created prefab variant"));

                var variant = AssetDatabase.LoadAssetAtPath<GameObject>(variantPath);
                Assert.That(variant, Is.Not.Null);
                Assert.AreEqual(PrefabAssetType.Variant, PrefabUtility.GetPrefabAssetType(variant));
            }
            finally
            {
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void CreatePrefab_TakesAPrefabPathAsTheFile_AndWontReplaceItUnlessAsked()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabOverwriteTests";
            var path = tempFolder + "/Made_" + suffix + ".prefab";
            var source = new GameObject("Source_" + suffix);

            try
            {
                EnsureFolder(tempFolder);

                Assert.That(Json(PrefabFunctions.CreatePrefab(source.name, path)), Does.Contain("Created prefab at " + path));
                Assert.IsTrue(File.Exists(Path.Combine(ApplicationPaths.ProjectRoot, path)),
                    "a save_path ending in .prefab is the file; it used to become a folder holding it");

                Assert.That(Json(PrefabFunctions.CreatePrefab(source.name, path)), Does.Contain("PREFAB_EXISTS"));
                Assert.That(Json(PrefabFunctions.CreatePrefab(source.name, path, overwrite: true)), Does.Contain("Created prefab"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(source);
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void CreatePrefab_OnAPrefabInstance_SaysItMadeAVariant()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabInstanceTests";
            var basePath = tempFolder + "/Base_" + suffix + ".prefab";
            GameObject instance = null;

            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(basePath, "BaseRoot_" + suffix);
                instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(basePath));

                var reply = Json(PrefabFunctions.CreatePrefab(instance.name, tempFolder + "/Derived_" + suffix + ".prefab"));

                Assert.That(reply, Does.Contain("Variant of " + basePath));
            }
            finally
            {
                if (instance != null)
                    UnityEngine.Object.DestroyImmediate(instance);
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void CreatePrefabVariant_RefusesTheBaseItselfAndAnExistingPrefabUnlessAsked()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabVariantExistsTests";
            var basePath = tempFolder + "/Base_" + suffix + ".prefab";
            var variantPath = tempFolder + "/Variant_" + suffix + ".prefab";

            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(basePath, "BaseRoot_" + suffix);

                Assert.That(Json(PrefabFunctions.CreatePrefabVariant(basePath, basePath)), Does.Contain("INVALID_PATH"));
                Assert.That(Json(PrefabFunctions.CreatePrefabVariant(basePath, variantPath)), Does.Contain("Created prefab variant"));
                Assert.That(Json(PrefabFunctions.CreatePrefabVariant(basePath, variantPath)), Does.Contain("PREFAB_EXISTS"));
                Assert.That(Json(PrefabFunctions.CreatePrefabVariant(basePath, variantPath, overwrite: true)), Does.Contain("Created prefab variant"));
            }
            finally
            {
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void UnpackPrefab_ReadsTheModeWithoutCaseAndRefusesAnUnknownOne()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabUnpackTests";
            var basePath = tempFolder + "/Base_" + suffix + ".prefab";
            GameObject instance = null;

            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(basePath, "BaseRoot_" + suffix);
                instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(basePath));

                Assert.That(Json(PrefabFunctions.UnpackPrefab(instance.name, "banana")), Does.Contain("INVALID_PARAM"));
                Assert.IsTrue(PrefabUtility.IsPartOfAnyPrefab(instance), "a refused mode must not unpack anything");

                Assert.That(Json(PrefabFunctions.UnpackPrefab(instance.name, "Outermost")), Does.Contain("(outermost)"));
            }
            finally
            {
                if (instance != null)
                    UnityEngine.Object.DestroyImmediate(instance);
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void CreatePrefabVariant_InvalidPathRejected()
        {
            Assert.That(Json(PrefabFunctions.CreatePrefabVariant(null, "Assets/x.prefab")), Does.Contain("INVALID_ARGUMENT"));
        }

        // A real base, so an unchecked path would get as far as the folder creation this pins.
        [Test]
        public void CreatePrefabVariant_RefusesAPathThatLeavesAssetsBeforeMakingAFolder()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabVariantEscapeTests";
            var basePath = tempFolder + "/Base_" + suffix + ".prefab";
            var escape = "KitWrightEscape_" + suffix;
            var traversed = Path.GetFullPath(Path.Combine(ApplicationPaths.ProjectRoot, "..", escape));
            var absolute = Path.Combine(Path.GetTempPath(), escape);

            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(basePath, "BaseRoot_" + suffix);

                foreach (var (variantPath, folder) in new[]
                         {
                             ("Assets/../../" + escape + "/Variant.prefab", traversed),
                             (absolute + "/Variant.prefab", absolute),
                         })
                {
                    Assert.That(Json(PrefabFunctions.CreatePrefabVariant(basePath, variantPath)), Does.Contain("INVALID_PATH"), variantPath);
                    Assert.IsFalse(Directory.Exists(folder), "create_prefab_variant made " + folder + " before refusing.");
                }
            }
            finally
            {
                foreach (var folder in new[] { traversed, absolute })
                    if (Directory.Exists(folder))
                        Directory.Delete(folder, true);
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void CreatePrefabVariant_MissingBaseRejected()
        {
            Assert.That(
                Json(PrefabFunctions.CreatePrefabVariant("Assets/__nope__/Missing.prefab", "Assets/__nope__/V.prefab")),
                Does.Contain("PREFAB_NOT_FOUND"));
        }

        [Test]
        public void GetPrefabVariantInfo_ReportsVariant()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var tempFolder = "Assets/__KitWrightMcpPrefabVariantInfoTests";
            var basePath = tempFolder + "/Base_" + suffix + ".prefab";
            var variantPath = tempFolder + "/Variant_" + suffix + ".prefab";

            try
            {
                EnsureFolder(tempFolder);
                CreatePrefabAsset(basePath, "BaseRoot_" + suffix);
                PrefabFunctions.CreatePrefabVariant(basePath, variantPath);

                var info = PrefabFunctions.GetPrefabVariantInfo(variantPath);
                var success = info.GetType().GetProperty("success")?.GetValue(info);
                Assert.AreEqual(true, success);
            }
            finally
            {
                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        private static string Json(object result) => JsonConvert.SerializeObject(result);

        private static void CreatePrefabAsset(string path, string rootName)
        {
            var root = new GameObject(rootName);
            try
            {
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                Assert.That(prefab, Is.Not.Null);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static GameObject CurrentStageRoot()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.That(stage, Is.Not.Null);
            return stage.prefabContentsRoot;
        }

        private static void AddChildToCurrentStage(string childName)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.That(stage, Is.Not.Null);

            var child = new GameObject(childName);
            SceneManager.MoveGameObjectToScene(child, stage.scene);
            child.transform.SetParent(stage.prefabContentsRoot.transform, false);
            EditorSceneManager.MarkSceneDirty(stage.scene);
        }

        private static void CloseAnyPrefabStageDiscardingChanges()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null)
                return;

            stage.ClearDirtiness();
            StageUtility.GoToMainStage();
        }

        private static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder))
                return;

            var parent = Path.GetDirectoryName(folder)?.Replace('\\', '/');
            var name = Path.GetFileName(folder);
            if (string.IsNullOrEmpty(parent))
                throw new InvalidOperationException("Temporary test folder must be under Assets.");

            if (!AssetDatabase.IsValidFolder(parent))
                EnsureFolder(parent);

            AssetDatabase.CreateFolder(parent, name);
        }

        [Test]
        public void ADirtyPrefabStage_IsRefusedOrHandled_NeverLeftToUnitysDialog()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            const string folder = "Assets/__KitWrightDirtyStageTests";
            const string prefabPath = folder + "/Open.prefab";
            const string otherPath = folder + "/Other.prefab";
            const string scenePath = folder + "/Extra.unity";

            try
            {
                EnsureFolder(folder);
                CreatePrefabAsset(prefabPath, "Open");
                CreatePrefabAsset(otherPath, "Other");
                Assert.IsTrue(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), scenePath, true));

                PrefabFunctions.OpenPrefabStage(prefabPath);
                AddChildToCurrentStage("KwUnsaved");

                var refused = new[]
                {
                    AssetFunctions.DeleteAsset(prefabPath),
                    AssetFunctions.DeleteAsset(folder),
                    AssetFunctions.MoveAsset(prefabPath, folder + "/Moved.prefab"),
                    AssetFunctions.CopyAsset(otherPath, prefabPath, overwrite: true),
                    Json(PrefabFunctions.CreatePrefabVariant(otherPath, prefabPath, overwrite: true)),
                    Json(PrefabFunctions.CreatePrefab("KwUnsaved", prefabPath, overwrite: true)),
                    Json(FileFunctions.WriteFile(prefabPath, "x", CodeFunctions.ComputeSha256(System.IO.File.ReadAllText(prefabPath)))),
                    Json(EditorUtilityFunctions.ImportAsset(System.IO.Path.GetFullPath(otherPath), prefabPath, confirm: true))
                };
                foreach (var answer in refused)
                    Assert.That(answer, Does.Contain("PREFAB_STAGE_DIRTY"));

                var unsaved = SceneFunctions.OpenScene(scenePath, additive: true, save_first: false);
                Assert.That(unsaved, Does.Contain("SCENE_HAS_UNSAVED_CHANGES").And.Contain(prefabPath));
                Assert.IsTrue(PrefabStageUtility.GetCurrentPrefabStage().scene.isDirty);

                Assert.IsNull(SceneFunctions.UnsavedChangesError(false, true, stageOnly: true));
                Assert.IsFalse(PrefabStageUtility.GetCurrentPrefabStage().scene.isDirty);
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).transform.Find("KwUnsaved"));

                AddChildToCurrentStage("KwDropped");
                Assert.IsNull(SceneFunctions.UnsavedChangesError(true, true, stageOnly: true));
                Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).transform.Find("KwDropped"));
            }
            finally
            {
                CloseAnyPrefabStageDiscardingChanges();
                AssetDatabase.DeleteAsset(folder);
            }
        }

        // A reference written straight to a field is an override only once it is recorded; without that, redo drops it.
        [Test]
        public void AssignedReferencesOnAPrefabInstanceSurviveUndoAndRedo()
        {
            const string folder = "Assets/__KwOverrideRedoTests";
            const string name = "KwOverrideRoot";
            GameObject instance = null;
            var donor = new GameObject("KwOverrideDonor");
            try
            {
                EnsureFolder(folder);
                var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
                AssetDatabase.CreateAsset(material, folder + "/KwMaterial.mat");

                var root = new GameObject(name, typeof(MeshRenderer), typeof(LODGroup));
                new GameObject("KwSource").transform.SetParent(root.transform);
#if KITWRIGHT_ANIMATION
                root.AddComponent<Animator>();
                root.AddComponent<UnityEngine.Animations.ParentConstraint>();
                var controller = UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPath(folder + "/KwController.controller");
#endif
#if KITWRIGHT_AUDIO
                root.AddComponent<AudioSource>();
                var clip = AudioClip.Create("KwClip", 80, 1, 8000, false);
                AssetDatabase.CreateAsset(clip, folder + "/KwClip.asset");
                var otherClip = AudioClip.Create("KwOtherClip", 80, 1, 8000, false);
                AssetDatabase.CreateAsset(otherClip, folder + "/KwOtherClip.asset");
#endif
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, folder + "/" + name + ".prefab");
                UnityEngine.Object.DestroyImmediate(root);
                instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);

                var renderer = instance.GetComponent<MeshRenderer>();
                // sharedMaterial has no serialized property of that name, so it goes through the reflection write.
                var other = new Material(material);
                AssetDatabase.CreateAsset(other, folder + "/KwOther.mat");
                UndoRedoKeeps(() => renderer.sharedMaterial == other,
                    "set_component_properties", "target", name, "component", "MeshRenderer",
                    "properties", "{\"sharedMaterial\":{\"assetPath\":\"" + folder + "/KwOther.mat\"}}");
                // Back to no override, or the next call on the same field passes on this one's.
                Undo.PerformUndo();
                UndoRedoKeeps(() => renderer.sharedMaterial == material,
                    "assign_material", "game_object_name", name, "material_path", folder + "/KwMaterial.mat");

                var lods = instance.GetComponent<LODGroup>();
                UndoRedoKeeps(() => lods.GetLODs().SelectMany(l => l.renderers).Any(r => r == renderer),
                    "create_lod_group", "target", name, "levels", "2");
#if KITWRIGHT_ANIMATION
                var animator = instance.GetComponent<Animator>();
                UndoRedoKeeps(() => animator.runtimeAnimatorController == controller,
                    "assign_animator", "game_object_name", name, "controller_path", folder + "/KwController.controller");

                var constraint = instance.GetComponent<UnityEngine.Animations.ParentConstraint>();
                UndoRedoKeeps(() => constraint.sourceCount == 1 && constraint.GetSource(0).sourceTransform != null,
                    "add_constraint", "target", name, "type", "parent", "source", name + "/KwSource");
#endif
#if KITWRIGHT_AUDIO
                var audio = instance.GetComponent<AudioSource>();
                UndoRedoKeeps(() => audio.clip == clip, "add_audio_source", "target", name, "clip", folder + "/KwClip.asset");
                Undo.PerformUndo();

                donor.AddComponent<AudioSource>().clip = otherClip;
                ToolCall.Ok("copy_component", "source_target", donor.name, "component_type", "AudioSource");
                UndoRedoKeeps(() => audio.clip == otherClip, "paste_component_values", "targets", name, "component_type", "AudioSource");
#endif
            }
            finally
            {
                if (instance != null) UnityEngine.Object.DestroyImmediate(instance);
                UnityEngine.Object.DestroyImmediate(donor);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        private static void UndoRedoKeeps(Func<bool> applied, string tool, params string[] pairs)
        {
            Undo.IncrementCurrentGroup();
            ToolCall.Ok(tool, pairs);
            Assert.IsTrue(applied(), tool);
            Undo.IncrementCurrentGroup();
            Undo.PerformUndo();
            Assert.IsFalse(applied(), tool + ": undo left it");
            Undo.PerformRedo();
            Assert.IsTrue(applied(), tool + ": redo lost it");
        }
    }
}
