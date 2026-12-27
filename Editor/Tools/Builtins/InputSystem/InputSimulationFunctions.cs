// Copyright (C) KitWright. Licensed under MIT.

#if KITWRIGHT_INPUTSYSTEM
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.EnhancedTouch;
using UnityEngine.InputSystem.LowLevel;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("InputSimulation")]
    internal static class InputSimulationFunctions
    {
        private const string AddedDevicesKey = "KitWright_InputSimulation_AddedDevices";
        private const string SavedFocusKey = "KitWright_InputSimulation_SavedFocusRules";

        private static readonly PropertyInfo DisabledInFrontend =
            typeof(InputDevice).GetProperty("disabledInFrontend", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly PropertyInfo DisabledInRuntime =
            typeof(InputDevice).GetProperty("disabledInRuntime", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly PropertyInfo DisabledInBackground =
            typeof(InputDevice).GetProperty("disabledWhileInBackground", BindingFlags.Instance | BindingFlags.NonPublic);

        // What this tool last wrote, by control. An event is seeded from whichever state buffer the editor tick
        // is on, which does not hold what the game was sent, so every event restates these.
        private static readonly Dictionary<InputControl<float>, float> Written = new Dictionary<InputControl<float>, float>();
        private static readonly HashSet<int> TouchesDown = new HashSet<int>();
        private static int inputUpdates;
        private static double queuedAt;
        private static int idleFrom;
        private static bool leased;

        // One gesture at a time per pointer: two on one interleave into a path neither call asked for. Two touch ids
        // stay independent, which is how a pinch is made.
        private static readonly SemaphoreSlim MouseDragGate = new SemaphoreSlim(1, 1);
        private static readonly Dictionary<int, SemaphoreSlim> TouchDragGates = new Dictionary<int, SemaphoreSlim>();

        [Description("Send a key to the Input System in Play Mode. Does not type into UI text fields: set their " +
                     "text with execute_code.")]
        [SimulatesInput]
        public static string SimulateKeyPress(
            [ToolParam("Key name, e.g. W, Space, LeftShift, Escape, 1")] string key,
            [ToolParam("Seconds held, up to 5. Default 0: a quick tap, or for press held until release.", Required = false)] float duration = 0f,
            [ToolParam("tap (default), press or release", Required = false)] string action = "tap")
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.ErrorMessage("PLAY_MODE_REQUIRED", "SimulateKeyPress only works in Play Mode.");

            var actionError = InputHandlingError() ?? InputInteractionFunctions.ChoiceError("action", action, "press", "release", "tap");
            if (actionError != null)
                return actionError;

            try
            {
                var keyboard = EnsureKeyboard();
                var deviceError = DeviceError(keyboard, "keyboard");
                if (deviceError != null)
                    return deviceError;

                var keyControl = FindKey(keyboard, key);
                if (keyControl == null)
                    return ToolResultFormatter.ErrorMessage("KEY_NOT_RECOGNIZED", $"Key '{key}' not recognized. Examples: W, A, S, D, Space, LeftShift, E, Escape, 1, 2");

                switch ((action ?? "tap").Trim().ToLowerInvariant())
                {
                    case "press":
                        QueueKeys(keyboard, true, keyControl);
                        if (duration > 0f)
                        {
                            var hold = Mathf.Clamp(duration, 0.01f, 5f);
                            ReleaseAfter(hold, () => QueueKeys(keyboard, false, keyControl));
                            return FormattableString.Invariant($"Key '{key}' pressed, holding for {hold:F2}s, released in the background") + DeliveryNote();
                        }

                        return $"Key '{key}' pressed (held down until action=release)" + DeliveryNote();
                    case "release":
                        QueueKeys(keyboard, false, keyControl);
                        return $"Key '{key}' released" + DeliveryNote();
                    default:
                        return TapKey(keyboard, keyControl, key, duration) + DeliveryNote();
                }
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
        }

        [Description("Simulate multiple keys held simultaneously in Play Mode, for example W plus LeftShift.")]
        [SimulatesInput]
        public static string SimulateKeyCombo(
            [ToolParam("Comma-separated key names, for example 'W,LeftShift' or 'A,Space'")] string keys,
            [ToolParam("Duration in seconds to hold the combo", Required = false)] float duration = 0.5f)
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.ErrorMessage("PLAY_MODE_REQUIRED", "SimulateKeyCombo only works in Play Mode.");

            var handlingError = InputHandlingError();
            if (handlingError != null)
                return handlingError;

            try
            {
                var keyboard = EnsureKeyboard();
                var deviceError = DeviceError(keyboard, "keyboard");
                if (deviceError != null)
                    return deviceError;

                duration = Mathf.Clamp(duration, 0.05f, 5f);
                var keyNames = (keys ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < keyNames.Length; i++)
                    keyNames[i] = keyNames[i].Trim();

                if (keyNames.Length == 0)
                    return ToolResultFormatter.ErrorMessage("INVALID_PARAM", "keys is empty; pass comma-separated key names such as 'W,LeftShift'.");

                // All of them before any is pressed: a typo used to press the rest and report the lot held.
                var unknown = keyNames.Where(name => FindKey(keyboard, name) == null).ToArray();
                if (unknown.Length > 0)
                    return ToolResultFormatter.ErrorMessage("KEY_NOT_RECOGNIZED",
                        $"Key(s) not recognized: {string.Join(", ", unknown)}. Examples: W, A, S, D, Space, LeftShift, E, Escape, 1, 2");

                var controls = keyNames.Select(name => FindKey(keyboard, name)).ToArray();
                QueueKeys(keyboard, true, controls);
                ReleaseAfter(duration, () => QueueKeys(keyboard, false, controls));

                return FormattableString.Invariant($"Holding keys [{keys}] for {duration:F2}s, released in the background") + DeliveryNote();
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
        }

        [Description("Drag the Input System mouse in Play Mode; returns once the button is up. Screen pixels, origin bottom-left.")]
        [SimulatesInput]
        public static async Task<string> SimulateMouseDrag(
            [ToolParam("Start X")] int start_x,
            [ToolParam("Start Y")] int start_y,
            [ToolParam("End X")] int end_x,
            [ToolParam("End Y")] int end_y,
            [ToolParam("Seconds, 0.1-3. Default 0.5.", Required = false)] float duration = 0.5f,
            [ToolParam("left (default), right or middle", Required = false)] string button = "left",
            [ToolParam(InputInteractionFunctions.ImageWidthText, Required = false)] int image_width = 0)
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.ErrorMessage("PLAY_MODE_REQUIRED", "SimulateMouseDrag only works in Play Mode.");

            var buttonError = InputHandlingError() ?? InputInteractionFunctions.ChoiceError("button", button, "left", "right", "middle");
            if (buttonError != null)
                return buttonError;

            await MouseDragGate.WaitAsync(RequestCancellation.EntryToken);
            try
            {
                var mouse = EnsureMouse();
                var deviceError = DeviceError(mouse, "mouse");
                if (deviceError != null)
                    return deviceError;

                duration = Mathf.Clamp(duration, 0.1f, 3f);
                int steps = Mathf.Max(5, Mathf.RoundToInt(duration * 30));
                var gap = duration / steps;
                var control = GetMouseButton(mouse, button);

                var from = new Vector2(start_x, start_y);
                var to = new Vector2(end_x, end_y);
                var mapError = InputInteractionFunctions.MapFromImage(image_width, ref from)
                               ?? InputInteractionFunctions.MapFromImage(image_width, ref to);
                if (mapError != null)
                    return mapError;

                QueueState(mouse, from, (control, 1f));

                for (int i = 1; i <= steps; i++)
                {
                    await NextFrameAfter(gap);

                    if (!EditorApplication.isPlaying || !mouse.added)
                        return ToolResultFormatter.ErrorMessage("INPUT_DEVICE_LOST", "Play Mode ended or the mouse device went away mid-drag.");

                    var t = (float)i / steps;
                    // The last step is the release.
                    QueueState(mouse, Vector2.Lerp(from, to, t), (control, i < steps ? 1f : 0f));
                }

                // The release has to be read before the reply, or the next gesture's press lands in the same frame.
                await NextFrameAfter(0f);

                return FormattableString.Invariant($"Mouse drag from ({from.x:0.#},{from.y:0.#}) to ({to.x:0.#},{to.y:0.#}) over {duration:F2}s ({steps} steps)") + UiNote() + DeliveryNote();
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
            finally
            {
                MouseDragGate.Release();
            }
        }

        [Description("Touch the Input System Touchscreen in Play Mode. Use it for code reading Touch.activeTouches or touch " +
                     "InputActions; simulate_mouse_click produces no touch.")]
        [SimulatesInput]
        public static string SimulateTouch(
            [ToolParam("Screen pixels from the left")] int x,
            [ToolParam("Screen pixels from the bottom")] int y,
            [ToolParam("tap (default), press or release", Required = false)] string action = "tap",
            [ToolParam("Seconds a tap is held, 0.05-5. Default 0.05.", Required = false)] float duration = 0f,
            [ToolParam("Default 1; a second id is a second finger (pinch).", Required = false)] int touch_id = 1,
            [ToolParam(InputInteractionFunctions.ImageWidthText, Required = false)] int image_width = 0)
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.ErrorMessage("PLAY_MODE_REQUIRED", "SimulateTouch only works in Play Mode.");

            var actionError = InputHandlingError() ?? InputInteractionFunctions.ChoiceError("action", action, "tap", "press", "release");
            if (actionError != null)
                return actionError;

            try
            {
                var touchscreen = EnsureDevice<Touchscreen>();
                var deviceError = DeviceError(touchscreen, "touchscreen");
                if (deviceError != null)
                    return deviceError;

                var position = new Vector2(x, y);
                var mapError = InputInteractionFunctions.MapFromImage(image_width, ref position);
                if (mapError != null)
                    return mapError;

                switch ((action ?? "tap").Trim().ToLowerInvariant())
                {
                    case "press":
                        QueueTouch(touchscreen, touch_id, UnityEngine.InputSystem.TouchPhase.Began, position);
                        return FormattableString.Invariant($"Touch {touch_id} began at ({position.x:0.#},{position.y:0.#}) and is still down") + UiNote() + DeliveryNote();

                    case "release":
                        QueueTouch(touchscreen, touch_id, UnityEngine.InputSystem.TouchPhase.Ended, position);
                        return FormattableString.Invariant($"Touch {touch_id} ended at ({position.x:0.#},{position.y:0.#})") + UiNote() + DeliveryNote();

                    default:
                        var hold = Mathf.Clamp(duration <= 0f ? 0.05f : duration, 0.05f, 5f);
                        QueueTouch(touchscreen, touch_id, UnityEngine.InputSystem.TouchPhase.Began, position);
                        ReleaseAfter(hold, () => QueueTouch(touchscreen, touch_id, UnityEngine.InputSystem.TouchPhase.Ended, position));
                        return FormattableString.Invariant($"Touch {touch_id} holding at ({position.x:0.#},{position.y:0.#}) for {hold:F2}s, released in the background") + UiNote() + DeliveryNote();
                }
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
        }

        [Description("Swipe one finger on the Input System Touchscreen in Play Mode, for code reading touch. " +
                     "Screen pixels, origin bottom-left.")]
        [SimulatesInput]
        public static async Task<string> SimulateTouchDrag(
            [ToolParam("Start X")] int start_x,
            [ToolParam("Start Y")] int start_y,
            [ToolParam("End X")] int end_x,
            [ToolParam("End Y")] int end_y,
            [ToolParam("Seconds, 0.1-3. Default 0.5.", Required = false)] float duration = 0.5f,
            [ToolParam("Default 1.", Required = false)] int touch_id = 1,
            [ToolParam(InputInteractionFunctions.ImageWidthText, Required = false)] int image_width = 0)
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.ErrorMessage("PLAY_MODE_REQUIRED", "SimulateTouchDrag only works in Play Mode.");

            var handlingError = InputHandlingError();
            if (handlingError != null)
                return handlingError;

            if (!TouchDragGates.TryGetValue(touch_id, out var gate))
                TouchDragGates[touch_id] = gate = new SemaphoreSlim(1, 1);

            await gate.WaitAsync(RequestCancellation.EntryToken);
            try
            {
                var touchscreen = EnsureDevice<Touchscreen>();
                var deviceError = DeviceError(touchscreen, "touchscreen");
                if (deviceError != null)
                    return deviceError;

                duration = Mathf.Clamp(duration, 0.1f, 3f);
                var steps = Mathf.Max(5, Mathf.RoundToInt(duration * 30));
                var gap = duration / steps;

                var from = new Vector2(start_x, start_y);
                var to = new Vector2(end_x, end_y);
                var mapError = InputInteractionFunctions.MapFromImage(image_width, ref from)
                               ?? InputInteractionFunctions.MapFromImage(image_width, ref to);
                if (mapError != null)
                    return mapError;

                QueueTouch(touchscreen, touch_id, UnityEngine.InputSystem.TouchPhase.Began, from);

                for (var i = 1; i <= steps; i++)
                {
                    await NextFrameAfter(gap);

                    if (!EditorApplication.isPlaying || !touchscreen.added)
                        return ToolResultFormatter.ErrorMessage("INPUT_DEVICE_LOST", "Play Mode ended or the touchscreen device went away mid-swipe.");

                    var t = (float)i / steps;
                    QueueTouch(touchscreen, touch_id,
                        i < steps ? UnityEngine.InputSystem.TouchPhase.Moved : UnityEngine.InputSystem.TouchPhase.Ended,
                        Vector2.Lerp(from, to, t));
                }

                await NextFrameAfter(0f);

                return FormattableString.Invariant($"Touch {touch_id} swiped from ({from.x:0.#},{from.y:0.#}) to ({to.x:0.#},{to.y:0.#}) over {duration:F2}s ({steps} steps)") + UiNote() + DeliveryNote();
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
            finally
            {
                gate.Release();
            }
        }

        [Description("Play Mode: press or hold a virtual gamepad button and set sticks and triggers. Omitted values stay as they were.")]
        [SimulatesInput]
        public static string SimulateGamepad(
            [ToolParam("south/a, east/b, west/x, north/y, start, select, left_shoulder, right_shoulder, left_trigger, right_trigger, " +
                       "dpad_up/down/left/right, left_stick, right_stick.", Required = false)] string button = null,
            [ToolParam("tap (default), press, release.", Required = false)] string action = "tap",
            [ToolParam("Seconds to hold a tap, max 5; 0 (default) = 50 ms.", Required = false)] float duration = 0f,
            [ToolParam("-1..1", Required = false)] float left_stick_x = float.NaN,
            [ToolParam("-1..1", Required = false)] float left_stick_y = float.NaN,
            [ToolParam("-1..1", Required = false)] float right_stick_x = float.NaN,
            [ToolParam("-1..1", Required = false)] float right_stick_y = float.NaN,
            [ToolParam("0..1", Required = false)] float left_trigger = float.NaN,
            [ToolParam("0..1", Required = false)] float right_trigger = float.NaN)
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.ErrorMessage("PLAY_MODE_REQUIRED", "SimulateGamepad only works in Play Mode.");

            var actionError = InputHandlingError() ?? InputInteractionFunctions.ChoiceError("action", action, "tap", "press", "release");
            if (actionError != null)
                return actionError;

            try
            {
                var gamepad = EnsureDevice<Gamepad>();
                var deviceError = DeviceError(gamepad, "gamepad");
                if (deviceError != null)
                    return deviceError;

                GamepadButton? target = null;
                if (!string.IsNullOrWhiteSpace(button))
                {
                    target = FindGamepadButton(button);
                    if (target == null)
                        return ToolResultFormatter.ErrorMessage("BUTTON_NOT_RECOGNIZED",
                            $"Gamepad button '{button}' not recognized. Examples: south, east, start, dpad_up, left_shoulder.");
                }

                var verb = (action ?? "tap").Trim().ToLowerInvariant();

                var writes = new List<(InputControl<float>, float)>();
                if (target != null)
                    writes.Add((gamepad[target.Value], verb != "release" ? 1f : 0f));

                void Move(AxisControl axis, float value, float min)
                {
                    if (!float.IsNaN(value))
                        writes.Add((axis, Mathf.Clamp(value, min, 1f)));
                }

                Move(gamepad.leftStick.x, left_stick_x, -1f);
                Move(gamepad.leftStick.y, left_stick_y, -1f);
                Move(gamepad.rightStick.x, right_stick_x, -1f);
                Move(gamepad.rightStick.y, right_stick_y, -1f);
                Move(gamepad.leftTrigger, left_trigger, 0f);
                Move(gamepad.rightTrigger, right_trigger, 0f);

                QueueState(gamepad, null, writes.ToArray());

                // From what was sent, not from the device: the game has not read the event yet.
                if (target == null)
                    return FormattableString.Invariant($"Gamepad updated (left stick {new Vector2(Sent(gamepad.leftStick.x), Sent(gamepad.leftStick.y))}, ") +
                           FormattableString.Invariant($"right stick {new Vector2(Sent(gamepad.rightStick.x), Sent(gamepad.rightStick.y))}, ") +
                           FormattableString.Invariant($"triggers {Sent(gamepad.leftTrigger):F2}/{Sent(gamepad.rightTrigger):F2})") + DeliveryNote();

                if (verb == "press")
                    return $"Gamepad button '{button}' pressed (held down)" + DeliveryNote();

                if (verb == "release")
                    return $"Gamepad button '{button}' released" + DeliveryNote();

                var holdFor = Mathf.Clamp(duration <= 0f ? 0.05f : duration, 0.05f, 5f);
                var held = gamepad[target.Value];
                ReleaseAfter(holdFor, () => QueueState(gamepad, null, (held, 0f)));

                return FormattableString.Invariant($"Holding gamepad button '{button}' for {holdFor:F2}s, released in the background") + DeliveryNote();
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
        }

        // Updating in FixedUpdate, the Input System has no update at timeScale 0, and an extra one leaves every event
        // in the queue: it takes only those older than fixedUnscaledTime.
        private static bool GameReadsNoInput() =>
            InputSystem.settings.updateMode == InputSettings.UpdateMode.ProcessEventsInFixedUpdate && Time.timeScale == 0f;

        private static string InputHandlingError() =>
#if ENABLE_INPUT_SYSTEM
            !GameReadsNoInput() ? null : ToolResultFormatter.ErrorMessage("INPUT_NOT_READ",
                "This project's Input System updates in FixedUpdate and Time.timeScale is 0, so the game reads no input now, " +
                "from a real device either. Raise it with set_time_scale (extended profile); simulate_mouse_click works without it.");
#else
            ToolResultFormatter.ErrorMessage("INPUT_SYSTEM_NOT_ACTIVE",
                "Active Input Handling is the old Input Manager only, which simulated Input System events never reach. " +
                "Use simulate_mouse_click for uGUI, or set Player Settings > Active Input Handling to Both.");
#endif

        private static string DeviceError(InputDevice device, string kind)
        {
            if (device == null)
                return ToolResultFormatter.ErrorMessage("INPUT_DEVICE_NOT_FOUND", $"No {kind} device found in Input System");

            // Off in the frontend alone it still sends, which is how TouchSimulation reads the mouse.
            if (device.enabled || !(DisabledInFrontend?.GetValue(device) is true && DisabledInRuntime?.GetValue(device) is true))
                return null;

            return ToolResultFormatter.ErrorMessage("INPUT_DEVICE_DISABLED",
                $"The {kind} was turned off with InputSystem.DisableDevice, so the game reads nothing from it." +
                (device is Mouse ? " The Device Simulator does that while it is open: use simulate_touch_drag." : string.Empty));
        }

        // StandaloneInputModule polls the old Input Manager, which no queued event reaches. By reflection: this
        // assembly does not reference uGUI.
        private static string UiNote()
        {
            var eventSystem = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI")
                ?.GetProperty("current")?.GetValue(null);
            var module = eventSystem?.GetType().GetProperty("currentInputModule")?.GetValue(eventSystem);
            return module?.GetType().Name == "StandaloneInputModule"
                ? ". Note: uGUI did not see this: the scene's StandaloneInputModule reads the old Input Manager. simulate_mouse_click does click it."
                : string.Empty;
        }

#if ENABLE_LEGACY_INPUT_MANAGER
        private const string LegacyNote = ". Note: UnityEngine.Input does not see simulated input.";
#else
        private const string LegacyNote = "";
#endif

        private static string DeliveryNote() => LegacyNote + (EditorApplication.isPaused
            ? ". Note: Play Mode is paused, so the input stays queued until a frame runs (unpause or step)."
            : string.Empty);

        private static float Sent(InputControl<float> control) => Written.TryGetValue(control, out var value) ? value : 0f;

        private static void QueueTouch(Touchscreen touchscreen, int touchId, UnityEngine.InputSystem.TouchPhase phase, Vector2 position)
        {
            if (!touchscreen.added || !Lease(touchscreen))
                return;

            // A touch id of 0 is "no touch" to the Input System, so a caller passing 0 would queue
            // events the Touchscreen device drops on the floor.
            touchId = touchId <= 0 ? 1 : touchId;
            if (phase == UnityEngine.InputSystem.TouchPhase.Ended)
                TouchesDown.Remove(touchId);
            else
                TouchesDown.Add(touchId);

            InputSystem.QueueStateEvent(touchscreen, new TouchState
            {
                touchId = touchId,
                phase = phase,
                position = position
            });

            WakePlayerLoop();
        }

        private static void QueueKeys(Keyboard keyboard, bool pressed, params KeyControl[] keys) =>
            QueueState(keyboard, null, keys.Select(key => ((InputControl<float>)key, pressed ? 1f : 0f)).ToArray());

        /// <summary>
        /// Writes only what the caller named, on top of what was written before: moving a stick does not release a
        /// held button, and a second press in the same tick does not undo the first. Writing through the controls
        /// also keeps <c>GamepadState</c>'s 32-bit button bitmask out of it, which matters because LeftTrigger and
        /// RightTrigger sit outside that mask.
        /// </summary>
        private static void QueueState(InputDevice device, Vector2? position, params (InputControl<float> control, float value)[] writes)
        {
            if (!device.added || !Lease(device))
                return;

            foreach (var (control, value) in writes)
                Written[control] = value;

            using (StateEvent.From(device, out var eventPtr))
            {
                foreach (var pair in Written)
                {
                    if (pair.Key.device == device)
                        pair.Key.WriteValueIntoEvent(pair.Value, eventPtr);
                }

                if (position != null)
                    ((UnityEngine.InputSystem.Pointer)device).position.WriteValueIntoEvent(position.Value, eventPtr);

                InputSystem.QueueEvent(eventPtr);
            }

            WakePlayerLoop();
        }

        // Only the player loop's own input update makes wasPressedThisFrame true for the game: an extra
        // InputSystem.Update() from the editor tick is a frame of its own that no script ever runs in.
        private static void WakePlayerLoop()
        {
            queuedAt = Time.realtimeSinceStartupAsDouble;
            EditorApplication.QueuePlayerLoopUpdate();
        }

        // Held from the first event until everything is released and read.
        private static bool Lease(InputDevice device)
        {
            // A release scheduled before Play Mode ended must not lift the focus rules again in Edit Mode.
            if (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode)
                return false;

            LiftFocusRules();
            idleFrom = inputUpdates + 2;
            if (!leased)
            {
                leased = true;
                InputSystem.onAfterUpdate += CountInputUpdate;
                EditorApplication.update += EndLeaseWhenIdle;
            }

            // Losing Game view focus, or having no display, leaves keyboard and pointers off, and lifting the rules does
            // not bring them back. What someone turned off with DisableDevice stays off. The flag is asked as well because
            // `enabled` answers true in an Editor update, where this runs, for a device that is off for want of focus.
            if ((!device.enabled || DisabledInBackground?.GetValue(device) is true) && DisabledInFrontend?.GetValue(device) is false)
                InputSystem.EnableDevice(device);

            return true;
        }

        private static void CountInputUpdate()
        {
            var type = InputState.currentUpdateType;
            // A fixed update takes only events older than itself, and a long frame is made up for by several from
            // before the event: counted as reads, they let a tap go before the game saw it.
            if (type == InputUpdateType.Fixed && Time.fixedUnscaledTime <= queuedAt)
                return;
            if (type == InputUpdateType.Dynamic || type == InputUpdateType.Fixed || type == InputUpdateType.Manual)
                inputUpdates++;
        }

        private static void EndLeaseWhenIdle()
        {
            if (inputUpdates >= idleFrom && TouchesDown.Count == 0 && Written.Values.All(value => value == 0f))
                EndLease();
            else if (!EditorApplication.isPaused)
                EditorApplication.QueuePlayerLoopUpdate();
        }

        private static void EndLease()
        {
            leased = false;
            InputSystem.onAfterUpdate -= CountInputUpdate;
            EditorApplication.update -= EndLeaseWhenIdle;
            RestoreFocusRules();
        }

        // The game reads a simulated keyboard or pointer only while it has focus, which in a run driven from
        // outside the editor it has not. The two settings together give it focus regardless. Never SetDirty:
        // this is the user's settings asset.
        internal static void LiftFocusRules()
        {
            var settings = InputSystem.settings;
            if (string.IsNullOrEmpty(SessionState.GetString(SavedFocusKey, string.Empty)))
                SessionState.SetString(SavedFocusKey, $"{(int)settings.editorInputBehaviorInPlayMode},{(int)settings.backgroundBehavior}");

            SetFocusRules(InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView, InputSettings.BackgroundBehavior.IgnoreFocus);
        }

        internal static void RestoreFocusRules()
        {
            var saved = SessionState.GetString(SavedFocusKey, string.Empty).Split(',');
            if (saved.Length != 2)
                return;

            SessionState.EraseString(SavedFocusKey);
            SetFocusRules((InputSettings.EditorInputBehaviorInPlayMode)int.Parse(saved[0]), (InputSettings.BackgroundBehavior)int.Parse(saved[1]));
        }

        // Every settings change makes the Input System set touch simulation to its own editor option: off, even when
        // the game turned it on.
        private static void SetFocusRules(InputSettings.EditorInputBehaviorInPlayMode behavior, InputSettings.BackgroundBehavior background)
        {
            var simulation = TouchSimulation.instance;
            var simulating = simulation != null && simulation.enabled;

            InputSystem.settings.editorInputBehaviorInPlayMode = behavior;
            InputSystem.settings.backgroundBehavior = background;

            if (simulating)
                TouchSimulation.Enable();
        }

        [InitializeOnLoadMethod]
        private static void GiveFocusRulesBack()
        {
            EditorApplication.playModeStateChanged += state =>
            {
                if (state != PlayModeStateChange.ExitingPlayMode)
                    return;

                Written.Clear();
                TouchesDown.Clear();
                EndLease();
            };

            AssemblyReloadEvents.beforeAssemblyReload += RestoreFocusRules;
            // A reload that beforeAssemblyReload did not get to leaves the lifted rules behind.
            RestoreFocusRules();
        }

        // GamepadButton already aliases the vendor names (A/B/X/Y, Cross/Circle/Square/Triangle) onto
        // South/East/West/North, so parsing the enum covers them without a mapping table of our own
        // that could contradict Unity's.
        internal static GamepadButton? FindGamepadButton(string name)
        {
            var wanted = (name ?? string.Empty).Replace("_", string.Empty).Replace(" ", string.Empty).Trim();

            // Enum.TryParse accepts an ordinal, so "3" would resolve to whichever button happens to
            // sit at 3 and the caller would never learn its name was not understood.
            if (wanted.Length == 0 || char.IsDigit(wanted[0]) || wanted[0] == '-')
                return null;

            return Enum.TryParse<GamepadButton>(wanted, true, out var parsed) ? parsed : (GamepadButton?)null;
        }

        /// <summary>
        /// Resumes once the player loop has read what was queued, and not before <paramref name="seconds"/>. EventSystem
        /// reads the pointer once a frame, so a drag queued faster than frames run reaches uGUI as a single
        /// position. A frame per step is what makes 'duration' mean what its name says.
        /// </summary>
        private static Task NextFrameAfter(float seconds)
        {
            var tcs = new TaskCompletionSource<bool>();
            var read = inputUpdates + 1;
            // A paused or stalled player loop must not keep the call from ever returning.
            var giveUp = EditorApplication.timeSinceStartup + seconds + 0.5;
            Schedule(seconds,
                () => inputUpdates >= read || EditorApplication.isPaused || GameReadsNoInput() ||
                      EditorApplication.timeSinceStartup >= giveUp || !EditorApplication.isPlaying,
                () => tcs.TrySetResult(true));
            return tcs.Task;
        }

        private static void ReleaseAfter(float seconds, Action release)
        {
            // The game has to have read the press before it is lifted, however short the hold.
            var read = inputUpdates + 2;
            Schedule(seconds, () => inputUpdates >= read || !EditorApplication.isPlaying, release);
        }

        // EditorApplication.update is the only tick a tool can schedule against while Play Mode runs.
        private static void Schedule(float seconds, Func<bool> ready, Action run)
        {
            var deadline = EditorApplication.timeSinceStartup + seconds;
            EditorApplication.CallbackFunction callback = null;
            callback = () =>
            {
                if (EditorApplication.timeSinceStartup < deadline || !ready())
                    return;

                EditorApplication.update -= callback;
                run();
            };

            EditorApplication.update += callback;
        }

        // A virtual device added for a simulation outlives Play Mode, so a gamepad or touchscreen the
        // machine never had stayed in the Input System's device list, visible to the next session.
        private static TDevice AddTrackedDevice<TDevice>() where TDevice : InputDevice
        {
            var device = InputSystem.AddDevice<TDevice>();
            SessionState.SetString(AddedDevicesKey, SessionState.GetString(AddedDevicesKey, string.Empty) + "," + device.deviceId);
            return device;
        }

        [InitializeOnLoadMethod]
        private static void RemoveAddedDevicesWhenPlayModeEnds()
        {
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredEditMode)
                    RemoveAddedDevices();
            };

            if (!EditorApplication.isPlayingOrWillChangePlaymode)
                RemoveAddedDevices();
        }

        private static void RemoveAddedDevices()
        {
            var ids = SessionState.GetString(AddedDevicesKey, string.Empty);
            if (string.IsNullOrEmpty(ids))
                return;

            SessionState.EraseString(AddedDevicesKey);
            foreach (var id in ids.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(id, out var deviceId))
                    continue;

                var device = InputSystem.GetDeviceById(deviceId);
                if (device != null)
                    InputSystem.RemoveDevice(device);
            }
        }

        private static TDevice EnsureDevice<TDevice>() where TDevice : InputDevice
        {
            try
            {
                var existing = InputSystem.GetDevice<TDevice>();
                if (existing != null)
                    return existing;

                return AddTrackedDevice<TDevice>();
            }
            catch
            {
                return null;
            }
        }

        private static string TapKey(Keyboard keyboard, KeyControl keyControl, string key, float duration)
        {
            var hold = duration <= 0f ? 0f : Mathf.Clamp(duration, 0.01f, 5f);
            QueueKeys(keyboard, true, keyControl);
            ReleaseAfter(hold, () => QueueKeys(keyboard, false, keyControl));
            return hold > 0f ? FormattableString.Invariant($"Holding key '{key}' for {hold:F2}s, released in the background") : $"Key '{key}' tapped";
        }

        private static Keyboard EnsureKeyboard()
        {
            var keyboard = Keyboard.current;
            if (keyboard != null)
                return keyboard;

            try
            {
                keyboard = InputSystem.GetDevice<Keyboard>();
                if (keyboard != null)
                    return keyboard;

                return AddTrackedDevice<Keyboard>();
            }
            catch
            {
                return null;
            }
        }

        private static Mouse EnsureMouse()
        {
            var mouse = Mouse.current;
            if (mouse != null)
                return mouse;

            try
            {
                mouse = InputSystem.GetDevice<Mouse>();
                if (mouse != null)
                    return mouse;

                return AddTrackedDevice<Mouse>();
            }
            catch
            {
                return null;
            }
        }

        private static KeyControl FindKey(Keyboard keyboard, string keyName)
        {
            if (keyboard == null || string.IsNullOrWhiteSpace(keyName))
                return null;

            try
            {
                var control = keyboard[keyName.ToLowerInvariant()] as KeyControl;
                if (control != null)
                    return control;
            }
            catch
            {
            }

            switch (keyName.Trim().ToLowerInvariant())
            {
                case "w": return keyboard.wKey;
                case "a": return keyboard.aKey;
                case "s": return keyboard.sKey;
                case "d": return keyboard.dKey;
                case "e": return keyboard.eKey;
                case "q": return keyboard.qKey;
                case "r": return keyboard.rKey;
                case "f": return keyboard.fKey;
                case "space": return keyboard.spaceKey;
                case "leftshift":
                case "lshift":
                case "shift":
                    return keyboard.leftShiftKey;
                case "rightshift":
                case "rshift":
                    return keyboard.rightShiftKey;
                case "leftctrl":
                case "lctrl":
                case "ctrl":
                    return keyboard.leftCtrlKey;
                case "leftalt":
                case "lalt":
                case "alt":
                    return keyboard.leftAltKey;
                case "tab": return keyboard.tabKey;
                case "escape":
                case "esc":
                    return keyboard.escapeKey;
                case "enter":
                case "return":
                    return keyboard.enterKey;
                case "backspace":
                    return keyboard.backspaceKey;
                case "1": return keyboard.digit1Key;
                case "2": return keyboard.digit2Key;
                case "3": return keyboard.digit3Key;
                case "4": return keyboard.digit4Key;
                case "5": return keyboard.digit5Key;
                case "6": return keyboard.digit6Key;
                case "7": return keyboard.digit7Key;
                case "8": return keyboard.digit8Key;
                case "9": return keyboard.digit9Key;
                case "0": return keyboard.digit0Key;
                default:
                    return null;
            }
        }

        private static ButtonControl GetMouseButton(Mouse mouse, string button)
        {
            switch ((button ?? "left").Trim().ToLowerInvariant())
            {
                case "right":
                    return mouse.rightButton;
                case "middle":
                    return mouse.middleButton;
                default:
                    return mouse.leftButton;
            }
        }
    }
}
#endif
