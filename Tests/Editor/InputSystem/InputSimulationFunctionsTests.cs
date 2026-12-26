// Copyright (C) KitWright. Licensed under MIT.

#if KITWRIGHT_INPUTSYSTEM
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class InputSimulationFunctionsTests
    {
        // A failed test stops before its own ExitPlayMode, and the next one would run in the Play Mode it left.
        [UnityTearDown]
        public IEnumerator LeavePlayMode()
        {
            // Setting it opens the Game view, an error without a graphics device.
            if (EditorApplication.isPaused)
                EditorApplication.isPaused = false;
            if (EditorApplication.isPlaying)
                yield return new ExitPlayMode();
        }

        [Test]
        public void FindGamepadButton_AcceptsTheSnakeCaseNamesTheToolAdvertises()
        {
            Assert.AreEqual(GamepadButton.DpadUp, InputSimulationFunctions.FindGamepadButton("dpad_up"));
            Assert.AreEqual(GamepadButton.LeftShoulder, InputSimulationFunctions.FindGamepadButton("left_shoulder"));
            Assert.AreEqual(GamepadButton.Start, InputSimulationFunctions.FindGamepadButton("START"));
        }

        [Test]
        public void FindGamepadButton_ResolvesTheVendorAliasesToTheSameFace()
        {
            Assert.AreEqual(InputSimulationFunctions.FindGamepadButton("south"), InputSimulationFunctions.FindGamepadButton("a"));
            Assert.AreEqual(InputSimulationFunctions.FindGamepadButton("south"), InputSimulationFunctions.FindGamepadButton("cross"));
            Assert.AreEqual(InputSimulationFunctions.FindGamepadButton("east"), InputSimulationFunctions.FindGamepadButton("b"));
        }

        [Test]
        public void FindGamepadButton_ReturnsNullRatherThanAGuess()
        {
            Assert.IsNull(InputSimulationFunctions.FindGamepadButton("turbo"));
            Assert.IsNull(InputSimulationFunctions.FindGamepadButton(""));
            Assert.IsNull(InputSimulationFunctions.FindGamepadButton(null));
        }

        // An enum member's ordinal parses as that enum, so "3" would silently mean the fourth button.
        [Test]
        public void FindGamepadButton_RejectsANumber()
        {
            Assert.IsNull(InputSimulationFunctions.FindGamepadButton("3"));
        }

        // Every member Gamepad's own indexer maps has to resolve, the two triggers included: they sit
        // outside GamepadState's 32-bit button bitmask, which is one reason this writes through the
        // controls rather than through that bitmask.
        [Test]
        public void FindGamepadButton_KeepsEveryButtonTheDeviceIndexerMaps()
        {
            foreach (GamepadButton value in Enum.GetValues(typeof(GamepadButton)))
            {
                Assert.IsNotNull(InputSimulationFunctions.FindGamepadButton(value.ToString()),
                    $"'{value}' is a real GamepadButton and must stay resolvable.");
            }

            Assert.AreEqual(GamepadButton.LeftTrigger, InputSimulationFunctions.FindGamepadButton("left_trigger"));
        }

        [Test]
        public void TouchToolsRefuseOutsidePlayMode()
        {
            StringAssert.Contains("PLAY_MODE_REQUIRED", InputSimulationFunctions.SimulateTouch(10, 10));
            // The drag tools refuse before their first await, so the task is already finished here.
            StringAssert.Contains("PLAY_MODE_REQUIRED", InputSimulationFunctions.SimulateTouchDrag(0, 0, 10, 10).Result);
            StringAssert.Contains("PLAY_MODE_REQUIRED", InputSimulationFunctions.SimulateMouseDrag(0, 0, 10, 10).Result);
            StringAssert.Contains("PLAY_MODE_REQUIRED", InputSimulationFunctions.SimulateGamepad("south"));
        }

        /// <summary>
        /// Samples the devices the way a game does: once per player frame, from inside the player
        /// loop. Reading the same controls from the test body instead reads whatever buffer the last
        /// editor update left behind, which says nothing about what the running game sees.
        /// </summary>
        private sealed class InputSampler : MonoBehaviour
        {
            public readonly List<bool> MouseDown = new List<bool>();
            public readonly List<float> MouseX = new List<float>();
            public readonly List<bool> TouchDown = new List<bool>();
            public readonly List<float> TouchX = new List<float>();
            public int SpacePresses;
            public bool Space, SpaceSeen;
            public bool W, A, South, DpadUp, DpadDown;
            public float StickX, LeftTrigger, RightTrigger;

            private void Update()
            {
                var mouse = UnityEngine.InputSystem.Mouse.current;
                if (mouse != null)
                {
                    MouseDown.Add(mouse.leftButton.isPressed);
                    MouseX.Add(mouse.position.ReadValue().x);
                }

                var touch = Touchscreen.current;
                if (touch != null)
                {
                    TouchDown.Add(touch.primaryTouch.press.isPressed);
                    TouchX.Add(touch.primaryTouch.position.ReadValue().x);
                }

                var keyboard = Keyboard.current;
                if (keyboard != null)
                {
                    if (keyboard.spaceKey.wasPressedThisFrame)
                        SpacePresses++;
                    Space = keyboard.spaceKey.isPressed;
                    SpaceSeen |= Space;
                    W = keyboard.wKey.isPressed;
                    A = keyboard.aKey.isPressed;
                }

                var pad = Gamepad.current;
                if (pad != null)
                {
                    South = pad.buttonSouth.isPressed;
                    DpadUp = pad.dpad.up.isPressed;
                    DpadDown = pad.dpad.down.isPressed;
                    StickX = pad.leftStick.ReadValue().x;
                    LeftTrigger = pad.leftTrigger.ReadValue();
                    RightTrigger = pad.rightTrigger.ReadValue();
                }
            }
        }

        private static InputSampler Sampler() => new GameObject("KwInputProbe").AddComponent<InputSampler>();

        private static readonly BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;

        // For a failure on a machine nobody can look at.
        private static string Describe(InputDevice device) => device == null
            ? "no device"
            : $"{device.name}: native={device.native} enabled={device.enabled} " +
              $"flags=[{typeof(InputDevice).GetField("m_DeviceFlags", Internal)?.GetValue(device)}] " +
              $"last={device.lastUpdateTime:F3} now={InputState.currentTime:F3}, all=[{string.Join(", ", InputSystem.devices.Select(d => d.name))}]";

        private static IEnumerable<float> WhileDown(IReadOnlyList<bool> down, IReadOnlyList<float> x)
        {
            for (var i = 0; i < down.Count && i < x.Count; i++)
                if (down[i])
                    yield return x[i];
        }

        // With the old Input Manager alone the player loop never runs the Input System, and the tools say so.
        private static void RequireInputSystemActive()
        {
#if !ENABLE_INPUT_SYSTEM
            Assert.Ignore("Active Input Handling is the old Input Manager only, so the player loop reads no Input System event.");
#endif
        }

        private static IEnumerable<object> Frames(int count)
        {
            var target = Time.frameCount + count;
            var giveUp = EditorApplication.timeSinceStartup + 10;
            while (Time.frameCount < target && EditorApplication.timeSinceStartup < giveUp)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
            }

            if (Time.frameCount < target)
                Assert.Ignore("Play Mode is not ticking here, so the player loop reads no input.");
        }

        [Test]
        public void LiftedFocusRulesGoBackToWhatTheyWere()
        {
            var settings = InputSystem.settings;
            var behavior = settings.editorInputBehaviorInPlayMode;
            var background = settings.backgroundBehavior;
            try
            {
                settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.PointersAndKeyboardsRespectGameViewFocus;
                settings.backgroundBehavior = InputSettings.BackgroundBehavior.ResetAndDisableNonBackgroundDevices;

                InputSimulationFunctions.LiftFocusRules();
                InputSimulationFunctions.LiftFocusRules();
                Assert.AreEqual(InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView, settings.editorInputBehaviorInPlayMode);
                Assert.AreEqual(InputSettings.BackgroundBehavior.IgnoreFocus, settings.backgroundBehavior);

                InputSimulationFunctions.RestoreFocusRules();
                Assert.AreEqual(InputSettings.EditorInputBehaviorInPlayMode.PointersAndKeyboardsRespectGameViewFocus, settings.editorInputBehaviorInPlayMode);
                Assert.AreEqual(InputSettings.BackgroundBehavior.ResetAndDisableNonBackgroundDevices, settings.backgroundBehavior);
            }
            finally
            {
                InputSimulationFunctions.RestoreFocusRules();
                settings.editorInputBehaviorInPlayMode = behavior;
                settings.backgroundBehavior = background;
            }
        }

        // Everything below enters Play Mode, because the injection itself is the part that cannot be
        // checked any other way: outside Play Mode every one of these tools returns PLAY_MODE_REQUIRED
        // before touching a device, so an Edit Mode assertion proves only that the guard works.
        [UnityTest]
        public IEnumerator SimulateKeyPress_IsAPressThisFrameForTheGame()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var sampler = Sampler();

            InputSimulationFunctions.SimulateKeyPress("space");
            foreach (var step in Frames(8))
                yield return step;

            Assert.AreEqual(1, sampler.SpacePresses,
                "the game has to see wasPressedThisFrame in exactly one frame. " + Describe(Keyboard.current));

            yield return new ExitPlayMode();
        }

        // A machine without a display reports no keyboard and mouse, or reports them off, and a Game view that is not
        // focused turns them off until it is.
        [UnityTest]
        public IEnumerator KeysAndDragsReachTheGameWithoutAWorkingKeyboardAndMouse(
            [Values(null, "disabledInRuntime", "disabledWhileInBackground")] string flag)
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var real = InputSystem.devices.Where(device => device is Keyboard || device is Mouse).ToArray();
            foreach (var device in real)
                InputSystem.RemoveDevice(device);

            var off = flag == null
                ? Array.Empty<InputDevice>()
                : new InputDevice[] { InputSystem.AddDevice<Keyboard>(), InputSystem.AddDevice<Mouse>() };
            foreach (var device in off)
            {
                // The Input System asks the backend once, on the first read, and then keeps the answer in a flag.
                InputSystem.EnableDevice(device);
                Assert.IsTrue(device.enabled, Describe(device));
                typeof(InputDevice).GetProperty(flag, Internal).SetValue(device, true);
            }

            try
            {
                var sampler = Sampler();
                // The tools run on the editor tick. In an Editor update `enabled` is true for a device without focus.
                typeof(InputSystem).GetMethod("Update", BindingFlags.Static | BindingFlags.NonPublic, null,
                    new[] { typeof(InputUpdateType) }, null).Invoke(null, new object[] { InputUpdateType.Editor });
                foreach (var device in off)
                    Assert.AreEqual(flag == "disabledWhileInBackground", device.enabled, Describe(device));

                InputSimulationFunctions.SimulateKeyPress("space");
                var drag = InputSimulationFunctions.SimulateMouseDrag(10, 20, 200, 240, 0.2f);
                while (!drag.IsCompleted)
                    yield return null;
                foreach (var step in Frames(3))
                    yield return step;

                Assert.IsTrue(sampler.SpaceSeen, "the key never reached the game. " + Describe(Keyboard.current));
                Assert.IsFalse(sampler.Space, "the tapped key is still held. " + Describe(Keyboard.current));
                Assert.Contains(true, sampler.MouseDown, $"the drag never reached the game. {drag.Result}. {Describe(Mouse.current)}");
                Assert.AreEqual(200f, sampler.MouseX.Last(), 1f, Describe(Mouse.current));
            }
            finally
            {
                foreach (var device in off)
                    InputSystem.RemoveDevice(device);
                foreach (var device in real)
                    InputSystem.AddDevice(device);
            }

            yield return new ExitPlayMode();
        }

        // The game with InputSystem.DisableDevice, or the Device Simulator, which does it to the mouse while it is open.
        [UnityTest]
        public IEnumerator ADeviceTurnedOffIsRefusedInsteadOfReportedAsPressed()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            // Once each, so that all four devices are there.
            InputSimulationFunctions.SimulateKeyPress("space");
            InputSimulationFunctions.SimulateTouch(10, 10);
            InputSimulationFunctions.SimulateGamepad("south");
            var first = InputSimulationFunctions.SimulateMouseDrag(10, 20, 30, 40, 0.1f);
            while (!first.IsCompleted)
                yield return null;
            StringAssert.Contains("Mouse drag", first.Result);

            var devices = new InputDevice[] { Keyboard.current, Mouse.current, Touchscreen.current, Gamepad.current };
            try
            {
                foreach (var device in devices)
                    InputSystem.DisableDevice(device);

                StringAssert.Contains("INPUT_DEVICE_DISABLED", InputSimulationFunctions.SimulateKeyPress("space"));
                StringAssert.Contains("INPUT_DEVICE_DISABLED", InputSimulationFunctions.SimulateKeyCombo("w,a"));
                StringAssert.Contains("INPUT_DEVICE_DISABLED", InputSimulationFunctions.SimulateTouch(10, 10));
                StringAssert.Contains("INPUT_DEVICE_DISABLED", InputSimulationFunctions.SimulateTouchDrag(10, 10, 20, 20).Result);
                StringAssert.Contains("INPUT_DEVICE_DISABLED", InputSimulationFunctions.SimulateGamepad("south"));
                var mouse = InputSimulationFunctions.SimulateMouseDrag(10, 20, 30, 40).Result;
                StringAssert.Contains("INPUT_DEVICE_DISABLED", mouse);
                StringAssert.Contains("simulate_touch_drag", mouse, "what still reaches the game while the Device Simulator is open");
                Assert.IsFalse(devices.Any(device => device.enabled), "a device turned off on purpose stays off");
            }
            finally
            {
                foreach (var device in devices)
                    InputSystem.EnableDevice(device);
            }

            StringAssert.Contains("tapped", InputSimulationFunctions.SimulateKeyPress("space"), "turned on again it works again");

            yield return new ExitPlayMode();
        }

        // TouchSimulation turns the mouse off too, but keeps reading what it sends.
        [UnityTest]
        public IEnumerator SimulateMouseDrag_StillDrivesTouchSimulation()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            UnityEngine.InputSystem.EnhancedTouch.TouchSimulation.Enable();
            try
            {
                var sampler = Sampler();
                var drag = InputSimulationFunctions.SimulateMouseDrag(10, 20, 200, 240, 0.2f);
                while (!drag.IsCompleted)
                    yield return null;
                foreach (var step in Frames(2))
                    yield return step;

                StringAssert.Contains("Mouse drag", drag.Result);
                Assert.Contains(true, sampler.TouchDown, Describe(Mouse.current));
                foreach (var step in Frames(6))
                    yield return step;
                Assert.IsTrue(UnityEngine.InputSystem.EnhancedTouch.TouchSimulation.instance.enabled,
                    "the game turned it on, and a tool that is done leaves it on");
            }
            finally
            {
                UnityEngine.InputSystem.EnhancedTouch.TouchSimulation.Disable();
            }

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator SimulateKeyPress_ReachesTheGameWithoutFocusAndPutsTheRulesBack()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var behavior = InputSystem.settings.editorInputBehaviorInPlayMode;
            var background = InputSystem.settings.backgroundBehavior;
            var sampler = Sampler();

            InputSimulationFunctions.SimulateKeyPress("w", action: "press");
            InputSimulationFunctions.SimulateKeyPress("a", action: "press");
            Assert.AreEqual(InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView,
                InputSystem.settings.editorInputBehaviorInPlayMode);
            Assert.AreEqual(InputSettings.BackgroundBehavior.IgnoreFocus, InputSystem.settings.backgroundBehavior);

            foreach (var step in Frames(3))
                yield return step;
            Assert.IsTrue(sampler.W, "the second press of one tick must not release the first");
            Assert.IsTrue(sampler.A);

            InputSimulationFunctions.SimulateKeyPress("w", action: "release");
            InputSimulationFunctions.SimulateKeyPress("a", action: "release");
            foreach (var step in Frames(8))
                yield return step;

            Assert.IsFalse(sampler.W || sampler.A);
            Assert.AreEqual(behavior, InputSystem.settings.editorInputBehaviorInPlayMode);
            Assert.AreEqual(background, InputSystem.settings.backgroundBehavior);

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator WithFixedUpdateInputTheToolsRefuseOnlyWhileTimeScaleIsZero()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var mode = InputSystem.settings.updateMode;
            var timeScale = Time.timeScale;
            try
            {
                Time.timeScale = 0f;
                StringAssert.Contains("tapped", InputSimulationFunctions.SimulateKeyPress("space"),
                    "input read in Update does not need FixedUpdate to run");
                foreach (var step in Frames(8))
                    yield return step;

                InputSystem.settings.updateMode = InputSettings.UpdateMode.ProcessEventsInFixedUpdate;
                StringAssert.Contains("INPUT_NOT_READ", InputSimulationFunctions.SimulateKeyPress("space"));
                StringAssert.Contains("INPUT_NOT_READ", InputSimulationFunctions.SimulateKeyCombo("w,a"));
                StringAssert.Contains("INPUT_NOT_READ", InputSimulationFunctions.SimulateMouseDrag(10, 20, 200, 240).Result);
                StringAssert.Contains("INPUT_NOT_READ", InputSimulationFunctions.SimulateTouch(10, 20));
                StringAssert.Contains("INPUT_NOT_READ", InputSimulationFunctions.SimulateTouchDrag(10, 20, 200, 240).Result);
                StringAssert.Contains("INPUT_NOT_READ", InputSimulationFunctions.SimulateGamepad("south"));
            }
            finally
            {
                InputSystem.settings.updateMode = mode;
                Time.timeScale = timeScale;
            }

            yield return new ExitPlayMode();
        }

        // Unity makes up for a long frame with several fixed updates from before the press, which read nothing of it.
        [UnityTest]
        public IEnumerator SimulateKeyPress_AfterALongFrameIsSeenWithFixedUpdateInput()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var mode = InputSystem.settings.updateMode;
            var timeScale = Time.timeScale;
            try
            {
                InputSystem.settings.updateMode = InputSettings.UpdateMode.ProcessEventsInFixedUpdate;
                Time.timeScale = 1f;
                var sampler = Sampler();
                foreach (var step in Frames(2))
                    yield return step;

                System.Threading.Thread.Sleep(150);
                InputSimulationFunctions.SimulateKeyPress("space");
                var giveUp = EditorApplication.timeSinceStartup + 10;
                while ((!sampler.SpaceSeen || sampler.Space) && EditorApplication.timeSinceStartup < giveUp)
                    yield return null;

                Assert.IsTrue(sampler.SpaceSeen, "the game never saw the key down");
                Assert.IsFalse(sampler.Space, "the tapped key is still held");
            }
            finally
            {
                InputSystem.settings.updateMode = mode;
                Time.timeScale = timeScale;
            }

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator SimulateMouseDrag_ThatStopsFixedUpdateDoesNotWaitOutEachStep()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var mode = InputSystem.settings.updateMode;
            var timeScale = Time.timeScale;
            try
            {
                InputSystem.settings.updateMode = InputSettings.UpdateMode.ProcessEventsInFixedUpdate;
                Time.timeScale = 1f;
                foreach (var step in Frames(2))
                    yield return step;

                var startedAt = EditorApplication.timeSinceStartup;
                var drag = InputSimulationFunctions.SimulateMouseDrag(10, 20, 200, 240, 1f);
                Time.timeScale = 0f;
                while (!drag.IsCompleted)
                {
                    EditorApplication.QueuePlayerLoopUpdate();
                    yield return null;
                }

                StringAssert.Contains("Mouse drag", drag.Result);
                // Waiting out the give-up on each of the 30 steps takes over 15 s.
                Assert.Less(EditorApplication.timeSinceStartup - startedAt, 8d, drag.Result);
            }
            finally
            {
                InputSystem.settings.updateMode = mode;
                Time.timeScale = timeScale;
            }

            yield return new ExitPlayMode();
        }

        // No player frame reads anything while paused, so a step that waits for one only runs into its give-up.
        [UnityTest]
        public IEnumerator SimulateMouseDrag_WhilePausedTakesItsDurationAndNoLonger()
        {
            RequireInputSystemActive();
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("No graphics device: pausing opens the Game view, which logs an error without one.");
            yield return new EnterPlayMode();
            EditorApplication.isPaused = true;

            var startedAt = EditorApplication.timeSinceStartup;
            var drag = InputSimulationFunctions.SimulateMouseDrag(10, 20, 200, 240, 1f);
            while (!drag.IsCompleted)
                yield return null;
            var elapsed = EditorApplication.timeSinceStartup - startedAt;
            EditorApplication.isPaused = false;

            StringAssert.Contains("paused", drag.Result);
            // Waiting out the give-up on each of the 30 steps takes over 15 s.
            Assert.Less(elapsed, 8d, drag.Result);

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator SimulateTouch_DrivesARealTouchscreenDeviceUpAndDown()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var sampler = Sampler();

            InputSimulationFunctions.SimulateTouch(120, 140, "press");
            Assert.IsNotNull(Touchscreen.current, "the tool is expected to add a Touchscreen when none exists");
            foreach (var step in Frames(3))
                yield return step;
            Assert.IsTrue(sampler.TouchDown.Last(), "a press should leave the touch down");
            Assert.AreEqual(120f, sampler.TouchX.Last(), 1f);

            InputSimulationFunctions.SimulateTouch(120, 140, "release");
            foreach (var step in Frames(3))
                yield return step;
            Assert.IsFalse(sampler.TouchDown.Last(), "a release should lift it");

            sampler.TouchDown.Clear();
            sampler.TouchX.Clear();
            var swipe = InputSimulationFunctions.SimulateTouchDrag(20, 20, 200, 240);
            while (!swipe.IsCompleted)
                yield return null;
            yield return null;

            var down = WhileDown(sampler.TouchDown, sampler.TouchX).ToList();
            var diag = $"downSamples=[{string.Join(",", down)}] tool=[{swipe.Result}]";

            StringAssert.Contains("swiped", swipe.Result);

            // Every phase used to be queued inside one editor tick, so a game got the whole swipe in
            // a single frame - one pointer position, never the press at the source. Spreading the
            // steps over frames is what these samples prove.
            Assert.Greater(down.Distinct().Count(), 2,
                "the finger has to be seen in motion across frames, not as one jump to the end. " + diag);
            Assert.Less(down.First(), 60f, "the first frame of the swipe is near the source. " + diag);
            Assert.Greater(down.Max(), 150f, "and it reaches the far end while still down. " + diag);

            yield return new ExitPlayMode();
        }

        /// <summary>
        /// Two defects in one drag. The release event wrote only the position, and StateEvent.From
        /// seeds an event with the device's current state, so the button stayed down: every later
        /// click and drag in the session ran with it held. And every step was queued inside one
        /// editor tick, so 'duration' only sized the path - uGUI, which reads the pointer in
        /// EventSystem.Update(), saw one position for the whole drag and never the press at the
        /// source.
        /// </summary>
        [UnityTest]
        public IEnumerator SimulateMouseDrag_LetsTheButtonGoAndSpendsTheDurationItWasGiven()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var sampler = Sampler();

            var startedAt = EditorApplication.timeSinceStartup;
            var drag = InputSimulationFunctions.SimulateMouseDrag(10, 20, 200, 240, 0.4f);
            while (!drag.IsCompleted)
                yield return null;
            // One more frame, so the release itself is sampled before it is read.
            foreach (var step in Frames(1))
                yield return step;

            var elapsed = EditorApplication.timeSinceStartup - startedAt;
            var down = WhileDown(sampler.MouseDown, sampler.MouseX).ToList();
            var diag = $"downSamples=[{string.Join(",", down)}] elapsed={elapsed:F3} " +
                       $"lastDown={sampler.MouseDown.LastOrDefault()} lastX={sampler.MouseX.LastOrDefault()} " +
                       $"tool=[{drag.Result}]";

            Assert.IsFalse(sampler.MouseDown.Last(), "a finished drag must not leave the button held. " + diag);
            Assert.AreEqual(200f, sampler.MouseX.Last(), 1f, "the pointer ends where it was sent. " + diag);
            Assert.Greater(down.Distinct().Count(), 2,
                "the pointer has to move across frames while the button is down, not jump once. " + diag);
            Assert.Less(down.First(), 60f, "the drag is seen starting near the source. " + diag);

            // Generous floor: the point is that the call spans frames at all, not that it hits 0.4s.
            Assert.Greater(elapsed, 0.2d, "and it spends the duration it was given. " + diag);

            yield return new ExitPlayMode();
        }

        // What uGUI's input module does: it knows the pointer only from the point action. A component, because a
        // lambda over a test method's local is lost in the domain reload of EnterPlayMode.
        private sealed class PointerActions : MonoBehaviour
        {
            public readonly List<Vector2> Presses = new List<Vector2>();
            private InputAction point, press;
            private Vector2 pointed;

            private void OnEnable()
            {
                point = new InputAction(type: InputActionType.PassThrough, binding: "<Mouse>/position");
                press = new InputAction(type: InputActionType.Button, binding: "<Mouse>/leftButton");
                point.performed += context => pointed = context.ReadValue<Vector2>();
                point.Enable();
                press.Enable();
            }

            private void OnDisable()
            {
                point.Dispose();
                press.Dispose();
            }

            private void Update()
            {
                if (press.WasPressedThisFrame())
                    Presses.Add(pointed);
            }
        }

        [UnityTest]
        public IEnumerator SimulateMouseDrag_TellsActionsWhereThePressIs()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var actions = new GameObject("KwPointerActions").AddComponent<PointerActions>();

            var first = InputSimulationFunctions.SimulateMouseDrag(100, 50, 160, 90, 0.2f);
            while (!first.IsCompleted)
                yield return null;
            var second = InputSimulationFunctions.SimulateMouseDrag(400, 50, 460, 90, 0.2f);
            while (!second.IsCompleted)
                yield return null;

            CollectionAssert.AreEqual(new[] { new Vector2(100, 50), new Vector2(400, 50) }, actions.Presses);

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator SimulateTouch_SaysThatAStandaloneInputModuleDoesNotSeeIt()
        {
            RequireInputSystemActive();
#if !ENABLE_LEGACY_INPUT_MANAGER
            Assert.Ignore("The module throws every frame without the legacy Input Manager, which this project has switched off.");
#endif
            var eventSystem = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI");
            if (eventSystem == null)
                Assert.Ignore("uGUI is not installed.");
            yield return new EnterPlayMode();
            var go = new GameObject("KwEventSystem", Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI"),
                Type.GetType("UnityEngine.EventSystems.StandaloneInputModule, UnityEngine.UI"));
            foreach (var step in Frames(3))
                yield return step;

            StringAssert.Contains("StandaloneInputModule", InputSimulationFunctions.SimulateTouch(10, 10));

            UnityEngine.Object.Destroy(go);
            yield return new ExitPlayMode();
        }

        // With Active Input Handling = Both, Input.GetKey reads the OS and never a queued event.
        [UnityTest]
        public IEnumerator SimulatedInput_SaysThatUnityEngineInputDoesNotSeeItWhereThatIsOn()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();

            var answers = new[] { InputSimulationFunctions.SimulateKeyPress("Space"), InputSimulationFunctions.SimulateTouch(10, 10) };
            foreach (var answer in answers)
            {
#if ENABLE_LEGACY_INPUT_MANAGER
                StringAssert.Contains("UnityEngine.Input does not see simulated input", answer);
#else
                StringAssert.DoesNotContain("UnityEngine.Input does not see", answer);
#endif
            }

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator SimulateMouseDrag_TwoAtOnceRunOneAfterTheOther()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var sampler = Sampler();

            var first = InputSimulationFunctions.SimulateMouseDrag(10, 20, 100, 20, 0.2f);
            var second = InputSimulationFunctions.SimulateMouseDrag(200, 20, 300, 20, 0.2f);
            while (!first.IsCompleted || !second.IsCompleted)
                yield return null;
            foreach (var step in Frames(1))
                yield return step;

            var presses = 0;
            for (var i = 0; i < sampler.MouseDown.Count; i++)
                if (sampler.MouseDown[i] && (i == 0 || !sampler.MouseDown[i - 1]))
                    presses++;
            Assert.AreEqual(2, presses, "each gesture has its own press and release");

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator SimulateGamepad_KeepsAHeldButtonWhileTheStickMoves()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var sampler = Sampler();

            var pressAnswer = InputSimulationFunctions.SimulateGamepad("south", "press");
            Assert.IsNotNull(Gamepad.current, $"the tool is expected to add a Gamepad when none exists; it said [{pressAnswer}]");
            // Same tick: a partial update must not release what the game has not even read yet.
            InputSimulationFunctions.SimulateGamepad(button: null, left_stick_x: 1f);
            foreach (var step in Frames(3))
                yield return step;
            Assert.IsTrue(sampler.South, "moving a stick must not release a held button");
            Assert.Greater(sampler.StickX, 0.5f);

            InputSimulationFunctions.SimulateGamepad("south", "release");
            foreach (var step in Frames(3))
                yield return step;
            Assert.IsFalse(sampler.South);
            Assert.Greater(sampler.StickX, 0.5f, "releasing a button must not centre the stick");

            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator SimulateGamepad_MovesTheAnalogTriggerAndNotTheDpad()
        {
            RequireInputSystemActive();
            yield return new EnterPlayMode();
            var sampler = Sampler();

            var answer = InputSimulationFunctions.SimulateGamepad(button: null, left_trigger: 1f, right_trigger: 0.5f);
            foreach (var step in Frames(3))
                yield return step;

            Assert.Greater(sampler.LeftTrigger, 0.9f, answer);
            Assert.AreEqual(0.5f, sampler.RightTrigger, 0.05f, answer);

            // GamepadButton.LeftTrigger is 32, outside GamepadState's 32-bit mask, so writing it through
            // that bitmask would have folded it onto bit 0 - D-pad Up.
            Assert.IsFalse(sampler.DpadUp, "the trigger must not fold onto the D-pad");
            Assert.IsFalse(sampler.DpadDown);

            // Named as a button it is a full press, and still not the D-pad.
            InputSimulationFunctions.SimulateGamepad("left_trigger", "press");
            foreach (var step in Frames(3))
                yield return step;
            Assert.Greater(sampler.LeftTrigger, 0.9f);
            Assert.IsFalse(sampler.DpadUp, "the trigger must not fold onto the D-pad");

            yield return new ExitPlayMode();
        }
    }
}
#endif
