// Copyright (C) KitWright. Licensed under MIT.

#if KITWRIGHT_AI_NAVIGATION && KITWRIGHT_AI
using System.Collections;
using System.IO;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.AI.Navigation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class NavMeshSurfaceFunctionsTests
    {
        private const string Folder = "Assets/__KwNavTests";
        private const string ScenePath = Folder + "/Nav.unity";

        [SetUp]
        public void SetUp()
        {
            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.Refresh();
        }

        private static JObject Json(object result) => JObject.FromObject(result);

        [Test]
        public void BakeNavMeshSurfaces_RefusesAnEmptyScene()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var task = NavMeshSurfaceFunctions.BakeNavMeshSurfaces();

            Assert.AreEqual("NO_NAVMESH_SURFACES", Json(task.Result).Value<string>("code"));
        }

        [Test]
        public void BakeNavMeshSurfaces_RefusesAnUnsavedSceneBeforeBaking()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Surface").AddComponent<NavMeshSurface>();

            var task = NavMeshSurfaceFunctions.BakeNavMeshSurfaces();

            Assert.AreEqual("SCENE_NOT_SAVED", Json(task.Result).Value<string>("code"));
        }

        [UnityTest]
        public IEnumerator BakeNavMeshSurfaces_SavesTheNavMeshDataAsAnAssetNextToTheScene()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.isStatic = true;
            var surface = new GameObject("Surface").AddComponent<NavMeshSurface>();
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, ScenePath));

            var task = NavMeshSurfaceFunctions.BakeNavMeshSurfaces(true, 120);
            while (!task.IsCompleted)
                yield return null;

            var result = Json(task.Result);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(surface.navMeshData);
            Assert.IsNotEmpty(AssetDatabase.GetAssetPath(surface.navMeshData));
            Assert.AreEqual(1, ((JArray)result["data"]["baked"]).Count);
            StringAssert.Contains("save_scene", result.Value<string>("hint"));
        }

        [UnityTest]
        public IEnumerator BakeNavMeshSurfaces_WithoutWaiting_SaysToSaveOnlyAfterTheBake()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            GameObject.CreatePrimitive(PrimitiveType.Plane).isStatic = true;
            var surface = new GameObject("Surface").AddComponent<NavMeshSurface>();
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, ScenePath));

            var result = Json(NavMeshSurfaceFunctions.BakeNavMeshSurfaces(false).Result);
            StringAssert.Contains("only after the bake finishes", result.Value<string>("hint"));

            // The bake must end before TearDown deletes the folder it writes into.
            var deadline = EditorApplication.timeSinceStartup + 120;
            while (surface.navMeshData == null && EditorApplication.timeSinceStartup < deadline)
                yield return null;
            Assert.IsNotNull(surface.navMeshData);
        }

        [UnityTest]
        public IEnumerator BakeNavMeshSurfaces_DoesNotStartASecondBakeOfABakingSurface()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            GameObject.CreatePrimitive(PrimitiveType.Plane).isStatic = true;
            var surface = new GameObject("Surface").AddComponent<NavMeshSurface>();
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, ScenePath));

            var first = Json(NavMeshSurfaceFunctions.BakeNavMeshSurfaces(false).Result);
            var second = Json(NavMeshSurfaceFunctions.BakeNavMeshSurfaces(false).Result);
            var waiting = NavMeshSurfaceFunctions.BakeNavMeshSurfaces(true, 120);
            while (!waiting.IsCompleted)
                yield return null;

            Assert.AreEqual(1, first["data"].Value<int>("started"), first.ToString());
            Assert.AreEqual(0, first["data"].Value<int>("alreadyBaking"), first.ToString());
            StringAssert.DoesNotContain("already baking", first.Value<string>("message"));
            Assert.AreEqual(0, second["data"].Value<int>("started"), second.ToString());
            Assert.AreEqual(1, second["data"].Value<int>("alreadyBaking"), second.ToString());

            var waited = Json(waiting.Result);
            Assert.IsTrue(waited.Value<bool>("success"), waited.ToString());
            StringAssert.Contains("already baking", waited.Value<string>("message"));
            StringAssert.DoesNotContain("after this finishes", waited.Value<string>("message"), "it has finished by now");
            Assert.IsNotNull(surface.navMeshData);
        }
    }
}
#endif
