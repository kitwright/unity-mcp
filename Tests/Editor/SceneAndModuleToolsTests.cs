// Copyright (C) KitWright. Licensed under MIT.

using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using static KitWright.Editor.Tests.ToolCall;

namespace KitWright.Editor.Tests
{
    public sealed class SceneAndModuleToolsTests
    {
        private const string Subject = "KwModuleSubject";

        private float previousTimeScale;
#if KITWRIGHT_AUDIO
        private float previousMasterVolume;
#endif

        [SetUp]
        public void RememberGlobals()
        {
            previousTimeScale = Time.timeScale;
#if KITWRIGHT_AUDIO
            previousMasterVolume = AudioListener.volume;
#endif

            LogAssert.ignoreFailingMessages = true;
        }

        [TearDown]
        public void RestoreGlobals()
        {
            LogAssert.ignoreFailingMessages = false;
            Time.timeScale = previousTimeScale;
#if KITWRIGHT_AUDIO
            AudioListener.volume = previousMasterVolume;
            Call("stop_clip_preview");
#endif

            var leftover = GameObject.Find(Subject);
            if (leftover != null)
                Object.DestroyImmediate(leftover);
        }

        private static void AnsweredOrSaidNotInstalled(string tool, params string[] pairs)
        {
            var answer = Call(tool, pairs);
            var code = (string)answer["code"];

            Assert.IsFalse(
                code == "FUNCTION_FAILED" || code == "FUNCTION_INVOKE_ERROR",
                $"{tool} threw out of its own body: {answer}");
        }

        private static GameObject CreateSubject()
        {
            var subject = new GameObject(Subject);
            return subject;
        }

        [Test]
        public void CameraProjectionSettingsAndCullingMaskAllLandOnTheCamera()
        {
            var subject = CreateSubject();
            var camera = subject.AddComponent<Camera>();

            Ok("set_camera_projection", "projection", "orthographic", "size", "7.5", "game_object_name", Subject);
            Assert.IsTrue(camera.orthographic);
            Assert.AreEqual(7.5f, camera.orthographicSize, 0.001f);

            Ok("set_camera_projection", "projection", "perspective", "size", "42", "game_object_name", Subject);
            Assert.IsFalse(camera.orthographic);
            Assert.AreEqual(42f, camera.fieldOfView, 0.001f);
            Refused("set_camera_projection", "projection", "isometric", "game_object_name", Subject);

            Ok("set_camera_settings",
                "game_object_name", Subject, "near", "0.05", "far", "500",
                "background_color", "0,0,1,1", "clear_flags", "SolidColor");
            Assert.AreEqual(0.05f, camera.nearClipPlane, 0.001f);
            Assert.AreEqual(500f, camera.farClipPlane, 0.001f);
            Assert.AreEqual(CameraClearFlags.SolidColor, camera.clearFlags);
            Assert.AreEqual(Color.blue, camera.backgroundColor);

            Ok("set_camera_culling_mask", "layers", "Default", "game_object_name", Subject);
            Assert.AreEqual(1 << 0, camera.cullingMask, "'set' replaces the mask with exactly the layers named.");

            Ok("set_camera_culling_mask", "layers", "UI", "game_object_name", Subject, "mode", "add");
            Assert.AreEqual((1 << 0) | (1 << 5), camera.cullingMask);

            Ok("set_camera_culling_mask", "layers", "Default", "game_object_name", Subject, "mode", "remove");
            Assert.AreEqual(1 << 5, camera.cullingMask);
        }

#if KITWRIGHT_AUDIO
        [Test]
        public void AudioSourceAndListenerAreAddedWithTheValuesAskedFor()
        {
            var subject = CreateSubject();

            Ok("add_audio_source", "target", Subject, "volume", "0.25", "pitch", "1.5", "loop", "true");
            var source = subject.GetComponent<AudioSource>();
            Assert.IsNotNull(source, "add_audio_source should have added the component.");
            Assert.AreEqual(0.25f, source.volume, 0.001f);
            Assert.AreEqual(1.5f, source.pitch, 0.001f);
            Assert.IsTrue(source.loop);

            Ok("get_audio_source_info", "target", Subject);

            var listener = Call("add_audio_listener", "target", Subject);
            if ((bool)listener["success"] != true)
                Ok("add_audio_listener", "target", Subject, "allow_multiple", "true");

            Assert.IsNotNull(subject.GetComponent<AudioListener>());
        }

        [Test]
        public void AnAudioSourceRefusedForItsClipIsNotAddedAtAll()
        {
            var subject = CreateSubject();

            Assert.AreEqual("CLIP_NOT_FOUND",
                Code("add_audio_source", "target", Subject, "clip", "Assets/__KitWrightNoSuchClip.wav"));
            Assert.IsNull(subject.GetComponent<AudioSource>(),
                "A refused add must not leave the component behind.");

            Assert.AreEqual("MIXER_GROUP_NOT_FOUND",
                Code("add_audio_source", "target", Subject, "mixer_group", "Assets/__KitWrightNoSuchMixer.mixer/Master"));
            Assert.IsNull(subject.GetComponent<AudioSource>());

            Ok("add_audio_source", "target", Subject, "volume", "0.5");
            Assert.IsNotNull(subject.GetComponent<AudioSource>());
        }

        [Test]
        public void GlobalAudioSetsTheMasterVolumeAndThePreviewRefusesAClipThatIsNotThere()
        {
            Ok("set_global_audio", "volume", "0.3");
            Assert.AreEqual(0.3f, AudioListener.volume, 0.001f);

            Refused("play_clip_preview", "clip", "Assets/__KitWrightNoSuchClip.wav");

            Ok("stop_clip_preview");
        }
#endif

#if KITWRIGHT_AI
        [Test]
        public void NavMeshAgentsAndObstaclesAreAddedAndADestinationNeedsAnAgent()
        {
            var subject = CreateSubject();

            AnsweredOrSaidNotInstalled("add_nav_mesh_agent", "target", Subject, "speed", "6", "radius", "0.4");
            var agent = subject.GetComponent<UnityEngine.AI.NavMeshAgent>();
            if (agent == null)
                Assert.Ignore("The AI module is not installed, so there is no agent to check.");

            Assert.AreEqual(6f, agent.speed, 0.001f);
            Assert.AreEqual(0.4f, agent.radius, 0.001f);

            var obstacle = CreateSubject();
            obstacle.name = Subject + "Obstacle";
            try
            {
                Ok("add_nav_mesh_obstacle", "target", obstacle.name, "carving", "true");
                Assert.IsTrue(obstacle.GetComponent<UnityEngine.AI.NavMeshObstacle>().carving);

                AnsweredOrSaidNotInstalled("set_agent_destination", "target", Subject, "destination", "1,0,1");
                Refused("set_agent_destination", "target", obstacle.name, "destination", "1,0,1");
            }
            finally
            {
                Object.DestroyImmediate(obstacle);
            }
        }
#endif

        [TestCase("red", 1f, 0f, 0f, 1f)]
        [TestCase("#FF0000", 1f, 0f, 0f, 1f)]
        [TestCase("1,0,0", 1f, 0f, 0f, 1f)]
        [TestCase("(0, 1, 0, 0.5)", 0f, 1f, 0f, 0.5f)]
        public void TryParseColor_ReadsEachDocumentedSpelling(string text, float r, float g, float b, float a)
        {
            Assert.IsTrue(ValueConverter.TryParseColor(text, Color.white, out var color, out var error), error);
            Assert.AreEqual(new Color(r, g, b, a), color);
        }

        [TestCase("#12")]
        [TestCase("a,b,c")]
        [TestCase("1,2")]
        [TestCase("notacolor")]
        [TestCase("1,NaN,0")]
        public void TryParseColor_RefusesWhatItCannotRead(string text)
        {
            Assert.IsFalse(ValueConverter.TryParseColor(text, Color.white, out var color, out var error));
            Assert.IsNotEmpty(error);
            Assert.AreEqual(Color.white, color);
        }

        [Test]
        public void ArgumentsThatAreNotWhatTheyLookLikeAreRefusedInsteadOfGuessed()
        {
            Assert.AreEqual("INVALID_PARAM", Code("set_time_scale", "scale", "0,5"));
            Assert.AreEqual("INVALID_PARAM", Code("set_time_scale", "scale", "NaN"));
            Assert.AreEqual(1f, Time.timeScale, 0.001f);

            Assert.AreEqual("INVALID_PARAM", Code("log_message", "message", "hello", "log_type", "bogus"));
            foreach (var alias in new[] { "log", "debug", "information", "warn" })
                Assert.AreNotEqual("INVALID_PARAM", Code("log_message", "message", "alias " + alias, "log_type", alias), alias);
            foreach (var alias in new[] { "err", "fatal", "exception" })
            {
                LogAssert.Expect(LogType.Error, "[MCP] alias " + alias);
                Assert.AreNotEqual("INVALID_PARAM", Code("log_message", "message", "alias " + alias, "log_type", alias), alias);
            }
            Assert.AreEqual("INVALID_PARAM", Code("create_material", "name", "KwNeverMade", "color", "a,b,c"));
            Assert.AreEqual("INVALID_PARAM", Code("raycast_at_point", "x", "NaN", "y", "0"));
            Assert.AreEqual("INVALID_PARAM", Code("raycast_at_point", "x", "1", "y", "1", "origin", "foo"));
        }

        [Test]
        public void ColoursAreReadTheSameWayByEveryTool()
        {
            Assert.AreEqual("INVALID_PARAM", Code("create_material", "name", "KwNeverMade", "color", "255,0,0"));
            Assert.AreEqual("INVALID_PARAM", Code("set_lighting_settings", "fog_color", "  "));

            var fog = RenderSettings.fogColor;
            try
            {
                Ok("set_lighting_settings", "fog_color", "red");
                Assert.AreEqual(Color.red, RenderSettings.fogColor);
            }
            finally
            {
                RenderSettings.fogColor = fog;
            }
        }

        [Test]
        public void TimeScaleIsWrittenAndTheFrameStepperNeedsPlayMode()
        {
            var before = Time.timeScale;
            Assert.AreEqual("PLAY_MODE_REQUIRED", Code("set_time_scale", "scale", "0.25"));
            Assert.AreEqual(before, Time.timeScale, 0.001f);

            Refused("set_time_scale", "scale", "fast");

            Assert.AreEqual("PLAY_MODE_REQUIRED", Code("set_paused", "paused", "true"));
            Assert.AreEqual("PLAY_MODE_REQUIRED", Code("step_frame"));
        }

        [Test]
        public void ModifyBuildScenesRefusesASceneThatIsNotThere()
        {
            Refused("modify_build_scenes", "action", "add", "scene_path", "Assets/__KitWrightNoSuchScene.unity");
            Refused("modify_build_scenes", "action", "sideways", "scene_path", "Assets/__KitWrightNoSuchScene.unity");

            Ok("get_build_settings");
        }

        [Test]
        public void TheAddressableToolsAnswerWhetherOrNotThePackageIsInstalled()
        {
            const string path = "Assets/__KitWrightNoSuchAsset.prefab";

            AnsweredOrSaidNotInstalled("mark_addressable", "path", path);
            AnsweredOrSaidNotInstalled("set_addressable_address", "path", path, "address", "kw/test");
            AnsweredOrSaidNotInstalled("set_addressable_label", "path", path, "label", "kw", "add", "true");
            AnsweredOrSaidNotInstalled("unmark_addressable", "path", path);
        }

        [Test]
        public void TheAddressableToolsKeepAnEntryAndSeeAFolderEntry()
        {
            const string folder = "Assets/__KitWrightAddressables";
            const string marked = folder + "/marked.mat";
            const string inFolder = folder + "/inFolder.mat";
            const string group = "KitWrightTestGroup";
            const string label = "KitWrightTestLabel";
            AssetDatabase.CreateFolder("Assets", "__KitWrightAddressables");
            try
            {
                var shader = Shader.Find("Sprites/Default");
                AssetDatabase.CreateAsset(new Material(shader), marked);
                var unrelated = new Material(shader);
                AssetDatabase.CreateAsset(unrelated, inFolder);
                EditorUtility.SetDirty(unrelated);

                var first = Call("mark_addressable", "path", marked, "group", group, "address", "kw/a");
                if (!(bool)first["success"])
                {
                    var code = (string)first["code"];
                    if (code == "ADDRESSABLES_REQUIRED" || code == "NO_ADDRESSABLE_SETTINGS" || code == "UNKNOWN_FUNCTION")
                        Assert.Ignore(code);
                    Assert.Fail(first.ToString());
                }

                var again = Ok("mark_addressable", "path", marked)["data"];
                Assert.AreEqual("kw/a", (string)again["address"]);
                Assert.AreEqual(group, (string)again["group"]);
                Assert.IsTrue(EditorUtility.IsDirty(unrelated), "An unrelated unsaved asset must stay unsaved.");

                Ok("mark_addressable", "path", folder, "group", group, "address", "kw/folder");
                var info = Ok("get_addressable_info", "path", inFolder)["data"];
                Assert.IsTrue((bool)info["addressable"], info.ToString());
                Assert.AreEqual("kw/folder/inFolder.mat", (string)info["address"]);
                Assert.AreEqual("INHERITED_FROM_FOLDER", Code("set_addressable_address", "path", inFolder, "address", "kw/b"));
                Assert.AreEqual("INHERITED_FROM_FOLDER", Code("unmark_addressable", "path", inFolder));
                Assert.AreEqual(folder, (string)Ok("mark_addressable", "path", inFolder)["data"]["inherited_from_folder"]);

                Ok("set_addressable_label", "path", folder, "label", label);
                Ok("mark_addressable", "path", inFolder, "address", "kw/own");
                var own = Ok("get_addressable_info", "path", inFolder)["data"];
                CollectionAssert.Contains(own["labels"].Values<string>(), label, "A file split out of a folder keeps its labels.");
                Assert.AreEqual(folder, (string)Ok("unmark_addressable", "path", inFolder)["data"]["inherited_from_folder"]);
            }
            finally
            {
                Call("unmark_addressable", "path", marked);
                Call("unmark_addressable", "path", folder);
                RemoveAddressableGroup(group);
                RemoveAddressableLabel(label);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        private static object AddressableSettings() =>
            TypeResolver.Resolve("UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject")
                ?.GetProperty("Settings")?.GetValue(null);

        private static void RemoveAddressableLabel(string label)
        {
            var settings = AddressableSettings();
            settings?.GetType().GetMethod("RemoveLabel", new[] { typeof(string), typeof(bool) })
                ?.Invoke(settings, new object[] { label, true });
        }

        private static void RemoveAddressableGroup(string name)
        {
            var settings = AddressableSettings();
            var group = settings?.GetType().GetMethod("FindGroup", new[] { typeof(string) })
                ?.Invoke(settings, new object[] { name });
            if (group != null)
                settings.GetType().GetMethod("RemoveGroup", new[] { group.GetType() })?.Invoke(settings, new[] { group });
        }
    }
}
