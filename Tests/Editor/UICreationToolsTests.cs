// Copyright (C) KitWright. Licensed under MIT.

using System.Linq;
using KitWright.Editor.Tools;
using UnityEditor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using static KitWright.Editor.Tests.ToolCall;

namespace KitWright.Editor.Tests
{
    /// <summary>
    /// The uGUI builders: a canvas and the button, text and image that go under it, plus the rect
    /// transform tool that positions them. None had a test, and between them they are how an agent
    /// builds a screen - a canvas made without its scaler, or a child anchored to nothing, is a screen
    /// that looks right in the inspector and wrong on a device.
    /// The types are matched by name rather than referenced, so this compiles with or without a direct
    /// reference to UnityEngine.UI.
    /// </summary>
    public sealed class UICreationToolsTests
    {
        private const string Canvas = "KwUiCanvas";
        private const string Button = "KwUiButton";
        private const string Label = "KwUiLabel";
        private const string Image = "KwUiImage";

        private EventSystem _preexistingEventSystem;

        [SetUp]
        public void RequireTheUiTools()
        {
            if (ToolRegistry.GetMethod("create_canvas") == null)
                Assert.Ignore("The uGUI tools are compiled out without the com.unity.ugui package.");

            // The canvas tool adds one on demand; left behind, it stops every later test that needs a scene without one.
            _preexistingEventSystem = Object.FindAnyObjectByType<EventSystem>();
        }

        [TearDown]
        public void DestroyTheCanvas()
        {
            var canvas = GameObject.Find(Canvas);
            if (canvas != null)
                Object.DestroyImmediate(canvas);

            var eventSystem = Object.FindAnyObjectByType<EventSystem>();
            if (eventSystem != null && eventSystem != _preexistingEventSystem)
                Object.DestroyImmediate(eventSystem.gameObject);
        }

        private static GameObject Find(string name)
        {
            var found = GameObject.Find(name);
            Assert.IsNotNull(found, $"'{name}' is not in the scene.");
            return found;
        }

        private static Component ComponentNamed(GameObject go, string typeName)
        {
            var component = go.GetComponents<Component>()
                .FirstOrDefault(c => c != null && c.GetType().Name == typeName);

            Assert.IsNotNull(component,
                $"'{go.name}' carries [{string.Join(", ", go.GetComponents<Component>().Select(c => c == null ? "null" : c.GetType().Name))}], no {typeName}.");
            return component;
        }

        private static string TextOf(Component component) =>
            component.GetType().GetProperty("text")?.GetValue(component) as string;

        [Test]
        public void CreateCanvasMakesAScalerAndARaycasterTooBecauseAScreenNeedsBoth()
        {
            Ok("create_canvas", "name", Canvas);

            var canvas = Find(Canvas);
            ComponentNamed(canvas, "Canvas");
            ComponentNamed(canvas, "CanvasScaler");
            ComponentNamed(canvas, "GraphicRaycaster");
        }

        // TextMeshPro once the project has its Essential Resources, legacy Text before.
        private static string LabelType => Resources.Load("TMP Settings") != null ? "TextMeshProUGUI" : "Text";

        [Test]
        public void CreateTextKeepsASizeThatTextMeshProTakesForItsDefault()
        {
            if (Resources.Load("TMP Settings") == null)
                Assert.Ignore("TMP Essential Resources are not imported.");

            Ok("create_canvas", "name", Canvas);
            Ok("create_text", "name", Label, "text", "x", "parent_name", Canvas, "size", "100,100");

            Assert.AreEqual(new Vector2(100, 100), ((RectTransform)Find(Label).transform).sizeDelta);
        }

        [Test]
        public void ButtonTextAndImageAllLandUnderTheCanvasTheyNamed()
        {
            Ok("create_canvas", "name", Canvas);

            Ok("create_button", "name", Button, "text", "Play", "parent_name", Canvas, "size", "200,50");
            var button = Find(Button);
            Assert.AreEqual(Canvas, button.transform.parent.name, "The button belongs under the canvas it named.");
            ComponentNamed(button, "Button");
            Assert.AreEqual("Play", TextOf(ComponentNamed(button.transform.GetChild(0).gameObject, LabelType)),
                "The label the caller asked for has to end up in the button's own text child.");

            Ok("create_text", "name", Label, "text", "Score: 0", "parent_name", Canvas, "font_size", "24");
            Assert.AreEqual("Score: 0", TextOf(ComponentNamed(Find(Label), LabelType)));

            Ok("create_image", "name", Image, "parent_name", Canvas, "color", "1,0,0,1", "size", "64,64");
            var image = ComponentNamed(Find(Image), "Image");
            Assert.AreEqual(Color.red, (Color)image.GetType().GetProperty("color").GetValue(image));

            Refused("create_button", "name", "KwOrphan", "text", "x", "parent_name", "KwNoSuchCanvas");
        }

        [Test]
        public void CreatorsAnswerTheInstanceIdTheNextCallCanUse()
        {
            var canvas = Ok("create_canvas", "name", Canvas);
            Assert.IsNotNull(canvas["data"]?["instanceId"]);

            var image = Ok("create_image", "name", Image, "parent_name", Canvas);
            Ok("set_rect_transform", "target", image["data"]["instanceId"].ToString(), "size", "12,34");

            Assert.AreEqual(new Vector2(12f, 34f), ((RectTransform)Find(Image).transform).sizeDelta);
        }

        [Test]
        public void SetRectTransformReleasesAStaleLayoutDriveAndWarnsAboutALiveOne()
        {
            Ok("create_canvas", "name", Canvas);
            Ok("create_image", "name", Image, "parent_name", Canvas);
            Ok("create_image", "name", "KwDrivenChild", "parent_name", Image);
            Ok("add_component", "target", Image, "component_type", "VerticalLayoutGroup");
            UnityEngine.Canvas.ForceUpdateCanvases();

            var driven = Ok("set_rect_transform", "target", "KwDrivenChild", "size", "10,10");
            StringAssert.Contains("VerticalLayoutGroup", driven.ToString(), "The layout overwrites this write.");

            Ok("add_component", "target", "KwDrivenChild", "component_type", "LayoutElement");
            Ok("set_component_properties", "target", "KwDrivenChild", "component", "LayoutElement",
                "properties", "{\"ignoreLayout\":true}");
            var freed = Ok("set_rect_transform", "target", "KwDrivenChild", "anchor", "top-right");

            var rect = (RectTransform)Find("KwDrivenChild").transform;
            Assert.IsNull(rect.drivenByObject, "A rect still driven is saved as zeros.");
            Assert.AreEqual(Vector2.one, rect.anchorMin);
            StringAssert.DoesNotContain("Warning", freed.ToString());
        }

        [Test]
        public void SetRectTransformAppliesTheAnchorPositionAndSizeItWasGiven()
        {
            Ok("create_canvas", "name", Canvas);
            Ok("create_image", "name", Image, "parent_name", Canvas);

            Ok("set_rect_transform",
                "target", Image, "anchor", "top-left", "anchored_position", "12,-34", "size", "80,90",
                "pivot", "0,1");

            var rect = (RectTransform)Find(Image).transform;
            Assert.AreEqual(new Vector2(0f, 1f), rect.anchorMin, "top-left anchors both corners to the top left.");
            Assert.AreEqual(new Vector2(0f, 1f), rect.anchorMax);
            Assert.AreEqual(new Vector2(12f, -34f), rect.anchoredPosition);
            Assert.AreEqual(new Vector2(80f, 90f), rect.sizeDelta);
            Assert.AreEqual(new Vector2(0f, 1f), rect.pivot);

            Refused("set_rect_transform", "target", "KwNothingCalledThis", "size", "10,10");
        }

        [Test]
        public void UndoingCreateCanvasRemovesTheEventSystemItAdded()
        {
            if (_preexistingEventSystem != null)
                Assert.Ignore("The open scene already has an EventSystem.");

            Undo.IncrementCurrentGroup();
            Ok("create_canvas", "name", Canvas);
            Undo.PerformUndo();

            Assert.IsTrue(Object.FindAnyObjectByType<EventSystem>() == null);
        }
    }
}
