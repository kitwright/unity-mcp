// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using Unity.Profiling.Memory;

namespace KitWright.Editor.Tests
{
    public sealed class MemorySnapshotFunctionsTests
    {
        [Test]
        public void TheSnapshotHintNamesNoToolThatIsHidden()
        {
            StringAssert.DoesNotContain("memory_open_snapshot_in_profiler", MemorySnapshotFunctions.OpenHint(true));
            StringAssert.Contains("memory_open_snapshot_in_profiler", MemorySnapshotFunctions.OpenHint(false));
        }

        [Test]
        public void TryParseCaptureFlags_DefaultsToManagedAndNativeObjects()
        {
            Assert.IsTrue(MemorySnapshotFunctions.TryParseCaptureFlags(null, out var flags, out var error));

            Assert.IsNull(error);
            Assert.AreEqual(CaptureFlags.ManagedObjects | CaptureFlags.NativeObjects, flags);
        }

        [Test]
        public void TryParseCaptureFlags_AcceptsCommaSeparatedFlags()
        {
            Assert.IsTrue(MemorySnapshotFunctions.TryParseCaptureFlags(
                "ManagedObjects, NativeAllocations",
                out var flags,
                out var error));

            Assert.IsNull(error);
            Assert.IsTrue((flags & CaptureFlags.ManagedObjects) != 0);
            Assert.IsTrue((flags & CaptureFlags.NativeAllocations) != 0);
        }

        [Test]
        public void TryParseCaptureFlags_RejectsUnknownFlag()
        {
            Assert.IsFalse(MemorySnapshotFunctions.TryParseCaptureFlags(
                "ManagedObjects,DefinitelyNotAFlag",
                out _,
                out var error));

            Assert.IsNotNull(error);
        }

        [Test]
        public void TryResolveSnapshotPath_AcceptsExistingRelativeNameWithoutExtension()
        {
            var storageDir = MakeTempStorageDir();
            var expectedPath = Path.Combine(storageDir, "capture.snap");
            Directory.CreateDirectory(storageDir);
            File.WriteAllText(expectedPath, "not a real snapshot");

            Assert.IsTrue(MemorySnapshotFunctions.TryResolveSnapshotPath(
                "capture",
                storageDir,
                out var path,
                out var error));

            Assert.IsNull(error);
            Assert.AreEqual(Path.GetFullPath(expectedPath), path);
        }

        [Test]
        public void TryResolveSnapshotPath_AcceptsExistingAbsoluteSnapPath()
        {
            var storageDir = MakeTempStorageDir();
            var expectedPath = Path.Combine(storageDir, "absolute.snap");
            Directory.CreateDirectory(storageDir);
            File.WriteAllText(expectedPath, "not a real snapshot");

            Assert.IsTrue(MemorySnapshotFunctions.TryResolveSnapshotPath(
                expectedPath,
                storageDir,
                out var path,
                out var error));

            Assert.IsNull(error);
            Assert.AreEqual(Path.GetFullPath(expectedPath), path);
        }

        [Test]
        public void TryResolveSnapshotPath_RejectsEmptySnapshot()
        {
            Assert.IsFalse(MemorySnapshotFunctions.TryResolveSnapshotPath(
                "",
                MakeTempStorageDir(),
                out var path,
                out var error));

            Assert.IsNull(path);
            Assert.IsNotNull(error);
        }

        [Test]
        public void TryResolveSnapshotPath_RejectsTraversalOutsideStorageDirectory()
        {
            Assert.IsFalse(MemorySnapshotFunctions.TryResolveSnapshotPath(
                "../outside.snap",
                MakeTempStorageDir(),
                out var path,
                out var error));

            Assert.IsNull(path);
            Assert.IsNotNull(error);
        }

        [Test]
        public void TryResolveSnapshotPath_RejectsAbsolutePathWithoutSnapExtension()
        {
            var storageDir = MakeTempStorageDir();
            var notSnap = Path.Combine(storageDir, "not-a-snapshot.txt");
            Directory.CreateDirectory(storageDir);
            File.WriteAllText(notSnap, "not a snapshot");

            Assert.IsFalse(MemorySnapshotFunctions.TryResolveSnapshotPath(
                notSnap,
                storageDir,
                out var path,
                out var error));

            Assert.IsNull(path);
            Assert.IsNotNull(error);
        }

        private sealed class PathOnlyCrawler
        {
            public object LoadWithoutLoadingToUI(string path) => path;
        }

        private sealed class CrawlFlagCrawler
        {
            public object LoadWithoutLoadingToUI(string path, bool crawl = false) => path + crawl;
        }

        [Test]
        public void TryCrawl_CallsTheSignatureTheInstalledVersionHas()
        {
            Assert.IsTrue(MemorySnapshotFunctions.TryCrawl(new PathOnlyCrawler(), "a.snap", out var snapshot));
            Assert.AreEqual("a.snap", snapshot);

            Assert.IsTrue(MemorySnapshotFunctions.TryCrawl(new CrawlFlagCrawler(), "a.snap", out snapshot));
            Assert.AreEqual("a.snapTrue", snapshot);
        }

        [Test]
        public void TryCrawl_SaysNoForAVersionWithoutTheMethod()
        {
            Assert.IsFalse(MemorySnapshotFunctions.TryCrawl(new object(), "a.snap", out _));
            Assert.IsFalse(MemorySnapshotFunctions.TryCrawl(null, "a.snap", out _));
        }

        [Test]
        public void CannotCrawl_CallsOnlyAnAbsentPackageNotInstalled()
        {
            StringAssert.Contains("not installed", MemorySnapshotFunctions.CannotCrawl(false));
            StringAssert.DoesNotContain("not installed", MemorySnapshotFunctions.CannotCrawl(true));
            StringAssert.Contains("1.1.6", MemorySnapshotFunctions.CannotCrawl(true));
        }

        private static string MakeTempStorageDir()
        {
            return Path.Combine(Path.GetTempPath(), "KitWrightMcpMemorySnapshotTests", Guid.NewGuid().ToString("N"));
        }
    }
}
