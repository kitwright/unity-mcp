// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.U2D;

namespace KitWright.Editor.Tests
{
    public sealed class ProfilerFunctionsTests
    {
        [Test]
        public void GetObjectMemory_MissingTargetReturnsStructuredError()
        {
            var result = ProfilerFunctions.GetObjectMemory(string.Empty);

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"TARGET_REQUIRED\"", result);
        }

        [Test]
        public void GetObjectMemory_OfAnAssetCountsItsSubAssets_AndSaysWhatAnAtlasLeavesOut()
        {
            var folder = "Assets/__KwObjectMemory_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folder.Substring("Assets/".Length));
            try
            {
                var main = new Mesh();
                AssetDatabase.CreateAsset(main, folder + "/m.asset");
                var alone = ProfilerFunctions.GetObjectMemory(folder + "/m.asset");
                StringAssert.DoesNotContain("sub-asset", alone);

                var page = new Texture2D(256, 256) { name = "page" };
                AssetDatabase.AddObjectToAsset(page, main);
                AssetDatabase.SaveAssets();
                var total = Profiler.GetRuntimeMemorySizeLong(main) + Profiler.GetRuntimeMemorySizeLong(page);
                StringAssert.Contains("Total (incl. 1 sub-asset(s)): " + ValueConverter.FormatBytes(total),
                    ProfilerFunctions.GetObjectMemory(folder + "/m.asset"));

                AssetDatabase.CreateAsset(new SpriteAtlas(), folder + "/a.spriteatlas");
                StringAssert.Contains("pages are not included", ProfilerFunctions.GetObjectMemory(folder + "/a.spriteatlas"));

                File.WriteAllText(folder + "/s.unity", "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n");
                AssetDatabase.ImportAsset(folder + "/s.unity");
                StringAssert.Contains("Type: SceneAsset", ProfilerFunctions.GetObjectMemory(folder + "/s.unity"));
            }
            finally
            {
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void GetObjectMemory_ReadsAPackagePathAsAnAsset()
        {
            StringAssert.Contains("Type: ", ProfilerFunctions.GetObjectMemory("Packages/com.kitwright.unity.mcp/package.json"));
            StringAssert.Contains("ASSET_NOT_FOUND", ProfilerFunctions.GetObjectMemory("Packages/com.kitwright.unity.mcp/none.png"));
        }

        [Test]
        public void ProfilerTools_ReturnUsableSessionTimingAndMemoryResults()
        {
            var originalProfilerEnabled = Profiler.enabled;
            var objectName = "KitWrightProfilerObject_" + Guid.NewGuid().ToString("N");
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = objectName;

            try
            {
                Assert.That(ProfilerFunctions.ProfilerStart(), Does.Contain("Profiler started"));
                Assert.That(ProfilerFunctions.ProfilerStatus(), Does.Contain("Profiler.enabled"));

                var frameTiming = PerformanceFunctions.GetPerformanceSnapshot(include_scene_counts: false, sample_frames: 5);
                Assert.That(frameTiming, Does.Contain("Frame Timing:"));
                Assert.That(frameTiming, Does.Contain("not measured in Edit Mode"));
                Assert.That(frameTiming, Does.Not.Contain("Approx FPS"));

                var counters = ProfilerFunctions.GetCounters();
                Assert.That(counters, Is.Not.Null);

                var objectMemory = ProfilerFunctions.GetObjectMemory(objectName);
                Assert.That(objectMemory, Does.Contain("Type: GameObject"));
                Assert.That(objectMemory, Does.Contain("Runtime Memory:"));

                var topTextures = ProfilerFunctions.GetTopMemoryObjects(type_name: "Texture2D", top_n: 1);
                Assert.That(topTextures, Does.Contain("Top memory objects: Texture2D"));

                var topAll = ProfilerFunctions.GetTopMemoryObjects(type_name: "All", top_n: 1);
                Assert.That(topAll, Does.Contain("Loaded object memory by type"));

                var badType = ProfilerFunctions.GetTopMemoryObjects(type_name: "DefinitelyNotAUnityObjectType", top_n: 1);
                Assert.That(badType, Does.Contain("Type not found"));
                Assert.That(badType, Does.Contain("\"success\":false").And.Contain("TYPE_NOT_FOUND"));
                Assert.That(ProfilerFunctions.GetObjectMemory("Assets/" + objectName), Does.Contain("ASSET_NOT_FOUND"));
                Assert.That(ProfilerFunctions.GetObjectMemory(objectName + "_missing"), Does.Contain("\"success\":false"));

                // Neither is in the known list, so both resolve through the type search.
                Assert.That(ProfilerFunctions.GetTopMemoryObjects(type_name: "gameobject", top_n: 1),
                    Does.Contain("Top memory objects: GameObject"));
                Assert.That(ProfilerFunctions.GetTopMemoryObjects(type_name: "Object", top_n: 1),
                    Does.Contain("Top memory objects: Object"));
                Assert.That(ProfilerFunctions.GetTopMemoryObjects(type_name: "StringBuilder", top_n: 1),
                    Does.Contain("Type not found"));

                var frameDebuggerDisable = ProfilerFunctions.FrameDebuggerDisable();
                Assert.That(frameDebuggerDisable, Does.Contain("Frame Debugger"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                ProfilerFunctions.ProfilerStop();
                Profiler.enabled = originalProfilerEnabled;
            }
        }

        [Test]
        public void MemorySnapshotTools_CreateListCompareAndCleanUpJsonSnapshots()
        {
            var prefix = "KitWrightProfilerSnapshot_" + Guid.NewGuid().ToString("N");
            var snapshotDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "MemoryCaptures/mcp-snapshots"));

            try
            {
                Assert.That(ProfilerFunctions.MemoryTakeSnapshot(prefix + "_a"), Does.Contain("Snapshot saved:"));
                Assert.That(ProfilerFunctions.MemoryTakeSnapshot(prefix + "_b"), Does.Contain("Snapshot saved:"));

                var files = Directory.GetFiles(snapshotDir, prefix + "*.json")
                    .Select(Path.GetFileName)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();

                Assert.That(files.Length, Is.EqualTo(2));

                var list = ProfilerFunctions.MemoryListSnapshots();
                Assert.That(list, Does.Contain(files[0]));
                Assert.That(list, Does.Contain(files[1]));

                var compare = ProfilerFunctions.MemoryCompareSnapshots(files[0], files[1]);
                Assert.That(compare, Does.Contain("Comparing"));
                Assert.That(compare, Does.Contain("Total Allocated"));

                var missing = ProfilerFunctions.MemoryCompareSnapshots(prefix + "_missing", files[1]);
                Assert.That(missing, Does.Contain("Snapshot not found"));
                Assert.That(missing, Does.Contain("\"success\":false").And.Contain("SNAPSHOT_NOT_FOUND"));
            }
            finally
            {
                if (Directory.Exists(snapshotDir))
                {
                    foreach (var file in Directory.GetFiles(snapshotDir, prefix + "*.json"))
                        File.Delete(file);
                }
            }
        }

        [Test]
        public void GetTopMemoryObjects_CursorContinuesTheRankingInsteadOfRestartingIt()
        {
            var textures = new[] { new Texture2D(4, 4), new Texture2D(8, 8), new Texture2D(16, 16) };
            try
            {
                // Compared against one whole read: two editor textures can share a name and size.
                var whole = RankedLines(ProfilerFunctions.GetTopMemoryObjects(type_name: "Texture2D", top_n: 3));
                Assert.AreEqual(3, whole.Count, "Three textures were just allocated, so three can be ranked.");

                for (var cursor = 0; cursor < 3; cursor++)
                {
                    var page = ProfilerFunctions.GetTopMemoryObjects(
                        type_name: "Texture2D", top_n: 1, cursor: cursor);
                    var lines = RankedLines(page);

                    Assert.AreEqual(1, lines.Count, page);
                    Assert.AreEqual(whole[cursor], lines[0],
                        $"cursor={cursor} did not land on rank {cursor} of the whole read.");
                    StringAssert.Contains($"Showing {cursor + 1}-{cursor + 1} of", page);
                }
            }
            finally
            {
                foreach (var texture in textures)
                    UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        // Rank prefix stripped: it is derived from the cursor separately from the slicing, so
        // leaving it in would let a page of the wrong objects still compare equal.
        private static System.Collections.Generic.List<string> RankedLines(string response) =>
            response.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("[") && line.Contains("] "))
                .Select(line => line.Substring(line.IndexOf("] ", StringComparison.Ordinal) + 2))
                .ToList();
    }
}
