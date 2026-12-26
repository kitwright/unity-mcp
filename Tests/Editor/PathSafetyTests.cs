// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class PathSafetyTests
    {
        [Test]
        public void ResolveProjectPath_RelativeEscape_Throws()
        {
            Assert.Throws<PathOutsideProjectException>(() =>
                PathSafety.ResolveProjectPath("../../../Users/me/.ssh/id_rsa"));
        }

        [Test]
        public void ResolveProjectPath_ABackslashSeparatesFoldersOnEverySystem()
        {
            Assert.AreEqual(PathSafety.ResolveProjectPath("Assets/Sub/a.txt"), PathSafety.ResolveProjectPath("Assets\\Sub\\a.txt"));
            Assert.Throws<PathOutsideProjectException>(() => PathSafety.ResolveProjectPath("..\\escape.txt"));
        }

        [Test]
        public void ResolveProjectPath_AbsoluteOutsideProject_Throws()
        {
            var outside = Path.Combine(Path.GetTempPath(), "kitwright-escape.txt");
            Assert.Throws<PathOutsideProjectException>(() => PathSafety.ResolveProjectPath(outside));
        }

        [Test]
        public void IsInsideDirectory_TellsCaseApartOnlyWhereTheFileSystemDoes()
        {
            var directory = Path.Combine(Path.GetTempPath(), "Project");
            var sibling = Path.Combine(Path.GetTempPath(), "project", "x.cs");

            Assert.AreEqual(UnityEngine.Application.platform != UnityEngine.RuntimePlatform.LinuxEditor,
                PathSafety.IsInsideDirectory(sibling, directory));
        }

        [TestCase("Assets/Foo/Bar.cs", "Assets/Foo/Bar.cs")]
        [TestCase("Assets/A/../B.cs", "Assets/B.cs")]
        [TestCase("Assets/a:/b.txt", "Assets/a:/b.txt")]
        [TestCase("ProjectSettings/ProjectVersion.txt::$DATA", "ProjectSettings/ProjectVersion.txt::$DATA")]
        public void ResolveProjectPath_InsideProject_Resolves(string requested, string expectedRelative)
        {
            Assert.AreEqual(
                Path.GetFullPath(Path.Combine(ApplicationPaths.ProjectRoot, expectedRelative)),
                PathSafety.ResolveProjectPath(requested));
        }

        [TestCase(@"C:\proj\Assets\a:\b.txt")]
        [TestCase(@"C:\proj\ProjectSettings\ProjectVersion.txt::$DATA")]
        [TestCase("/proj/Assets/a:/b.txt")]
        public void ParentOf_AlwaysShortensThePathUntilItEnds(string path)
        {
            var current = path;
            for (var steps = 0; current != null; steps++)
            {
                Assert.Less(steps, 20, "the walk to the root never ended at " + current);
                current = PathSafety.ParentOf(current);
            }
        }

        // Every one of these starts with "Assets/", which is all the write tools used to check.
        [TestCase("Assets/../../outside.png")]
        [TestCase("Assets/../Library/sneak.png")]
        [TestCase("Assets/Textures/../../../escape.png")]
        [TestCase("NotAssets/x.png")]
        [TestCase("")]
        [TestCase(null)]
        public void ResolveAssetPath_LandingOutsideAssets_Throws(string requested)
        {
            Assert.Throws<PathOutsideProjectException>(() => PathSafety.ResolveAssetPath(requested));
        }

        // The junction lives under the project's Temp folder: inside the root, so the path passes the
        // containment check exactly as a link under Assets would, and Unity never imports Temp.
        [Test]
        public void ResolveProjectPath_ThroughAJunction_Throws()
        {
            if (Path.DirectorySeparatorChar != '\\')
                Assert.Ignore("mklink is Windows-only; the reparse-point check itself is not.");

            var target = Path.Combine(Path.GetTempPath(), "kitwright-junction-target-" + Guid.NewGuid().ToString("N"));
            var link = Path.Combine(ApplicationPaths.ProjectRoot, "Temp", "kitwright-junction-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(Path.GetDirectoryName(link));

            if (!TryCreateJunction(link, target))
            {
                Directory.Delete(target, true);
                Assert.Ignore("Could not create a junction on this machine.");
            }

            try
            {
                File.WriteAllText(Path.Combine(target, "secret.txt"), "outside the project");
                var through = "Temp/" + Path.GetFileName(link) + "/secret.txt";

                // Without the check this resolves to a path under the project root and reads the file
                // that actually sits in the system temp directory.
                Assert.Throws<PathOutsideProjectException>(() => PathSafety.ResolveProjectPath(through));
            }
            finally
            {
                try { Directory.Delete(link); } catch { }
                try { Directory.Delete(target, true); } catch { }
            }
        }

        internal static bool TryCreateJunction(string link, string target)
        {
            var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            process.WaitForExit(10000);
            return process.HasExited && process.ExitCode == 0 && Directory.Exists(link);
        }

        [TestCase("Assets/Textures/white.png", "Assets/Textures/white.png")]
        [TestCase("Assets\\Textures\\white.png", "Assets/Textures/white.png")]
        [TestCase("Assets/Textures/../white.png", "Assets/white.png")]
        public void ResolveAssetPath_StayingUnderAssets_Resolves(string requested, string expectedRelative)
        {
            Assert.AreEqual(
                Path.GetFullPath(Path.Combine(ApplicationPaths.ProjectRoot, expectedRelative)),
                PathSafety.ResolveAssetPath(requested));
        }
    }
}
