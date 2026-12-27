// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using static KitWright.Editor.Tests.ToolCall;
using Object = UnityEngine.Object;

namespace KitWright.Editor.Tests
{
    /// <summary>
    /// set_material_property used to edit and save a package's shared material and a forced type that
    /// disagreed with the shader, and to store Infinity for 1e40 (set_material_properties, which replaced it,
    /// keeps those refusals); set_parent answered success for a
    /// reparent Unity refuses. Each test names a call that must now refuse or say what it did, and checks
    /// that nothing changed.
    /// </summary>
    public sealed class MaterialAndParentSafetyTests
    {
        private const string FolderName = "__KitWrightMaterialAndParentSafetyTests";
        private const string Folder = "Assets/" + FolderName;

        private readonly List<GameObject> made = new List<GameObject>();

        [SetUp]
        public void CreateFolder()
        {
            if (AssetDatabase.IsValidFolder(Folder))
                AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", FolderName);
        }

        [TearDown]
        public void DestroyEverythingCreated()
        {
            foreach (var go in made)
            {
                if (go != null)
                    Object.DestroyImmediate(go);
            }

            made.Clear();
            AssetDatabase.DeleteAsset(Folder);
        }

        private static string Unique(string stem) => "Kw" + stem + "_" + Guid.NewGuid().ToString("N");

        private static string Id(GameObject go) => ObjectIdCodec.GetSerializableId(go);

        private static string Id(Transform transform) => ObjectIdCodec.GetSerializableId(transform);

        private GameObject Make(GameObject go)
        {
            made.Add(go);
            return go;
        }

        private static string NewMaterial(string stem)
        {
            var path = $"{Folder}/{Unique(stem)}.mat";
            var shader = Shader.Find("Sprites/Default");
            Assert.IsNotNull(shader, "A test shader is required.");
            AssetDatabase.CreateAsset(new Material(shader), path);
            AssetDatabase.SaveAssets();
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Material>(path), "Setup failed: " + path);
            return path;
        }

        private GameObject NewPrefabInstance(out GameObject child)
        {
            var root = new GameObject(Unique("PrefabRoot"));
            new GameObject(Unique("PrefabChild")).transform.SetParent(root.transform);
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{Folder}/{root.name}.prefab");
            Object.DestroyImmediate(root);

            var instance = Make((GameObject)PrefabUtility.InstantiatePrefab(prefab));
            child = instance.transform.GetChild(0).gameObject;
            return instance;
        }

        [TestCase("Assets/Materials/Foo.mat", true, true)]
        [TestCase("Packages/com.unity.render-pipelines.universal/Runtime/Materials/Lit.mat", true, false)]
        [TestCase("Resources/unity_builtin_extra", true, false)]
        [TestCase("Library/unity default resources", true, false)]
        [TestCase("", true, false)]
        [TestCase(null, true, false)]
        [TestCase("", false, true)]
        public void IsEditableMaterial_AcceptsOnlyProjectAssetsAndSceneEmbeddedMaterials(string assetPath, bool persistent, bool expected)
        {
            Assert.AreEqual(expected, MaterialFunctions.IsEditableMaterial(assetPath, persistent));
        }

        [Test]
        public void IsEditableMaterial_RefusesAReadOnlyMaterialAndLetsAWritablePackageThrough()
        {
            Assert.IsFalse(MaterialFunctions.IsEditableMaterial("Assets/Models/Hero.fbx", true, notEditable: true));
            Assert.IsFalse(MaterialFunctions.IsEditableMaterial("Packages/com.unity.x/Mat.mat", true, writablePackage: false));
            Assert.IsTrue(MaterialFunctions.IsEditableMaterial("Packages/com.local.x/Mat.mat", true, writablePackage: true));
            Assert.IsFalse(MaterialFunctions.IsEditableMaterial("Library/unity default resources", true, writablePackage: true));
        }

        [Test]
        public void SetMaterialProperties_RefusesTheSharedDefaultMaterialOfASceneObject()
        {
            var cube = Make(GameObject.CreatePrimitive(PrimitiveType.Cube));
            cube.name = Unique("Cube");
            var shared = cube.GetComponent<Renderer>().sharedMaterial;
            if (AssetDatabase.GetAssetPath(shared).StartsWith("Assets/", StringComparison.Ordinal))
                Assert.Ignore("This project's default material is a project asset.");

            // A property no shader declares: if the refusal is missing the call cannot edit the shared material.
            var answer = Refused("set_material_properties", "material", cube.name, "properties", "{\"_KwNoSuchProperty\":1}");

            Assert.AreEqual("MATERIAL_READ_ONLY", (string)answer["code"]);
        }

        [Test]
        public void SetMaterialProperties_EditsTheRendererMaterialOfASceneObject()
        {
            var path = NewMaterial("Renderer");
            var cube = Make(GameObject.CreatePrimitive(PrimitiveType.Cube));
            cube.name = Unique("Cube");
            cube.GetComponent<Renderer>().sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(path);

            var answer = Ok("set_material_properties", "material", cube.name, "properties", "{\"_Color\":[0,0,1,1]}");

            Assert.AreEqual(path, (string)answer["data"]["assetPath"]);
            Assert.AreEqual(Color.blue, AssetDatabase.LoadAssetAtPath<Material>(path).GetColor("_Color"));
        }

        [Test]
        public void SetMaterialProperties_DirtiesTheSceneOfTheRendererNotTheActiveOne()
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                if (SceneManager.GetSceneAt(i).isDirty)
                    Assert.Ignore("A loaded scene has unsaved changes.");
            }

            var setup = EditorSceneManager.GetSceneManagerSetup();
            var material = new Material(Shader.Find("Sprites/Default"));
            try
            {
                var active = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.IsTrue(EditorSceneManager.SaveScene(active, Folder + "/Active.unity"));
                var additive = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                cube.name = Unique("Cube");
                SceneManager.MoveGameObjectToScene(cube, additive);
                cube.GetComponent<Renderer>().sharedMaterial = material;
                Assert.IsTrue(EditorSceneManager.SaveScene(additive, Folder + "/Additive.unity"));
                SceneManager.SetActiveScene(active);

                Ok("set_material_properties", "material", cube.name, "properties", "{\"_Color\":[0,0,1,1]}");

                Assert.IsTrue(additive.isDirty);
                Assert.IsFalse(active.isDirty);
            }
            finally
            {
                if (setup.Any(s => s.isLoaded) && setup.All(s => !string.IsNullOrEmpty(s.path)))
                    EditorSceneManager.RestoreSceneManagerSetup(setup);
                else
                    EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void SetMaterialProperties_OnAProjectMaterialNamesTheAssetAndSaysEveryRendererChanges()
        {
            var path = NewMaterial("Edit");

            var answer = Ok("set_material_properties", "material", path, "properties", "{\"_Color\":[1,0,0,1]}");

            Assert.AreEqual(path, (string)answer["data"]["assetPath"]);
            StringAssert.Contains("every renderer", (string)answer["data"]["note"]);
            Assert.AreEqual(Color.red, AssetDatabase.LoadAssetAtPath<Material>(path).GetColor("_Color"));
        }

        [Test]
        public void SetMaterialProperties_ReportsAValueOfTheWrongKindAndLeavesThePropertyAlone()
        {
            var path = NewMaterial("Mismatch");
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            var before = material.GetColor("_Color");

            var answer = Refused("set_material_properties", "material", path, "properties", "{\"_Color\":1}");

            Assert.AreEqual("PROPERTY_SET_FAILED", (string)answer["code"]);
            StringAssert.Contains("_Color", answer["data"]["unknown"].ToString());
            Assert.AreEqual(before, material.GetColor("_Color"));
        }

        [Test]
        public void SetMaterialProperties_TakesBackWhatGetMaterialPropertiesShows()
        {
            var path = NewMaterial("RoundTrip");
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            var color = new Color(0.25f, 0.5f, 1f, 0.5f);
            var flip = new Vector4(-1f, 1f, 0.5f, 2f);
            material.SetColor("_Color", color);
            material.SetVector("_Flip", flip);

            var shown = Ok("get_material_properties", "path", path)["data"]["properties"];
            var back = new JObject();
            foreach (var name in new[] { "_Color", "_Flip" })
                back[name] = shown.Single(p => (string)p["name"] == name)["value"];
            material.SetColor("_Color", Color.black);
            material.SetVector("_Flip", Vector4.zero);

            Ok("set_material_properties", "material", path, "properties", back.ToString());

            Assert.AreEqual(color, material.GetColor("_Color"));
            Assert.AreEqual(flip, material.GetVector("_Flip"));
        }

        [Test]
        public void SetMaterialProperties_WritingBackTheShownRenderQueueDoesNotPinIt()
        {
            var path = NewMaterial("Queue");
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            int Stored() => new SerializedObject(material).FindProperty("m_CustomRenderQueue").intValue;
            void Write(int queue) => Ok("set_material_properties", "material", path, "renderQueue", queue.ToString());
            var shown = (int)Ok("get_material_properties", "path", path)["data"]["renderQueue"];

            Write(shown);
            Assert.AreEqual(-1, Stored(), "an inherited queue stays inherited");
            Write(shown + 1);
            Assert.AreEqual(shown + 1, Stored());
            Write(shown + 1);
            Assert.AreEqual(shown + 1, Stored());
            Write(-1);
            Assert.AreEqual(-1, Stored());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetMaterialProperties_TakesBackATextureThatIsNotTheMainAsset(bool builtIn)
        {
            var path = NewMaterial("SubTexture");
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            Texture2D texture;
            if (builtIn)
                texture = AssetDatabase.GetBuiltinExtraResource<Texture2D>("Default-Particle.psd");
            else
            {
                var main = new Texture2D(4, 4) { name = "Main" };
                AssetDatabase.CreateAsset(main, $"{Folder}/{Unique("Textures")}.asset");
                texture = new Texture2D(8, 8) { name = "Second" };
                AssetDatabase.AddObjectToAsset(texture, main);
                AssetDatabase.SaveAssets();
            }

            material.SetTexture("_MainTex", texture);
            var shown = Ok("get_material_properties", "path", path)["data"]["properties"]
                .Single(p => (string)p["name"] == "_MainTex")["value"];
            material.SetTexture("_MainTex", null);

            Ok("set_material_properties", "material", path, "properties", new JObject { ["_MainTex"] = shown }.ToString());

            Assert.AreEqual(texture, material.GetTexture("_MainTex"));

            shown["subAsset"] = "KwNoSuchTexture";
            Refused("set_material_properties", "material", path, "properties", new JObject { ["_MainTex"] = shown }.ToString());
            Assert.AreEqual(texture, material.GetTexture("_MainTex"));
        }

        [TestCase("1e40")]
        [TestCase("-1e40")]
        [TestCase("3.5e38")]
        public void SetMaterialProperties_RefusesAFloatThatDoesNotFitAFloat(string value)
        {
            var path = NewMaterial("Huge");
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (!material.HasProperty("PixelSnap"))
                Assert.Ignore("The test shader has no float property.");
            var before = material.GetFloat("PixelSnap");

            var answer = Refused("set_material_properties", "material", path, "properties", "{\"PixelSnap\":" + value + "}");

            StringAssert.Contains("PixelSnap", answer["data"]["unknown"].ToString());
            Assert.AreEqual(before, material.GetFloat("PixelSnap"));
        }

        [Test]
        public void SetParent_ReportsAReparentUnityRefusedInsteadOfSayingItWorked()
        {
            var root = new GameObject(Unique("AssetRoot"));
            new GameObject(Unique("AssetChild")).transform.SetParent(root.transform);
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{Folder}/{root.name}.prefab");
            Object.DestroyImmediate(root);
            var assetChild = prefab.transform.GetChild(0).gameObject;
            var other = Make(new GameObject(Unique("Other")));

            LogAssert.ignoreFailingMessages = true;
            try
            {
                var answer = Refused("set_parent", "child", Id(assetChild), "parent", Id(other));

                Assert.AreEqual("REPARENT_FAILED", (string)answer["code"]);
                Assert.AreSame(prefab.transform, assetChild.transform.parent);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void SetComponentProperties_ReportsATransformParentUnityRefused()
        {
            var instance = NewPrefabInstance(out var child);
            var other = Make(new GameObject(Unique("Other")));
            var properties = "{\"parent\":{\"fileID\":\"" + Id(other.transform) + "\"}}";

            LogAssert.ignoreFailingMessages = true;
            try
            {
                var answer = Call("set_component_properties", "target", Id(child), "component", "Transform", "properties", properties);

                StringAssert.Contains("set_parent", answer.ToString());
                Assert.AreSame(instance.transform, child.transform.parent);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void SetParent_RefusesToMoveAChildOfAPrefabInstance()
        {
            var instance = NewPrefabInstance(out var child);
            var other = Make(new GameObject(Unique("Other")));

            var parented = Refused("set_parent", "child", Id(child), "parent", Id(other));
            var unparented = Refused("set_parent", "child", Id(child));

            Assert.AreEqual("PREFAB_INSTANCE_CHILD", (string)parented["code"]);
            Assert.AreEqual("PREFAB_INSTANCE_CHILD", (string)unparented["code"]);
            Assert.AreSame(instance.transform, child.transform.parent);
        }

        [Test]
        public void SetParent_StillMovesTheRootOfAPrefabInstance()
        {
            var instance = NewPrefabInstance(out _);
            var other = Make(new GameObject(Unique("Other")));

            Ok("set_parent", "child", Id(instance), "parent", Id(other));
            Assert.AreSame(other.transform, instance.transform.parent);

            Ok("set_parent", "child", Id(instance));
            Assert.IsNull(instance.transform.parent);
        }

        [Test]
        public void SetParent_SaysWhenTheObjectIsAlreadyARoot()
        {
            var go = Make(new GameObject(Unique("Root")));

            var answer = Ok("set_parent", "child", Id(go));

            StringAssert.Contains("already a root", (string)answer["message"]);
        }
    }
}
