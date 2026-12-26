// Copyright (C) KitWright. Licensed under MIT.

using System.Collections;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace KitWright.Editor.Tests
{
    public sealed class EditorWindowInteractionFunctionsTests
    {
        private const string ProbeTitle = "KitWrightClickProbe";

        private sealed class ClickProbeWindow : EditorWindow
        {
            internal int Clicks;

            public void CreateGUI()
            {
                var button = new Button(() => Clicks++) { text = "probe" };
                button.style.position = Position.Absolute;
                button.style.left = 0;
                button.style.top = 0;
                button.style.width = 280;
                button.style.height = 40;
                rootVisualElement.Add(button);

                var label = new Label("off") { name = "offLabel" };
                label.style.position = Position.Absolute;
                label.style.left = 200;
                label.style.top = 0;
                label.style.width = 80;
                label.style.height = 40;
                label.SetEnabled(false);
                button.Add(label);

                // Both bands are deep enough that the tool's pixelsPerPoint division cannot land a
                // click in the wrong one on a HiDPI editor.
                var imgui = new IMGUIContainer(() => GUILayout.Label("imgui"));
                imgui.style.position = Position.Absolute;
                imgui.style.left = 0;
                imgui.style.top = 60;
                imgui.style.width = 280;
                imgui.style.height = 140;
                rootVisualElement.Add(imgui);

                var disabled = new Button(() => Clicks++) { name = "off" };
                disabled.style.position = Position.Absolute;
                disabled.style.left = 0;
                disabled.style.top = 220;
                disabled.style.width = 130;
                disabled.style.height = 60;
                disabled.SetEnabled(false);
                rootVisualElement.Add(disabled);

                var row = new VisualElement();
                row.AddManipulator(new Clickable(() => Clicks++));
                row.style.position = Position.Absolute;
                row.style.left = 150;
                row.style.top = 220;
                row.style.width = 130;
                row.style.height = 60;
                var note = new Label("note") { name = "offNote" };
                note.style.height = 60;
                note.SetEnabled(false);
                row.Add(note);
                rootVisualElement.Add(row);
            }
        }

        // The tool used to post a legacy Event into the window's GUIView, which never reaches the
        // window's UI Toolkit panel: every click reported success and did nothing.
        [UnityTest]
        public IEnumerator SimulateEditorWindowClick_ActivatesAUIToolkitButton_AndRefusesIMGUI()
        {
            var window = ScriptableObject.CreateInstance<ClickProbeWindow>();
            try
            {
                window.titleContent = new GUIContent(ProbeTitle);
                window.position = new Rect(120, 120, 300, 300);

                // A batchmode run has no graphics device, and Show() says so as an error the test
                // framework would otherwise fail on before the check below can skip the test.
                LogAssert.ignoreFailingMessages = true;
                window.Show();
                window.Repaint();

                // The panel lays the probe out on an editor tick, and a click before that would be
                // picked against a root that is still zero-sized.
                yield return null;
                yield return null;

                // Without a real view the panel hit-tests nothing, and a click that picks nothing
                // proves nothing either way, so skip rather than assert against an empty panel.
                var root = window.rootVisualElement;
                var probeButton = root?.Q<Button>();
                var pickPoint = new Vector2(40f, 20f) / EditorGUIUtility.pixelsPerPoint;
                var picked = root?.panel?.Pick(root.LocalToWorld(pickPoint));
                if (probeButton == null || picked == null || (picked != probeButton && !probeButton.Contains(picked)))
                    Assert.Ignore("This editor session has no rendered view, so the panel cannot hit-test the probe.");

                StringAssert.Contains("No element had keyboard focus",
                    EditorWindowInteractionFunctions.SimulateEditorWindowKey(ProbeTitle, text: "a"));
                StringAssert.DoesNotContain("focus",
                    EditorWindowInteractionFunctions.SimulateEditorWindowKey(ProbeTitle, key: "Escape"));

                var clicked = EditorWindowInteractionFunctions.SimulateEditorWindowClick(ProbeTitle, 40, 20);
                StringAssert.DoesNotContain("No element had keyboard focus",
                    EditorWindowInteractionFunctions.SimulateEditorWindowKey(ProbeTitle, text: "a"), "the click focused the button");
                Assert.AreEqual(1, window.Clicks, clicked);
                StringAssert.Contains($"click x1 on '{EditorWindowInteractionFunctions.NameOf(picked)}'", clicked);

                // The same button read off a capture half as wide as the window.
                var halfWidth = Mathf.RoundToInt(window.position.width * EditorGUIUtility.pixelsPerPoint / 2f);
                clicked = EditorWindowInteractionFunctions.SimulateEditorWindowClick(ProbeTitle, 20, 10, image_width: halfWidth);
                Assert.AreEqual(2, window.Clicks, clicked);

                var refused = EditorWindowInteractionFunctions.SimulateEditorWindowClick(ProbeTitle, 40, 180);
                StringAssert.Contains("IMGUI_CLICK_UNSUPPORTED", refused);
                Assert.AreEqual(2, window.Clicks, "A refused click must not dispatch anything either.");

                // An image as wide as the window in points: the coordinates are points on any display.
                var inPoints = Mathf.RoundToInt(window.position.width);
                refused = EditorWindowInteractionFunctions.SimulateEditorWindowClick(ProbeTitle, 40, 250, image_width: inPoints);
                StringAssert.Contains("ELEMENT_DISABLED", refused);
                Assert.AreEqual(2, window.Clicks, refused);

                // The button under a disabled child still takes the press.
                clicked = EditorWindowInteractionFunctions.SimulateEditorWindowClick(ProbeTitle, 240, 20, image_width: inPoints);
                Assert.AreEqual(3, window.Clicks, clicked);

                clicked = EditorWindowInteractionFunctions.SimulateEditorWindowClick(ProbeTitle, 200, 250, image_width: inPoints);
                StringAssert.Contains("on 'offNote'", clicked);
                Assert.AreEqual(4, window.Clicks, "the row under a disabled label takes the press: " + clicked);
            }
            finally
            {
                // Close() logs the same missing-device error as Show(), so it has to run while
                // failing messages are still ignored.
                window.Close();
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void RefusesClick_OnlyWhereADisabledControlWouldTakeIt()
        {
            VisualElement In(VisualElement parent, VisualElement child, bool enabled = true)
            {
                child.SetEnabled(enabled);
                parent.Add(child);
                return child;
            }

            var root = new VisualElement();
            var row = In(root, new VisualElement());

            bool Refused(VisualElement picked) => EditorWindowInteractionFunctions.RefusesClick(picked, root);

            Assert.IsFalse(Refused(row));
            Assert.IsFalse(Refused(In(row, new Label(), enabled: false)), "a disabled label of an enabled row");
            Assert.IsTrue(Refused(In(row, new Button(), enabled: false)), "a disabled button");
            Assert.IsTrue(Refused(In(In(row, new Button(), enabled: false), new Label())), "the label of a disabled button");
            Assert.IsTrue(Refused(In(row, new TextField(), enabled: false)), "a disabled field");
            Assert.IsFalse(Refused(In(In(row, new Button()), new TextField(), enabled: false)), "a disabled field in a button");
            Assert.IsFalse(Refused(In(In(row, new Toggle()), new Label(), enabled: false)), "a disabled label in a toggle");

            var above = new VisualElement();
            above.Add(root);
            root.SetEnabled(false);
            Assert.IsTrue(Refused(row), "nothing up to the window's root is enabled");
        }

        [Test]
        public void SimulateEditorWindowClick_ExposesWindowAndPixelParameters()
        {
            var method = typeof(EditorWindowInteractionFunctions).GetMethod(
                "SimulateEditorWindowClick",
                BindingFlags.Public | BindingFlags.Static);

            Assert.IsNotNull(method);
            var names = method.GetParameters().Select(p => p.Name).ToArray();
            CollectionAssert.Contains(names, "window");
            CollectionAssert.Contains(names, "x");
            CollectionAssert.Contains(names, "y");
        }

        [Test]
        public void EditorWindowInteractionTools_AreNotReadOnly()
        {
            Assert.IsFalse(ToolRegistry.IsReadOnly(typeof(EditorWindowInteractionFunctions).GetMethod("SimulateEditorWindowClick")));
            Assert.IsFalse(ToolRegistry.IsReadOnly(typeof(EditorWindowInteractionFunctions).GetMethod("SimulateEditorWindowKey")));
        }
    }
}
