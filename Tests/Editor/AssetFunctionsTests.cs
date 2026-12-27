// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    public sealed class AssetFunctionsTests
    {
        private const string FolderName = "__KitWrightAssetFunctionsTests";
        private string _folder;

        [SetUp]
        public void SetUp()
        {
            _folder = "Assets/" + FolderName;
            if (!AssetDatabase.IsValidFolder(_folder))
                AssetDatabase.CreateFolder("Assets", FolderName);
        }

        [TearDown]
        public void TearDown()
        {
            if (AssetDatabase.IsValidFolder(_folder))
                AssetDatabase.DeleteAsset(_folder);
        }

        [Test]
        public void DeleteAsset_MovesTheAssetToTheTrashInsteadOfUnlinkingIt()
        {
            var path = _folder + "/Doomed_" + Guid.NewGuid().ToString("N") + ".mat";
            var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
            Assert.IsNotNull(shader, "A test shader is required.");
            AssetDatabase.CreateAsset(new Material(shader), path);
            AssetDatabase.SaveAssets();
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(path), "Setup failed: asset was not created.");

            var result = AssetFunctions.DeleteAsset(path);

            StringAssert.Contains("trash", result);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(path), "Asset is still loadable after delete.");
        }

        [Test]
        public void CreateMaterial_RefusesToReplaceTheMaterialAlreadyAtThatPath()
        {
            var name = "KwMat_" + Guid.NewGuid().ToString("N");
            var path = _folder + "/" + name + ".mat";
            var setup = AssetFunctions.CreateMaterial(name, "1,0,0,1", "Sprites/Default", _folder + "/");
            var created = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.IsNotNull(created, "Setup failed: " + setup);
            created.renderQueue = 3123;
            AssetDatabase.SaveAssets();
            var guid = AssetDatabase.AssetPathToGUID(path);

            var refused = AssetFunctions.CreateMaterial(name, "0,1,0,1", "Sprites/Default", _folder + "/");

            // CreateAsset over an existing path rewrites the asset but keeps its GUID, so every
            // reference silently follows the replacement instead of breaking visibly.
            StringAssert.Contains("MATERIAL_EXISTS", refused);
            Assert.AreEqual(3123, AssetDatabase.LoadAssetAtPath<Material>(path).renderQueue);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));

            AssetFunctions.CreateMaterial(name, "0,1,0,1", "Sprites/Default", _folder + "/", overwrite: true);
            Assert.AreNotEqual(3123, AssetDatabase.LoadAssetAtPath<Material>(path).renderQueue,
                "overwrite=true still has to replace it.");
        }

        // A file pulled from version control before the Editor refreshes, or one left in conflict, loads as no
        // Material and is still the user's.
        [Test]
        public void CreateMaterial_RefusesToReplaceAFileUnityHasNotLoaded()
        {
            var name = "KwUnimported_" + Guid.NewGuid().ToString("N");
            var path = _folder + "/" + name + ".mat";
            const string theirs = "<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> other\n";
            File.WriteAllText(path, theirs);

            var refused = AssetFunctions.CreateMaterial(name, "0,1,0,1", "Sprites/Default", _folder);

            StringAssert.Contains("MATERIAL_EXISTS", refused);
            Assert.AreEqual(theirs, File.ReadAllText(path));
        }

        [Test]
        public void CreateMaterial_TakesASavePathWithNoTrailingSlash()
        {
            var name = "KwMatNoSlash_" + Guid.NewGuid().ToString("N");

            var result = AssetFunctions.CreateMaterial(name, "1,1,1,1", "Sprites/Default", _folder);

            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(_folder + "/" + name + ".mat"),
                "Concatenating the name onto the folder wrote it beside the folder: " + result);
        }

        // The name is half the path written, so validating only the folder leaves a name free to
        // walk out of it.
        [Test]
        public void CreateMaterial_RefusesANameThatWalksOutOfTheSavePath()
        {
            var name = "../../Escaped_" + Guid.NewGuid().ToString("N");

            var result = AssetFunctions.CreateMaterial(name, "1,1,1,1", "Sprites/Default", _folder);

            StringAssert.Contains("INVALID_PATH", result);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(_folder + "/" + name + ".mat"));
        }

        [Test]
        public void DeleteAsset_MovesASpriteAtlasToTheTrashInsteadOfUnlinkingIt()
        {
            var path = _folder + "/Doomed_" + Guid.NewGuid().ToString("N") + ".spriteatlas";
            var created = SpriteAtlasFunctions.CreateSpriteAtlas(path).ToString();
            Assert.IsNotNull(AssetDatabase.LoadMainAssetAtPath(path), "Setup failed: " + created);

            var result = AssetFunctions.DeleteAsset(path);

            StringAssert.Contains("trash", result);
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(path), "Atlas is still loadable after delete.");
        }

        [Test]
        public void DeleteAsset_TrashesAFileWrittenOutsideTheEditorBeforeItWasImported()
        {
            var path = _folder + "/Unimported_" + Guid.NewGuid().ToString("N") + ".txt";
            System.IO.File.WriteAllText(System.IO.Path.GetFullPath(path), "written behind the AssetDatabase's back");

            var result = AssetFunctions.DeleteAsset(path);

            StringAssert.Contains("trash", result);
            Assert.IsFalse(System.IO.File.Exists(System.IO.Path.GetFullPath(path)), result);
        }

        [Test]
        public void FindAssets_FolderScopesTheSearchAndAMissingFolderIsReported()
        {
            var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
            Assert.IsNotNull(shader, "A test shader is required.");
            AssetDatabase.CreateAsset(new Material(shader), _folder + "/KwScoped.mat");
            AssetDatabase.SaveAssets();

            var scoped = PathsIn(AssetFunctions.FindAssets("t:Material", max: 500, folder: _folder));
            CollectionAssert.AreEqual(new[] { _folder + "/KwScoped.mat" }, scoped);

            StringAssert.Contains("FOLDER_NOT_FOUND", AssetFunctions.FindAssets("t:Material", folder: _folder + "/NoSuchFolder"));
        }

        [Test]
        public void DeleteAsset_MissingPathReportsAssetNotFound()
        {
            var result = AssetFunctions.DeleteAsset(_folder + "/NoSuchAsset.mat");

            StringAssert.Contains("ASSET_NOT_FOUND", result);
        }

        [Test]
        public void FindAssets_PagesJoinIntoTheSameListAsOneWholeRead()
        {
            var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
            Assert.IsNotNull(shader, "A test shader is required.");
            var tag = "KitWrightPaged" + Guid.NewGuid().ToString("N").Substring(0, 8);
            for (var i = 0; i < 3; i++)
                AssetDatabase.CreateAsset(new Material(shader), $"{_folder}/{tag}_{i}.mat");
            AssetDatabase.SaveAssets();

            var filter = "t:Material " + tag;
            var whole = PathsIn(AssetFunctions.FindAssets(filter, max: 50));
            Assert.AreEqual(3, whole.Count, "Setup failed: the three materials are not findable.");

            var first = AssetFunctions.FindAssets(filter, max: 2);
            StringAssert.Contains("Found 3 assets.", first);
            StringAssert.Contains("Showing 1-2 of 3; pass cursor=2", first);

            var second = AssetFunctions.FindAssets(filter, max: 2, cursor: 2);
            StringAssert.Contains("end of the list", second);

            var walked = PathsIn(first).Concat(PathsIn(second)).ToList();
            CollectionAssert.AreEqual(whole, walked,
                "Two pages must reproduce the whole list exactly - no gap, no repeat.");

            // Pins the contract only: the API happens to hand back sorted paths here, so removing
            // the OrderBy does not currently fail anything.
            CollectionAssert.AreEqual(whole.OrderBy(p => p, StringComparer.Ordinal).ToList(), whole,
                "find_assets must return paths in a stable order for the cursor to mean anything.");
        }

        [Test]
        public void FindAssets_CursorPastTheEndSaysSoInsteadOfReturningPageOne()
        {
            // A borrowed filter made this depend on what the editor version ships: an empty result
            // answers "no assets found" and never reaches the cursor check.
            var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
            Assert.IsNotNull(shader, "A test shader is required.");
            var tag = "KitWrightPastEnd" + Guid.NewGuid().ToString("N").Substring(0, 8);
            AssetDatabase.CreateAsset(new Material(shader), $"{_folder}/{tag}.mat");
            AssetDatabase.SaveAssets();

            var result = AssetFunctions.FindAssets("t:Material " + tag, max: 1, cursor: 100000);

            StringAssert.Contains("past the end", result);
            Assert.IsFalse(result.Contains("  - "), "A past-the-end cursor must list nothing.");
        }

        [Test]
        public void FindAssets_SaysWhenATypeFilterMayBeMisspelled_AndWhenMaxWasClamped()
        {
            StringAssert.Contains("misspelled", AssetFunctions.FindAssets("t:KwNoSuchTypeAnywhere"));
            Assert.IsFalse(AssetFunctions.FindAssets("KwNoSuchNameAnywhere").Contains("misspelled"),
                "only a t: filter has a type name to get wrong");

            StringAssert.Contains("outside 1-500", AssetFunctions.FindAssets("t:Script", max: 9999));
        }

        [Test]
        public void FindAssets_Folder_LimitsTheSearch_AndRefusesOneThatDoesNotExist()
        {
            StringAssert.Contains("FOLDER_NOT_FOUND", AssetFunctions.FindAssets("t:Script", folder: "Assets/KwNoSuchFolderAnywhere"));

            var paths = PathsIn(AssetFunctions.FindAssets("t:Script ScriptCompilerPipeline", folder: "Packages/com.kitwright.unity.mcp/Editor"));
            Assert.IsTrue(paths.Any(p => p.EndsWith("ScriptCompilerPipeline.cs")), string.Join("\n", paths));
            Assert.IsTrue(paths.All(p => p.StartsWith("Packages/com.kitwright.unity.mcp/Editor/")), string.Join("\n", paths));
        }

        private static List<string> PathsIn(string response) =>
            response.Split('\n')
                .Where(line => line.TrimStart().StartsWith("- "))
                .Select(line => line.Trim().Substring(2))
                .ToList();

        [Test]
        public void CreateFolder_OnDiskButNotImported_IsTakenIn_NotDoubled()
        {
            var outer = _folder + "/MadeOutside";
            System.IO.Directory.CreateDirectory(outer + "/Inner");

            var result = AssetFunctions.CreateFolder(outer + "/Inner");

            StringAssert.Contains("already exists", result);
            Assert.IsTrue(AssetDatabase.IsValidFolder(outer + "/Inner"));
            CollectionAssert.AreEqual(new[] { outer }, AssetDatabase.GetSubFolders(_folder));
            CollectionAssert.AreEqual(new[] { outer + "/Inner" }, AssetDatabase.GetSubFolders(outer));
        }

        [Test]
        public void NameLimit_CountsBytesWhereTheFileSystemDoes()
        {
            var accented = new string('\u1EC7', 100);

            Assert.IsFalse(AssetFunctions.IsNameTooLong(accented, countsBytes: false));
            Assert.IsTrue(AssetFunctions.IsNameTooLong(accented, countsBytes: true));
            Assert.IsFalse(AssetFunctions.IsNameTooLong(new string('a', 250), countsBytes: true));
            Assert.IsTrue(AssetFunctions.IsNameTooLong(new string('a', 251), countsBytes: false));
        }

        [Test]
        public void TextWritingTools_RefuseANameTooLongForTheFileSystem()
        {
            var name = _folder + "/" + new string('a', 260);

            StringAssert.Contains("INVALID_PATH", FileFunctions.WriteFile(name + ".txt", "x"));
            StringAssert.Contains("INVALID_PATH", AssemblyDefinitionFunctions.CreateAssemblyDef(name + ".asmdef").ToString());
            StringAssert.Contains("250", ShaderFunctions.CreateShader(new string('a', 260), _folder).ToString());
        }

        [Test]
        public void DeleteAsset_OfThePrefabOpenInPrefabMode_ClosesTheStage()
        {
            var path = _folder + "/Staged.prefab";
            var source = new GameObject("Staged");
            PrefabUtility.SaveAsPrefabAsset(source, path);
            UnityEngine.Object.DestroyImmediate(source);
            UnityEditor.SceneManagement.PrefabStageUtility.OpenPrefab(path);
            try
            {
                // Unity on Linux moves the prefab to the trash, but not the folder around it.
                var result = AssetFunctions.DeleteAsset(Application.platform == RuntimePlatform.LinuxEditor ? path : _folder);

                StringAssert.Contains("closed its Prefab Mode", result);
                Assert.IsNull(UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage());
            }
            finally { UnityEditor.SceneManagement.StageUtility.GoToMainStage(); }
        }

        [Test]
        public void FolderTools_StopAtAFileInTheWay_WithoutLeavingAJunkFolder()
        {
            var file = _folder + "/notes.txt";
            System.IO.File.WriteAllText(file, "x");
            System.IO.File.WriteAllText(_folder + "/other.txt", "x");
            AssetDatabase.ImportAsset(file);
            AssetDatabase.ImportAsset(_folder + "/other.txt");

            StringAssert.Contains("FILE_IN_THE_WAY", AssetFunctions.CreateFolder(file));
            StringAssert.Contains("FILE_IN_THE_WAY", AssetFunctions.CreateFolder(file + "/Sub"));
            StringAssert.Contains("FILE_IN_THE_WAY", AssetFunctions.MoveAsset(_folder + "/other.txt", file + "/other.txt"));
            StringAssert.Contains("FILE_IN_THE_WAY", SceneFunctions.CreateNewScene("S", file + "/", additive: true));
            Assert.IsEmpty(AssetDatabase.GetSubFolders(_folder));
        }

        [Test]
        public void ANameOver250Characters_IsRefusedBeforeUnitySeesIt()
        {
            var longName = new string('d', 251);
            Assert.IsFalse(AssetFunctions.TryNormalizeAssetPath($"{_folder}/{longName}", out _));
            Assert.IsFalse(AssetFunctions.TryNormalizeAssetPath($"{_folder}/{longName}/a.txt", out _));
            Assert.IsTrue(AssetFunctions.TryNormalizeAssetPath($"{_folder}/{new string('d', 250)}", out _));
        }

        [Test]
        public void ALongNewName_IsRefused_ByTheToolsThatDoNotNormalizeTheirPath()
        {
            var longPath = $"{_folder}/{new string('d', 260)}.prefab";
            var go = new GameObject("KwLongName");
            try
            {
                var source = _folder + "/Source.prefab";
                PrefabUtility.SaveAsPrefabAsset(go, source);

                StringAssert.Contains("250", Newtonsoft.Json.JsonConvert.SerializeObject(PrefabFunctions.CreatePrefab(go.name, longPath)));
                StringAssert.Contains("250", Newtonsoft.Json.JsonConvert.SerializeObject(PrefabFunctions.CreatePrefabVariant(source, longPath)));
                StringAssert.Contains("250", SceneFunctions.CreateNewScene(new string('d', 260), _folder + "/", additive: true));
                StringAssert.Contains("250", SceneFunctions.SaveScene($"{_folder}/{new string('d', 260)}.unity"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void AFolderSavePathThatNamesTheAsset_IsRefused()
        {
            var material = AssetFunctions.CreateMaterial("Floor", "1,1,1,1", "Sprites/Default", _folder + "/Floor.mat");
            StringAssert.Contains("INVALID_PATH", material);
            StringAssert.Contains("name='Floor'", material);
#if KITWRIGHT_ANIMATION
            StringAssert.Contains("INVALID_PATH", AnimationFunctions.CreateAnimatorController("C", _folder + "/C.controller/"));
#endif
            StringAssert.Contains("INVALID_PATH", SceneFunctions.CreateNewScene("S", _folder + "/S.unity", additive: true));
            Assert.IsEmpty(AssetDatabase.GetSubFolders(_folder));

            AssetDatabase.CreateFolder(_folder, "Kw.Unity");
            Assert.IsNull(AssetFunctions.FileAsFolderError(_folder + "/Kw.Unity/", ".unity"));
        }
    }
}
