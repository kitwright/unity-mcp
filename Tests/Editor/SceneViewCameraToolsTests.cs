// Copyright (C) KitWright. Licensed under MIT.

using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using static KitWright.Editor.Tests.ToolCall;

namespace KitWright.Editor.Tests
{
    /// <summary>
    /// The four Scene View camera writers. A batchmode run has no Scene View window at all, so the
    /// contract checked there is that each tool says so instead of throwing; run from an open editor
    /// the same test reads the camera back and the view is put where it was afterwards.
    /// </summary>
    public sealed class SceneViewCameraToolsTests
    {
        private const string Subject = "KwSceneViewSubject";
        private const string NoView = "NO_SCENE_VIEW";

        private static string Vector(JToken point) =>
            $"{(float)point["x"]},{(float)point["y"]},{(float)point["z"]}";

        [Test]
        public void TheSceneViewToolsMoveTheCameraOrSayThereIsNoSceneView()
        {
            var before = Call("get_scene_view_camera");
            if ((string)before["code"] == NoView)
            {
                // No window to drive. All three still have to answer, and none of them may throw:
                // a NO_SCENE_VIEW answer is the tool working, a FUNCTION_FAILED is not.
                Assert.AreEqual(NoView, Code("set_scene_view_camera", "pivot", "1,2,3"));
                Assert.AreEqual(NoView, Code("frame_object", "target", "Main Camera"));
                Assert.AreEqual(NoView, Code("align_view_to_object", "target", "Main Camera"));
                return;
            }

            var subject = new GameObject(Subject);
            subject.transform.position = new Vector3(12f, 3f, -4f);

            try
            {
                // Each answer is read back in the same call: a capture can follow at once, so none of
                // them may leave the view half way through an animation.
                var placed = Ok("set_scene_view_camera", "pivot", "1,2,3", "rotation", "30,45,0", "size", "12");
                Assert.AreEqual("1,2,3", Vector(placed["data"]["pivot"]));
                Assert.AreEqual(12f, (float)placed["data"]["size"], 0.01f);

                var framed = Ok("frame_object", "target", Subject);
                Assert.AreEqual(12f, (float)framed["data"]["pivot"]["x"], 0.01f);
                Assert.AreEqual(3f, (float)framed["data"]["pivot"]["y"], 0.01f);

                subject.transform.rotation = Quaternion.Euler(0f, 90f, 0f);
                var aligned = Ok("align_view_to_object", "target", Subject);
                Assert.AreEqual(90f, (float)aligned["data"]["rotation"]["y"], 0.1f);
                if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null)
                {
                    Assert.AreEqual(12f, (float)aligned["data"]["cameraPosition"]["x"], 0.05f);
                    Assert.AreEqual(-4f, (float)aligned["data"]["cameraPosition"]["z"], 0.05f);
                }

                Assert.AreEqual("GAME_OBJECT_NOT_FOUND", Code("frame_object", "target", "KwNothingCalledThis"));
                Assert.AreEqual("GAME_OBJECT_NOT_FOUND", Code("align_view_to_object", "target", "KwNothingCalledThis"));
                Assert.AreEqual("INVALID_VECTOR", Code("set_scene_view_camera", "pivot", "over there"));
            }
            finally
            {
                Object.DestroyImmediate(subject);

                // Whoever is running this from an open editor gets their view back.
                Call("set_scene_view_camera",
                    "pivot", Vector(before["data"]["pivot"]),
                    "rotation", Vector(before["data"]["rotation"]),
                    "size", ((float)before["data"]["size"]).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }
}
