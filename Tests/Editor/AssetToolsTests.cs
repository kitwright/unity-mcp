// Copyright (C) KitWright. Licensed under MIT.

using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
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
