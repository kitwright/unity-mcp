// Copyright (C) KitWright. Licensed under MIT.

using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static KitWright.Editor.Tests.ToolCall;
#if KITWRIGHT_ANIMATION
using UnityEngine.Animations;
#endif

namespace KitWright.Editor.Tests
{
    /// <summary>
    /// The three leftovers that each add or remove something on a live object: the LOD group builder,
    /// the constraint adder, and the NavMesh wipe. Grouped because each needs one GameObject and a
    /// component to read back.
    /// </summary>
    public sealed class LodConstraintAndNavMeshToolsTests
    {
        private const string Subject = "KwLodSubject";
        private const string Source = "KwLodSource";

        private GameObject subject;
        private GameObject source;

        [SetUp]
        public void CreateSubject()
        {
            subject = new GameObject(Subject);

            var child = new GameObject("KwLodChild");
            child.transform.SetParent(subject.transform, false);
            child.AddComponent<MeshFilter>().sharedMesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            child.AddComponent<MeshRenderer>();

            source = new GameObject(Source);
        }

        [TearDown]
        public void DestroySubject()
        {
            if (subject != null)
                Object.DestroyImmediate(subject);
            if (source != null)
                Object.DestroyImmediate(source);

            subject = null;
            source = null;
        }

        [Test]
        public void CreateLodGroupPutsTheChildRenderersOnLod0AndReconfiguresInPlace()
        {
            var made = Ok("create_lod_group", "target", Subject, "levels", "3");

            Assert.AreEqual(3, (int)made["data"]["levels"]);
            Assert.AreEqual(1, (int)made["data"]["lod0RendererCount"], "The child renderer belongs to LOD0.");

            var group = subject.GetComponent<LODGroup>();
            Assert.IsNotNull(group, "create_lod_group should have added the component itself.");
            Assert.AreEqual(3, group.GetLODs().Length);
            Assert.AreEqual(1, group.GetLODs()[0].renderers.Length);

            // Called twice, an agent must get the same component back reconfigured, not a second one.
            Ok("create_lod_group", "target", Subject, "levels", "2");
            Assert.AreEqual(1, subject.GetComponents<LODGroup>().Length);
            Assert.AreEqual(2, subject.GetComponent<LODGroup>().GetLODs().Length);

            Assert.AreEqual(8, (int)Ok("create_lod_group", "target", Subject, "levels", "99")["data"]["levels"],
                "A level count past the maximum clamps instead of failing.");
            Assert.AreEqual("GAME_OBJECT_NOT_FOUND", Code("create_lod_group", "target", "KwNothingCalledThis"));
        }

        [Test]
        public void CreateLodGroupKeepsRenderersAlreadySplitAcrossLevels()
        {
            var near = subject.GetComponentInChildren<MeshRenderer>();
            var farObject = new GameObject("KwLodFar");
            farObject.transform.SetParent(subject.transform, false);
            var far = farObject.AddComponent<MeshRenderer>();
            var group = subject.AddComponent<LODGroup>();
            group.SetLODs(new[] { new LOD(0.5f, new Renderer[] { near }), new LOD(0.1f, new Renderer[] { far }) });

            var made = Ok("create_lod_group", "target", Subject, "levels", "3");

            var lods = group.GetLODs();
            Assert.AreEqual(3, lods.Length);
            CollectionAssert.AreEqual(new Renderer[] { near }, lods[0].renderers);
            CollectionAssert.AreEqual(new Renderer[] { far }, lods[1].renderers);
            Assert.AreEqual(1, (int)made["data"]["lod0RendererCount"]);

            Assert.AreEqual("LOD_LEVELS_ASSIGNED", Code("create_lod_group", "target", Subject, "levels", "1"));
            Assert.AreEqual(3, group.GetLODs().Length, "A refused call must not change the group.");
        }

#if KITWRIGHT_ANIMATION
        [Test]
        public void AddConstraintBindsItsSourceAndLeavesNothingBehindWhenTheSourceIsMissing()
        {
            var added = Ok("add_constraint", "target", Subject, "type", "lookat", "source", Source);

            var constraint = subject.GetComponent<LookAtConstraint>();
            Assert.IsNotNull(constraint, "add_constraint should have added the constraint component.");
            Assert.AreEqual(1, constraint.sourceCount);
            Assert.AreEqual(source.transform, constraint.GetSource(0).sourceTransform);
            Assert.IsTrue(constraint.constraintActive, "activate defaults to true.");
            Assert.IsTrue(constraint.locked);
            Assert.AreEqual("LookAt", (string)added["data"]["type"]);

            Assert.AreEqual("INVALID_CONSTRAINT_TYPE", Code("add_constraint", "target", Subject, "type", "wobble"));

            // The source used to be resolved after the component was added, so a typo left a dead
            // constraint on the object next to an answer that said the call had failed.
            Assert.AreEqual("SOURCE_NOT_FOUND",
                Code("add_constraint", "target", Source, "type", "position", "source", "KwNothingCalledThis"));
            Assert.IsNull(source.GetComponent<PositionConstraint>(),
                "A refused add_constraint must not leave a constraint behind.");
        }
#endif

#if KITWRIGHT_ANIMATION
        // Left alone Unity computes the offset in its next editor loop, and a scene saved before that holds none.
        [TestCase("position", "m_TranslationOffset")]
        [TestCase("rotation", "m_RotationOffset")]
        [TestCase("scale", "m_ScaleOffset")]
        [TestCase("aim", "m_RotationOffset")]
        [TestCase("parent", "m_TranslationOffsets.Array.data[0]")]
        public void AddConstraintKeepsThePoseInASceneSavedRightAfter(string type, string offset)
        {
            source.transform.SetPositionAndRotation(new Vector3(10f, 0f, 0f), Quaternion.Euler(0f, 90f, 0f));
            source.transform.localScale = new Vector3(2f, 2f, 2f);
            subject.transform.SetPositionAndRotation(new Vector3(1f, 2f, 3f), Quaternion.Euler(10f, 20f, 30f));
            subject.transform.localScale = new Vector3(1f, 2f, 3f);
            var pose = Pose();

            var added = Ok("add_constraint", "target", Subject, "type", type, "source", Source);

            Assert.IsTrue((bool)added["data"]["active"]);
            Assert.IsTrue((bool)added["data"]["locked"]);
            var stored = new SerializedObject((Component)subject.GetComponent<IConstraint>()).FindProperty(offset).vector3Value;
            Assert.AreNotEqual(type == "scale" ? Vector3.one : Vector3.zero, stored, "the offset is not there yet");
            Assert.AreEqual(pose, Pose());

            // A second source moves the average: the pose is kept again.
            Ok("add_constraint", "target", Subject, "type", type, "source", "KwLodChild");
            Assert.AreEqual(2, subject.GetComponent<IConstraint>().sourceCount);
            Assert.AreEqual(pose, Pose());
        }

        [Test]
        public void UndoTakesBackASourceAddedToAnExistingConstraint([Values] bool activate)
        {
            subject.AddComponent<PositionConstraint>();
            Undo.IncrementCurrentGroup();

            Ok("add_constraint", "target", Subject, "type", "position", "source", Source, "activate", activate ? "true" : "false");
            Undo.IncrementCurrentGroup();
            Undo.PerformUndo();

            var constraint = subject.GetComponent<PositionConstraint>();
            Assert.AreEqual(0, constraint.sourceCount);
            Assert.IsFalse(constraint.constraintActive);
            Undo.PerformRedo();
            Assert.AreEqual(1, constraint.sourceCount);
            Assert.AreEqual(activate, constraint.constraintActive);
        }

        private string Pose() =>
            $"{subject.transform.position:F2} {subject.transform.eulerAngles:F1} {subject.transform.localScale:F2}";

        [Test]
        public void AddConstraintRefusesToActivateWhereUnityComputesNoOffset([Values] bool throughParent)
        {
            var parent = new GameObject("KwLodParent");
            try
            {
                subject.transform.SetParent(parent.transform, false);
                (throughParent ? parent : subject).SetActive(false);
                var id = ObjectIdCodec.GetSerializableId(subject).ToString();

                Assert.AreEqual("TARGET_INACTIVE", Code("add_constraint", "target", id, "type", "position", "source", Source));
                Assert.IsNull(subject.GetComponent<PositionConstraint>(), "A refused call must not leave a constraint behind.");

                var added = Ok("add_constraint", "target", id, "type", "position", "source", Source, "activate", "false");
                Assert.IsFalse((bool)added["data"]["active"]);
                Assert.AreEqual(1, subject.GetComponent<PositionConstraint>().sourceCount);
            }
            finally
            {
                subject.transform.SetParent(null);
                Object.DestroyImmediate(parent);
            }
        }
#endif

#if KITWRIGHT_AI
        [Test]
        public void ClearingTheSceneNavMeshLeavesNothingForTheReaderToFind()
        {
            if ((bool)Ok("get_nav_mesh_info")["data"]["hasNavMesh"])
                Assert.Ignore("The open scene has a baked NavMesh, and throwing away someone's bake is not this test's job.");

            Ok("clear_nav_mesh");
            Assert.IsFalse((bool)Ok("get_nav_mesh_info")["data"]["hasNavMesh"]);
        }
#endif
    }
}
