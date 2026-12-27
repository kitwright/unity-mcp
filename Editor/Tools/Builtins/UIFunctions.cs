// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;

using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("UI")]
    internal static class UIFunctions
    {
        [Description("Create a Canvas in the scene (required for UI elements)")]
        public static string CreateCanvas(
            [ToolParam("Name for the Canvas", Required = false)] string name = "Canvas",
            [ToolParam("Render mode: ScreenSpaceOverlay, ScreenSpaceCamera, WorldSpace", Required = false)] string render_mode = "ScreenSpaceOverlay")
        {
            if (!TryParseRenderMode(render_mode, out var mode))
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "render_mode", provided = render_mode, valid = Enum.GetNames(typeof(RenderMode)) });

            var canvasGo = new GameObject(name);
            StageUtility.PlaceGameObjectInCurrentStage(canvasGo);
            Undo.RegisterCreatedObjectUndo(canvasGo, $"Create Canvas {name}");

            var uiLayer = LayerMask.NameToLayer("UI");
            if (uiLayer >= 0)
                canvasGo.layer = uiLayer;

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = mode;

            var note = string.Empty;
            if (mode == RenderMode.ScreenSpaceCamera)
            {
                canvas.worldCamera = Camera.main;
                if (canvas.worldCamera == null)
                    note = " No Camera.main to assign: a Screen Space - Camera canvas renders as Overlay until Canvas.worldCamera is set.";
            }

            canvasGo.AddComponent<CanvasScaler>();
            canvasGo.AddComponent<GraphicRaycaster>();
            var eventSystemNote = EnsureEventSystem();

            Selection.activeGameObject = canvasGo;
            return Created(canvasGo, $"Created Canvas '{name}' with {mode} render mode.{note}{eventSystemNote}");
        }

        private static string Created(GameObject go, string message) => ToolResultFormatter.Success(message,
            new { instanceId = ObjectIdCodec.GetSerializableId(go), name = go.name, path = ObjectsHelper.GetGameObjectPath(go) });

        internal static bool TryParseRenderMode(string value, out RenderMode mode)
        {
            mode = RenderMode.ScreenSpaceOverlay;
            return string.IsNullOrWhiteSpace(value) ||
                ValueConverter.TryParseEnum(value.Replace("_", "").Replace("-", "").Replace(" ", ""), out mode);
        }

        [Description("Create a UI Button with a TextMeshPro label (legacy UI.Text if TMP Essential Resources are not imported).")]
        public static string CreateButton(
            [ToolParam("Name for the button")] string name,
            [ToolParam("Button label text")] string text,
            [ToolParam("Parent Canvas/UI element name, hierarchy path, or instance ID (finds inactive too)", Required = false)] string parent_name = "Canvas",
            [ToolParam("Anchored position as 'x,y'", Required = false)] string position = "0,0",
            [ToolParam("Size as 'width,height'", Required = false)] string size = "160,40",
            [ToolParam("Anchor preset: 'top-left','top-center','top-right','middle-left','center','middle-right','bottom-left','bottom-center','bottom-right','stretch-horizontal','stretch-vertical','stretch-full'", Required = false)] string anchor = null,
            [ToolParam("Pivot as 'x,y' (0-1)", Required = false)] string pivot = null)
        {
            var parent = ResolveParent(parent_name, out var parentError);
            if (parent == null)
                return parentError;

            var invalidLayout = CheckLayout(size, position, pivot, anchor);
            if (invalidLayout != null)
                return invalidLayout;

            var buttonGo = new GameObject(name);
            buttonGo.transform.SetParent(parent, false);
            // After parenting: registering dirties the scene (or stage) the object is in right then.
            Undo.RegisterCreatedObjectUndo(buttonGo, $"Create Button {name}");

            var rect = buttonGo.AddComponent<RectTransform>();
            rect.sizeDelta = ValueConverter.ParseVector2(size, new Vector2(160, 40));
            rect.anchoredPosition = ValueConverter.ParseVector2(position, Vector2.zero);
            ApplyAnchorPreset(rect, anchor, pivot);

            var image = buttonGo.AddComponent<Image>();
            image.color = new Color(0.2f, 0.5f, 0.9f, 1f);
            buttonGo.AddComponent<Button>();

            // Text child
            var textGo = new GameObject("Text");
            textGo.transform.SetParent(buttonGo.transform, false);
            var textRect = textGo.AddComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.sizeDelta = Vector2.zero;

            var labelNote = AddLabel(textGo, text, 16);

            SetLayerRecursively(buttonGo, parent.gameObject.layer);
            var eventSystemNote = EnsureEventSystem();

            Selection.activeGameObject = buttonGo;
            return Created(buttonGo, $"Created UI Button '{name}' with text '{text}'{labelNote}{eventSystemNote}");
        }

        [Description("Create a UI text element: TextMeshPro, or legacy UI.Text if TMP Essential Resources are not imported.")]
        public static string CreateText(
            [ToolParam("Name for the text element")] string name,
            [ToolParam("Text content")] string text,
            [ToolParam("Parent Canvas/UI element name, hierarchy path, or instance ID (finds inactive too)", Required = false)] string parent_name = "Canvas",
            [ToolParam("Font size", Required = false)] string font_size = "20",
            [ToolParam("Anchored position as 'x,y'", Required = false)] string position = "0,0",
            [ToolParam("Size as 'width,height'", Required = false)] string size = "300,60",
            [ToolParam("Anchor preset: 'top-left','top-center','top-right','middle-left','center','middle-right','bottom-left','bottom-center','bottom-right','stretch-horizontal','stretch-vertical','stretch-full'", Required = false)] string anchor = null,
            [ToolParam("Pivot as 'x,y' (0-1)", Required = false)] string pivot = null)
        {
            var parent = ResolveParent(parent_name, out var parentError);
            if (parent == null)
                return parentError;

            // Before the GameObject exists: failing after it is created leaves an orphan behind.
            if (!ValueConverter.TryParseInt(font_size, out var fontSize) || fontSize < MinFontSize || fontSize > MaxFontSize)
                return ToolResultFormatter.Error("INVALID_FONT_SIZE", new { font_size, valid = $"an integer from {MinFontSize} to {MaxFontSize}" });

            var invalidLayout = CheckLayout(size, position, pivot, anchor);
            if (invalidLayout != null)
                return invalidLayout;

            var textGo = new GameObject(name);
            textGo.transform.SetParent(parent, false);
            Undo.RegisterCreatedObjectUndo(textGo, $"Create Text {name}");
            textGo.layer = parent.gameObject.layer;

            var rect = textGo.AddComponent<RectTransform>();
            rect.sizeDelta = ValueConverter.ParseVector2(size, new Vector2(300, 60));
            rect.anchoredPosition = ValueConverter.ParseVector2(position, Vector2.zero);
            ApplyAnchorPreset(rect, anchor, pivot);

            var labelNote = AddLabel(textGo, text, fontSize);

            Selection.activeGameObject = textGo;
            return Created(textGo, $"Created UI Text '{name}'{labelNote}");
        }

        [Description("Create a UI Image.")]
        public static string CreateImage(
            [ToolParam("Name of the image")] string name,
            [ToolParam("Parent UI element: name, path or instance id, inactive included. Default 'Canvas'.", Required = false)] string parent_name = "Canvas",
            [ToolParam("0-1 'r,g,b,a', #hex or color name. Default white.", Required = false)] string color = "1,1,1,1",
            [ToolParam("'w,h'. Default 100,100.", Required = false)] string size = "100,100",
            [ToolParam("Anchored 'x,y'. Default 0,0.", Required = false)] string position = "0,0",
            [ToolParam("top-/bottom- + left/center/right, middle-left, center, middle-right, stretch-horizontal/-vertical/-full",
                Required = false)] string anchor = null,
            [ToolParam("'x,y' (0-1)", Required = false)] string pivot = null)
        {
            var parent = ResolveParent(parent_name, out var parentError);
            if (parent == null)
                return parentError;

            if (!ValueConverter.TryParseColor(color, Color.white, out var imageColor, out var colorError))
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "color", provided = color, detail = colorError });
            if (!IsUnitColor(imageColor))
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "color", provided = color, detail = UnitColorDetail(imageColor) });

            var invalidLayout = CheckLayout(size, position, pivot, anchor);
            if (invalidLayout != null)
                return invalidLayout;

            var imageGo = CreateImageObject(parent, name, ValueConverter.ParseVector2(size, new Vector2(100, 100)), ValueConverter.ParseVector2(position, Vector2.zero), anchor, pivot);
            var image = imageGo.GetComponent<Image>();
            image.color = imageColor;

            Selection.activeGameObject = imageGo;
            return Created(imageGo, $"Created UI Image '{name}'");
        }

        [Description("Create a compound uGUI control — the same object Unity's GameObject > UI menu creates, with its " +
                     "whole child tree already wired: a Slider's Fill Area/Handle, a Dropdown's Template and item list, " +
                     "a ScrollView's Viewport/Content/Scrollbars, and the built-in UI skin sprites on each. " +
                     "Dropdown and input_field are TextMeshPro when TMP Essential Resources are imported; a Toggle's label is legacy UI.Text. " +
                     "create_button, create_text and create_image cover the three single-part elements; this covers the " +
                     "rest.\n" +
                     "Layout groups are deliberately not here: add_component with VerticalLayoutGroup, " +
                     "HorizontalLayoutGroup, GridLayoutGroup or ContentSizeFitter, then set_component_properties, " +
                     "already does that with no new tool.")]
        public static string CreateUiElement(
            [ToolParam("Control kind: 'slider', 'toggle', 'dropdown', 'input_field', 'scroll_view', 'scrollbar', 'panel', 'raw_image'.")] string kind,
            [ToolParam("Name for the new element. Defaults to the control's Unity name (e.g. 'Slider').", Required = false)] string name = null,
            [ToolParam("Parent Canvas/UI element name, hierarchy path, or instance ID (finds inactive too)", Required = false)] string parent_name = "Canvas",
            [ToolParam("Anchored position as 'x,y'", Required = false)] string position = "0,0",
            [ToolParam("Size as 'width,height'. Omit to keep the control's own default, which is what the Unity menu gives you.", Required = false)] string size = null,
            [ToolParam("Anchor preset: 'top-left','top-center','top-right','middle-left','center','middle-right','bottom-left','bottom-center','bottom-right','stretch-horizontal','stretch-vertical','stretch-full'", Required = false)] string anchor = null,
            [ToolParam("Pivot as 'x,y' (0-1)", Required = false)] string pivot = null)
        {
            var parent = ResolveParent(parent_name, out var parentError);
            if (parent == null)
                return parentError;

            var invalidLayout = CheckLayout(size, position, pivot, anchor);
            if (invalidLayout != null)
                return invalidLayout;

            var normalized = (kind ?? string.Empty).ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");
            var resources = BuiltinControlResources();

            var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var activeWasClean = !active.isDirty;

            GameObject go;
            var labelNote = string.Empty;
            switch (normalized)
            {
                case "slider": go = DefaultControls.CreateSlider(resources); break;
                case "toggle": go = DefaultControls.CreateToggle(resources); break;
                case "dropdown":
                    go = CreateTmpControl("CreateDropdown", resources);
                    if (go == null) { go = DefaultControls.CreateDropdown(resources); labelNote = LegacyTextNote(); }
                    break;
                case "inputfield":
                    go = CreateTmpControl("CreateInputField", resources);
                    if (go == null) { go = DefaultControls.CreateInputField(resources); labelNote = LegacyTextNote(); }
                    break;
                case "scrollview": go = DefaultControls.CreateScrollView(resources); break;
                case "scrollbar": go = DefaultControls.CreateScrollbar(resources); break;
                case "panel": go = DefaultControls.CreatePanel(resources); break;
                case "rawimage": go = DefaultControls.CreateRawImage(resources); break;
                default:
                    return ToolResultFormatter.Error("UNKNOWN_UI_KIND", new
                    {
                        kind,
                        valid = new[] { "slider", "toggle", "dropdown", "input_field", "scroll_view", "scrollbar", "panel", "raw_image" }
                    });
            }

            if (!string.IsNullOrWhiteSpace(name))
                go.name = name;
            go.transform.SetParent(parent, false);
            // Unity's factories assemble the children in the active scene, which marks it changed though nothing stays there.
            if (activeWasClean && go.scene != active)
                SceneFunctions.ClearSceneDirtiness?.Invoke(null, new object[] { active });
            Undo.RegisterCreatedObjectUndo(go, $"Create {normalized}");
            SetLayerRecursively(go, parent.gameObject.layer);
            var eventSystemNote = EnsureEventSystem();

            var rect = go.GetComponent<RectTransform>();
            // On stretch anchors (a panel) sizeDelta is a margin added to the parent's size, not a size.
            if (string.IsNullOrEmpty(anchor) && !string.IsNullOrEmpty(size) && rect.anchorMin != rect.anchorMax)
                ApplyAnchorPreset(rect, "center", null);
            rect.anchoredPosition = ValueConverter.ParseVector2(position, Vector2.zero);
            if (!string.IsNullOrEmpty(size))
                rect.sizeDelta = ValueConverter.ParseVector2(size, rect.sizeDelta);
            ApplyAnchorPreset(rect, anchor, pivot);

            Selection.activeGameObject = go;
            return Created(go, $"Created UI {normalized} '{go.name}' under '{parent.name}' with {go.transform.childCount} child object(s).{labelNote}{eventSystemNote}");
        }

        internal static string LegacyTextNote()
        {
            var tmp = TypeResolver.Resolve("TMPro.TextMeshProUGUI");
            if (tmp == null)
                return " Legacy UI.Text: TextMeshPro is not installed.";

            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(tmp.Assembly)?.assetPath;
            return " Legacy UI.Text: TMP Essential Resources are missing. Import with execute_code: " +
                   $"AssetDatabase.ImportPackage(\"{package}/Package Resources/TMP Essential Resources.unitypackage\", false)";
        }

        // Null without TMP Essential Resources: adding a TMP text then opens the TMP Importer window.
        private static Type TmpTextType() =>
            Resources.Load("TMP Settings") == null ? null : TypeResolver.Resolve("TMPro.TextMeshProUGUI");

        // Returns the note for the answer: empty for TextMeshPro.
        private static string AddLabel(GameObject go, string text, int fontSize)
        {
            var tmp = TmpTextType();
            if (tmp == null)
            {
                var legacy = go.AddComponent<Text>();
                legacy.text = text;
                legacy.alignment = TextAnchor.MiddleCenter;
                legacy.color = Color.white;
                legacy.fontSize = fontSize;
                legacy.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                return LegacyTextNote();
            }

            // TMP swaps a sizeDelta of exactly (100, 100) for the TMP Settings default as it is added.
            var rect = (RectTransform)go.transform;
            var size = rect.sizeDelta;
            var label = (Graphic)go.AddComponent(tmp);
            rect.sizeDelta = size;
            tmp.GetProperty("text").SetValue(label, text);
            tmp.GetProperty("fontSize").SetValue(label, (float)fontSize);
            var alignment = tmp.GetProperty("alignment");
            alignment.SetValue(label, Enum.Parse(alignment.PropertyType, "Center"));
            label.color = Color.white;
            return string.Empty;
        }

        private static GameObject CreateTmpControl(string factory, DefaultControls.Resources sprites)
        {
            var create = TmpTextType()?.Assembly.GetType("TMPro.TMP_DefaultControls")?.GetMethod(factory);
            if (create == null)
                return null;

            // TMP declares its own Resources struct, with the same field names.
            var resourcesType = create.GetParameters()[0].ParameterType;
            var resources = Activator.CreateInstance(resourcesType);
            foreach (var field in typeof(DefaultControls.Resources).GetFields())
                resourcesType.GetField(field.Name)?.SetValue(resources, field.GetValue(sprites));
            return (GameObject)create.Invoke(null, new[] { resources });
        }

        // The sprites Unity's own GameObject > UI menu hands DefaultControls. Missing ones stay null,
        // which DefaultControls treats as "untextured" rather than failing.
        private static DefaultControls.Resources BuiltinControlResources()
        {
            return new DefaultControls.Resources
            {
                standard = BuiltinSprite("UI/Skin/UISprite.psd"),
                background = BuiltinSprite("UI/Skin/Background.psd"),
                inputField = BuiltinSprite("UI/Skin/InputFieldBackground.psd"),
                knob = BuiltinSprite("UI/Skin/Knob.psd"),
                checkmark = BuiltinSprite("UI/Skin/Checkmark.psd"),
                dropdown = BuiltinSprite("UI/Skin/DropdownArrow.psd"),
                mask = BuiltinSprite("UI/Skin/UIMask.psd")
            };
        }

        private static Sprite BuiltinSprite(string path) => AssetDatabase.GetBuiltinExtraResource<Sprite>(path);

        // Interactable controls do nothing without one, and a Canvas made outside create_canvas may not have it.
        // An inactive EventSystem is not replaced: a second one would exist once the first is reactivated.
        private static string EnsureEventSystem()
        {
            var existing = ObjectsHelper.FindObjectsByTypeUnsorted<EventSystem>(FindObjectsInactive.Include);
            if (existing.Length > 0)
                return existing.Any(e => e.gameObject.activeInHierarchy) ? string.Empty : InactiveEventSystemNote;

            // The current stage is the prefab itself, and every instance of it would bring a second EventSystem.
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                return " No EventSystem added inside a prefab; the scene that shows it needs one.";

            var esGo = new GameObject("EventSystem");
            StageUtility.PlaceGameObjectInCurrentStage(esGo);
            // Registered before its components, or undo leaves it behind.
            Undo.RegisterCreatedObjectUndo(esGo, "Create EventSystem");
            esGo.AddComponent<EventSystem>();
            ObjectFactory.AddComponent(esGo, ChooseInputModuleType(ActiveInputHandler(), TypeResolver.Resolve(InputSystemModuleTypeName)));
            return " Added an EventSystem.";
        }

        private const string InactiveEventSystemNote = " An EventSystem exists but is inactive: activate it for the UI to respond.";

        private const string InputSystemModuleTypeName = "UnityEngine.InputSystem.UI.InputSystemUIInputModule";

        // StandaloneInputModule reads UnityEngine.Input, which throws every frame once the project's
        // Active Input Handling excludes the old Input Manager. Unity's own menu picks the same way.
        internal static Type ChooseInputModuleType(int activeInputHandler, Type inputSystemModule) =>
            activeInputHandler != 0 && inputSystemModule != null ? inputSystemModule : typeof(StandaloneInputModule);

        // 0 = Input Manager (old), 1 = Input System Package (new), 2 = both.
        private static int ActiveInputHandler()
        {
            var settings = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset");
            if (settings == null || settings.Length == 0 || settings[0] == null)
                return 0;

            using (var serialized = new SerializedObject(settings[0]))
                return serialized.FindProperty("activeInputHandler")?.intValue ?? 0;
        }

        private static void SetLayerRecursively(GameObject root, int layer)
        {
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                t.gameObject.layer = layer;
        }

        // Shared sprite-placement helper for CreateImage.
        internal static GameObject CreateImageObject(Transform parent, string name, Vector2 size, Vector2 position, string anchor, string pivot)
        {
            var imageGo = new GameObject(name);
            imageGo.transform.SetParent(parent, false);
            Undo.RegisterCreatedObjectUndo(imageGo, $"Create Image {name}");
            imageGo.layer = parent.gameObject.layer;

            var rect = imageGo.AddComponent<RectTransform>();
            rect.sizeDelta = size;
            rect.anchoredPosition = position;
            ApplyAnchorPreset(rect, anchor, pivot);

            imageGo.AddComponent<Image>();
            return imageGo;
        }

        [Description("Set a UI element's RectTransform; give at least one value, omitted ones are kept. " +
                     "But an anchor preset also sets the pivot (pivot overrides), and stretch-* resets the stretched axis's " +
                     "offsets, losing that width or height.")]
        public static string SetRectTransform(
            [ToolParam("UI element: name, path or instance id")] string target,
            [ToolParam("top-/bottom- + left/center/right, middle-left, center, middle-right, stretch-horizontal/-vertical/-full",
                Required = false)] string anchor = null,
            [ToolParam("'x,y'", Required = false)] string anchored_position = null,
            [ToolParam("Size delta 'w,h'", Required = false)] string size = null,
            [ToolParam("'x,y' (0-1)", Required = false)] string pivot = null)
        {
            var go = ObjectsHelper.FindTarget(target);
            if (go == null)
                return ObjectsHelper.NotFoundText("target", target);

            var rect = go.GetComponent<RectTransform>();
            if (rect == null)
                return ToolResultFormatter.Error("NO_RECT_TRANSFORM", new { target, hint = "Target is not a UI element (no RectTransform)." });

            var invalidLayout = CheckLayout(size, anchored_position, pivot, anchor, "anchored_position");
            if (invalidLayout != null)
                return invalidLayout;

            if (string.IsNullOrEmpty(anchor) && string.IsNullOrEmpty(anchored_position) && string.IsNullOrEmpty(size) && string.IsNullOrEmpty(pivot))
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "anchor/anchored_position/size/pivot" },
                    "Give at least one of anchor, anchored_position, size, pivot.");

            // A pending layout rebuild still drives a rect that has just opted out, and a save in that state writes zeros.
            Canvas.ForceUpdateCanvases();
            Undo.RecordObject(rect, $"Set RectTransform of {go.name}");

            if (!string.IsNullOrEmpty(anchor) || !string.IsNullOrEmpty(pivot))
                ApplyAnchorPreset(rect, anchor, pivot);
            if (!string.IsNullOrEmpty(anchored_position))
                rect.anchoredPosition = ValueConverter.ParseVector2(anchored_position, Vector2.zero);
            if (!string.IsNullOrEmpty(size))
                rect.sizeDelta = ValueConverter.ParseVector2(size, Vector2.zero);

            var driver = rect.drivenByObject as Component;
            var note = driver == null
                ? ""
                : $". Warning: {driver.GetType().Name} on '{driver.name}' drives this RectTransform and may overwrite these values";
            return $"RectTransform on '{go.name}': anchoredPos={rect.anchoredPosition}, sizeDelta={rect.sizeDelta}, pivot={rect.pivot}{note}";
        }

        private static readonly string[] AnchorPresets =
        {
            "top-left", "top-center", "top-right", "middle-left", "center", "middle-right",
            "bottom-left", "bottom-center", "bottom-right", "stretch-horizontal", "stretch-vertical", "stretch-full"
        };

        private static string NormalizeAnchor(string anchor) =>
            anchor.ToLowerInvariant().Replace(" ", "").Replace("_", "-");

        private static string CheckLayout(string size, string position, string pivot, string anchor, string positionParam = "position") =>
            CheckVector2("size", size) ?? CheckVector2(positionParam, position) ?? CheckVector2("pivot", pivot) ?? CheckAnchor(anchor);

        private static string CheckAnchor(string anchor) =>
            string.IsNullOrEmpty(anchor) || Array.IndexOf(AnchorPresets, NormalizeAnchor(anchor)) >= 0
                ? null
                : ToolResultFormatter.Error("INVALID_PARAM", new { param = "anchor", provided = anchor, valid = AnchorPresets });

        // Finite is not enough: 3e38 passes, and the rect's corner math overflows to Infinity.
        private const float MaxRectValue = 1e6f;
        private const int MinFontSize = 1;
        private const int MaxFontSize = 1000;

        private static string CheckVector2(string param, string value)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            if (ValueConverter.TryParseVector2(value, out var parsed, out var detail))
            {
                if (Mathf.Abs(parsed.x) <= MaxRectValue && Mathf.Abs(parsed.y) <= MaxRectValue)
                    return null;
                detail = $"components must be within +/-{MaxRectValue:0}";
            }
            return ToolResultFormatter.Error("INVALID_PARAM", new { param, provided = value, expected = "Vector2 'x,y'", detail });
        }

        internal static bool IsUnitColor(Color color) =>
            color.r >= 0f && color.r <= 1f && color.g >= 0f && color.g <= 1f &&
            color.b >= 0f && color.b <= 1f && color.a >= 0f && color.a <= 1f;

        internal static string UnitColorDetail(Color color)
        {
            var max = Mathf.Max(color.r, Mathf.Max(color.g, color.b));
            var min = Mathf.Min(color.r, Mathf.Min(color.g, color.b));
            return max > 1f && min >= 0f && max <= 255f
                ? "each component must be within 0-1 (0-255 values are not accepted)"
                : "each component must be within 0-1";
        }

        internal static void ApplyAnchorPreset(RectTransform rect, string anchor, string pivot)
        {
            if (!string.IsNullOrEmpty(pivot))
            {
                var p = ValueConverter.ParseVector2(pivot, Vector2.zero);
                rect.pivot = p;
            }

            if (string.IsNullOrEmpty(anchor)) return;

            switch (NormalizeAnchor(anchor))
            {
                case "top-left":
                    rect.anchorMin = new Vector2(0, 1);
                    rect.anchorMax = new Vector2(0, 1);
                    rect.pivot = new Vector2(0, 1);
                    break;
                case "top-center":
                    rect.anchorMin = new Vector2(0.5f, 1);
                    rect.anchorMax = new Vector2(0.5f, 1);
                    rect.pivot = new Vector2(0.5f, 1);
                    break;
                case "top-right":
                    rect.anchorMin = new Vector2(1, 1);
                    rect.anchorMax = new Vector2(1, 1);
                    rect.pivot = new Vector2(1, 1);
                    break;
                case "middle-left":
                    rect.anchorMin = new Vector2(0, 0.5f);
                    rect.anchorMax = new Vector2(0, 0.5f);
                    rect.pivot = new Vector2(0, 0.5f);
                    break;
                case "center":
                    rect.anchorMin = new Vector2(0.5f, 0.5f);
                    rect.anchorMax = new Vector2(0.5f, 0.5f);
                    rect.pivot = new Vector2(0.5f, 0.5f);
                    break;
                case "middle-right":
                    rect.anchorMin = new Vector2(1, 0.5f);
                    rect.anchorMax = new Vector2(1, 0.5f);
                    rect.pivot = new Vector2(1, 0.5f);
                    break;
                case "bottom-left":
                    rect.anchorMin = new Vector2(0, 0);
                    rect.anchorMax = new Vector2(0, 0);
                    rect.pivot = new Vector2(0, 0);
                    break;
                case "bottom-center":
                    rect.anchorMin = new Vector2(0.5f, 0);
                    rect.anchorMax = new Vector2(0.5f, 0);
                    rect.pivot = new Vector2(0.5f, 0);
                    break;
                case "bottom-right":
                    rect.anchorMin = new Vector2(1, 0);
                    rect.anchorMax = new Vector2(1, 0);
                    rect.pivot = new Vector2(1, 0);
                    break;
                case "stretch-horizontal":
                    rect.anchorMin = new Vector2(0, 0.5f);
                    rect.anchorMax = new Vector2(1, 0.5f);
                    rect.pivot = new Vector2(0.5f, 0.5f);
                    rect.offsetMin = new Vector2(0, rect.offsetMin.y);
                    rect.offsetMax = new Vector2(0, rect.offsetMax.y);
                    break;
                case "stretch-vertical":
                    rect.anchorMin = new Vector2(0.5f, 0);
                    rect.anchorMax = new Vector2(0.5f, 1);
                    rect.pivot = new Vector2(0.5f, 0.5f);
                    rect.offsetMin = new Vector2(rect.offsetMin.x, 0);
                    rect.offsetMax = new Vector2(rect.offsetMax.x, 0);
                    break;
                case "stretch-full":
                    rect.anchorMin = Vector2.zero;
                    rect.anchorMax = Vector2.one;
                    rect.pivot = new Vector2(0.5f, 0.5f);
                    rect.offsetMin = Vector2.zero;
                    rect.offsetMax = Vector2.zero;
                    break;
            }

            // If user also specified a custom pivot, override the preset's pivot
            if (!string.IsNullOrEmpty(pivot))
                rect.pivot = ValueConverter.ParseVector2(pivot, Vector2.zero);
        }

        internal static string ParentNotFoundHint(bool canvasToolExposed) =>
            canvasToolExposed
                ? "No object has that name. Create it first (create_canvas if there is no Canvas), or pass an existing UI element."
                : "No object has that name. Pass an existing Canvas or a UI element inside one as parent_name.";

        private static Transform ResolveParent(string name, out string error)
        {
            error = null;
            // In Prefab Mode a bare name, the default 'Canvas' above all, must not reach into the scene behind.
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var inPrefab = stage != null && !string.IsNullOrEmpty(name) && !name.Contains("/") && !ObjectIdCodec.LooksLikeId(name);
            var parent = (inPrefab
                ? ObjectsHelper.FindObject(name, ObjectsHelper.MethodByName, searchInactive: true, root: stage.prefabContentsRoot)
                : ObjectsHelper.FindTarget(name))?.transform;
            if (parent == null)
            {
                var hint = inPrefab
                    ? $"The open prefab has no object with that name. Pass one of its objects as parent_name; its root is '{stage.prefabContentsRoot.name}'."
                    : ParentNotFoundHint(MCPToolExportPolicy.IsToolExposed("create_canvas"));
                error = ToolResultFormatter.Error("PARENT_NOT_FOUND", new { parent_name = name, hint });
                return null;
            }

            // A UI prefab is usually edited without a Canvas of its own; it gets one where it is used.
            if (parent.GetComponentInParent<Canvas>(true) == null &&
                (stage == null || !stage.IsPartOfPrefabContents(parent.gameObject)))
            {
                error = ToolResultFormatter.Error("NOT_UNDER_CANVAS", new { parent_name = name },
                    "A UI element only renders under a Canvas: pass a Canvas or a UI element inside one as parent_name" +
                    (MCPToolExportPolicy.IsToolExposed("create_canvas") ? ", or make one with create_canvas." : "."));
                return null;
            }

            if (!(parent is RectTransform))
            {
                error = ToolResultFormatter.Error("NO_RECT_TRANSFORM", new { parent_name = name },
                    "The parent has no RectTransform, so a UI element cannot be laid out under it.");
                return null;
            }

            return parent;
        }

        [Description("Play Mode: what a click at a screen point would hit (EventSystem.RaycastAll): ordered hits, the handler " +
                     "that receives the click or the element swallowing it, and screen_size.")]
        [ReadOnlyTool]
        public static string RaycastAtPoint(
            [ToolParam("Screen X in pixels.")] float x,
            [ToolParam("Screen Y in pixels.")] float y,
            [ToolParam("x,y are 0-1 of the screen. Default false.", Required = false)] bool normalized = false,
            [ToolParam("bottom_left (default) or top_left (y down). Downscaled screenshot pixels are not screen pixels: divide " +
                       "by the image size and set normalized.", Required = false)] string origin = "bottom_left",
            [ToolParam("1-100, default 20.", Required = false)] int max_results = 20)
        {
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y))
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "x/y", x = x.ToString(), y = y.ToString() },
                    "x and y must be finite numbers.");

            var originName = string.IsNullOrWhiteSpace(origin) ? "bottom_left" : origin.Trim().ToLowerInvariant();
            if (originName != "bottom_left" && originName != "top_left")
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "origin", provided = origin },
                    "Expected 'bottom_left' or 'top_left'.");

            var eventSystem = EventSystem.current;
            if (eventSystem == null)
            {
                return ToolResultFormatter.Error("NO_EVENT_SYSTEM", new
                {
                    hint = "No live EventSystem. One is only current while the game runs, even when the scene contains one: enter Play Mode first."
                });
            }

            // The pointer position is in Screen space, the resolution the canvases are laid out in. The
            // Game View window's own pixel size (what TryResolveGameViewSize reads) is smaller whenever
            // a fixed resolution is scaled to fit, which put normalized and top_left points off target.
            var screenWidth = Screen.width;
            var screenHeight = Screen.height;

            var px = normalized ? x * screenWidth : x;
            var py = normalized ? y * screenHeight : y;
            if (originName == "top_left")
                py = screenHeight - py;

            var outsideScreen = px < 0f || py < 0f || px > screenWidth || py > screenHeight;

            var pointerData = new PointerEventData(eventSystem) { position = new Vector2(px, py) };
            var results = new List<RaycastResult>();
            eventSystem.RaycastAll(pointerData, results);

            max_results = Mathf.Clamp(max_results, 1, 100);
            var hits = new List<object>(Mathf.Min(results.Count, max_results));
            foreach (var result in results.Take(max_results))
            {
                var go = result.gameObject;
                if (go == null)
                    continue;

                var graphic = go.GetComponent<Graphic>();
                hits.Add(new
                {
                    path = ObjectsHelper.GetGameObjectPath(go),
                    raycast_component = graphic != null ? graphic.GetType().Name : DescribeNonGraphicRaycastReceiver(go),
                    raycast_target = graphic != null ? (bool?)graphic.raycastTarget : null,
                    raycaster = result.module != null ? result.module.GetType().Name : null,
                    sorting_layer = result.sortingLayer,
                    sorting_order = result.sortingOrder,
                    depth = result.depth,
                    distance = result.distance,
                    click_handler = DescribeClickHandler(PressHandlerOf(go))
                });
            }

            object clickReceiver = null;
            object swallowedBy = null;
            if (results.Count > 0 && results[0].gameObject != null)
            {
                var topHandlerGo = PressHandlerOf(results[0].gameObject);
                if (topHandlerGo != null)
                    clickReceiver = DescribeClickHandler(topHandlerGo);
                else
                    swallowedBy = new
                    {
                        path = ObjectsHelper.GetGameObjectPath(results[0].gameObject),
                        hint = results[0].gameObject.GetComponent<Graphic>() != null
                            ? "The topmost hit has no click or pointer-down handler up its parent chain, so a click " +
                              "here is consumed without reaching anything -- check for a stray raycastTarget Graphic " +
                              "or a leftover full-screen shield."
                            : "The topmost hit is a physics object with no click or pointer-down handler up its parent " +
                              "chain, so a click here reaches nothing."
                    };
            }

            return ServerJson.Serialize(Response.Success(
                results.Count == 0
                    ? outsideScreen
                        ? $"The point ({px:0.##}, {py:0.##}) is outside the {screenWidth}x{screenHeight} screen, so nothing can be hit there."
                        : "No raycast hits at this point."
                    : $"Raycast hit {results.Count} element(s); showing {hits.Count}.",
                new
                {
                    screen_position = new { x = px, y = py },
                    screen_size = new { width = screenWidth, height = screenHeight },
                    outside_screen = outsideScreen,
                    hit_count = results.Count,
                    click_receiver = clickReceiver,
                    swallowed_by = swallowedBy,
                    hits
                }));
        }

        // Sliders and scrollbars act on pointer-down alone.
        internal static GameObject PressHandlerOf(GameObject go)
        {
            var handler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(go);
            return handler != null ? handler : ExecuteEvents.GetEventHandler<IPointerDownHandler>(go);
        }

        private static string DescribeNonGraphicRaycastReceiver(GameObject go)
        {
#if KITWRIGHT_PHYSICS
            var collider = go.GetComponent<Collider>();
            if (collider != null)
                return collider.GetType().Name;
#endif
#if KITWRIGHT_PHYSICS2D
            var collider2D = go.GetComponent<Collider2D>();
            if (collider2D != null)
                return collider2D.GetType().Name;
#endif
            return "<none>";
        }

        private static object DescribeClickHandler(GameObject handlerGo)
        {
            if (handlerGo == null)
                return null;

            var handlerComponents = handlerGo.GetComponents<Component>()
                .Where(c => c is IPointerClickHandler || c is IPointerDownHandler)
                .Select(c => c.GetType().Name)
                .ToArray();

            var selectable = handlerGo.GetComponent<Selectable>();
            return new
            {
                path = ObjectsHelper.GetGameObjectPath(handlerGo),
                components = handlerComponents,
                interactable = selectable != null ? (bool?)selectable.IsInteractable() : null
            };
        }
    }
}
