// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using KitWright.Editor.Services;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tests
{
    public sealed class HierarchyFunctionsTests
    {
        [Test]
        public void FindTarget_ResolvesInactiveObjectsByNamePathAndInstanceId()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject firstRoot = null;
            GameObject secondRoot = null;
            GameObject inactiveByName = null;

            try
            {
                firstRoot = new GameObject("FirstRoot_" + suffix);
                secondRoot = new GameObject("SecondRoot_" + suffix);
                var duplicateName = "Duplicate_" + suffix;
                var firstChild = new GameObject(duplicateName);
                var secondChild = new GameObject(duplicateName);
                inactiveByName = new GameObject("Inactive_" + suffix);

                firstChild.transform.SetParent(firstRoot.transform);
                secondChild.transform.SetParent(secondRoot.transform);
                firstChild.SetActive(false);
                inactiveByName.SetActive(false);

                Assert.AreSame(inactiveByName, ObjectsHelper.FindTarget(inactiveByName.name));
                Assert.AreSame(firstChild, ObjectsHelper.FindTarget(firstRoot.name + "/" + duplicateName));
                Assert.AreSame(secondChild, ObjectsHelper.FindTarget(secondRoot.name + "/" + duplicateName));
                Assert.AreSame(firstChild, ObjectsHelper.FindTarget(ObjectIdCodec.GetSerializableId(firstChild)));
            }
            finally
            {
                if (firstRoot != null) UnityEngine.Object.DestroyImmediate(firstRoot);
                if (secondRoot != null) UnityEngine.Object.DestroyImmediate(secondRoot);
                if (inactiveByName != null) UnityEngine.Object.DestroyImmediate(inactiveByName);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void SaveFailedHint_OffersDiscardOnlyForASceneWithoutAPath()
        {
            StringAssert.DoesNotContain("discard_unsaved", SceneFunctions.SaveFailedHint(hasPath: true));
            StringAssert.Contains("discard_unsaved", SceneFunctions.SaveFailedHint(hasPath: false));
        }

        [Test]
        public void GetSceneInfo_CutsChildrenButStillListsEveryRoot()
        {
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            var suffix = Guid.NewGuid().ToString("N");
            var crowded = new GameObject("KwCrowded_" + suffix);
            var last = new GameObject("KwLastRoot_" + suffix);

            try
            {
                for (var i = 0; i < 501; i++)
                    new GameObject("KwCrowd").transform.SetParent(crowded.transform);

                var info = SceneFunctions.GetSceneInfo();

                StringAssert.Contains(last.name, info);
                StringAssert.Contains("more objects not listed; use get_hierarchy", info);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(crowded);
                UnityEngine.Object.DestroyImmediate(last);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void HierarchyAndSceneInfo_IncludeLoadedAdditiveScenes()
        {
            var originalSetup = EditorSceneManager.GetSceneManagerSetup();
            bool canRestoreOriginalSetup = CanRestoreSceneSetup(originalSetup);
            if (!Application.isBatchMode && !canRestoreOriginalSetup)
                Assert.Ignore("Skipping additive-scene test because the interactive editor has unsaved untitled scenes.");
            if (!Application.isBatchMode && AnyLoadedSceneIsDirty())
                Assert.Ignore("Skipping additive-scene test: replacing a modified scene opens Unity's save prompt, " +
                              "and that modal blocks the editor loop the MCP server pumps on.");

            Scene additiveScene = default;

            string suffix = Guid.NewGuid().ToString("N");
            string tempFolder = "Assets/__KitWrightMcpSceneHierarchyTests";
            string activeScenePath = tempFolder + "/Active_" + suffix + ".unity";
            string additiveScenePath = tempFolder + "/Additive_" + suffix + ".unity";
            string activeRootName = "KitWrightActiveRoot_" + suffix;
            string additiveRootName = "KitWrightAdditiveRoot_" + suffix;
            string inactiveRootName = "KitWrightInactiveAdditiveRoot_" + suffix;

            SkipIfAnySceneDirty();

            try
            {
                EnsureFolder(tempFolder);

                var activeScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.IsTrue(EditorSceneManager.SaveScene(activeScene, activeScenePath));
                new GameObject(activeRootName);

                additiveScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Assert.IsTrue(additiveScene.IsValid());
                Assert.IsTrue(EditorSceneManager.SaveScene(additiveScene, additiveScenePath));
                var additiveRoot = new GameObject(additiveRootName);
                SceneManager.MoveGameObjectToScene(additiveRoot, additiveScene);
                var inactiveRoot = new GameObject(inactiveRootName);
                SceneManager.MoveGameObjectToScene(inactiveRoot, additiveScene);
                inactiveRoot.SetActive(false);

                Assert.IsTrue(SceneManager.SetActiveScene(activeScene));

                var hierarchy = HierarchyFunctions.GetHierarchy(
                    depth: 1,
                    include_components: false,
                    include_inactive: true);

                Assert.That(hierarchy, Does.Contain("Scene: " + activeScene.name));
                Assert.That(hierarchy, Does.Contain(activeRootName));
                Assert.That(hierarchy, Does.Contain("Scene: " + additiveScene.name + " (additive)"));
                Assert.That(hierarchy, Does.Contain(additiveRootName));
                Assert.That(hierarchy, Does.Match(inactiveRootName + @" #\S+ \[INACTIVE\]"));

                var rootLookup = HierarchyFunctions.GetHierarchy(
                    root_name: inactiveRootName,
                    depth: 1,
                    include_components: false,
                    include_inactive: true);

                Assert.That(rootLookup, Does.Match(inactiveRootName + @" #\S+ \[INACTIVE\]"));
                Assert.That(rootLookup, Does.Not.Contain("GAME_OBJECT_NOT_FOUND"));

                var sceneInfo = SceneFunctions.GetSceneInfo();
                Assert.That(sceneInfo, Does.Contain("Scene: " + activeScene.name + " (active)"));
                Assert.That(sceneInfo, Does.Contain(activeRootName));
                Assert.That(sceneInfo, Does.Contain("Scene: " + additiveScene.name + " (additive)"));
                Assert.That(sceneInfo, Does.Contain(additiveRootName));
                Assert.That(sceneInfo, Does.Contain(inactiveRootName));
            }
            finally
            {
                SettleDirtyScenes(tempFolder);

                if (canRestoreOriginalSetup)
                {
                    EditorSceneManager.RestoreSceneManagerSetup(originalSetup);
                }
                else if (Application.isBatchMode)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                }

                if (AssetDatabase.IsValidFolder(tempFolder))
                    AssetDatabase.DeleteAsset(tempFolder);
            }
        }

        [Test]
        public void SceneAndSelectionResources_SayWhatTheyLeaveOut()
        {
            var parent = new GameObject("ResourceCap_" + Guid.NewGuid().ToString("N"));
            var selected = Selection.objects;
            try
            {
                var children = new UnityEngine.Object[510];
                for (var i = 0; i < children.Length; i++)
                {
                    var child = new GameObject("c" + i);
                    child.transform.SetParent(parent.transform);
                    children[i] = child;
                }
                Selection.objects = children;

                var context = new EditorContextBuilder(null, null);
                var scene = context.GetActiveSceneSummary();
                Assert.AreEqual(501, scene.Split('\n').Length);
                Assert.That(scene, Does.EndWith("... (truncated)"));
                Assert.That(context.GetSelectionSummary(), Does.StartWith("Selection (510 item(s), the first 5):"));
            }
            finally
            {
                Selection.objects = selected;
                UnityEngine.Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void FindObject_TakesANumericNameAndALeadingSlash_AndSceneInfoMarksHiddenChildren()
        {
            // Past the int range, so it can never be a live instance id.
            var root = new GameObject("9000000001");
            try
            {
                var parent = root.transform;
                for (var i = 0; i < 3; i++)
                {
                    var child = new GameObject("Deep_" + i);
                    child.transform.SetParent(parent);
                    parent = child.transform;
                }

                Assert.AreSame(root, ObjectsHelper.FindObject(root.name));
                Assert.AreSame(root.transform.GetChild(0).gameObject, ObjectsHelper.FindObject("/" + root.name + "/Deep_0"));
                Assert.That(SceneFunctions.GetSceneInfo(), Does.Contain("- Deep_1 (1 children)"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        //  Edge cases: GetHierarchy boundary conditions

        // max_nodes without a resume handle means an agent that hits the cap can only re-ask for
        // a bigger page, paying again for everything it already read. These pin that the cap hands
        // back a place to continue from, and that continuing loses nothing. The fixture is nested
        // on purpose: over a flat scene every paging bug still reassembles correctly.
        [Test]
        public void GetHierarchy_PagesJoinIntoTheSameTreeAsOneWholeRead()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject root = null;

            try
            {
                root = BuildNestedFixture(suffix);
                var rootName = root.name;

                var whole = ObjectLines(HierarchyFunctions.GetHierarchy(rootName, depth: 10, max_nodes: 5000));
                Assert.AreEqual(7, whole.Count, "fixture shape changed; the paging arithmetic below assumes seven nodes");

                var paged = new List<string>();
                var cursor = 0;
                for (var guard = 0; guard < 50; guard++)
                {
                    var page = HierarchyFunctions.GetHierarchy(rootName, depth: 10, max_nodes: 1, cursor: cursor);
                    paged.AddRange(ObjectLines(page));

                    var marker = page.IndexOf("next_cursor=", StringComparison.Ordinal);
                    if (marker < 0)
                        break;

                    cursor = int.Parse(page.Substring(marker + "next_cursor=".Length).Trim());
                }

                CollectionAssert.AreEqual(whole, paged,
                    "one object per page must reassemble into the same walk, in the same order");
            }
            finally
            {
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_TruncatedPageReportsAResumeCursorAndAPageStartingMidTreeNamesItsParent()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject root = null;

            try
            {
                root = BuildNestedFixture(suffix);

                var first = HierarchyFunctions.GetHierarchy(root.name, depth: 10, max_nodes: 1);
                StringAssert.Contains("truncated at max_nodes=1", first);
                StringAssert.Contains("next_cursor=1", first);

                // Node 1 is the first child, so this page opens one level in.
                var second = HierarchyFunctions.GetHierarchy(root.name, depth: 10, max_nodes: 1, cursor: 1);
                StringAssert.Contains("resuming under", second);
                StringAssert.Contains(root.name, second);
            }
            finally
            {
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_CursorPastTheEndSaysSoInsteadOfReturningAnEmptyTree()
        {
            StringAssert.Contains("is past the end", HierarchyFunctions.GetHierarchy(cursor: 100000));
        }

        // Two levels below the root, so a walk that fails to descend while fast-forwarding lands
        // on different nodes than the walk that printed them.
        private static GameObject BuildNestedFixture(string suffix)
        {
            var root = new GameObject("PageRoot_" + suffix);
            var a = new GameObject("A");
            var b = new GameObject("B");
            var c = new GameObject("C");
            a.transform.SetParent(root.transform);
            b.transform.SetParent(root.transform);
            c.transform.SetParent(root.transform);

            var a1 = new GameObject("A1");
            var a2 = new GameObject("A2");
            a1.transform.SetParent(a.transform);
            a2.transform.SetParent(a.transform);

            var b1 = new GameObject("B1");
            b1.transform.SetParent(b.transform);
            return root;
        }

        // The scene header and the resume note are scaffolding, not objects; comparing pages
        // against a whole read only means anything if both sides drop them.
        private static List<string> ObjectLines(string hierarchy)
        {
            var kept = new List<string>();
            foreach (var raw in hierarchy.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.StartsWith("Scene:", StringComparison.Ordinal)) continue;
                if (line.StartsWith("(resuming under", StringComparison.Ordinal)) continue;
                if (line.StartsWith("...", StringComparison.Ordinal)) continue;
                if (line.StartsWith("cursor=", StringComparison.Ordinal)) continue;
                kept.Add(line);
            }
            return kept;
        }

        // An empty open scene has no hierarchy to report, so these tests bring their own object.
        private static string HierarchyOfAProbe(int depth)
        {
            var probe = new GameObject("KwDepthProbe");
            try { return HierarchyFunctions.GetHierarchy(depth: depth); }
            finally { UnityEngine.Object.DestroyImmediate(probe); }
        }

        [Test]
        public void GetHierarchy_DepthZero_ClampedToOneStillReturnsHierarchy()
        {
            // depth=0 gets clamped to 1 by Mathf.Clamp(depth, 1, 10)
            var result = HierarchyOfAProbe(0);

            Assert.IsNotNull(result);
            Assert.IsNotEmpty(result);
            // Should contain Scene header since it's a full hierarchy call
            Assert.That(result, Does.Contain("Scene:"));
        }

        [Test]
        public void GetHierarchy_NegativeDepth_ClampedToOneStillReturnsHierarchy()
        {
            // depth=-1 gets clamped to 1 by Mathf.Clamp(depth, 1, 10)
            var result = HierarchyOfAProbe(-1);

            Assert.IsNotNull(result);
            Assert.IsNotEmpty(result);
            Assert.That(result, Does.Contain("Scene:"));
        }

        [Test]
        public void GetHierarchy_DepthExceedsMax_ClampedToTen()
        {
            // depth=100 gets clamped to 10 by Mathf.Clamp(depth, 1, 10)
            var result = HierarchyOfAProbe(100);

            Assert.IsNotNull(result);
            Assert.IsNotEmpty(result);
            Assert.That(result, Does.Contain("Scene:"));
        }

        [Test]
        public void GetHierarchy_NonexistentRootName_ReturnsGameObjectNotFoundError()
        {
            var result = HierarchyFunctions.GetHierarchy(
                root_name: "NonExistent_Object_" + Guid.NewGuid().ToString("N"));

            StringAssert.Contains("GAME_OBJECT_NOT_FOUND", result);
            StringAssert.Contains("\"success\":false", result);
        }

        [Test]
        public void NotFound_SuggestsNearMissesAndFlagsStaleInstanceIds()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject target = null;

            try
            {
                target = new GameObject("SuggestProbe_" + suffix);

                // Wrong case only: name resolution is case-sensitive, so this reaches the suggester.
                var wrongCase = HierarchyFunctions.GetHierarchy(root_name: "suggestprobe_" + suffix);
                StringAssert.Contains("GAME_OBJECT_NOT_FOUND", wrongCase);
                StringAssert.Contains(target.name, wrongCase);
                StringAssert.Contains("case-sensitive", wrongCase);

                // One transposed character still lands inside the edit-distance budget.
                var typo = ObjectsHelper.SuggestTargets("SuggestPorbe_" + suffix);
                CollectionAssert.Contains(typo, target.name);

                // A stale instance id cannot be name-matched, so it gets its own explanation.
                var staleId = HierarchyFunctions.GetHierarchy(root_name: "-999999");
                StringAssert.Contains("GAME_OBJECT_NOT_FOUND", staleId);
                StringAssert.Contains("domain reload", staleId);
                Assert.IsEmpty(ObjectsHelper.SuggestTargets("-999999"),
                    "A numeric query must not be name-matched against the scene.");

                Assert.AreEqual(0, ObjectsHelper.EditDistance("abc", "abc"));
                Assert.AreEqual(1, ObjectsHelper.EditDistance("abc", "abd"));
                Assert.AreEqual(2, ObjectsHelper.EditDistance("abc", "acb"));
                Assert.AreEqual(3, ObjectsHelper.EditDistance("", "abc"));
            }
            finally
            {
                if (target != null) UnityEngine.Object.DestroyImmediate(target);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void ResolveById_ReportsTheResolvedIdentityAndRefusesOutOfRangeIds()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject target = null;

            try
            {
                target = new GameObject("IdOccupant_" + suffix);
                var collider = target.AddComponent<BoxCollider>();
                var goId = ObjectIdCodec.GetSerializableId(target);
                var componentId = ObjectIdCodec.GetSerializableId(collider);

                // A resolve that succeeds names what it resolved, so acting on the wrong object is
                // visible in the response rather than silent.
                Assert.AreSame(target, ObjectsHelper.FindObject(goId, ObjectsHelper.MethodById));
                Assert.That(HierarchyFunctions.GetHierarchy(root_name: goId, depth: 1, include_components: false),
                    Does.Contain(target.name));

                // The id is live but is not the GameObject asked for: report the current occupant
                // instead of a bare not-found, which is what makes a reassigned id diagnosable.
                var byComponentId = HierarchyFunctions.GetHierarchy(root_name: componentId);
                StringAssert.Contains("GAME_OBJECT_NOT_FOUND", byComponentId);
                StringAssert.Contains("BoxCollider", byComponentId);
                StringAssert.Contains(target.name, byComponentId);

#if !UNITY_6000_3_OR_NEWER
                // Only the int-based id path can truncate: a 64-bit id (YAML fileID, or one cached
                // from another Unity version) must not narrow onto a live object. EntityId is 64-bit,
                // so on 6000.3+ this value is a legitimately unrelated id and asserting it resolves
                // to nothing would only be asserting that Unity has not handed it out yet.
                var truncating = ((long)target.GetInstanceID() + 4294967296L)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                Assert.IsNull(ObjectIdCodec.ToObject(truncating),
                    "An out-of-range id must not resolve to whatever its low 32 bits point at.");
                Assert.IsNull(ObjectsHelper.FindObject(truncating, ObjectsHelper.MethodById));
#endif
            }
            finally
            {
                if (target != null) UnityEngine.Object.DestroyImmediate(target);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

#if UNITY_6000_3_OR_NEWER
        [Test]
        public void IdsForThousandsOfLiveObjectsCompactTheCacheAFewTimesNotOncePerId()
        {
            var objects = new List<TextAsset>();
            try
            {
                for (var i = 0; i < 8000; i++)
                    objects.Add(new TextAsset(string.Empty) { hideFlags = HideFlags.HideAndDontSave });

                var before = ObjectIdCodec.CompactionCount;
                var ids = new List<string>();
                foreach (var o in objects)
                    ids.Add(ObjectIdCodec.GetSerializableId(o));
                foreach (var o in objects)
                    ObjectIdCodec.GetSerializableId(o);

                Assert.LessOrEqual(ObjectIdCodec.CompactionCount - before, 8,
                    "Every new id past 1024 live ones used to walk the whole cache.");
                for (var i = 0; i < objects.Count; i++)
                    Assert.AreSame(objects[i], ObjectIdCodec.ToObject(ids[i]));
            }
            finally
            {
                foreach (var o in objects)
                    UnityEngine.Object.DestroyImmediate(o);
            }
        }
#endif

        [Test]
        public void FindObjectsByTypeUnsorted_PreservesInactiveFilter()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject activeObj = null;
            GameObject inactiveObj = null;

            try
            {
                activeObj = new GameObject("CompatActive_" + suffix);
                inactiveObj = new GameObject("CompatInactive_" + suffix);
                inactiveObj.SetActive(false);

                var included = ObjectsHelper.FindObjectsByTypeUnsorted<Transform>(FindObjectsInactive.Include);
                var excluded = ObjectsHelper.FindObjectsByTypeUnsorted<Transform>(FindObjectsInactive.Exclude);

                Assert.IsTrue(Array.Exists(included, item => item == activeObj.transform));
                Assert.IsTrue(Array.Exists(included, item => item == inactiveObj.transform));
                Assert.IsTrue(Array.Exists(excluded, item => item == activeObj.transform));
                Assert.IsFalse(Array.Exists(excluded, item => item == inactiveObj.transform));
            }
            finally
            {
                if (activeObj != null) UnityEngine.Object.DestroyImmediate(activeObj);
                if (inactiveObj != null) UnityEngine.Object.DestroyImmediate(inactiveObj);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void SerializedObjectReferenceId_TracksAssignedReference()
        {
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject target = null;
            Mesh mesh = null;

            try
            {
                target = new GameObject("SerializedReferenceCompat_" + Guid.NewGuid().ToString("N"));
                var filter = target.AddComponent<MeshFilter>();
                mesh = new Mesh();
                filter.sharedMesh = mesh;

                using (var serializedObject = new SerializedObject(filter))
                {
                    var meshProperty = serializedObject.FindProperty("m_Mesh");
                    Assert.IsNotNull(meshProperty);
                    Assert.IsTrue(ObjectIdCodec.HasSerializedObjectReferenceId(meshProperty));

                    meshProperty.objectReferenceValue = null;
                    serializedObject.ApplyModifiedPropertiesWithoutUndo();
                    Assert.IsFalse(ObjectIdCodec.HasSerializedObjectReferenceId(meshProperty));
                }
            }
            finally
            {
                if (target != null) UnityEngine.Object.DestroyImmediate(target);
                if (mesh != null) UnityEngine.Object.DestroyImmediate(mesh);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_ExcludeInactive_DoesNotShowInactiveObjects()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject activeObj = null;
            GameObject inactiveObj = null;

            try
            {
                activeObj = new GameObject("ActiveTest_" + suffix);
                inactiveObj = new GameObject("InactiveTest_" + suffix);
                inactiveObj.SetActive(false);

                var result = HierarchyFunctions.GetHierarchy(
                    depth: 1,
                    include_components: false,
                    include_inactive: false);

                Assert.That(result, Does.Contain("ActiveTest_" + suffix));
                Assert.That(result, Does.Not.Contain("InactiveTest_" + suffix));
            }
            finally
            {
                if (activeObj != null) UnityEngine.Object.DestroyImmediate(activeObj);
                if (inactiveObj != null) UnityEngine.Object.DestroyImmediate(inactiveObj);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_IncludeInactive_ShowsInactiveObjectsWithMarker()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject inactiveObj = null;

            try
            {
                inactiveObj = new GameObject("InactiveMarkerTest_" + suffix);
                inactiveObj.SetActive(false);

                var result = HierarchyFunctions.GetHierarchy(
                    depth: 1,
                    include_components: false,
                    include_inactive: true);

                Assert.That(result, Does.Match("InactiveMarkerTest_" + suffix + @" #\S+ \[INACTIVE\]"));
            }
            finally
            {
                if (inactiveObj != null) UnityEngine.Object.DestroyImmediate(inactiveObj);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_IncludeComponents_ShowsComponentNames()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject testObj = null;

            try
            {
                testObj = new GameObject("ComponentTest_" + suffix);
                testObj.AddComponent<BoxCollider>();

                var withComponents = HierarchyFunctions.GetHierarchy(
                    root_name: "ComponentTest_" + suffix,
                    depth: 1,
                    include_components: true);

                var withoutComponents = HierarchyFunctions.GetHierarchy(
                    root_name: "ComponentTest_" + suffix,
                    depth: 1,
                    include_components: false);

                Assert.That(withComponents, Does.Contain("BoxCollider"));
                Assert.That(withoutComponents, Does.Not.Contain("BoxCollider"));
            }
            finally
            {
                if (testObj != null) UnityEngine.Object.DestroyImmediate(testObj);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_PrintsInstanceIdThatResolvesBackToTheObject()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject testObj = null;

            try
            {
                testObj = new GameObject("IdTest_" + suffix);
                var expectedId = ObjectIdCodec.GetSerializableId(testObj);

                var withIds = HierarchyFunctions.GetHierarchy(
                    root_name: testObj.name,
                    depth: 1,
                    include_components: false);

                Assert.That(withIds, Does.Contain(testObj.name + " #" + expectedId));

                Assert.AreSame(testObj, ObjectsHelper.FindTarget(expectedId));

                var withoutIds = HierarchyFunctions.GetHierarchy(
                    root_name: testObj.name,
                    depth: 1,
                    include_components: false,
                    include_ids: false);

                Assert.That(withoutIds, Does.Contain(testObj.name));
                Assert.That(withoutIds, Does.Not.Contain("#" + expectedId));
            }
            finally
            {
                if (testObj != null) UnityEngine.Object.DestroyImmediate(testObj);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_RootNameByHierarchyPath_ReturnsSubtreeOnly()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject parent = null;

            try
            {
                parent = new GameObject("PathParent_" + suffix);
                var child = new GameObject("PathChild_" + suffix);
                child.transform.SetParent(parent.transform);

                var result = HierarchyFunctions.GetHierarchy(
                    root_name: "PathParent_" + suffix + "/PathChild_" + suffix,
                    depth: 1,
                    include_components: false);

                Assert.That(result, Does.Contain("PathChild_" + suffix));
                Assert.That(result, Does.Not.Contain("GAME_OBJECT_NOT_FOUND"));
            }
            finally
            {
                if (parent != null) UnityEngine.Object.DestroyImmediate(parent);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void GetHierarchy_MaxNodes_StopsAtBudgetAndSaysSo()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject parent = null;

            try
            {
                parent = new GameObject("CapParent_" + suffix);
                for (int i = 0; i < 2; i++)
                    new GameObject("CapChild" + i + "_" + suffix).transform.SetParent(parent.transform);

                // Budget of 2 pays for the parent and the first child only.
                var capped = HierarchyFunctions.GetHierarchy(
                    root_name: parent.name, depth: 2, include_components: false, max_nodes: 2);

                Assert.That(capped, Does.Contain("CapChild0_" + suffix));
                Assert.That(capped, Does.Not.Contain("CapChild1_" + suffix));
                Assert.That(capped, Does.Contain("truncated at max_nodes=2"));

                // A budget that exactly fits must not report a truncation.
                var exact = HierarchyFunctions.GetHierarchy(
                    root_name: parent.name, depth: 2, include_components: false, max_nodes: 3);

                Assert.That(exact, Does.Contain("CapChild1_" + suffix));
                Assert.That(exact, Does.Not.Contain("truncated at max_nodes"));
            }
            finally
            {
                if (parent != null) UnityEngine.Object.DestroyImmediate(parent);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void SingleTargetResolve_TwoObjectsShareAName_ErrorsInsteadOfPickingOne()
        {
            var name = "__KitWrightAmbiguous_" + Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject first = null;
            GameObject second = null;

            try
            {
                first = new GameObject(name);
                second = new GameObject(name);

                Assert.AreEqual(2, ObjectsHelper.FindObjects(name, findAll: true).Count,
                    "Both objects must be in the search pool for the ambiguity to be real.");

                var ambiguous = Assert.Throws<AmbiguousTargetException>(
                    () => ObjectsHelper.FindObject(name));
                Assert.AreEqual(2, ambiguous.Candidates.Count,
                    "The error must name every candidate so the caller can re-target by id.");

                var deleted = new FunctionInvoker().Invoke(new FunctionCall
                {
                    FunctionName = "delete_game_object",
                    Parameters = new Dictionary<string, string> { ["target"] = name }
                });

                StringAssert.Contains("\"code\":\"AMBIGUOUS_TARGET\"", deleted);
                Assert.IsFalse(first == null, "Neither match may be destroyed on an ambiguous delete.");
                Assert.IsFalse(second == null, "Neither match may be destroyed on an ambiguous delete.");
            }
            finally
            {
                if (first != null) UnityEngine.Object.DestroyImmediate(first);
                if (second != null) UnityEngine.Object.DestroyImmediate(second);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void FindGameObjects_AnInactiveSceneRoot_IsHiddenAlsoAsInParent()
        {
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            var root = new GameObject("__KitWrightInactiveRoot_" + Guid.NewGuid().ToString("N"));
            try
            {
                root.SetActive(false);
                foreach (var parent in new[] { null, root.name })
                {
                    var result = JObject.FromObject(GameObjectFunctions.FindGameObjects(root.name, in_parent: parent));
                    StringAssert.Contains("Found 0 object(s). 1 inactive match(es) hidden", result.Value<string>("message"));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                if (!wasDirty)
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void FindGameObjects_OnlyInactiveMatches_SaysHowManyItHid()
        {
            var wasDirty = SceneManager.GetActiveScene().isDirty;
            var parent = new GameObject("__KitWrightInactiveOnlyParent_" + Guid.NewGuid().ToString("N"));
            var hidden = new GameObject("__KitWrightInactiveOnly_" + Guid.NewGuid().ToString("N"));
            hidden.transform.SetParent(parent.transform);
            try
            {
                hidden.SetActive(false);
                var result = JObject.FromObject(GameObjectFunctions.FindGameObjects(hidden.name));

                StringAssert.Contains("Found 0 object(s).", result.Value<string>("message"));
                StringAssert.Contains("1 inactive match(es) hidden", result.Value<string>("message"));
                Assert.IsNull(JObject.FromObject(GameObjectFunctions.FindGameObjects(hidden.name, include_inactive: true))["data"][0]["components"],
                    "a listed match carries no null components key");
            }
            finally
            {
                var scene = parent.scene;
                UnityEngine.Object.DestroyImmediate(parent);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void SetActive_ByName_ReachesAnInactiveChild_AndAnActiveMatchStillWins()
        {
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            var suffix = Guid.NewGuid().ToString("N");
            var parent = new GameObject("__KitWrightHiddenParent_" + suffix);
            var kid = new GameObject("__KitWrightHiddenKid_" + suffix);
            kid.transform.SetParent(parent.transform);
            var hiddenRoot = new GameObject("__KitWrightHiddenRoot_" + suffix);
            GameObject twin = null;
            try
            {
                kid.SetActive(false);
                hiddenRoot.SetActive(false);
                ToolCall.Ok("set_active", "target", kid.name, "active", "true");
                ToolCall.Ok("set_active", "target", hiddenRoot.name, "active", "true");
                Assert.IsTrue(kid.activeSelf);
                Assert.IsTrue(hiddenRoot.activeSelf);

                twin = new GameObject(kid.name);
                twin.SetActive(false);
                Assert.AreSame(kid, ObjectsHelper.FindObject(kid.name));
            }
            finally
            {
                if (twin != null) UnityEngine.Object.DestroyImmediate(twin);
                UnityEngine.Object.DestroyImmediate(hiddenRoot);
                UnityEngine.Object.DestroyImmediate(parent);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        [Test]
        public void FindGameObjects_MaxCap_ReportsThePreCapTotalAndTheShownCount()
        {
            var name = "__KitWrightCapped_" + Guid.NewGuid().ToString("N");
            var scene = SceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            GameObject first = null;
            GameObject second = null;

            try
            {
                first = new GameObject(name);
                second = new GameObject(name);

                var page1 = JObject.FromObject(GameObjectFunctions.FindGameObjects(name, max: 1));
                var page2 = JObject.FromObject(GameObjectFunctions.FindGameObjects(name, max: 1, cursor: 1));

                StringAssert.Contains("Found 2 object(s).", page1.Value<string>("message"));
                StringAssert.Contains("Showing 1-1 of 2; pass cursor=1", page1.Value<string>("message"));
                StringAssert.Contains("Showing 2-2 of 2; end of the list.", page2.Value<string>("message"));
                Assert.That(page2.Value<string>("message"), Does.Not.Contain("pass cursor="));

                Assert.AreNotEqual(
                    page1["data"][0]["instanceId"].ToString(),
                    page2["data"][0]["instanceId"].ToString(),
                    "Page two returned the object from page one, so the cursor was ignored.");
            }
            finally
            {
                if (first != null) UnityEngine.Object.DestroyImmediate(first);
                if (second != null) UnityEngine.Object.DestroyImmediate(second);
                if (!wasDirty && scene.IsValid())
                    ClearSceneDirtiness(scene);
            }
        }

        // while the run is in flight, and swapping a dirty scene opens Unity's save prompt.
        internal static void SkipIfAnySceneDirty()
        {
            if (!Application.isBatchMode && AnyLoadedSceneIsDirty())
                Assert.Ignore("Skipping: replacing a modified scene opens Unity's save prompt, " +
                              "and that modal blocks the editor loop the MCP server pumps on.");
        }

        internal static bool AnyLoadedSceneIsDirty()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                if (SceneManager.GetSceneAt(i).isDirty)
                    return true;
            }
            return false;
        }

        // Restoring over a dirty scene opens Unity's save prompt, which blocks the whole run.
        // Only the scenes these tests created may be written: SkipIfAnySceneDirty proved every
        // other loaded scene was clean before the swap, so anything dirty on one now came from
        // the run itself, and saving it would commit test residue into the user's own project.
        internal static void SettleDirtyScenes(string ownedPathPrefix)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isDirty || string.IsNullOrEmpty(scene.path))
                    continue;

                if (scene.path.StartsWith(ownedPathPrefix, StringComparison.Ordinal))
                    EditorSceneManager.SaveScene(scene);
                else
                    ClearSceneDirtiness(scene);
            }
        }

        internal static void ClearSceneDirtiness(Scene scene)
        {
            var method = typeof(EditorSceneManager).GetMethod(
                "ClearSceneDirtiness",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            method?.Invoke(null, new object[] { scene });
        }

        private static bool CanRestoreSceneSetup(SceneSetup[] setup)
        {
            foreach (var scene in setup)
            {
                if (string.IsNullOrEmpty(scene.path) || !File.Exists(scene.path))
                    return false;
            }

            return setup.Length > 0;
        }

        private static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder))
                return;

            var parent = Path.GetDirectoryName(folder)?.Replace('\\', '/');
            var name = Path.GetFileName(folder);
            if (string.IsNullOrEmpty(parent))
                throw new InvalidOperationException("Temporary test folder must be under Assets.");

            if (!AssetDatabase.IsValidFolder(parent))
                EnsureFolder(parent);

            AssetDatabase.CreateFolder(parent, name);
        }
    }
}
