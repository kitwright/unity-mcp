// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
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

        // find_assets and every listing name a registry package's files under Packages/; they are in Library/PackageCache.
        [Test]
        public void ReadTools_OpenAPackagesPathOfARegistryPackage()
        {
            var package = RegistryPackage();
            var path = package.assetPath + "/package.json";

            var read = Newtonsoft.Json.JsonConvert.SerializeObject(FileFunctions.ReadFile(path));

            StringAssert.Contains(package.name, read);
            StringAssert.DoesNotContain("FILE_NOT_FOUND", read);
            Assert.AreEqual("File exists", FileFunctions.Exists(path));
            StringAssert.Contains("package.json", FileFunctions.ListDirectory(package.assetPath));
            Assert.AreEqual(Path.GetFullPath(Path.Combine(package.resolvedPath, "package.json")), PathSafety.ResolveProjectPath(path));
        }

        // The edit compiled and answered success, then was gone when the Package Manager restored the package.
        [Test]
        public void WriteTools_RefuseARegistryPackagesCachedCopy()
        {
            var package = RegistryPackage();
            var manifest = Path.Combine(package.resolvedPath, "package.json");
            var created = Path.Combine(package.resolvedPath, "__kw.txt");
            var before = File.ReadAllText(manifest);

            try
            {
                foreach (var folder in new[] { package.assetPath, "packages/" + package.name, package.resolvedPath })
                {
                    StringAssert.Contains("READ_ONLY_PACKAGE", FileFunctions.WriteFile(folder + "/__kw.txt", "x"), folder);
                    StringAssert.Contains("READ_ONLY_PACKAGE",
                        FileFunctions.WriteFile(folder + "/package.json", "x", CodeFunctions.ComputeSha256(before)), folder);
                    StringAssert.Contains("READ_ONLY_PACKAGE",
                        CodeFunctions.PatchScript(folder + "/package.json", "\"name\"", "\"nome\""), folder);
                    StringAssert.Contains("READ_ONLY_PACKAGE",
                        CodeFunctions.EditScriptMembers(folder + "/package.json", "[]"), folder);
                }

                Assert.AreEqual(before, File.ReadAllText(manifest));
                Assert.IsFalse(File.Exists(created));
            }
            finally
            {
                File.Delete(created);
            }
        }

        [Test]
        public void AsmdefTools_ReadARegistryPackagesAsmdefAndRefuseToEditIt()
        {
            var path = AssetDatabase.FindAssets("t:AssemblyDefinitionAsset", new[] { "Packages" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .First(p => PathSafety.IsInsideDirectory(Path.GetFullPath(p), PackageCache));
            var before = File.ReadAllText(Path.GetFullPath(path));

            StringAssert.Contains("\"success\":true", Json(AssemblyDefinitionFunctions.GetAssemblyDefInfo(path)));
            foreach (var answer in new[]
                     {
                         AssemblyDefinitionFunctions.AddAssemblyReferences(path, "KwNoSuchAssembly"),
                         AssemblyDefinitionFunctions.RemoveAssemblyReferences(path, "KwNoSuchAssembly"),
                         AssemblyDefinitionFunctions.SetAssemblyPlatforms(path, "Editor"),
                         AssemblyDefinitionFunctions.UpdateAssemblyDefSettings(path, allow_unsafe_code: true)
                     })
                StringAssert.Contains("READ_ONLY_PACKAGE", Json(answer));

            Assert.AreEqual(before, File.ReadAllText(Path.GetFullPath(path)));
        }

        // CI embeds this package in its project; a developer's project has it as a file: package outside the project.
        [Test]
        public void WriteFile_ReachesAnEmbeddedPackageAndNoFolderOutsideTheProject()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FileFunctions).Assembly);
            var path = package.assetPath + "/__kw.txt";
            var file = Path.Combine(package.resolvedPath, "__kw.txt");

            try
            {
                if (package.source != UnityEditor.PackageManager.PackageSource.Embedded)
                {
                    // A Git, registry or tarball install lies in Library/PackageCache, inside the project.
                    if (PathSafety.IsInsideDirectory(package.resolvedPath, PackageCache))
                        StringAssert.Contains("READ_ONLY_PACKAGE", Json(FileFunctions.WriteFile(path, "x")));
                    else
                        Assert.Throws<PathOutsideProjectException>(() => FileFunctions.WriteFile(path, "x"));
                    Assert.IsFalse(File.Exists(file));
                    return;
                }

                StringAssert.StartsWith("Written 1 chars", FileFunctions.WriteFile(path, "x"));
                StringAssert.StartsWith("Patched script", CodeFunctions.PatchScript(path, "x", "y"));
                Assert.AreEqual("y", File.ReadAllText(file));
            }
            finally
            {
                File.Delete(file);
                File.Delete(file + ".meta");
            }
        }

        private static string PackageCache => Path.Combine(ApplicationPaths.ProjectRoot, "Library", "PackageCache");

        private static UnityEditor.PackageManager.PackageInfo RegistryPackage()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/com.unity.ext.nunit");
            Assert.IsTrue(PathSafety.IsInsideDirectory(package.resolvedPath, PackageCache), package.resolvedPath);
            return package;
        }

        private static string Json(object answer) => answer as string ?? Newtonsoft.Json.JsonConvert.SerializeObject(answer);

        private static List<string> Entries(string response) =>
            response.Split('\n')
                .Where(line => line.TrimStart().StartsWith("- "))
                .Select(line => line.Trim().Substring(2))
                .ToList();
    }
}
