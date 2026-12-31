// Copyright (C) KitWright. Licensed under MIT.

using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json.Linq;
using UnityEngine.TestTools;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static KitWright.Editor.Tests.ToolCall;

namespace KitWright.Editor.Tests
{
    /// <summary>
    /// The asset tools that write to disk: a folder, a material, a texture, a ScriptableObject, and the
    /// copy/move pair (a move in place is the rename). Every one of them had no test, and they are the tools an agent uses to
    /// build the thing it was asked for - a failure here is a project left half-written, not a query
    /// that returned nothing. Everything is created under one temp folder that the teardown deletes.
    /// </summary>
    public sealed class AssetToolsTests
    {
        private const string Folder = "Assets/__KitWrightAssetToolTests";
        private const string Subject = "KwAssetToolSubject";

        [SetUp]
        public void CreateFolder()
        {
            if (AssetDatabase.IsValidFolder(Folder))
                AssetDatabase.DeleteAsset(Folder);

            Ok("create_folder", "path", Folder);
            Assert.IsTrue(AssetDatabase.IsValidFolder(Folder), "create_folder should have made the folder.");
        }

        [TearDown]
        public void DeleteFolder()
        {
            if (AssetDatabase.IsValidFolder(Folder))
                AssetDatabase.DeleteAsset(Folder);

            var leftover = GameObject.Find(Subject);
            if (leftover != null)
                Object.DestroyImmediate(leftover);
        }

        [Test]
        public void CreateFolderRefusesToLeaveTheProject()
        {
            // The path guard is the one thing here that is a safety property rather than a feature.
            Refused("create_folder", "path", "../__KitWrightOutsideTheProject");
            Refused("create_folder", "path", "C:/__KitWrightOutsideTheProject");
        }

        [Test]
        public void CreateMaterialWritesTheAssetAndAssignItLandsOnTheRenderer()
        {
            var created = Ok("create_material",
                "name", "KwMat", "color", "0.2,0.4,0.6,1", "shader", "Sprites/Default",
                "save_path", Folder + "/");

            var path = Folder + "/KwMat.mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.IsNotNull(material, $"Expected a material at {path}. Tool said: {created}");

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                cube.name = Subject;
                Ok("assign_material", "game_object_name", Subject, "material_path", path);
                Assert.AreEqual(material, cube.GetComponent<Renderer>().sharedMaterial);

                Refused("assign_material", "game_object_name", Subject, "material_path", Folder + "/NotThere.mat");
            }
            finally
            {
                Object.DestroyImmediate(cube);
            }
        }

        [Test]
        public void CopyMoveAndRenameLeaveTheAssetWhereTheySay()
        {
            // Sprites/Default rather than the default Standard: this project is on URP, where
            // Shader.Find("Standard") is not guaranteed to resolve.
            Ok("create_material", "name", "KwSource", "shader", "Sprites/Default", "save_path", Folder + "/");
            var source = Folder + "/KwSource.mat";

            Ok("copy_asset", "source_path", source, "destination_path", Folder + "/KwCopy.mat");
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(Folder + "/KwCopy.mat"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(source), "A copy leaves the original.");

            Ok("create_folder", "path", Folder + "/Sub");
            Ok("move_asset", "source_path", Folder + "/KwCopy.mat", "destination_path", Folder + "/Sub/KwCopy.mat");
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(Folder + "/KwCopy.mat"), "A move is not a copy.");
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(Folder + "/Sub/KwCopy.mat"));

            Ok("move_asset", "source_path", source, "destination_path", Folder + "/KwRenamed.mat");
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(Folder + "/KwRenamed.mat"), "A move in place is a rename.");
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(source));

            Refused("copy_asset", "source_path", Folder + "/NotThere.mat", "destination_path", Folder + "/X.mat");
            Refused("move_asset", "source_path", Folder + "/NotThere.mat", "destination_path", Folder + "/X.mat");
        }

        [Test]
        public void CreateTextureWritesAPngAndCanImportItAsASprite()
        {
            var path = Folder + "/kw_texture.png";
            Ok("create_texture", "path", path, "width", "8", "height", "8", "color", "#ff0000ff");

            Assert.IsTrue(File.Exists(Path.GetFullPath(path)), "The PNG has to be on disk, not only in memory.");
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            Assert.IsNotNull(texture);
            Assert.AreEqual(8, texture.width);

            var spritePath = Folder + "/kw_sprite.png";
            Ok("create_texture", "path", spritePath, "width", "8", "height", "8", "as_sprite", "true");
            var importer = (TextureImporter)AssetImporter.GetAtPath(spritePath);
            Assert.AreEqual(TextureImporterType.Sprite, importer.textureType,
                "as_sprite is what makes the file usable by a uGUI Image.");
        }

        [Test]
        public void CreateAssetMakesAScriptableObjectAndNamesATypeItCannotFind()
        {
            var path = Folder + "/kw_profile.asset";
            var created = Call("create_asset", "type", "VolumeProfile", "path", path);

            if ((bool)created["success"] != true)
                Assert.Ignore($"VolumeProfile is not available in this project: {created}");

            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<ScriptableObject>(path),
                $"Expected an asset at {path}. Tool said: {created}");

            Refused("create_asset", "type", "KwTypeNobodyDeclared", "path", Folder + "/kw_nope.asset");
        }

        [UnityTest]
        public IEnumerator FindReferences_RemembersNoDependencyPastAnAssetChange()
        {
            var texture = Folder + "/texture.asset";
            var user = Folder + "/user.mat";
            AssetDatabase.CreateAsset(new Texture2D(2, 2), texture);
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), user);
            AssetDatabase.SaveAssets();
            var material = AssetDatabase.LoadAssetAtPath<Material>(user);
            void Matches(string after) =>
                CollectionAssert.AreEqual(AssetDatabase.GetDependencies(user, false), ReferenceFunctions.DirectDependencies(user), after);
            // The scan yields, so its task only completes across editor ticks.
            Task<object> scan = null;
            IEnumerator Scan(string target)
            {
                scan = ReferenceFunctions.FindReferences(target, include_scene: false, max_scan_seconds: 60);
                while (!scan.IsCompleted) yield return null;
            }
            string[] Users() => JObject.FromObject(scan.Result)["data"]["referenced_by"].Values<string>().ToArray();

            yield return Scan(texture);
            CollectionAssert.IsEmpty(Users());
            material.mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(texture);
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssetIfDirty(material);
            Matches("SaveAssetIfDirty");
            yield return Scan(texture);
            CollectionAssert.Contains(Users(), user);

            var moved = Folder + "/moved.asset";
            AssetDatabase.MoveAsset(texture, moved);
            Matches("MoveAsset of the dependency");
            CollectionAssert.Contains(ReferenceFunctions.DirectDependencies(user), moved);

            AssetDatabase.DeleteAsset(moved);
            Matches("DeleteAsset of the dependency");

            var first = Folder + "/first.asset";
            var second = Folder + "/second.asset";
            AssetDatabase.CreateAsset(new Texture2D(2, 2), first);
            AssetDatabase.CreateAsset(new Texture2D(2, 2), second);
            material.mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(first);
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssetIfDirty(material);
            yield return Scan(second);
            CollectionAssert.IsEmpty(Users());

            File.WriteAllText(user, File.ReadAllText(user).Replace(AssetDatabase.AssetPathToGUID(first), AssetDatabase.AssetPathToGUID(second)));
            yield return Scan(second);
            CollectionAssert.Contains(Users(), user, "an edit on disk not yet imported");
            Matches("an edit on disk not yet imported");
            AssetDatabase.ImportAsset(user, ImportAssetOptions.ForceSynchronousImport);
            Matches("ImportAsset");
        }

        // The scene scan reads properties only when Unity says the scene uses the target at all.
        [Test]
        public void FindReferences_SeesEverySortOfSceneUse()
        {
            var materialPath = Folder + "/used.mat";
            var meshPath = Folder + "/used.asset";
            var spritePath = Folder + "/used.png";
            var unused = Folder + "/unused.mat";
            var material = new Material(Shader.Find("Sprites/Default"));
            AssetDatabase.CreateAsset(material, materialPath);
            AssetDatabase.CreateAsset(new Material(material), unused);
            var mesh = new Mesh();
            AssetDatabase.CreateAsset(mesh, meshPath);
            File.WriteAllBytes(spritePath, new Texture2D(4, 4).EncodeToPNG());
            AssetDatabase.ImportAsset(spritePath, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(spritePath);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();

            var root = new GameObject("KwSceneUses", typeof(SpriteRenderer), typeof(UnityEngine.UI.Button), typeof(UnityEngine.UI.Image));
            try
            {
                var child = new GameObject("child", typeof(MeshRenderer), typeof(MeshFilter));
                child.transform.SetParent(root.transform);
                child.SetActive(false);
                child.GetComponent<MeshRenderer>().sharedMaterial = material;
                child.GetComponent<MeshFilter>().sharedMesh = mesh;
                root.GetComponent<SpriteRenderer>().sprite = AssetDatabase.LoadAssetAtPath<Sprite>(spritePath);
                UnityEditor.Events.UnityEventTools.AddObjectPersistentListener(root.GetComponent<UnityEngine.UI.Button>().onClick,
                    UnityEngine.Object.DestroyImmediate, mesh);

                string[] Uses(string target) => JObject.FromObject(ReferenceFunctions.FindReferences(target, include_referenced_by: false).Result)
                    ["data"]["referenced_by_scene"].Select(u => $"{u["component"]}.{u["field"]}").ToArray();

                CollectionAssert.AreEquivalent(new[] { "MeshRenderer.m_Materials.Array.data[0]" }, Uses(materialPath));
                CollectionAssert.Contains(Uses(meshPath), "MeshFilter.m_Mesh");
                CollectionAssert.AreEquivalent(new[] { "SpriteRenderer.m_Sprite" }, Uses(spritePath));
                var script = AssetDatabase.GetAssetPath(MonoScript.FromMonoBehaviour(root.GetComponent<UnityEngine.UI.Image>()));
                CollectionAssert.Contains(Uses(script), "Image.m_Script");
                CollectionAssert.IsEmpty(Uses(unused));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        [Test]
        public void FindReferences_SeesAnOverrideOnAVisualEffect()
        {
            var type = System.Type.GetType("UnityEngine.VFX.VisualEffect, UnityEngine.VFXModule");
            if (type == null) Assert.Ignore("The VFX module is switched off in this project.");
            var path = Folder + "/vfx.mat";
            var material = new Material(Shader.Find("Sprites/Default"));
            AssetDatabase.CreateAsset(material, path);
            var go = new GameObject("KwVisualEffect", type);
            try
            {
                using (var so = new SerializedObject(go.GetComponent(type)))
                {
                    var sheet = so.FindProperty("m_PropertySheet.m_NamedObject.m_Array");
                    sheet.arraySize = 1;
                    var entry = sheet.GetArrayElementAtIndex(0);
                    entry.FindPropertyRelative("m_Name").stringValue = "mainTexture";
                    entry.FindPropertyRelative("m_Overridden").boolValue = true;
                    entry.FindPropertyRelative("m_Value").objectReferenceValue = material;
                    so.ApplyModifiedPropertiesWithoutUndo();
                }

                var uses = JObject.FromObject(ReferenceFunctions.FindReferences(path, include_referenced_by: false).Result)
                    ["data"]["referenced_by_scene"].Select(u => $"{u["component"]}.{u["field"]}").ToArray();
                CollectionAssert.AreEquivalent(new[] { "VisualEffect.m_PropertySheet.m_NamedObject.m_Array.Array.data[0].m_Value" }, uses);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void FindReferences_ReadsTheJsonOfABulkyComponentTypeOnlyOnce()
        {
            var go = new GameObject("KwBulky", typeof(LineRenderer));
            try
            {
                var line = go.GetComponent<LineRenderer>();
                var guid = System.Guid.NewGuid().ToString("N");
                bool MayReference() => ReferenceFunctions.MayReference(line, guid, new HashSet<Object>());

                Assert.IsFalse(MayReference());
                line.positionCount = 10000;
                Assert.IsFalse(MayReference(), "the JSON was read, and does not hold the guid");
                Assert.IsTrue(MayReference(), "left to the property walk, which skips the points");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void FindReferences_SeesAPrefabThroughItsSceneInstance()
        {
            var path = Folder + "/used.prefab";
            var source = new GameObject("KwSource", typeof(MeshFilter));
            var prefab = PrefabUtility.SaveAsPrefabAsset(source, path);
            UnityEngine.Object.DestroyImmediate(source);
            var instance = PrefabUtility.InstantiatePrefab(prefab);
            try
            {
                var uses = JObject.FromObject(ReferenceFunctions.FindReferences(path, include_referenced_by: false).Result)
                    ["data"]["referenced_by_scene"].Select(u => $"{u["component"]}.{u["field"]}").ToArray();
                CollectionAssert.Contains(uses, "MeshFilter.m_CorrespondingSourceObject");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        // Unity's index answers with what it last saw, so a test stands in for it with a wrong answer.
        [UnityTest]
        public IEnumerator FindReferences_ScansEvenWhenTheIndexAnswers_AndUsesItOnlyPastTheScanLimit()
        {
            var target = Folder + "/texture.asset";
            var user = Folder + "/user.mat";
            var stale = Folder + "/stale.mat";
            var texture = new Texture2D(2, 2);
            AssetDatabase.CreateAsset(texture, target);
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")) { mainTexture = texture }, user);
            // A project with nothing else in it would be scanned whole within the limit of one asset below.
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), Folder + "/other.mat");
            AssetDatabase.SaveAssets();

            var index = ReferenceFunctions.SearchIndex;
            ReferenceFunctions.SearchIndex = _ => new List<string> { stale };
            try
            {
                var full = ReferenceFunctions.FindReferences(target, include_scene: false, max_scan_seconds: 60);
                while (!full.IsCompleted) yield return null;
                var data = JObject.FromObject(full.Result)["data"];
                CollectionAssert.AreEqual(new[] { user }, data["referenced_by"].Values<string>().ToArray());
                Assert.AreEqual("manual_scan", (string)data["reverse_scan_method"]);

                var cut = ReferenceFunctions.FindReferences(target, include_scene: false, max_assets_scanned: 1);
                while (!cut.IsCompleted) yield return null;
                var answer = JObject.FromObject(cut.Result);
                CollectionAssert.Contains(answer["data"]["from_search_index"].Values<string>().ToArray(), stale);
                CollectionAssert.Contains(answer["data"]["referenced_by"].Values<string>().ToArray(), stale);
                StringAssert.Contains("may be stale", (string)answer["message"]);
                Assert.IsTrue((bool)answer["data"]["truncated"]);
            }
            finally
            {
                ReferenceFunctions.SearchIndex = index;
            }
        }
    }
}
