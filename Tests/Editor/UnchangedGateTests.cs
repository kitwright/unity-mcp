// Copyright (C) KitWright. Licensed under MIT.

#if UNITY_EDITOR_WIN
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace KitWright.Editor.Tests
{
    public sealed class UnchangedGateTests
    {
        private const string Folder = "Assets/KwUnchangedGateTemp";
        private readonly List<string> _files = new List<string>();

        [SetUp]
        public void SetUp()
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Folder + "/kept.txt", "a");
            UnchangedGate.ForgetLinks();
            _files.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var file in _files)
                File.Delete(file);
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, true);
            File.Delete(Folder + ".meta");
            UnchangedGate.Clock = Stopwatch.GetTimestamp;
            UnchangedGate.ExtraRoots = null;
            UnchangedGate.ForgetLinks();
        }

        // The stamp once the watches are open and the search for links is over.
        internal static long Settled()
        {
            for (var turn = 0; turn < 50; turn++)
            {
                var stamp = UnchangedGate.Stamp();
                if (stamp >= 0 && UnchangedGate.Stamp() == stamp)
                    return stamp;
                UnchangedGate.LinkSearch?.Wait(10000);
            }

            Assert.Ignore("The gate does not open here (compile errors, a link in the project, or not a local NTFS drive).");
            return -1;
        }

        private static void Vouch()
        {
            var stamp = Settled();
            UnchangedGate.VouchScripts(stamp, scanned: true);
            Assert.IsTrue(UnchangedGate.ScriptsVouched(UnchangedGate.Stamp(), scanned: true), "nothing changed yet");
        }

        // Asked for at once: the record has to be there when the change has returned.
        private static void AssertSeen() =>
            Assert.IsFalse(UnchangedGate.ScriptsVouched(UnchangedGate.Stamp(), scanned: true));

        internal static void Run(string commandLine)
        {
            var start = new ProcessStartInfo("cmd.exe", "/c " + commandLine) { UseShellExecute = false, CreateNoWindow = true };
            using (var process = Process.Start(start))
                process.WaitForExit();
        }

        [TestCase("edit")]
        [TestCase("new file")]
        [TestCase("delete")]
        [TestCase("rename over")]
        [TestCase("new folder")]
        [TestCase("time only")]
        [TestCase("package manifest")]
        public void AChangeIsSeenByTheNextLook(string change)
        {
            var file = Folder + "/kept.txt";
            var other = Folder + "/other.txt";
            if (change == "rename over")
                File.WriteAllText(other, "b");
            Vouch();

            switch (change)
            {
                case "edit": File.WriteAllText(file, "b"); break;
                case "new file": File.WriteAllText(other, "b"); break;
                case "delete": File.Delete(file); break;
                case "rename over": File.Replace(other, file, null); break;
                case "new folder": Directory.CreateDirectory(Folder + "/sub"); break;
                case "time only": File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1)); break;
                case "package manifest":
                    // Only its time, and back: nothing for the package manager to resolve.
                    var written = File.GetLastWriteTimeUtc("Packages/manifest.json");
                    File.SetLastWriteTimeUtc("Packages/manifest.json", DateTime.UtcNow);
                    File.SetLastWriteTimeUtc("Packages/manifest.json", written);
                    break;
            }

            AssertSeen();
        }

        [Test]
        public void ACheckThatAChangeRanIntoDoesNotCount()
        {
            var stamp = Settled();
            File.WriteAllText(Folder + "/during.txt", "written while the check ran");
            UnchangedGate.VouchScripts(stamp, scanned: true);

            AssertSeen();
        }

        [Test]
        public void WhatUnityIgnoresChangesNothing()
        {
            Directory.CreateDirectory(Folder + "/Hidden~");
            Vouch();

            File.WriteAllText(Folder + "/Hidden~/a.txt", "a");
            // In the root itself: a file written into a subfolder also reports that folder as modified.
            _files.Add("Assets/.kw-gate-swap");
            _files.Add("Assets/kw-gate-backup.cs~");
            foreach (var file in _files)
                File.WriteAllText(file, "a");

            Assert.IsTrue(UnchangedGate.ScriptsVouched(UnchangedGate.Stamp(), scanned: true));
        }

        [Test]
        public void ARefreshThatFindsNothingLeavesTheGateClosed()
        {
            AssetDatabase.Refresh();
            Vouch();

            AssetDatabase.Refresh();

            Assert.IsTrue(UnchangedGate.ScriptsVouched(UnchangedGate.Stamp(), scanned: true),
                "Unity writes its own file into the watched folders on every refresh");
        }

        [Test]
        public void AnEditInALocalPackageIsSeen()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UnchangedGate).Assembly);
            if (package == null || (package.source != PackageSource.Local && package.source != PackageSource.Embedded))
                Assert.Ignore("This package is not a local one here, and no test writes into the package cache.");
            var file = Path.Combine(package.resolvedPath, "kw-gate-temp.txt");
            _files.Add(file);
            Vouch();

            File.WriteAllText(file, "a");

            AssertSeen();
        }

        [Test]
        public void TooManyChangesToListTakeTheFullPath()
        {
            Vouch();

            var name = Folder + "/" + new string('n', 120);
            for (var i = 0; i < 2000; i++)
                File.WriteAllText(name + i, "");

            Assert.AreEqual(-1, UnchangedGate.Stamp(), "the queue overflowed, so what changed is unknown");
            Assert.IsFalse(UnchangedGate.ScriptsVouched(Settled(), scanned: true), "and it stays unknown after watching again");
        }

        // Unity ignores "pkg~", and so did the outer watch when it was the only one: a package there (manifest "file:x~")
        // or a project there (a package repository with "file:../..") was never seen to change.
        [Test]
        public void AnEditInARootBelowAnotherRootIsSeen()
        {
            var package = Path.GetFullPath(Folder + "/pkg~");
            Directory.CreateDirectory(package);
            File.WriteAllText(package + "/Kept.cs", "a");
            UnchangedGate.ForgetLinks();
            UnchangedGate.ExtraRoots = new[] { package };
            Vouch();

            File.WriteAllText(package + "/Kept.cs", "b");

            AssertSeen();
        }

        [Test]
        public void WhatTheEditorWritesIntoItsOwnFoldersIsNoChangeToARootThatHoldsTheProject()
        {
            var project = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
            var file = Path.Combine(project, "Temp", "kw-gate-temp.txt");
            _files.Add(file);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            UnchangedGate.ExtraRoots = new[] { project };
            Vouch();

            File.WriteAllText(file, "a");

            Assert.IsTrue(UnchangedGate.ScriptsVouched(UnchangedGate.Stamp(), scanned: true));
        }

        [Test]
        public void AJunctionAmongChangesTooManyToListShutsTheGate()
        {
            var target = TempFolder();
            Directory.CreateDirectory(target);
            var link = Path.GetFullPath(Folder + "/link");
            try
            {
                Vouch();
                var name = Folder + "/" + new string('n', 120);
                for (var i = 0; i < 2000; i++)
                    File.WriteAllText(name + i, "");
                Run($"mklink /J \"{link}\" \"{target}\"");

                UnchangedGate.Stamp();
                AssertShutForTheSession();
            }
            finally
            {
                if (Directory.Exists(link))
                    Directory.Delete(link);
                Directory.Delete(target, true);
            }
        }

        // Windows refused the next request, the folder still there: nothing more would ever be reported.
        [Test]
        public void AWatchThatCannotListenShutsTheGate()
        {
            Settled();
            var watches = (List<KitWright.HotReload.Editor.WindowsFolderWatch>)Gate("_watches");
            var filter = typeof(KitWright.HotReload.Editor.WindowsFolderWatch)
                .GetField("filter", BindingFlags.NonPublic | BindingFlags.Instance);
            // Windows takes no request that asks for nothing: the one after the next record fails.
            foreach (var watch in watches)
                filter.SetValue(watch, 0u);
            File.WriteAllText(Folder + "/kept.txt", "b");

            Assert.AreEqual(-1, UnchangedGate.Stamp());
        }

        // A tarball replaced, no reload: what came while nothing watched may be a link.
        [Test]
        public void AJunctionMadeAfterTheWatchesClosedWithoutAReloadShutsTheGate()
        {
            var tarball = Path.GetTempFileName();
            var target = TempFolder();
            Directory.CreateDirectory(target);
            var link = Path.GetFullPath("ProjectSettings/KwGateTempLink");
            try
            {
                Settled();
                ((List<(string, DateTime)>)Gate("_tarballs")).Add((tarball, DateTime.MinValue));
                Assert.AreEqual(-1, UnchangedGate.Stamp(), "the tarball changed");
                Run($"mklink /J \"{link}\" \"{target}\"");
                Assert.IsTrue(Directory.Exists(link), "mklink failed");

                AssertShutForTheSession();
            }
            finally
            {
                if (Directory.Exists(link))
                    Directory.Delete(link);
                Directory.Delete(target);
                File.Delete(tarball);
            }
        }

        private static object Gate(string field) =>
            typeof(UnchangedGate).GetField(field, BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

        [Test]
        public void ACheckThatFailedIsNotOneThatFoundNothing()
        {
            Assert.IsTrue(CompilationFunctions.IsUnchanged(new ScriptChangeState()));
            Assert.IsFalse(CompilationFunctions.IsUnchanged(new ScriptChangeState { AnalysisError = "cannot stat" }));
        }

        private static string TempFolder() =>
            Path.GetFullPath(Path.Combine(Path.GetTempPath(), "kw-gate-" + Guid.NewGuid().ToString("N")));

        internal static void AssertShutForTheSession()
        {
            UnchangedGate.Stamp();
            UnchangedGate.LinkSearch?.Wait(10000);
            Assert.AreEqual(-1, UnchangedGate.Stamp(), "a write below the junction's target would not be reported");
            UnchangedGate.Close();
            Assert.AreEqual(-1, UnchangedGate.Stamp(), "and a domain reload does not forget it");
        }

        [Test]
        public void AJunctionMadeInTheProjectShutsTheGate()
        {
            var target = TempFolder();
            Directory.CreateDirectory(target);
            var link = Path.GetFullPath(Folder + "/link");
            try
            {
                Vouch();
                Run($"mklink /J \"{link}\" \"{target}\"");
                Assert.IsTrue(Directory.Exists(link), "mklink failed");

                AssertShutForTheSession();
            }
            finally
            {
                if (Directory.Exists(link))
                    Directory.Delete(link);
                Directory.Delete(target, true);
            }
        }

        [Test]
        public void AFolderMovedInWithAJunctionInsideShutsTheGate()
        {
            var outside = TempFolder();
            var target = TempFolder();
            Directory.CreateDirectory(Path.Combine(outside, "sub"));
            Directory.CreateDirectory(target);
            var moved = Path.GetFullPath(Folder + "/moved");
            try
            {
                Run($"mklink /J \"{Path.Combine(outside, "sub", "link")}\" \"{target}\"");
                Vouch();
                Directory.Move(outside, moved);

                AssertShutForTheSession();
            }
            finally
            {
                foreach (var folder in new[] { outside, moved })
                {
                    if (Directory.Exists(Path.Combine(folder, "sub", "link")))
                        Directory.Delete(Path.Combine(folder, "sub", "link"));
                    if (folder == outside && Directory.Exists(folder))
                        Directory.Delete(folder, true);
                }

                Directory.Delete(target, true);
            }
        }

        [Test]
        public void TheProjectIsNotLookedThroughAgainAfterAReload()
        {
            Settled();
            UnchangedGate.LastLookedAt = null;

            // What a domain reload does to the watches.
            UnchangedGate.Close();
            Settled();

            Assert.IsNull(UnchangedGate.LastLookedAt);
        }

        [Test]
        public void ANewFolderIsLookedAtByItself()
        {
            Settled();

            Directory.CreateDirectory(Folder + "/new");
            Settled();

            CollectionAssert.AreEqual(new[] { Path.GetFullPath(Folder + "/new") }, UnchangedGate.LastLookedAt);
        }

        [Test]
        public void AProofIsGoodFor30Seconds()
        {
            Vouch();
            var seen = UnchangedGate.RefreshesSeen;
            var stamp = UnchangedGate.Stamp();
            AssetDatabase.Refresh();
            stamp = Settled();
            UnchangedGate.VouchScripts(stamp, scanned: true);
            UnchangedGate.VouchImport(stamp, seen);
            Assert.IsTrue(UnchangedGate.ImportVouched(stamp));
            var now = Stopwatch.GetTimestamp();

            UnchangedGate.Clock = () => now + 31 * Stopwatch.Frequency;

            Assert.IsFalse(UnchangedGate.ScriptsVouched(stamp, scanned: true));
            Assert.IsFalse(UnchangedGate.ScriptsVouched(stamp, scanned: false));
            Assert.IsFalse(UnchangedGate.ImportVouched(stamp));
        }

        [Test]
        public void AForcedRefreshRunsEvenWhenNothingChanged()
        {
            AssetDatabase.Refresh();
            Settled();
            if (EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false).HasPendingScriptChanges)
                Assert.Ignore("Scripts are pending in this project.");

            // Twice: a folder written to a moment ago may be reported only once something lists it.
            Refresh(true);
            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            var forced = Refresh(true);
            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            var plain = Refresh(false);

            Assert.IsTrue(forced.PrimaryRefreshInvoked);
            Assert.IsFalse(plain.PrimaryRefreshInvoked, "the forced one vouched for the import");
            Assert.IsTrue(Refresh(true).PrimaryRefreshInvoked, "forced, so it runs although all of it is vouched for");
        }

        private static EditorRefreshResult Refresh(bool force) => EditorRefreshPipeline.RefreshAndRequestCompilationAsync(
            forceUpdate: force, compileOverPatches: true, stateBefore: ScriptChangeState.Empty).Result;

        [Test]
        public void AMenuItemMovesTheStamp()
        {
            Vouch();
            LogAssert.Expect(LogType.Error, new Regex("ExecuteMenuItem failed"));

            MenuItemFunctions.ExecuteMenuItem("Window/KitWright no such item");

            AssertSeen();
        }

        [UnityTest]
        public IEnumerator ASnippetThatRegistersACustomDependencyMovesTheStamp()
        {
            Vouch();

            var task = ScriptExecutionFunctions.ExecuteCode("// RegisterCustomDependency\nreturn 1;", skip_refresh: true);
            while (!task.IsCompleted)
                yield return null;

            AssertSeen();
        }

        [Test]
        public void AJunctionOrASecondNameCountsAsALink()
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "kw-gate-" + Guid.NewGuid().ToString("N")));
            var other = root + "-other";
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            Directory.CreateDirectory(other);
            try
            {
                var file = Path.Combine(root, "sub", "a.cs");
                File.WriteAllText(file, "a");
                Assert.AreEqual(false, UnchangedGate.HasLinks(new[] { root }));

                Run($"mklink /H \"{Path.Combine(other, "a.cs")}\" \"{file}\"");
                Assert.AreEqual(true, UnchangedGate.HasLinks(new[] { root }), "hard link");
                Assert.AreEqual(true, UnchangedGate.HasLinks(new[] { file }), "hard link, asked about the file");
                File.Delete(Path.Combine(other, "a.cs"));

                Run($"mklink /J \"{Path.Combine(root, "sub", "link")}\" \"{other}\"");
                Assert.AreEqual(true, UnchangedGate.HasLinks(new[] { root }), "junction");
                Directory.Delete(Path.Combine(root, "sub", "link"));
            }
            finally
            {
                Directory.Delete(root, true);
                Directory.Delete(other, true);
            }
        }

        [Test]
        public void ADriveIsJudgedAsDriveInfoJudgesIt()
        {
            foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.IsReady))
                Assert.AreEqual(drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS",
                    UnchangedGate.IsOnLocalNtfs(@"\\?\" + drive.Name), drive.Name);
        }

        [TestCase(@"\\?\UNC\server\share\project")]
        [TestCase(@"\\?\Volume{0b1a}\project")]
        [TestCase(null)]
        public void AShareIsNotWatched(string finalPath) => Assert.IsFalse(UnchangedGate.IsOnLocalNtfs(finalPath));

        [TestCase(1)]
        [TestCase(2)]
        public void ARefreshUnderStartAssetEditingIsNotVouchedFor(int depth)
        {
            var stamp = Settled();
            var seen = UnchangedGate.RefreshesSeen;
            for (var i = 0; i < depth; i++)
                AssetDatabase.StartAssetEditing();
            try
            {
                AssetDatabase.Refresh();
                UnchangedGate.VouchImport(stamp, seen);
                Assert.IsFalse(UnchangedGate.ImportVouched(stamp), "nothing was refreshed");
            }
            finally
            {
                for (var i = 0; i < depth; i++)
                    AssetDatabase.StopAssetEditing();
            }

            AssetDatabase.Refresh();
            stamp = Settled();
            seen = UnchangedGate.RefreshesSeen;
            AssetDatabase.Refresh();
            UnchangedGate.VouchImport(stamp, seen);
            Assert.IsTrue(UnchangedGate.ImportVouched(UnchangedGate.Stamp()), "Unity's own file tells a refresh that ran");
        }

        [Test]
        public void ANewScriptIsReportedRightAfterACleanCheck()
        {
            Settled();
            var first = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            if (first.HasPendingScriptChanges)
                Assert.Ignore("Scripts are pending in this project.");
            // Twice, as above: listing the project's scripts is what brings such a late report.
            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            Assert.IsTrue(UnchangedGate.ScriptsVouched(UnchangedGate.Stamp(), scanned: true));

            var script = Folder + "/KwGateNewScript.cs";
            File.WriteAllText(script, "// new");
            File.SetLastWriteTimeUtc(script, DateTime.UtcNow.AddMinutes(1));

            var state = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            Assert.AreEqual(1, state.UnknownProjectScriptCount);
        }
    }

    // A class of its own: a SetUp runs again after a domain reload, and forgetting what was searched is the thing under test.
    public sealed class UnchangedGateReloadTests
    {
        private static string Target => Path.Combine(Path.GetTempPath(), "kw-gate-reload");

        // Outside Assets: once Unity has imported a link it stops writing its sync file for the rest of the Editor session.
        private static string Link => Path.GetFullPath("ProjectSettings/KwGateTempLink");

        [UnityTest]
        public IEnumerator AJunctionMadeJustBeforeADomainReloadShutsTheGate()
        {
            UnchangedGate.ForgetLinks();
            UnchangedGateTests.Settled();
            MakeLink();

            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            AssertShutAndUnlink();
        }

        [UnityTest]
        public IEnumerator AJunctionMadeWhileNothingWatchedShutsTheGateAfterADomainReload()
        {
            UnchangedGate.ForgetLinks();
            UnchangedGateTests.Settled();
            UnchangedGate.Close();
            MakeLink();

            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            AssertShutAndUnlink();
        }

        private static void MakeLink()
        {
            Directory.CreateDirectory(Target);
            UnchangedGateTests.Run($"mklink /J \"{Link}\" \"{Target}\"");
            Assert.IsTrue(Directory.Exists(Link), "mklink failed");
        }

        // After a reload: the locals of the test are gone.
        private static void AssertShutAndUnlink()
        {
            try
            {
                UnchangedGateTests.AssertShutForTheSession();
            }
            finally
            {
                Directory.Delete(Link);
                Directory.Delete(Target);
                UnchangedGate.ForgetLinks();
            }
        }
    }
}
#endif
