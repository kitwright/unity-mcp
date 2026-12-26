// Copyright (C) KitWright. Licensed under MIT.

using System.Collections;
using System.Collections.Generic;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System.Text;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace KitWright.Editor.Tests
{
    public sealed class InputInteractionFunctionsTests
    {
        // Static, not a captured local: a lambda's closure is allocated when the method starts,
        // before EnterPlayMode reloads the domain, and the restored iterator gets it back as null.
        private static int s_clicks;

        private static void CountClick() => s_clicks++;

        [Test]
        public void ChoiceError_NamesAValueItDoesNotKnow_AndLetsAKnownOrOmittedOneThrough()
        {
            Assert.IsNull(InputInteractionFunctions.ChoiceError("button", "Right", "left", "right", "middle"));
            Assert.IsNull(InputInteractionFunctions.ChoiceError("button", null, "left", "right", "middle"));
            Assert.IsNull(InputInteractionFunctions.ChoiceError("button", " ", "left", "right", "middle"));

            var refused = InputInteractionFunctions.ChoiceError("button", "banana", "left", "right", "middle");

            StringAssert.Contains("INVALID_PARAM", refused);
            StringAssert.Contains("banana", refused);
            StringAssert.Contains("left, right, middle", refused);
        }

        [Test]
        public void FromImagePoint_ScalesUpAndFlipsAScreenshotPoint()
        {
            var screen = new Vector2(1080f, 1920f);

            Assert.AreEqual(new Vector2(540f, 420f), InputInteractionFunctions.FromImagePoint(new Vector2(144f, 400f), 288, screen));
            Assert.AreEqual(new Vector2(0f, 1920f), InputInteractionFunctions.FromImagePoint(Vector2.zero, 288, screen));

            var untouched = new Vector2(10f, 20f);
            Assert.IsNull(InputInteractionFunctions.MapFromImage(0, ref untouched));
            Assert.AreEqual(new Vector2(10f, 20f), untouched);
            StringAssert.Contains("INVALID_PARAM", InputInteractionFunctions.MapFromImage(-1, ref untouched));
        }

        [Test]
        public void PressHandlerOf_FindsClickAndPointerDownHandlersUpTheChain()
        {
            var slider = new GameObject("KwSlider", typeof(RectTransform), typeof(Slider));
            var handle = new GameObject("KwHandle", typeof(RectTransform), typeof(Image));
            var panel = new GameObject("KwPanel", typeof(RectTransform), typeof(Image));
            try
            {
                handle.transform.SetParent(slider.transform, false);

                Assert.AreSame(slider, UIFunctions.PressHandlerOf(handle), "a Slider acts on pointer-down, with no click handler");
                Assert.IsNull(UIFunctions.PressHandlerOf(panel));
            }
            finally
            {
                Object.DestroyImmediate(slider);
                Object.DestroyImmediate(panel);
            }
        }

        // ExecuteAlways: an EventSystem and a raycaster only register themselves while they run.
        [ExecuteAlways]
        private sealed class EditModeEventSystem : EventSystem
        {
        }

        [ExecuteAlways]
        private sealed class OneTargetRaycaster : BaseRaycaster
        {
            public GameObject Target;

            public override Camera eventCamera => null;

            public override void Raycast(PointerEventData eventData, List<RaycastResult> results) =>
                results.Add(new RaycastResult { gameObject = Target, module = this });
        }

        [Test]
        public void RaycastAtPoint_NamesTheSameHandlerForTheHitAsForTheClick()
        {
            var slider = new GameObject("KwSlider", typeof(RectTransform), typeof(Slider));
            var handle = new GameObject("KwHandle", typeof(RectTransform), typeof(Image));
            var panel = new GameObject("KwPanel", typeof(RectTransform), typeof(Image));
            var events = new GameObject("KwEvents", typeof(EditModeEventSystem), typeof(OneTargetRaycaster));
            try
            {
                handle.transform.SetParent(slider.transform, false);
                var raycaster = events.GetComponent<OneTargetRaycaster>();
                raycaster.Target = handle;

                var data = JObject.Parse(UIFunctions.RaycastAtPoint(1, 1))["data"];

                Assert.AreEqual("KwSlider/KwHandle", (string)data["hits"][0]["path"]);
                Assert.AreEqual("KwSlider", (string)data["click_receiver"]["path"]);
                Assert.IsTrue(JToken.DeepEquals(data["click_receiver"], data["hits"][0]["click_handler"]), data.ToString());

                raycaster.Target = panel;
                data = JObject.Parse(UIFunctions.RaycastAtPoint(1, 1))["data"];

                Assert.AreEqual("KwPanel", (string)data["swallowed_by"]["path"]);
                Assert.IsFalse(data["hits"][0]["click_handler"] is JObject, data.ToString());
            }
            finally
            {
                foreach (var go in new[] { slider, panel, events })
                    Object.DestroyImmediate(go);
            }
        }

        private sealed class OwnClickButton : Button
        {
            public override void OnPointerClick(PointerEventData eventData) => CountClick();
        }

        private sealed class PlainSubclassButton : Button
        {
        }

        [TestCase(typeof(Button), true)]
        [TestCase(typeof(PlainSubclassButton), true)]
        [TestCase(typeof(Toggle), true)]
        [TestCase(typeof(Slider), true)]
        [TestCase(typeof(Scrollbar), true)]
        [TestCase(typeof(InputField), true)]
        [TestCase(typeof(Dropdown), false)]
        [TestCase(typeof(OwnClickButton), false)]
        public void RefusalReason_SaysLeftButtonOnlyOfWhatIsKnownToIgnoreTheOthers(System.Type type, bool leftOnly)
        {
            var go = new GameObject("KwSelectable", typeof(RectTransform));
            try
            {
                var selectable = (Selectable)go.AddComponent(type);

                Assert.IsNull(InputInteractionFunctions.RefusalReason(selectable, PointerEventData.InputButton.Left));
                foreach (var other in new[] { PointerEventData.InputButton.Right, PointerEventData.InputButton.Middle })
                    Assert.AreEqual(leftOnly ? "reacts to the left button only" : null,
                        InputInteractionFunctions.RefusalReason(selectable, other));
                Assert.AreEqual(type == typeof(OwnClickButton), InputInteractionFunctions.HandlesPressItself(selectable));

                selectable.interactable = false;
                Assert.AreEqual("is not interactable", InputInteractionFunctions.RefusalReason(selectable, PointerEventData.InputButton.Right));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

#if KITWRIGHT_PHYSICS || KITWRIGHT_PHYSICS2D
        [ExecuteAlways]
        private sealed class MouseMessages : MonoBehaviour
        {
            public string Seen = string.Empty;
            private void OnMouseDown() => Seen += "down ";
            private void OnMouseUp() => Seen += "up ";
            private void OnMouseUpAsButton() => Seen += "asButton ";
        }

        [Test]
        public void HandlesMouseMessages_IsFalseForAColliderNoScriptListensOn()
        {
            var go = new GameObject("KwNoMouseMessages");
            try
            {
                Assert.IsFalse(InputInteractionFunctions.HandlesMouseMessages(go));
                go.AddComponent<MouseMessages>();
                Assert.IsTrue(InputInteractionFunctions.HandlesMouseMessages(go));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void SendClickMessages_KeepsUnitysOrder()
        {
            var go = new GameObject("KwMouseMessages");
            try
            {
                var messages = go.AddComponent<MouseMessages>();

                InputInteractionFunctions.SendClickMessages(new List<GameObject> { go });

                Assert.AreEqual("down asButton up ", messages.Seen);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }
#endif

        [UnityTest]
        public IEnumerator TryClickUiDocument_PressesAButtonOfAPanelNoRaycasterKnows()
        {
            // A runtime panel is only laid out for sure while the player loop runs.
            yield return new EnterPlayMode();
            s_clicks = 0;

            var settings = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            settings.sortingOrder = 30000;
            var go = new GameObject("KwUiDocument");
            try
            {
                var document = go.AddComponent<UnityEngine.UIElements.UIDocument>();
                document.panelSettings = settings;
                var button = new UnityEngine.UIElements.Button(CountClick);
                button.style.width = 200;
                button.style.height = 100;
                document.rootVisualElement.Add(button);
                for (var i = 0; i < 5; i++)
                    yield return null;

                var bounds = button.worldBound;
                var laidOut = !float.IsNaN(bounds.width) && bounds.width > 0f;
                if (!laidOut && Application.isBatchMode)
                    Assert.Ignore("This batchmode run does not lay runtime panels out.");
                Assert.IsTrue(laidOut, "The panel was not laid out: " + bounds);

                // At the panel's scale of 1 a screen point is a panel point, counted from the other edge.
                var screen = new Vector2(1000f, 1000f);
                var at = new Vector2(bounds.center.x, screen.y - bounds.center.y);
                var results = new StringBuilder();

                Assert.IsTrue(InputInteractionFunctions.TryClickUiDocument(results, at, screen,
                    PointerEventData.InputButton.Left, out _), results.ToString());
                Assert.AreEqual(1, s_clicks, results.ToString());

                button.SetEnabled(false);
                Assert.IsFalse(InputInteractionFunctions.TryClickUiDocument(results, at, screen,
                    PointerEventData.InputButton.Left, out var hit), results.ToString());
                Assert.IsTrue(hit, results.ToString());
                Assert.AreEqual(1, s_clicks, results.ToString());
                StringAssert.Contains("is disabled, not clicked", results.ToString());
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(settings);
            }

            yield return new ExitPlayMode();
        }

#if KITWRIGHT_PHYSICS && KITWRIGHT_PHYSICS2D
        private static readonly Vector2 Centre = new Vector2(0.5f, 0.5f);

        // Far from the origin and drawn last, so nothing of the open scene is hit.
        private static GameObject Place(string name, float x, params System.Type[] components)
        {
            var go = new GameObject(name, components);
            go.transform.position = new Vector3(9000f + x, 9000f, 0f);
            return go;
        }

        private static Camera PlaceCamera(string name, float x, float depth)
        {
            var camera = Place(name, x, typeof(Camera)).GetComponent<Camera>();
            camera.transform.position += Vector3.back * 10f;
            camera.depth = depth;
            camera.clearFlags = CameraClearFlags.SolidColor;
            return camera;
        }

        [Test]
        public void MouseMessageTargets_AreThe3DAndThe2DHit_EachByItsBody()
        {
            var camera = PlaceCamera("KwCamera", 0f, 90f);
            var body = Place("KwBody", 0f, typeof(Rigidbody));
            var part = Place("KwPart", 0f, typeof(BoxCollider));
            var body2D = Place("KwBody2D", 0f, typeof(Rigidbody2D));
            var part2D = Place("KwPart2D", 0f, typeof(BoxCollider2D));
            try
            {
                CollectionAssert.AreEqual(new[] { part, part2D }, InputInteractionFunctions.MouseMessageTargets(Centre), "a collider alone");

                part.transform.SetParent(body.transform);
                part2D.transform.SetParent(body2D.transform);
                CollectionAssert.AreEqual(new[] { body, body2D }, InputInteractionFunctions.MouseMessageTargets(Centre));

                part.layer = LayerMask.NameToLayer("Ignore Raycast");
                CollectionAssert.AreEqual(new[] { body2D }, InputInteractionFunctions.MouseMessageTargets(Centre));

                part2D.layer = LayerMask.NameToLayer("Water");
                camera.eventMask = ~(1 << part2D.layer);
                CollectionAssert.IsEmpty(InputInteractionFunctions.MouseMessageTargets(Centre), "the camera sends no events to that layer");
            }
            finally
            {
                foreach (var go in new[] { camera.gameObject, body, body2D, part, part2D })
                    Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void MouseMessageTargets_ReadThePointInTheCamerasPartOfTheScreen_AndTheCameraDrawnLastWins()
        {
            var camera = PlaceCamera("KwCamera", 0f, 90f);
            var above = PlaceCamera("KwCameraAbove", 100f, 91f);
            var seen = Place("KwSeen", 0f, typeof(BoxCollider));
            var seenAbove = Place("KwSeenAbove", 100f, typeof(BoxCollider));
            try
            {
                CollectionAssert.AreEqual(new[] { seenAbove }, InputInteractionFunctions.MouseMessageTargets(Centre));

                seenAbove.SetActive(false);
                CollectionAssert.IsEmpty(InputInteractionFunctions.MouseMessageTargets(Centre), "it clears the screen, so the first one is not seen");

                above.clearFlags = CameraClearFlags.Depth;
                CollectionAssert.AreEqual(new[] { seen }, InputInteractionFunctions.MouseMessageTargets(Centre));

                above.enabled = false;
                camera.rect = new Rect(0.5f, 0f, 0.5f, 1f);
                CollectionAssert.AreEqual(new[] { seen }, InputInteractionFunctions.MouseMessageTargets(new Vector2(0.75f, 0.5f)));
                CollectionAssert.DoesNotContain(InputInteractionFunctions.MouseMessageTargets(new Vector2(0.25f, 0.5f)), seen);
            }
            finally
            {
                foreach (var go in new[] { camera.gameObject, above.gameObject, seen, seenAbove })
                    Object.DestroyImmediate(go);
            }
        }
#endif

        // One Play Mode session for every case: simulate_mouse_click refuses outside it, and each
        // entry costs seconds. The canvas sorts above anything the open scene brings along.
        [UnityTest]
        public IEnumerator SimulateMouseClick_PressesAButtonOnceAndOnlyWhenUguiWould()
        {
            yield return new EnterPlayMode();
            s_clicks = 0;

            if (EventSystem.current == null)
                new GameObject("KwClickEventSystem", typeof(EventSystem));

            var canvasGo = new GameObject("KwClickCanvas", typeof(Canvas), typeof(GraphicRaycaster), typeof(CanvasGroup));
            var canvas = canvasGo.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = short.MaxValue;
            var group = canvasGo.GetComponent<CanvasGroup>();

            var buttonGo = new GameObject("KwClickButton", typeof(RectTransform), typeof(Image), typeof(Button));
            Stretch(buttonGo, canvasGo.transform);
            var button = buttonGo.GetComponent<Button>();
            button.onClick.AddListener(CountClick);

            var labelGo = new GameObject("KwClickLabel", typeof(RectTransform), typeof(Text));
            Stretch(labelGo, buttonGo.transform);
            var label = labelGo.GetComponent<Text>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.text = "Label";
            label.raycastTarget = false;

            // One frame, so the canvas has been drawn and its graphics have a depth to raycast by.
            yield return null;

            int x = Screen.width / 2, y = Screen.height / 2;

            // Clamped to the edge, this would press the full-screen button.
            if (InputInteractionFunctions.TryGetGameViewRenderSize(out _))
            {
                var offScreen = InputInteractionFunctions.SimulateMouseClick(1000000, y);
                StringAssert.Contains("INVALID_PARAM", offScreen);
                Assert.AreEqual(0, s_clicks, offScreen);
            }

            var answer = InputInteractionFunctions.SimulateMouseClick(x, y);

            // An overlay canvas only gets a depth for its graphics in a render pass, and GraphicRaycaster skips a
            // graphic without one: a batchmode run, or an editor whose Game View is not repainting, has none, so
            // the EventSystem sees nothing and the tool falls back to invoking the button directly.
            if ((Application.isBatchMode || buttonGo.GetComponent<Image>().depth == -1) && !answer.Contains("EventSystem: clicked on"))
                Assert.Ignore("The canvas has no render pass here (batchmode, or a Game View that is not repainting), " +
                              "so its graphics have no depth for the EventSystem to raycast by: " + answer);

            StringAssert.Contains("clicked on 'KwClickButton'", answer);
            Assert.AreEqual(1, s_clicks, "A hit on the Button's own Image fires onClick once. " + answer);

            foreach (var other in new[] { "right", "middle" })
            {
                answer = InputInteractionFunctions.SimulateMouseClick(x, y, other);
                Assert.AreEqual(1, s_clicks, $"A uGUI Button does not react to the {other} button. " + answer);
                StringAssert.Contains("left button only", answer);
                StringAssert.Contains("CLICK_NOT_HANDLED", answer);
            }

            label.raycastTarget = true;
            answer = InputInteractionFunctions.SimulateMouseClick(x, y);
            StringAssert.Contains("clicked on 'KwClickLabel'", answer);
            Assert.AreEqual(2, s_clicks, "A hit on the child Text bubbles to the Button and fires it once. " + answer);

            label.raycastTarget = false;
            button.interactable = false;
            answer = InputInteractionFunctions.SimulateMouseClick(x, y);
            Assert.AreEqual(2, s_clicks, "A non-interactable Button is not pressed. " + answer);
            StringAssert.Contains("'KwClickButton' is not interactable", answer);
            StringAssert.Contains("CLICK_NOT_HANDLED", answer);
            StringAssert.DoesNotContain("clicked on", answer);

            button.interactable = true;
            // A block of its own: a capture in the method's scope is made before Play Mode and lost on the reload.
            {
                var self = button;
                UnityEngine.Events.UnityAction disableSelf = () => self.interactable = false;
                button.onClick.AddListener(disableSelf);
                answer = InputInteractionFunctions.SimulateMouseClick(x, y);
                Assert.AreEqual(3, s_clicks, answer);
                StringAssert.DoesNotContain("not interactable", answer, "it was when it was pressed");
                button.onClick.RemoveListener(disableSelf);
                button.interactable = true;
            }

            var cover = new GameObject("KwClickCover", typeof(RectTransform), typeof(Image));
            Stretch(cover, canvasGo.transform);
            yield return null;

            answer = InputInteractionFunctions.SimulateMouseClick(x, y);
            Assert.AreEqual(3, s_clicks, answer);
            StringAssert.Contains("CLICK_NOT_HANDLED", answer);
            StringAssert.Contains("nothing pressed. 'KwClickCanvas/KwClickCover' was hit", answer);
            StringAssert.Contains("Clickable under it: 'KwClickCanvas/KwClickButton", answer);
            StringAssert.DoesNotContain("clicked on", answer);

            button.gameObject.SetActive(false);
            answer = InputInteractionFunctions.SimulateMouseClick(x, y);
            StringAssert.Contains("Nothing clickable lies under that point", answer);
            button.gameObject.SetActive(true);
            Object.DestroyImmediate(cover);

            var own = new GameObject("KwOwnClickButton", typeof(RectTransform), typeof(Image), typeof(OwnClickButton));
            Stretch(own, canvasGo.transform);
            yield return null;

            answer = InputInteractionFunctions.SimulateMouseClick(x, y, "right");
            Assert.AreEqual(4, s_clicks, answer);
            StringAssert.Contains("clicked on 'KwOwnClickButton'", answer);
            StringAssert.DoesNotContain("left button only", answer);
            own.GetComponent<Button>().interactable = false;
            answer = InputInteractionFunctions.SimulateMouseClick(x, y);
            Assert.AreEqual(5, s_clicks, answer);
            StringAssert.Contains("is not interactable, but its class overrides the click handler", answer);
            Object.DestroyImmediate(own);
            s_clicks = 3;

            group.interactable = false;
            yield return null;

            answer = InputInteractionFunctions.SimulateMouseClick(x, y);
            Assert.AreEqual(3, s_clicks, "A CanvasGroup that is not interactable disables the Button under it. " + answer);
            StringAssert.Contains("'KwClickButton' is not interactable", answer);

            yield return new ExitPlayMode();
        }

        // The fallback answers when no raycast did, so it has to stand in for one: the button on top,
        // measured with its canvas's camera, and nothing when something covers it.
        [UnityTest]
        public IEnumerator DirectButtonFallback_PressesOnlyTheButtonARaycastWouldHaveHit()
        {
            yield return new EnterPlayMode();

            var cameraGo = new GameObject("KwFallbackCamera", typeof(Camera));
            var cameraCanvas = NewCanvas("KwCameraCanvas", RenderMode.ScreenSpaceCamera, 0);
            cameraCanvas.worldCamera = cameraGo.GetComponent<Camera>();
            NewButton("KwCameraButton", cameraCanvas);
            yield return null;

            var point = new Vector2(Screen.width / 2f, Screen.height / 2f);
            var answer = Fallback(point);
            StringAssert.Contains("invoked 'KwCameraButton'", answer,
                "a camera canvas's rect is in world space, so it has to be measured with that camera");

            NewButton("KwUnder", NewCanvas("KwUnderCanvas", RenderMode.ScreenSpaceOverlay, 32000));
            NewButton("KwOver", NewCanvas("KwOverCanvas", RenderMode.ScreenSpaceOverlay, 32001));
            yield return null;

            answer = Fallback(point);
            StringAssert.Contains("invoked 'KwOver'", answer, "the button drawn on top, not the first one the scene lists");

            var cover = new GameObject("KwCover", typeof(RectTransform), typeof(Image));
            Stretch(cover, NewCanvas("KwCoverCanvas", RenderMode.ScreenSpaceOverlay, 32002).transform);
            yield return null;

            answer = Fallback(point);
            StringAssert.Contains("'KwOver' is covered by 'KwCover', not invoked", answer);

            yield return new ExitPlayMode();
        }

        private static string Fallback(Vector2 point)
        {
            var results = new System.Text.StringBuilder();
            InputInteractionFunctions.AppendDirectButtonFallback(results, point, PointerEventData.InputButton.Left, out _);
            return results.ToString();
        }

        private static Canvas NewCanvas(string name, RenderMode mode, int order)
        {
            var canvas = new GameObject(name, typeof(Canvas)).GetComponent<Canvas>();
            canvas.renderMode = mode;
            canvas.sortingOrder = order;
            return canvas;
        }

        private static void NewButton(string name, Canvas canvas)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            Stretch(go, canvas.transform);
        }

        private static void Stretch(GameObject child, Transform parent)
        {
            var rect = child.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.sizeDelta = Vector2.zero;
        }
    }
}
