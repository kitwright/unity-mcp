// Copyright (C) KitWright. Licensed under MIT.

using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using static KitWright.Editor.Tests.ToolCall;

namespace KitWright.Editor.Tests
{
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
                Assert.AreEqual(NoView, Code("set_scene_view_camera", "pivot", "1,2,3"));
                Assert.AreEqual(NoView, Code("frame_object", "target", "Main Camera"));
                Assert.AreEqual(NoView, Code("align_view_to_object", "target", "Main Camera"));
                return;
            }

            var subject = new GameObject(Subject);
            subject.transform.position = new Vector3(12f, 3f, -4f);

            try
            {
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

                Call("set_scene_view_camera",
                    "pivot", Vector(before["data"]["pivot"]),
                    "rotation", Vector(before["data"]["rotation"]),
                    "size", ((float)before["data"]["size"]).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }
}
