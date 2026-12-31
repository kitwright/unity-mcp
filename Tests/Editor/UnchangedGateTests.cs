// Copyright (C) KitWright. Licensed under MIT.

#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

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
            UnchangedGate.Close();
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
            UnchangedGate.Close();
        }

        // The stamp once the watches are open and the search for links is over.
        private static long Settled()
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

        private static void Run(string commandLine)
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

        [Test]
        public void AJunctionInTheProjectKeepsTheGateShut()
        {
            var target = Path.Combine(Path.GetTempPath(), "kw-gate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(target);
            var link = Path.GetFullPath(Folder + "/link");
            try
            {
                Vouch();
                Run($"mklink /J \"{link}\" \"{target}\"");
                Assert.IsTrue(Directory.Exists(link), "mklink failed");

                UnchangedGate.Stamp();
                UnchangedGate.LinkSearch.Wait(10000);
                Assert.AreEqual(-1, UnchangedGate.Stamp(), "a write below the junction's target would not be reported");

                Directory.Delete(link);
                Settled();
            }
            finally
            {
                if (Directory.Exists(link))
                    Directory.Delete(link);
                Directory.Delete(target, true);
            }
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
                Assert.IsFalse(UnchangedGate.HasLinks(new[] { root }));

                Run($"mklink /H \"{Path.Combine(other, "a.cs")}\" \"{file}\"");
                Assert.IsTrue(UnchangedGate.HasLinks(new[] { root }), "hard link");
                File.Delete(Path.Combine(other, "a.cs"));

                Run($"mklink /J \"{Path.Combine(root, "sub", "link")}\" \"{other}\"");
                Assert.IsTrue(UnchangedGate.HasLinks(new[] { root }), "junction");
                Directory.Delete(Path.Combine(root, "sub", "link"));
            }
            finally
            {
                Directory.Delete(root, true);
                Directory.Delete(other, true);
            }
        }

        [TestCase(@"\\?\UNC\server\share\project")]
        [TestCase(@"\\?\Volume{0b1a}\project")]
        [TestCase(null)]
        public void AShareIsNotWatched(string finalPath) => Assert.IsFalse(UnchangedGate.IsOnLocalNtfs(finalPath));

        [Test]
        public void ARefreshUnderStartAssetEditingIsNotVouchedFor()
        {
            var stamp = Settled();
            AssetDatabase.StartAssetEditing();
            try
            {
                UnchangedGate.VouchImport(stamp);
                Assert.IsFalse(UnchangedGate.ImportVouched(stamp), "nothing imports now");
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }

            stamp = Settled();
            UnchangedGate.VouchImport(stamp);
            Assert.IsTrue(UnchangedGate.ImportVouched(UnchangedGate.Stamp()), "and the import that proves it changes nothing watched");
        }

        [Test]
        public void ANewScriptIsReportedRightAfterACleanCheck()
        {
            Settled();
            var first = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            if (first.HasPendingScriptChanges)
                Assert.Ignore("Scripts are pending in this project.");
            Assert.IsTrue(UnchangedGate.ScriptsVouched(UnchangedGate.Stamp(), scanned: true));

            var script = Folder + "/KwGateNewScript.cs";
            File.WriteAllText(script, "// new");
            File.SetLastWriteTimeUtc(script, DateTime.UtcNow.AddMinutes(1));

            var state = EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            Assert.AreEqual(1, state.UnknownProjectScriptCount);
        }
    }
}
#endif
