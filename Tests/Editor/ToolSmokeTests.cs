// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.IO;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class ToolSmokeTests
    {
        private const string TempFolder = "Assets/__KitWrightCapabilityTests";

        [Test]
        public void CapabilitySurface_IncludesSafeToolsAndExcludesRiskyGlobalTools()
        {
            ToolRegistry.ScanAssemblies();

            Assert.IsNotNull(ToolRegistry.GetMethod("get_asset_import_settings"));
            Assert.IsNotNull(ToolRegistry.GetMethod("find_references"));
#if KITWRIGHT_PHYSICS
            Assert.IsNotNull(ToolRegistry.GetMethod("physics_raycast"));
#endif
            Assert.IsNotNull(ToolRegistry.GetMethod("get_project_settings"));
            Assert.IsNotNull(ToolRegistry.GetMethod("get_editor_pref"));
            Assert.IsNull(ToolRegistry.GetMethod("dismiss_dialog"));
        }

        [Test]
        public void AssetImportSettings_ValidateWholeRequestBeforeReimport()
        {
            EnsureFolder(TempFolder);
            var assetPath = TempFolder + "/import-test.png";
            var absolutePath = Path.GetFullPath(assetPath);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);

            try
            {
                texture.SetPixels(new[] { Color.red, Color.green, Color.blue, Color.white });
                texture.Apply();
                File.WriteAllBytes(absolutePath, texture.EncodeToPNG());
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);

                var importer = (TextureImporter)AssetImporter.GetAtPath(assetPath);
                Assert.IsNotNull(importer);
                var originalSize = importer.maxTextureSize;

                var invalid = AssetImportFunctions.SetAssetImportSettings(
                    assetPath,
                    "{\"maxTextureSize\":64,\"unknownField\":true}");
                AssertError(invalid, "INVALID_SETTINGS");
                StringAssert.Contains("textureCompression", Newtonsoft.Json.JsonConvert.SerializeObject(invalid),
                    "an unknown field answers with the writable ones");
                StringAssert.Contains("set_texture_as_sprite", Newtonsoft.Json.JsonConvert.SerializeObject(
                    AssetImportFunctions.SetAssetImportSettings(assetPath, "{\"textureType\":\"Sprite\"}")));
                StringAssert.Contains("Uncompressed", Newtonsoft.Json.JsonConvert.SerializeObject(
                    AssetImportFunctions.SetAssetImportSettings(assetPath, "{\"textureCompression\":\"bogus\"}")));
                Assert.AreEqual(originalSize, ((TextureImporter)AssetImporter.GetAtPath(assetPath)).maxTextureSize);

                var valid = AssetImportFunctions.SetAssetImportSettings(
                    assetPath,
                    "{\"maxTextureSize\":64,\"isReadable\":true}");
                AssertSuccess(valid);

                importer = (TextureImporter)AssetImporter.GetAtPath(assetPath);
                Assert.AreEqual(64, importer.maxTextureSize);
                Assert.IsTrue(importer.isReadable);
                AssertSuccess(AssetImportFunctions.GetAssetImportSettings(assetPath));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
                DeleteTempFolder();
            }
        }

        [Test]
        public void MeshPhysicsParticleAndTimelineTools_ExerciseSceneObjects()
        {
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var noDirector = new GameObject("CapabilityNoDirector_" + Guid.NewGuid().ToString("N"));
#if KITWRIGHT_PHYSICS2D
            var collider2DObject = new GameObject("CapabilityCollider2D_" + Guid.NewGuid().ToString("N"));
#endif
#if KITWRIGHT_PARTICLES
            var particleObject = new GameObject("CapabilityParticle_" + Guid.NewGuid().ToString("N"));
#endif

            try
            {
                cube.name = "CapabilityCube_" + Guid.NewGuid().ToString("N");
                AssertSuccess(MeshFunctions.GetMeshInfo(cube.name));

                var parent = new GameObject("KwSmokeMeshParent");
                try
                {
                    cube.transform.SetParent(parent.transform);
                    AssertSuccess(MeshFunctions.GetMeshInfo(parent.name));
                }
                finally
                {
                    cube.transform.SetParent(null);
                    UnityEngine.Object.DestroyImmediate(parent);
                }
#if KITWRIGHT_PHYSICS
                AssertSuccess(PhysicsQueryFunctions.PhysicsRaycast("0,0,-5", "0,0,1", 20f));
                AssertSuccess(PhysicsQueryFunctions.PhysicsOverlap("0,0,0", "box", size: "2,2,2"));
                AssertError(PhysicsQueryFunctions.PhysicsRaycast("NaN,0,0", "0,0,1"), "INVALID_PARAM");
#endif
#if KITWRIGHT_PHYSICS2D
                collider2DObject.transform.position = new Vector3(3f, 4f, 0f);
                collider2DObject.AddComponent<BoxCollider2D>();
                AssertSuccess(PhysicsQueryFunctions.Physics2DOverlapPoint("3,4"));
#endif
#if KITWRIGHT_PARTICLES
                var particle = particleObject.AddComponent<ParticleSystem>();
                AssertSuccess(ParticleFunctions.ParticleControl(particleObject.name, "simulate", 0.1f));
                Assert.That(particle.time, Is.EqualTo(0.1f).Within(0.02f));
                AssertError(ParticleFunctions.ParticleControl(particleObject.name, "simulate", float.NaN), "INVALID_PARAM");
#endif

                AssertError(TimelineFunctions.DirectorEvaluate(noDirector.name), "PLAYABLE_DIRECTOR_NOT_FOUND");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(cube);
                UnityEngine.Object.DestroyImmediate(noDirector);
#if KITWRIGHT_PHYSICS2D
                UnityEngine.Object.DestroyImmediate(collider2DObject);
#endif
#if KITWRIGHT_PARTICLES
                UnityEngine.Object.DestroyImmediate(particleObject);
#endif
                RestoreSceneDirtiness(scene, wasDirty);
            }
        }

        [Test]
        public void ComponentBatchTools_CopyPasteAndAddWithUndoTracking()
        {
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            var source = new GameObject("CapabilitySource_" + Guid.NewGuid().ToString("N"));
            var target = new GameObject("CapabilityTarget_" + Guid.NewGuid().ToString("N"));
            var sourceCollider = source.AddComponent<BoxCollider>();
            var targetCollider = target.AddComponent<BoxCollider>();
            sourceCollider.size = new Vector3(2f, 3f, 4f);

            try
            {
                AssertSuccess(ComponentBatchFunctions.CopyComponent(source.name, "BoxCollider"));
                AssertSuccess(ComponentBatchFunctions.PasteComponentValues(target.name, "BoxCollider"));
                Assert.AreEqual(sourceCollider.size, targetCollider.size);

                AssertSuccess(GameObjectFunctions.AddComponent(target.name, "Rigidbody"));
                Assert.IsNotNull(target.GetComponent<Rigidbody>());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(source);
                UnityEngine.Object.DestroyImmediate(target);
                RestoreSceneDirtiness(scene, wasDirty);
            }
        }

        [Test]
        public void MaterialAndLightingSetters_ValidateBeforeMutationAndReadBack()
        {
            EnsureFolder(TempFolder);
            var materialPath = TempFolder + "/capability.mat";
            var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
            Assert.IsNotNull(shader, "A test shader with a color property is required.");
            var material = new Material(shader);

            var originalAmbientMode = RenderSettings.ambientMode;
            var requestedMode = originalAmbientMode == UnityEngine.Rendering.AmbientMode.Flat ? "Skybox" : "Flat";
            try
            {
                AssetDatabase.CreateAsset(material, materialPath);
                var colorProperty = material.HasProperty("_Color") ? "_Color" : "_BaseColor";
                Assert.IsTrue(material.HasProperty(colorProperty));

                AssertSuccess(UnityCliAssetFunctions.SetMaterialProperties(materialPath, "{\"" + colorProperty + "\":[0.2,0.4,0.6,1]}"));
                AssertSuccess(MaterialFunctions.GetMaterialProperties(materialPath));

                var invalidLighting = LightingFunctions.SetLightingSettings(
                    ambient_mode: requestedMode,
                    fog_color: "not-a-color");
                AssertError(invalidLighting, "INVALID_PARAM");
                Assert.AreEqual(originalAmbientMode, RenderSettings.ambientMode,
                    "An invalid later parameter must not leave ambientMode partially changed.");
                AssertSuccess(LightingFunctions.GetLightingSettings());
            }
            finally
            {
                DeleteTempFolder();
            }
        }

        [UnityTest]
        public IEnumerator FindReferences_FindsPrefabAndHonorsScanLimit()
        {
            EnsureFolder(TempFolder);
            var materialPath = TempFolder + "/referenced.mat";
            var prefabPath = TempFolder + "/referencer.prefab";
            var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
            var material = new Material(shader);
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);

            try
            {
                AssetDatabase.CreateAsset(material, materialPath);
                // Second scannable asset so max_assets_scanned:1 below is guaranteed to
                // truncate even in a project whose Assets/ folder is otherwise empty (CI).
                AssetDatabase.CreateAsset(new Material(shader), TempFolder + "/decoy.mat");
                go.GetComponent<Renderer>().sharedMaterial = material;
                PrefabUtility.SaveAsPrefabAsset(go, prefabPath);
                AssetDatabase.SaveAssets();

                var task = ReferenceFunctions.FindReferences(
                    materialPath,
                    max_results: 20,
                    include_referenced_by: true,
                    max_assets_scanned: 50000,
                    max_scan_seconds: 60,
                    prefer_manual_scan: true);
                while (!task.IsCompleted)
                    yield return null;
                if (task.Exception != null)
                    throw task.Exception;

                AssertSuccess(task.Result);
                var data = GetProperty<object>(task.Result, "data");
                var referencedBy = (IEnumerable)GetProperty<object>(data, "referenced_by");
                var foundPrefab = false;
                foreach (var item in referencedBy)
                {
                    if (string.Equals(item as string, prefabPath, StringComparison.Ordinal))
                        foundPrefab = true;
                }
                Assert.IsTrue(foundPrefab,
                    "Expected reverse dependency scan to find the generated prefab. Result: " +
                    Newtonsoft.Json.JsonConvert.SerializeObject(data));
                AssertSuccess(ReferenceFunctions.FindBrokenReferences("assets", prefabPath));

                // Batch mode has no index ready: the default call must scan, not build one first.
                var defaultTask = ReferenceFunctions.FindReferences(materialPath);
                while (!defaultTask.IsCompleted)
                    yield return null;
                if (UnityEngine.Application.isBatchMode)
                {
                    Assert.AreEqual("manual_scan", GetProperty<string>(GetProperty<object>(defaultTask.Result, "data"), "reverse_scan_method"));
                    Assert.Greater(GetProperty<int>(GetProperty<object>(defaultTask.Result, "data"), "scanned"), 0, "the scan had no time left");
                }

                var limitedTask = ReferenceFunctions.FindReferences(
                    materialPath,
                    include_referenced_by: true,
                    max_assets_scanned: 1,
                    max_scan_seconds: 10,
                    prefer_manual_scan: true);
                while (!limitedTask.IsCompleted)
                    yield return null;
                if (limitedTask.Exception != null)
                    throw limitedTask.Exception;

                AssertSuccess(limitedTask.Result);
                var limitedData = GetProperty<object>(limitedTask.Result, "data");
                Assert.AreEqual(1, GetProperty<int>(limitedData, "scanned"));
                Assert.IsTrue(GetProperty<bool>(limitedData, "referenced_by_truncated"));
                Assert.AreEqual("asset_limit", GetProperty<string>(limitedData, "reverse_scan_stop_reason"));
                StringAssert.Contains("INCOMPLETE", GetProperty<string>(limitedTask.Result, "message"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DeleteTempFolder();
            }
        }

        [Test]
        public void FindBrokenReferences_RefusesScenesAndFoldersAndReadsSubAssets()
        {
            EnsureFolder(TempFolder);
            var mainPath = TempFolder + "/holder.mat";
            var texturePath = TempFolder + "/doomed.asset";
            var gonePath = TempFolder + "/gone.asset";
            try
            {
                AssertError(ReferenceFunctions.FindBrokenReferences("assets", TempFolder), "INVALID_PARAM");
                AssertError(ReferenceFunctions.FindBrokenReferences("assets", TempFolder + "/any.unity"), "INVALID_PARAM");

                var shader = Shader.Find("Sprites/Default");
                var main = new Material(shader);
                AssetDatabase.CreateAsset(main, mainPath);
                var texture = new Texture2D(2, 2);
                AssetDatabase.CreateAsset(texture, texturePath);
                var sub = new Material(shader) { name = "sub", mainTexture = texture };
                AssetDatabase.AddObjectToAsset(sub, main);
                EditorUtility.SetDirty(main);
                AssetDatabase.SaveAssetIfDirty(main);
                AssetDatabase.DeleteAsset(texturePath);
                StringAssert.Contains("::sub", BrokenFindings(mainPath));

                File.WriteAllText(gonePath,
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                    "  m_Script: {fileID: 11500000, guid: 0123456789abcdef0123456789abcdef, type: 3}\n  m_Name: gone\n");
                AssetDatabase.ImportAsset(gonePath, ImportAssetOptions.ForceSynchronousImport);
                StringAssert.Contains("missing_script", BrokenFindings(gonePath));
            }
            finally
            {
                DeleteTempFolder();
            }
        }

        private static string BrokenFindings(string path)
        {
            var result = ReferenceFunctions.FindBrokenReferences("assets", path);
            AssertSuccess(result);
            return Newtonsoft.Json.JsonConvert.SerializeObject(GetProperty<object>(result, "data"));
        }

        [Test]
        public void FindReferences_SeesAPrefabInstanceHeldOnlyByItsTransform()
        {
            EnsureFolder(TempFolder);
            var prefabPath = TempFolder + "/empty.prefab";
            var source = new GameObject("empty");
            GameObject instance = null;
            try
            {
                var prefab = PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);

                // No await on this path, so the task is already complete.
                var result = ReferenceFunctions.FindReferences(prefabPath, include_referenced_by: false).Result;

                AssertSuccess(result);
                var data = GetProperty<object>(result, "data");
                Assert.IsNotEmpty((IEnumerable)GetProperty<object>(data, "referenced_by_scene"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(source);
                if (instance != null) UnityEngine.Object.DestroyImmediate(instance);
                DeleteTempFolder();
            }
        }

        private sealed class ReferenceHolder : ScriptableObject
        {
            [Serializable]
            public class Inner
            {
                public Material material;
            }

            public int[] numbers = new int[4];
            public Inner[] nested = { new Inner() };
            public ExposedReference<Material> exposed;
        }

        [Test]
        public void ReferenceScan_ReachesNestedListsAndExposedReferences()
        {
            var holder = ScriptableObject.CreateInstance<ReferenceHolder>();
            try
            {
                using (var serialized = new SerializedObject(holder))
                {
                    var paths = new System.Collections.Generic.List<string>();
                    foreach (var property in ReferenceFunctions.ObjectReferences(serialized))
                        paths.Add(property.propertyPath);

                    CollectionAssert.Contains(paths, "nested.Array.data[0].material");
                    CollectionAssert.Contains(paths, "exposed.defaultValue");
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(holder);
            }
        }

        [Test]
        public void ProjectAndUndoStateTools_ReturnStructuredSuccess()
        {
            AssertSuccess(ProjectSettingsFunctions.GetProjectSettings());
            AssertSuccess(ProjectSettingsFunctions.GetProjectSettings("PhysicsManager"));
            AssertSuccess(ProjectSettingsFunctions.GetProjectSettings("QualitySettings"));
            AssertSuccess(ProjectSettingsFunctions.GetProjectSettings("PlayerSettings"));
            AssertError(ProjectSettingsFunctions.GetProjectSettings("NopeManager"), "SETTINGS_SINGLETON_NOT_FOUND");
            AssertSuccess(UndoFunctions.GetUndoState());
        }

        private static void AssertSuccess(object result)
        {
            Assert.IsNotNull(result);
            Assert.IsTrue(GetProperty<bool>(result, "success"), result.ToString());
        }

        private static void AssertError(object result, string code)
        {
            Assert.IsNotNull(result);
            Assert.IsFalse(GetProperty<bool>(result, "success"));
            Assert.AreEqual(code, GetProperty<string>(result, "code"));
        }

        private static T GetProperty<T>(object target, string name)
        {
            var property = target.GetType().GetProperty(name);
            Assert.IsNotNull(property, $"Missing property '{name}' on {target.GetType().FullName}.");
            return (T)property.GetValue(target);
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
                return;

            var parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            var name = Path.GetFileName(path);
            if (!AssetDatabase.IsValidFolder(parent))
                EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, name);
        }

        private static void DeleteTempFolder()
        {
            if (AssetDatabase.IsValidFolder(TempFolder))
                AssetDatabase.DeleteAsset(TempFolder);
        }

        private static void RestoreSceneDirtiness(Scene scene, bool wasDirty)
        {
            if (wasDirty || !scene.IsValid())
                return;

            var method = typeof(EditorSceneManager).GetMethod(
                "ClearSceneDirtiness",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            method?.Invoke(null, new object[] { scene });
        }
    }
}
