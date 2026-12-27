// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Text;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.UIElements;
using Button = UnityEngine.UI.Button;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("InputSimulation")]
    internal static class InputInteractionFunctions
    {
        [Description("Click in Play Mode by dispatching UI and physics events (no Input System needed). Screen pixels, origin " +
                     "bottom-left; for capture_game_view image pixels pass image_width.")]
        [SimulatesInput]
        public static string SimulateMouseClick(
            [ToolParam("Screen X")] int x,
            [ToolParam("Screen Y")] int y,
            [ToolParam("left (default), right or middle", Required = false)] string button = "left",
            [ToolParam(ImageWidthText, Required = false)] int image_width = 0)
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.ErrorMessage("PLAY_MODE_REQUIRED", "SimulateMouseClick only works in Play Mode.");

            var buttonError = ChoiceError("button", button, "left", "right", "middle");
            if (buttonError != null)
                return buttonError;

            try
            {
                var point = new Vector2(x, y);
                var mapError = MapFromImage(image_width, ref point);
                if (mapError != null)
                    return mapError;

                if (TryGetGameViewRenderSize(out var size) &&
                    (point.x < 0f || point.y < 0f || point.x > size.x || point.y > size.y))
                    return ToolResultFormatter.Error("INVALID_PARAM", new
                    {
                        x = point.x,
                        y = point.y,
                        render_width = size.x,
                        render_height = size.y,
                        hint = "Off screen, nothing clicked. Pass screen pixels from the bottom-left, or image_width for a point read off a capture."
                    });

                var results = new StringBuilder();
                var inputButton = ParseButton(button);
                var uiPosition = ResolveUiClickPosition(point.x, point.y, out var uiMessage);
                var viewportPosition = ResolveViewportClickPosition(point.x, point.y, out var viewportMessage);

                if (!string.IsNullOrEmpty(uiMessage))
                    results.AppendLine(uiMessage);
                if (!string.IsNullOrEmpty(viewportMessage))
                    results.AppendLine(viewportMessage);

                var pressedUi = AppendUiClickResult(results, Mathf.RoundToInt(uiPosition.x), Mathf.RoundToInt(uiPosition.y), inputButton, out var hitUi);
                var pressedObject = AppendPhysicsClickResult(results, viewportPosition, inputButton, out var hitObject);

                var summary = FormattableString.Invariant($"Mouse {button} click at ({point.x:0.#}, {point.y:0.#}) -> UI({uiPosition.x:F1}, {uiPosition.y:F1}) viewport({viewportPosition.x:F3}, {viewportPosition.y:F3}):\n{results}");
                return pressedUi || pressedObject
                    ? summary
                    : ToolResultFormatter.Error(hitUi || hitObject ? "CLICK_NOT_HANDLED" : "NOTHING_AT_POINT",
                        new { x = point.x, y = point.y }, summary);
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
        }

        internal const string ImageWidthText =
            "Width of the captured image x,y were read off; they then count from its top-left. Omit for screen pixels.";

        internal static Vector2 FromImagePoint(Vector2 point, int imageWidth, Vector2 screen)
        {
            var scale = screen.x / imageWidth;
            return new Vector2(point.x * scale, screen.y - point.y * scale);
        }

        // Turns an image point into screen pixels in place; 0 means it already is one.
        internal static string MapFromImage(int imageWidth, ref Vector2 point)
        {
            if (imageWidth == 0)
                return null;
            if (imageWidth < 0)
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "image_width", provided = imageWidth, expected = "a positive width" });
            if (!TryGetGameViewRenderSize(out var screen))
                return ToolResultFormatter.Error("GAME_VIEW_SIZE_UNAVAILABLE",
                    new { hint = "Open the Game view, or pass screen pixels without image_width." });

            point = FromImagePoint(point, imageWidth, screen);
            return null;
        }

        private static Vector2 ResolveUiClickPosition(float x, float y, out string message)
        {
            message = null;

            if (!TryGetGameViewRenderSize(out var renderSize))
                return new Vector2(x, y);

            if (renderSize.x <= 0f || renderSize.y <= 0f)
                return new Vector2(x, y);

            message = FormattableString.Invariant($"  UI mapping: input ({x:F1}, {y:F1}) in render {renderSize.x:F0}x{renderSize.y:F0}");
            return new Vector2(x, y);
        }

        private static Vector2 ResolveViewportClickPosition(float x, float y, out string message)
        {
            message = null;

            if (!TryGetGameViewRenderSize(out var renderSize) || renderSize.x <= 0f || renderSize.y <= 0f)
                return new Vector2(0.5f, 0.5f);

            var viewport = new Vector2(x / Mathf.Max(1f, renderSize.x), y / Mathf.Max(1f, renderSize.y));
            message = FormattableString.Invariant($"  Physics mapping: input ({x:F1}, {y:F1}) in render {renderSize.x:F0}x{renderSize.y:F0} -> viewport ({viewport.x:F3}, {viewport.y:F3})");
            return viewport;
        }

        private static bool AppendUiClickResult(StringBuilder results, int x, int y, PointerEventData.InputButton inputButton,
            out bool hit)
        {
            hit = false;
            Canvas.ForceUpdateCanvases();

            var eventSystem = EventSystem.current ?? UnityEngine.Object.FindAnyObjectByType<EventSystem>();
            if (eventSystem == null)
            {
                results.AppendLine("  EventSystem: skipped (no EventSystem found)");
                if (TryGetGameViewRenderSize(out var renderSize))
                {
                    var pressed = TryClickUiDocument(results, new Vector2(x, y), renderSize, inputButton, out hit);
                    if (hit)
                        return pressed;
                }

                return AppendDirectButtonFallback(results, new Vector2(x, y), inputButton, out hit);
            }

            var pointerData = CreatePointerData(eventSystem, new Vector2(x, y), inputButton);
            var raycasts = new List<RaycastResult>();
            eventSystem.RaycastAll(pointerData, raycasts);
            var target = raycasts.Count == 0 ? null : raycasts[0].gameObject;
            if (target == null)
            {
                results.AppendLine("  EventSystem: no UI element at position");
                return AppendDirectButtonFallback(results, new Vector2(x, y), inputButton, out hit);
            }

            hit = true;
            var raycast = raycasts[0];
            // Looked up before the events: a handler may destroy what it was clicked on.
            var pressHandler = UIFunctions.PressHandlerOf(target);
            // A press may disable or destroy its own button, so the refusal is asked now too.
            string refused = null, refusal = null;
            var pressedBesides = false;
            var handlesItself = false;
            if (pressHandler != null && pressHandler.TryGetComponent<Selectable>(out var selectable))
            {
                refused = pressHandler.name;
                refusal = RefusalReason(selectable, inputButton);
                handlesItself = HandlesPressItself(selectable);
                pressedBesides = handlesItself || ExecuteEvents.GetEventHandler<IPointerDownHandler>(target) != pressHandler ||
                                 pressHandler.GetComponents<MonoBehaviour>().Any(c => c != selectable && c.isActiveAndEnabled &&
                                     (c is IPointerClickHandler || c is IPointerDownHandler));
            }

            pointerData.pointerCurrentRaycast = raycast;
            pointerData.pointerPressRaycast = raycast;
            ExecuteEvents.ExecuteHierarchy(target, pointerData, ExecuteEvents.pointerEnterHandler);
            ExecuteEvents.ExecuteHierarchy(target, pointerData, ExecuteEvents.pointerDownHandler);
            ExecuteEvents.ExecuteHierarchy(target, pointerData, ExecuteEvents.pointerUpHandler);
            ExecuteEvents.ExecuteHierarchy(target, pointerData, ExecuteEvents.pointerClickHandler);
            if (pressHandler == null)
            {
                var under = raycasts.Skip(1).Select(r => r.gameObject == null ? null : UIFunctions.PressHandlerOf(r.gameObject))
                    .FirstOrDefault(handlerGo => handlerGo != null);
                results.AppendLine($"  EventSystem: nothing pressed. '{ObjectsHelper.GetGameObjectPath(target)}' was hit and has no " +
                                   "click or pointer-down handler. " +
                                   (under == null
                                       ? "Nothing clickable lies under that point."
                                       : $"Clickable under it: '{ObjectsHelper.GetGameObjectPath(under)}'."));
                return false;
            }

            if (refusal != null && !pressedBesides)
            {
                results.AppendLine($"  EventSystem: nothing pressed. '{refused}' {refusal}");
                return false;
            }

            results.AppendLine($"  EventSystem: clicked on '{(target != null ? target.name : refused)}'");
            // The click above is what presses a Button; invoking onClick too would fire it twice.
            if (refusal != null)
                results.AppendLine($"  '{refused}' {refusal}, " +
                                   (handlesItself ? "but its class overrides the click handler" : "so the click did not press it"));

            return true;
        }

        // Runtime UI Toolkit needs no EventSystem, so without one no raycaster knows about its panels.
        internal static bool TryClickUiDocument(StringBuilder results, Vector2 position, Vector2 renderSize,
            PointerEventData.InputButton inputButton, out bool hit)
        {
            hit = false;
            UIDocument top = null;
            VisualElement picked = null;
            var at = Vector2.zero;
            foreach (var document in ObjectsHelper.FindObjectsByTypeUnsorted<UIDocument>(FindObjectsInactive.Exclude))
            {
                var panel = document.isActiveAndEnabled && document.panelSettings != null ? document.rootVisualElement?.panel : null;
                if (panel == null)
                    continue;

                // ScreenToPanel counts from the top-left.
                var point = RuntimePanelUtils.ScreenToPanel(panel, new Vector2(position.x, renderSize.y - position.y));
                var element = panel.Pick(point);
                if (element == null || (top != null &&
                    (document.panelSettings.sortingOrder, document.sortingOrder).CompareTo(
                        (top.panelSettings.sortingOrder, top.sortingOrder)) <= 0))
                    continue;

                top = document;
                picked = element;
                at = point;
            }

            if (top == null)
                return false;

            hit = true;
            var tree = picked.panel.visualTree;
            var name = EditorWindowInteractionFunctions.NameOf(picked);
            if (EditorWindowInteractionFunctions.RefusesClick(picked, tree))
            {
                results.AppendLine($"  UI Toolkit: '{name}' in '{top.name}' is disabled, not clicked");
                return false;
            }

            using (var down = PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, mousePosition = at, button = (int)inputButton, clickCount = 1 }))
                tree.SendEvent(down);
            using (var up = PointerUpEvent.GetPooled(new Event { type = EventType.MouseUp, mousePosition = at, button = (int)inputButton, clickCount = 1 }))
                tree.SendEvent(up);
            results.AppendLine($"  UI Toolkit: sent pointer down/up to '{name}' in '{top.name}'");
            return true;
        }

        // What Selectable.IsInteractable (CanvasGroups included) and Button.OnPointerClick check. A Dropdown opens on any button.
        internal static string RefusalReason(Selectable selectable, PointerEventData.InputButton inputButton)
        {
            if (!selectable.IsInteractable())
                return "is not interactable";
            return inputButton == PointerEventData.InputButton.Left || HandlesPressItself(selectable) ||
                   DeclaringType(selectable, nameof(IPointerClickHandler.OnPointerClick))?.Name.EndsWith("Dropdown") == true
                ? null
                : "reacts to the left button only";
        }

        // A class outside uGUI and TextMesh Pro that overrides a handler decides for itself what a click does.
        internal static bool HandlesPressItself(Selectable selectable) =>
            new[] { nameof(IPointerClickHandler.OnPointerClick), nameof(IPointerDownHandler.OnPointerDown) }
                .Select(handler => DeclaringType(selectable, handler))
                .Any(type => type != null && type.Namespace != "UnityEngine.UI" && type.Namespace != "TMPro");

        private static Type DeclaringType(Selectable selectable, string handler) =>
            selectable.GetType().GetMethod(handler, new[] { typeof(PointerEventData) })?.DeclaringType;

        // Reached when no raycast answered, so this stands in for one: the button drawn on top at the
        // point, measured with its own canvas's camera, and only if nothing that takes raycasts is
        // drawn over it. It used to take whichever button the scene listed first, with no camera -
        // right for an overlay canvas only - and pressed it through a modal panel covering it.
        internal static bool AppendDirectButtonFallback(StringBuilder results, Vector2 position, PointerEventData.InputButton inputButton,
            out bool hit)
        {
            hit = false;
            Button button = null;
            foreach (var candidate in ObjectsHelper.FindObjectsByTypeUnsorted<Button>(FindObjectsInactive.Exclude))
            {
                if (candidate.isActiveAndEnabled && Contains(candidate.transform as RectTransform, position) &&
                    (button == null || DrawsAbove(candidate, button)))
                    button = candidate;
            }

            if (button == null)
                return false;

            hit = true;
            foreach (var graphic in ObjectsHelper.FindObjectsByTypeUnsorted<Graphic>(FindObjectsInactive.Exclude))
            {
                if (!graphic.isActiveAndEnabled || !graphic.raycastTarget || graphic.transform.IsChildOf(button.transform) ||
                    !Contains(graphic.rectTransform, position) || !DrawsAbove(graphic, button))
                    continue;

                results.AppendLine($"  Direct button hit: '{button.name}' is covered by '{graphic.name}', not invoked");
                return false;
            }

            var refusal = RefusalReason(button, inputButton);
            if (refusal == null && inputButton != PointerEventData.InputButton.Left)
                refusal = "was found without a raycast, which can only stand in for a left click";
            if (refusal != null)
            {
                results.AppendLine($"  Direct button hit: '{button.name}' {refusal}, not invoked");
                return false;
            }

            button.onClick?.Invoke();
            results.AppendLine($"  Direct button hit: invoked '{button.name}'");
            return true;
        }

        private static bool Contains(RectTransform rect, Vector2 position)
        {
            if (rect == null)
                return false;

            var canvas = RootCanvasOf(rect);
            var eventCamera = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay
                ? null
                : canvas.worldCamera != null ? canvas.worldCamera : Camera.main;
            return RectTransformUtility.RectangleContainsScreenPoint(rect, position, eventCamera);
        }

        private static Canvas RootCanvasOf(UnityEngine.Component component)
        {
            var canvas = component.GetComponentInParent<Canvas>();
            return canvas == null ? null : canvas.rootCanvas;
        }

        // ponytail: root canvas order then draw depth, as GraphicRaycaster sorts; a nested canvas
        // with overrideSorting is ranked by its root. Good enough for a fallback that only runs
        // when no raycaster answered.
        private static bool DrawsAbove(UnityEngine.Component a, UnityEngine.Component b)
        {
            return DrawKey(a).CompareTo(DrawKey(b)) > 0;
        }

        private static (int overlay, int layer, int order, int depth) DrawKey(UnityEngine.Component component)
        {
            var canvas = RootCanvasOf(component);
            var graphic = component as Graphic;
            if (graphic == null && component is Selectable selectable)
                graphic = selectable.targetGraphic;
            if (graphic == null)
                graphic = component.GetComponent<Graphic>();
            return canvas == null
                ? (0, 0, 0, graphic != null ? graphic.depth : -1)
                : (canvas.renderMode == RenderMode.ScreenSpaceOverlay ? 1 : 0,
                    SortingLayer.GetLayerValueFromID(canvas.sortingLayerID),
                    canvas.sortingOrder,
                    graphic != null ? graphic.depth : -1);
        }

        private static bool AppendPhysicsClickResult(StringBuilder results, Vector2 viewportPosition,
            PointerEventData.InputButton inputButton, out bool hit)
        {
            hit = false;
#if KITWRIGHT_PHYSICS || KITWRIGHT_PHYSICS2D
            var targets = MouseMessageTargets(viewportPosition);
            if (targets.Count == 0)
            {
                results.AppendLine("  Physics raycast: " + (Camera.allCamerasCount == 0 ? "skipped (no enabled camera)" : "no 2D or 3D collider hit"));
                return false;
            }

            hit = true;
            var listening = targets.FindAll(HandlesMouseMessages);
            if (inputButton != PointerEventData.InputButton.Left || listening.Count == 0)
            {
                results.AppendLine($"  Physics raycast: hit '{targets[0].name}', " + (listening.Count == 0
                    ? "and no script on it has an OnMouseDown, OnMouseUp or OnMouseUpAsButton"
                    : "but Unity sends OnMouse messages for the left button only"));
                return false;
            }

            // Written before the messages: a handler may destroy what was clicked.
            results.AppendLine("  Physics raycast: OnMouseDown on '" + string.Join("' and '", listening.Select(target => target.name)) + "'");
            SendClickMessages(listening);
            return true;
#else
            results.AppendLine("  Physics raycast: skipped (neither physics module is installed)");
            return false;
#endif
        }

#if KITWRIGHT_PHYSICS || KITWRIGHT_PHYSICS2D
        internal static bool HandlesMouseMessages(GameObject target)
        {
            const BindingFlags declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (var behaviour in target.GetComponents<MonoBehaviour>())
            {
                for (var type = behaviour == null ? null : behaviour.GetType(); type != null && type != typeof(MonoBehaviour); type = type.BaseType)
                {
                    if (type.GetMethods(declared).Any(m => m.Name == "OnMouseDown" || m.Name == "OnMouseUp" || m.Name == "OnMouseUpAsButton"))
                        return true;
                }
            }

            return false;
        }

        internal static void SendClickMessages(List<GameObject> targets)
        {
            foreach (var target in targets)
                Send(target, "OnMouseDown");

            foreach (var target in targets)
            {
                Send(target, "OnMouseUpAsButton");
                Send(target, "OnMouseUp");
            }

            void Send(GameObject target, string message)
            {
                // Each handler may destroy what was clicked.
                if (target != null)
                    target.SendMessage(message, SendMessageOptions.DontRequireReceiver);
            }
        }

        /// <summary>
        /// What a mouse at a point of the screen (0-1) is over, as Unity decides it for its OnMouse messages: the 3D hit and the 2D
        /// hit each get them, and an object with a body gets them for its colliders. The camera drawn last wins, and one that clears
        /// the screen hides what those before it show.
        /// </summary>
        internal static List<GameObject> MouseMessageTargets(Vector2 screenPoint)
        {
            const int ignoreRaycast = 1 << 2;
            GameObject hit3D = null, hit2D = null;
#if KITWRIGHT_PHYSICS
            Physics.SyncTransforms();
#endif
#if KITWRIGHT_PHYSICS2D
            Physics2D.SyncTransforms();
#endif
            foreach (var camera in Camera.allCameras.OrderBy(camera => camera.depth))
            {
                var area = camera.rect;
                if (camera.targetTexture != null || camera.targetDisplay != Display.activeEditorGameViewTarget ||
                    camera.eventMask == 0 || !area.Contains(screenPoint))
                    continue;

                var ray = camera.ViewportPointToRay((screenPoint - area.min) / area.size);
                var distance = (camera.farClipPlane - camera.nearClipPlane) / Vector3.Dot(ray.direction, camera.transform.forward);
                var mask = camera.cullingMask & camera.eventMask & ~ignoreRaycast;
                var clears = camera.clearFlags == CameraClearFlags.Skybox || camera.clearFlags == CameraClearFlags.SolidColor;
#if KITWRIGHT_PHYSICS
                hit3D = Physics.Raycast(ray, out var hit, distance, mask) ? hit.transform.gameObject : clears ? null : hit3D;
#endif
#if KITWRIGHT_PHYSICS2D
                var flat = Physics2D.GetRayIntersection(ray, distance, mask);
                hit2D = flat.collider != null ? flat.transform.gameObject : clears ? null : hit2D;
#endif
            }

            return new[] { hit3D, hit2D }.Where(target => target != null).ToList();
        }
#endif

        private static PointerEventData CreatePointerData(EventSystem eventSystem, Vector2 position, PointerEventData.InputButton inputButton)
        {
            return new PointerEventData(eventSystem)
            {
                position = position,
                pressPosition = position,
                button = inputButton
            };
        }

        internal static bool TryGetGameViewRenderSize(out Vector2 size)
        {
            size = default;

            try
            {
                var playModeViewType = Type.GetType("UnityEditor.PlayModeView,UnityEditor");
                var getMainPlayModeView = playModeViewType?.GetMethod(
                    "GetMainPlayModeView",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var playModeView = getMainPlayModeView?.Invoke(null, null);
                if (playModeView == null)
                    return false;

                var targetRenderSizeProperty = playModeView.GetType().GetProperty(
                    "targetRenderSize",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var targetSizeProperty = playModeView.GetType().GetProperty(
                    "targetSize",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                var value = targetRenderSizeProperty?.GetValue(playModeView, null)
                           ?? targetSizeProperty?.GetValue(playModeView, null);

                if (value is Vector2 vector2)
                {
                    size = vector2;
                    return size.x > 0f && size.y > 0f;
                }
            }
            catch
            {
            }

            return false;
        }

        // A value the tool did not recognise used to fall through to its default: "banana" clicked left.
        internal static string ChoiceError(string param, string value, params string[] allowed)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            foreach (var choice in allowed)
            {
                if (string.Equals(choice, value.Trim(), StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            return ToolResultFormatter.Error("INVALID_PARAM",
                new { param, provided = value, expected = "one of " + string.Join(", ", allowed) });
        }

        private static PointerEventData.InputButton ParseButton(string button)
        {
            switch ((button ?? "left").Trim().ToLowerInvariant())
            {
                case "right":
                    return PointerEventData.InputButton.Right;
                case "middle":
                    return PointerEventData.InputButton.Middle;
                default:
                    return PointerEventData.InputButton.Left;
            }
        }
    }
}
