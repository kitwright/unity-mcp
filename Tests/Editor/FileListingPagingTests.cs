// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using UnityEditor;

namespace KitWright.Editor.Tests
{
    public sealed class FileListingPagingTests
    {
        private const string FolderName = "__KitWrightFileListingPagingTests";
        private string _folder;

        [SetUp]
        public void SetUp()
        {
            _folder = "Assets/" + FolderName;
            if (!AssetDatabase.IsValidFolder(_folder))
                AssetDatabase.CreateFolder("Assets", FolderName);

            for (var i = 0; i < 3; i++)
                File.WriteAllText($"{_folder}/paged_{i}.txt", "x");
            AssetDatabase.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
            if (AssetDatabase.IsValidFolder(_folder))
                AssetDatabase.DeleteAsset(_folder);
        }

        [Test]
        public void SearchFiles_PagesJoinIntoTheSameListAsOneWholeRead()
        {
            var whole = Entries(FileFunctions.SearchFiles("paged_*.txt", _folder, max: 50));
            Assert.AreEqual(3, whole.Count, "Setup failed: the three files are not searchable.");

            var first = FileFunctions.SearchFiles("paged_*.txt", _folder, max: 2);
            StringAssert.Contains("Found 3 files.", first);
            StringAssert.Contains("Showing 1-2 of 3; pass cursor=2", first);

            var second = FileFunctions.SearchFiles("paged_*.txt", _folder, max: 2, cursor: 2);
            StringAssert.Contains("end of the list", second);

            CollectionAssert.AreEqual(whole, Entries(first).Concat(Entries(second)).ToList());

            // Pins the contract only, same as find_assets: it does not fail today.
            CollectionAssert.AreEqual(whole.OrderBy(p => p, StringComparer.Ordinal).ToList(), whole,
                "search_files must return paths in a stable order for the cursor to mean anything.");
        }

        [Test]
        public void ListDirectory_PagesTheFilesAndAlwaysKeepsTheSubdirectories()
        {
            AssetDatabase.CreateFolder(_folder, "sub");

            var first = FileFunctions.ListDirectory(_folder, max: 2);
            StringAssert.Contains("Showing 1-2 of 3; pass cursor=2", first);
            StringAssert.Contains("[DIR] sub/", first);

            var second = FileFunctions.ListDirectory(_folder, max: 2, cursor: 2);
            StringAssert.Contains("end of the list", second);
            StringAssert.Contains("paged_2.txt", second);
            Assert.That(second, Does.Not.Contain("paged_0.txt"),
                "Page two repeated page one, so the cursor was ignored.");
        }

        [Test]
        public void SearchFiles_ListsProjectRelativeAssetsWithoutTheirMetaFiles()
        {
            var found = FileFunctions.SearchFiles("paged_*", _folder);

            CollectionAssert.AreEqual(
                Enumerable.Range(0, 3).Select(i => $"{_folder}/paged_{i}.txt").ToList(), Entries(found));
            StringAssert.Contains("Found 3 files.", found);
            Assert.AreEqual(3, Entries(FileFunctions.SearchFiles("*.meta", _folder)).Count,
                "Asking for .meta files by name must still list them.");
        }

        [Test]
        public void SearchFiles_WithoutAWildcard_SaysThatOnlyWholeNamesAreMatched()
        {
            StringAssert.Contains("'*paged*'", FileFunctions.SearchFiles("paged", _folder));
        }

        [Test]
        public void SearchFiles_TakesAFolderInThePatternOnlyThroughThePathCheck()
        {
            Assert.AreEqual(3, Entries(FileFunctions.SearchFiles("**/paged_*.txt", _folder)).Count);
            Assert.AreEqual(3, Entries(FileFunctions.SearchFiles(FolderName + "/paged_*.txt")).Count);
            StringAssert.Contains("INVALID_PARAM", FileFunctions.SearchFiles("*/paged_*.txt", _folder));
            Assert.Catch<ArgumentException>(() => FileFunctions.SearchFiles("../../../*", _folder));
        }

        // A registry package's files are not under Packages/, though every listing names them there.
        [Test]
        public void ReadTools_OpenAPackagesPathOfARegistryPackage()
        {
            const string package = "Packages/com.unity.ext.nunit";
            Assume.That(Directory.Exists(Path.Combine(ApplicationPaths.ProjectRoot, package)), Is.False,
                "The package is embedded here, so there is nothing to map.");
            Assume.That(UnityEditor.PackageManager.PackageInfo.FindForAssetPath(package + "/package.json"), Is.Not.Null);

            var read = Newtonsoft.Json.JsonConvert.SerializeObject(FileFunctions.ReadFile(package + "/package.json"));

            StringAssert.Contains("com.unity.ext.nunit", read);
            StringAssert.DoesNotContain("FILE_NOT_FOUND", read);
            Assert.AreEqual("File exists", FileFunctions.Exists(package + "/package.json"));
            StringAssert.Contains("package.json", FileFunctions.ListDirectory(package));
        }

        [Test]
        public void WriteFile_RefusesAPackagesPathOfARegistryPackage()
        {
            const string package = "Packages/com.unity.ext.nunit";
            var literal = Path.Combine(ApplicationPaths.ProjectRoot, package);
            Assume.That(Directory.Exists(literal), Is.False, "The package is embedded here, so a write lands in it.");
            Assume.That(UnityEditor.PackageManager.PackageInfo.FindForAssetPath(package + "/package.json"), Is.Not.Null);

            try
            {
                StringAssert.Contains("READ_ONLY_PACKAGE", FileFunctions.WriteFile(package + "/__kw.txt", "x"));
                StringAssert.Contains("READ_ONLY_PACKAGE",
                    FileFunctions.WriteFile(package + "/package.json", "x", new string('0', 64)));
                // package.json is not on disk under Packages/, so the script tools cannot find it either.
                StringAssert.Contains("READ_ONLY_PACKAGE", CodeFunctions.PatchScript(package + "/package.json", "a", "b"));
                StringAssert.Contains("READ_ONLY_PACKAGE", CodeFunctions.EditScriptMembers(package + "/package.json", "[]"));
                Assert.IsFalse(Directory.Exists(literal), "A refused write must not create the folder.");
            }
            finally
            {
                if (Directory.Exists(literal)) Directory.Delete(literal, true);
            }
        }

        private static List<string> Entries(string response) =>
            response.Split('\n')
                .Where(line => line.TrimStart().StartsWith("- "))
                .Select(line => line.Trim().Substring(2))
                .ToList();
    }
}
