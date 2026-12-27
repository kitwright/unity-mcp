// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tests
{
    public sealed class SafetyFixesTests
    {
        private const string Folder = "Assets/__KitWrightSafetyFixes";

        private sealed class Holder : ScriptableObject
        {
            public int Stored;
            [NonSerialized] public int Transient;
        }

        [SetUp]
        public void CreateFolder()
        {
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(Folder));
        }

        [TearDown]
        public void DeleteFolder() => AssetDatabase.DeleteAsset(Folder);

        [Test]
        public void SceneToolsRefuseANameTwoOpenScenesShare()
        {
            var paths = new[] { Folder + "/A/Twin.unity", Folder + "/B/Twin.unity" };
            var previous = SceneManager.GetActiveScene().path;
            var setup = EditorSceneManager.GetSceneManagerSetup();
            try
            {
                var first = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                foreach (var path in paths)
                {
                    AssetDatabase.CreateFolder(Folder, Path.GetFileName(Path.GetDirectoryName(path)));
                    EditorSceneManager.SaveScene(first, path, true);
                }
                AssetDatabase.Refresh();
                EditorSceneManager.OpenScene(paths[0]);
                EditorSceneManager.OpenScene(paths[1], OpenSceneMode.Additive);

                foreach (var reply in new[] { SceneFunctions.SetActiveScene("Twin"), SceneFunctions.CloseScene("Twin") })
                {
                    StringAssert.Contains("AMBIGUOUS_SCENE", reply);
                    StringAssert.Contains(paths[0], reply);
                    StringAssert.Contains(paths[1], reply);
                }
                Assert.AreEqual(2, SceneManager.sceneCount);

                StringAssert.StartsWith("Active scene", SceneFunctions.SetActiveScene(paths[1]));
                Assert.AreEqual(paths[1], SceneManager.GetActiveScene().path);
                StringAssert.StartsWith("Closed scene", SceneFunctions.CloseScene(paths[1]));
                Assert.AreEqual(paths[0], SceneManager.GetSceneAt(0).path);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                if (setup.Any(s => !string.IsNullOrEmpty(s.path)))
                    EditorSceneManager.RestoreSceneManagerSetup(setup);
            }
        }

        [Test]
        public void DiscardingAPrefabStageWithAutoSaveOnSaysWhatItCannotDiscard()
        {
            var path = Folder + "/Auto.prefab";
            var source = new GameObject("Auto");
            PrefabUtility.SaveAsPrefabAsset(source, path);
            UnityEngine.Object.DestroyImmediate(source);

            var autoSave = typeof(PrefabStage).GetProperty("autoSave",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var stage = PrefabStageUtility.OpenPrefab(path);
            var before = (bool)autoSave.GetValue(stage);
            try
            {
                autoSave.SetValue(stage, true);
                StringAssert.Contains("may already be saved", Json(PrefabFunctions.ClosePrefabStage(save: false)));

                stage = PrefabStageUtility.OpenPrefab(path);
                autoSave.SetValue(stage, false);
                StringAssert.DoesNotContain("may already be saved", Json(PrefabFunctions.ClosePrefabStage(save: false)));
            }
            finally
            {
                stage = PrefabStageUtility.OpenPrefab(path);
                autoSave.SetValue(stage, before);
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
            }
        }

        [Test]
        public void WritingAFieldUnityDoesNotSerializeSaysItWillBeLost()
        {
            var holder = ScriptableObject.CreateInstance<Holder>();
            try
            {
                var results = ComponentSerializer.WriteProperties(holder,
                    new JObject { ["Transient"] = 3, ["stored"] = 4 });

                Assert.IsTrue(results[0].Success);
                StringAssert.Contains("not serialized", Warning(results[0]));
                Assert.IsTrue(results[1].Success);
                Assert.IsNull(Warning(results[1]));
                Assert.AreEqual(4, holder.Stored);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(holder);
            }
        }

#if KITWRIGHT_ANIMATION
        [Test]
        public void CurveToolsRefuseAClipImportedFromAModel()
        {
            var path = Folder + "/Moving.dae";
            File.WriteAllText(path, Collada);
            AssetDatabase.ImportAsset(path);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.IsNotNull(clip, "the model should import with a clip");

            StringAssert.Contains("CLIP_READ_ONLY", Json(UnityCliAssetFunctions.SetAnimationCurve(path, "Transform",
                "m_LocalPosition.x", "[{\"time\":0,\"value\":1}]")));
            StringAssert.Contains("CLIP_READ_ONLY", Json(AnimationInspectFunctions.RemoveAnimationCurve(path, "Transform",
                "m_LocalPosition.x", confirm: true)));
        }

        private const string Collada =
            "<?xml version=\"1.0\"?><COLLADA xmlns=\"http://www.collada.org/2005/11/COLLADASchema\" version=\"1.4.1\">" +
            "<library_animations><animation id=\"a\">" +
            "<source id=\"t\"><float_array id=\"ta\" count=\"2\">0 1</float_array><technique_common><accessor source=\"#ta\" count=\"2\"><param type=\"float\"/></accessor></technique_common></source>" +
            "<source id=\"v\"><float_array id=\"va\" count=\"2\">0 5</float_array><technique_common><accessor source=\"#va\" count=\"2\"><param type=\"float\"/></accessor></technique_common></source>" +
            "<source id=\"i\"><Name_array id=\"ia\" count=\"2\">LINEAR LINEAR</Name_array><technique_common><accessor source=\"#ia\" count=\"2\"><param type=\"name\"/></accessor></technique_common></source>" +
            "<sampler id=\"s\"><input semantic=\"INPUT\" source=\"#t\"/><input semantic=\"OUTPUT\" source=\"#v\"/><input semantic=\"INTERPOLATION\" source=\"#i\"/></sampler>" +
            "<channel source=\"#s\" target=\"n/location.X\"/></animation></library_animations>" +
            "<library_visual_scenes><visual_scene id=\"vs\"><node id=\"n\" name=\"n\"><translate sid=\"location\">0 0 0</translate></node></visual_scene></library_visual_scenes>" +
            "<scene><instance_visual_scene url=\"#vs\"/></scene></COLLADA>";
#endif

        [Test]
        public void ReadingSuccessWithoutAFullParseStillWrapsTextThatOnlyStartsLikeAnEnvelope()
        {
            foreach (var envelope in new[] { "{\"success\":false,\"data\":[1,{\"a\":2}]}", "{\"data\":{\"success\":1},\"success\":false}" })
            {
                Assert.AreEqual(envelope, FunctionInvoker.WrapLegacyStringResult(envelope));
                Assert.IsTrue(ToolResultFormatter.IsError(envelope));
            }

            foreach (var text in new[] { "{\"success\":true}\n{\"success\":true}", "{\"success\":true,\"data\":[1", "{\"data\":{\"success\":false}}", "{success}" })
            {
                Assert.AreNotEqual(text, FunctionInvoker.WrapLegacyStringResult(text), text);
                Assert.IsTrue((bool)JObject.Parse(FunctionInvoker.WrapLegacyStringResult(text))["success"], text);
            }
        }

        [DllImport("libc")]
        private static extern int chmod(string path, int mode);

        [Test]
        public void AtomicWriteKeepsTheUnixMode()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
                Assert.Ignore("Unix permissions only.");

            var path = Path.GetFullPath(Folder + "/private.txt");
            File.WriteAllText(path, "a");
            chmod(path, Convert.ToInt32("600", 8));

            AtomicFile.WriteAllText(path, "b");

            var mac = Application.platform == RuntimePlatform.OSXEditor;
            var start = new System.Diagnostics.ProcessStartInfo("stat", (mac ? "-f %Lp " : "-c %a ") + "\"" + path + "\"")
            { UseShellExecute = false, RedirectStandardOutput = true };
            using (var stat = System.Diagnostics.Process.Start(start))
                Assert.AreEqual("600", stat.StandardOutput.ReadToEnd().Trim());
        }

        private static string Warning(object result) => (string)JObject.FromObject(result)["Warning"];

        private static string Json(object value) => value as string ?? JsonConvert.SerializeObject(value);
    }
}
