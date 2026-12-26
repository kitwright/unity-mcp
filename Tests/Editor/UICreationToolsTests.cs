// Copyright (C) KitWright. Licensed under MIT.

using System.Linq;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEditor.SceneManagement;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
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

        private static readonly string[][] ChildCreates =
        {
            new[] { "create_button", "text", "x" },
            new[] { "create_text", "text", "x" },
            new[] { "create_image" },
            new[] { "create_ui_element", "kind", "toggle" },
            new[] { "create_game_object" },
        };

        private static void CreateUnder(string[] create, string parent) =>
            Ok(create[0], create.Skip(1).Concat(new[] { "name", "KwUiChild", create[0] == "create_game_object" ? "parent" : "parent_name", parent }).ToArray());

        [Test]
        public void CreateUnderAParentInAnotherSceneDirtiesThatSceneOnly()
        {
            var originalSetup = EditorSceneManager.GetSceneManagerSetup();
            var canRestore = originalSetup.Length > 0 &&
                             originalSetup.All(scene => !string.IsNullOrEmpty(scene.path) && System.IO.File.Exists(scene.path));
            if (!Application.isBatchMode && !canRestore)
                Assert.Ignore("Skipping: the interactive editor has unsaved untitled scenes, and replacing them is not ours to do.");
            HierarchyFunctionsTests.SkipIfAnySceneDirty();

            var folder = "Assets/__KitWrightUiSceneTests_" + System.Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folder.Substring("Assets/".Length));
            try
            {
                var active = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.IsTrue(EditorSceneManager.SaveScene(active, folder + "/Active.unity"));
                var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(new GameObject(Canvas, typeof(RectTransform), typeof(UnityEngine.Canvas)), other);
                // Without one the tool adds an EventSystem to the active scene, which rightly dirties it.
                SceneManager.MoveGameObjectToScene(new GameObject("KwUiEvents", typeof(EventSystem)), other);
                SceneManager.SetActiveScene(active);

                foreach (var create in ChildCreates)
                {
                    Assert.IsTrue(EditorSceneManager.SaveScene(other, folder + "/Other.unity"));
                    Assert.IsTrue(EditorSceneManager.SaveScene(active));

                    CreateUnder(create, Canvas);

                    Assert.IsTrue(other.isDirty, create[0] + " left its scene clean, so a save drops the element.");
                    Assert.IsFalse(active.isDirty, create[0] + " dirtied the active scene.");
                }
            }
            finally
            {
                HierarchyFunctionsTests.SettleDirtyScenes(folder);
                if (canRestore)
                    EditorSceneManager.RestoreSceneManagerSetup(originalSetup);
                else if (Application.isBatchMode)
                    EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void CreateInPrefabModeDirtiesTheStage()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("A Prefab Stage is already open.");

            const string path = "Assets/KwUiStagePrefab.prefab";
            var behind = SceneManager.GetActiveScene();
            var wasDirty = behind.isDirty;
            var root = new GameObject("KwUiStageRoot", typeof(RectTransform), typeof(UnityEngine.Canvas));
            try
            {
                PrefabUtility.SaveAsPrefabAsset(root, path);
                Object.DestroyImmediate(root);
                // A scene that is already dirty cannot show that a tool dirtied it.
                if (!wasDirty || Application.isBatchMode)
                {
                    HierarchyFunctionsTests.ClearSceneDirtiness(behind);
                    wasDirty = false;
                }
                var stage = PrefabStageUtility.OpenPrefab(path);

                foreach (var create in ChildCreates)
                {
                    stage.ClearDirtiness();

                    CreateUnder(create, stage.prefabContentsRoot.name);

                    Assert.IsTrue(stage.scene.isDirty, create[0] + " left the stage clean, so leaving it drops the element.");
                    Assert.AreEqual(wasDirty, behind.isDirty, create[0] + " dirtied the scene behind the stage.");
                }
                stage.ClearDirtiness();
            }
            finally
            {
                if (root != null) Object.DestroyImmediate(root);
                // A failed assert leaves the stage dirty, and a dirty stage stays open under every later test.
                var left = PrefabStageUtility.GetCurrentPrefabStage();
                if (left != null) left.ClearDirtiness();
                StageUtility.GoToMainStage();
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void CreateCanvasMakesAScalerAndARaycasterTooBecauseAScreenNeedsBoth()
        {
            Ok("create_canvas", "name", Canvas);

            var canvas = Find(Canvas);
            ComponentNamed(canvas, "Canvas");
            ComponentNamed(canvas, "CanvasScaler");
            ComponentNamed(canvas, "GraphicRaycaster");
        }

        // The Import TMP Essentials menu item opens a window no tool can press.
        [Test]
        public void LegacyTextNote_NamesTheCallThatImportsTheTmpEssentials()
        {
            var note = UIFunctions.LegacyTextNote();
            if (TypeResolver.Resolve("TMPro.TextMeshProUGUI") == null)
            {
                StringAssert.Contains("TextMeshPro is not installed", note);
                return;
            }

            var path = System.Text.RegularExpressions.Regex.Match(note, "AssetDatabase\\.ImportPackage\\(\"([^\"]+)\", false\\)").Groups[1].Value;
            Assert.IsTrue(System.IO.File.Exists(FileUtil.GetPhysicalPath(path)), note);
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
