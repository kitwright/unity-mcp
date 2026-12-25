// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace KitWright.Editor.Threading
{
    /// <summary>
    /// Reads and dismisses the modal dialog holding the editor. Windows only. Works off the
    /// editor thread on purpose: a modal is exactly when that thread cannot answer.
    /// </summary>
    internal static class Win32Dialogs
    {
        internal const string CloseCaption = "Close";

#if UNITY_EDITOR_WIN
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

        [DllImport("user32.dll")]
        private static extern int GetWindowLongW(IntPtr hWnd, int index);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWnd, EnumWindowsProc callback, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder name, int count);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeoutPtr(
            IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutW(
            IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam,
            uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private const uint BM_CLICK = 0x00F5;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_GETTEXT = 0x000D;
        private const uint WM_COMMAND = 0x0111;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint GW_OWNER = 4;
        private const int GWL_STYLE = -16;
        private const int WS_VISIBLE = 0x10000000;
        private const string DialogClass = "#32770";

        private const int CloseWaitMs = 1500;

        // Long enough that a pumping editor always answers, short enough that one that is not
        // pumping costs a probe a quarter second per window instead of the rest of the session.
        private const uint TextTimeoutMs = 250;

        // A dialog that has not acknowledged a click in five seconds is not going to.
        private const uint ClickTimeoutMs = 5000;
#endif

        /// <summary>
        /// The blocking dialog's title, message and buttons, or null when nothing conclusive is visible.
        /// A progress bar asks nothing, so it is not one.
        /// </summary>
        public static string BlockingDialog()
        {
            if (!TryDescribeBlockingDialog(out var title, out var message, out var buttons, out var progress) || progress)
                return null;

            return Describe(title, message, buttons);
        }

        internal static string Describe(string title, string message, string[] buttons)
        {
            const int maxMessage = 300;
            var text = title;
            if (!string.IsNullOrWhiteSpace(message))
            {
                var body = string.Join(" ", message.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
                text += ": " + (body.Length > maxMessage ? body.Substring(0, maxMessage) + "..." : body);
            }

            return buttons.Length == 0 ? text : $"{text} [buttons: {string.Join(" | ", buttons)}]";
        }

        internal static bool TryDescribeBlockingDialog(
            out string title, out string message, out string[] buttons, out bool progress)
        {
            message = null;
            buttons = Array.Empty<string>();
            progress = false;

            var dialog = FindBlockingDialog(out title);
            if (dialog == IntPtr.Zero)
                return false;

            progress = HasProgressBar(dialog);
            message = BodyText(dialog);
            buttons = ButtonCaptions(dialog);
            return true;
        }

        /// <summary>
        /// Whether Unity has a progress bar up. Its own method because the main window stays enabled
        /// under some of them, and the pump stalls all the same.
        /// </summary>
        internal static bool ProgressBarShowing()
        {
            var showing = false;
#if UNITY_EDITOR_WIN
            try
            {
                var ownPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                EnumWindows((hWnd, _) =>
                {
                    GetWindowThreadProcessId(hWnd, out var pid);
                    showing = pid == ownPid && IsWindowVisible(hWnd) && HasProgressBar(hWnd);
                    return !showing;
                }, IntPtr.Zero);
            }
            catch
            {
                return false;
            }
#endif
            return showing;
        }

        /// <summary>Clicks a button by caption. Returns null on success, or why it refused.</summary>
        internal static string ClickBlockingDialogButton(string expectedTitle, string caption)
        {
#if UNITY_EDITOR_WIN
            var dialog = FindBlockingDialog(out var title);
            if (dialog == IntPtr.Zero)
                return "No modal dialog is open, or more than one editor window is enabled so it cannot be identified.";

            if (!string.Equals(title, expectedTitle, StringComparison.Ordinal))
                return $"The open dialog is '{title}', not '{expectedTitle}'. Refusing to click a dialog the caller did not expect.";

            var buttons = ButtonCaptions(dialog);

            // A Unity IMGUI modal draws its buttons rather than owning Win32 ones, so there is
            // nothing to click; closing the window is the only lever, and it means Cancel.
            if (buttons.Length == 0)
            {
                if (!string.Equals(caption, CloseCaption, StringComparison.OrdinalIgnoreCase))
                    return $"'{title}' is a Unity window with no clickable buttons. " +
                           $"Pass button='{CloseCaption}' to close it, which is what its title-bar X does.";

                PostMessageW(dialog, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return WaitUntilClosed(dialog) ? null : StillOpen(title, caption);
            }

            var target = FindButton(dialog, caption);
            if (target == IntPtr.Zero)
                return $"'{title}' has no button captioned '{caption}'. Buttons: {string.Join(" | ", buttons)}.";

            // Timeout for the same reason TextOf has one: this runs off the editor thread, and a
            // plain SendMessage waits for the target's thread with no way out. The click is still
            // delivered; only the wait for its acknowledgement is bounded.
            SendMessageTimeoutPtr(
                target, BM_CLICK, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, ClickTimeoutMs, out _);
            if (WaitUntilClosed(dialog))
                return null;

            // BM_CLICK can be lost on a dialog that is not active; the command it stands for is not. A dialog
            // that is disabled meanwhile took the click and is waiting on one of its own.
            if (IsWindowEnabled(dialog))
            {
                SendMessageTimeoutPtr(dialog, WM_COMMAND, (IntPtr)GetDlgCtrlID(target), target,
                    SMTO_ABORTIFHUNG, ClickTimeoutMs, out _);
                if (WaitUntilClosed(dialog))
                    return null;
            }

            return StillOpen(title, caption);
#else
            return "Dismissing editor dialogs is implemented for Windows only.";
#endif
        }

        /// <summary>One titled top-level window of this process, as the picker needs it.</summary>
        internal struct DialogWindow
        {
            public bool IsDialog;
            public bool Visible;
            public bool Enabled;
            public bool OwnerDisabled;
            // Windows hides the windows a minimized one owns.
            public bool OwnerMinimized;
        }

        /// <summary>Index of the window blocking the editor, or -1 when none can be told for sure.</summary>
        internal static int PickBlockingDialog(IReadOnlyList<DialogWindow> windows)
        {
            var only = -1;
            var enabled = 0;
            var anyDisabled = false;
            for (var i = 0; i < windows.Count; i++)
            {
                var window = windows[i];
                if (!window.Visible && !window.OwnerMinimized)
                    continue;

                // A native dialog with a disabled owner is modal, however many other windows stayed enabled.
                if (window.IsDialog && window.Enabled && window.OwnerDisabled)
                    return i;

                if (!window.Enabled)
                    anyDisabled = true;
                else if (enabled++ == 0)
                    only = i;
            }

            // Unity's own modal windows are not Win32 dialogs: with a second window enabled, naming one
            // would be a guess.
            return anyDisabled && enabled == 1 ? only : -1;
        }

        private static IntPtr FindBlockingDialog(out string title)
        {
            title = null;
#if UNITY_EDITOR_WIN
            try
            {
                var ownPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                var handles = new List<IntPtr>();
                var titles = new List<string>();
                var windows = new List<DialogWindow>();

                EnumWindows((hWnd, _) =>
                {
                    GetWindowThreadProcessId(hWnd, out var pid);
                    if (pid != ownPid)
                        return true;

                    var visible = IsWindowVisible(hWnd);
                    var ownerMinimized = IsOwnerMinimized(hWnd);
                    if (!visible && !ownerMinimized)
                        return true;

                    var text = TextOf(hWnd);
                    if (text.Length == 0)
                        return true;

                    var owner = GetWindow(hWnd, GW_OWNER);
                    handles.Add(hWnd);
                    titles.Add(text);
                    windows.Add(new DialogWindow
                    {
                        IsDialog = ClassOf(hWnd) == DialogClass,
                        Visible = visible,
                        Enabled = IsWindowEnabled(hWnd),
                        OwnerDisabled = owner != IntPtr.Zero && !IsWindowEnabled(owner),
                        OwnerMinimized = ownerMinimized
                    });
                    return true;
                }, IntPtr.Zero);

                var picked = PickBlockingDialog(windows);
                if (picked < 0)
                    return IntPtr.Zero;

                title = titles[picked];
                return handles[picked];
            }
            catch
            {
                return IntPtr.Zero;
            }
#else
            return IntPtr.Zero;
#endif
        }

#if UNITY_EDITOR_WIN
        private static bool IsOwnerMinimized(IntPtr hWnd)
        {
            for (var owner = GetWindow(hWnd, GW_OWNER); owner != IntPtr.Zero; owner = GetWindow(owner, GW_OWNER))
            {
                if (IsIconic(owner))
                    return true;
            }

            return false;
        }

        // IsWindowVisible answers for the parents too, which says no to every control of a hidden dialog.
        private static bool IsShownInParent(IntPtr child) => (GetWindowLongW(child, GWL_STYLE) & WS_VISIBLE) != 0;

        private static bool WaitUntilClosed(IntPtr dialog)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (IsWindow(dialog))
            {
                if (clock.ElapsedMilliseconds >= CloseWaitMs)
                    return false;
                System.Threading.Thread.Sleep(20);
            }

            return true;
        }

        private static string StillOpen(string title, string caption) =>
            $"'{caption}' was sent to '{title}' and it is still open, or opened another dialog. Call get_editor_dialog.";

        // Returning false from the visitor stops the walk, the way EnumChildWindows itself works.
        private static void ForEachChild(IntPtr dialog, Func<IntPtr, bool> visit)
        {
            EnumChildWindows(dialog, (child, _) => visit(child), IntPtr.Zero);
        }

        // The message body sits in a Static or, for Unity's own prompts, an Edit control.
        private static string BodyText(IntPtr dialog)
        {
            var parts = new List<string>();
            ForEachChild(dialog, child =>
            {
                var className = ClassOf(child);
                if (className.Equals("Static", StringComparison.OrdinalIgnoreCase) ||
                    className.Equals("Edit", StringComparison.OrdinalIgnoreCase))
                {
                    var text = TextOf(child);
                    if (text.Length > 0)
                        parts.Add(text);
                }
                return true;
            });

            return parts.Count == 0 ? null : string.Join("\n", parts);
        }

        // Class names are read without a window message, so this answers while the editor thread is busy.
        private static bool HasProgressBar(IntPtr window)
        {
            var found = false;
            ForEachChild(window, child =>
            {
                found = IsShownInParent(child) &&
                        ClassOf(child).Equals("msctls_progress32", StringComparison.OrdinalIgnoreCase);
                return !found;
            });
            return found;
        }

        private static IntPtr FindButton(IntPtr dialog, string caption)
        {
            var match = IntPtr.Zero;
            ForEachChild(dialog, child =>
            {
                if (!IsButton(child) || !IsWindowEnabled(child) ||
                    !CaptionOf(child).Equals(caption, StringComparison.OrdinalIgnoreCase))
                    return true;

                match = child;
                return false;
            });
            return match;
        }

        private static bool IsButton(IntPtr hWnd)
        {
            return ClassOf(hWnd).Equals("Button", StringComparison.OrdinalIgnoreCase) && IsShownInParent(hWnd);
        }

        private static string CaptionOf(IntPtr hWnd) => TextOf(hWnd).Replace("&", string.Empty);

        private static string ClassOf(IntPtr hWnd)
        {
            var name = new StringBuilder(64);
            GetClassNameW(hWnd, name, name.Capacity);
            return name.ToString();
        }

        /// <summary>
        /// The window title, or empty when the owning thread does not answer in time.
        /// </summary>
        /// <remarks>
        /// Never GetWindowText here. For a window of the calling process it sends WM_GETTEXT and
        /// waits with no timeout for the owning thread to pump. This runs off the editor thread on
        /// purpose, and during a domain reload that thread stops pumping -- so the call parks in
        /// user32, where Mono cannot abort it, and the domain unload waits on that thread pool job
        /// forever. Editor stuck in "Reloading Domain", nothing in any log. Bound the send instead.
        /// </remarks>
        private static string TextOf(IntPtr hWnd)
        {
            var text = new StringBuilder(512);
            if (SendMessageTimeoutW(
                    hWnd, WM_GETTEXT, (IntPtr)text.Capacity, text,
                    SMTO_ABORTIFHUNG, TextTimeoutMs, out _) == IntPtr.Zero)
                return string.Empty;

            return text.ToString();
        }

        private static string[] ButtonCaptions(IntPtr dialog)
        {
            var captions = new List<string>();
            ForEachChild(dialog, child =>
            {
                if (IsButton(child))
                {
                    var caption = CaptionOf(child);
                    if (caption.Length > 0)
                        captions.Add(caption);
                }
                return true;
            });

            return captions.Count == 0 ? Array.Empty<string>() : captions.ToArray();
        }
#else
        private static string BodyText(IntPtr dialog) => null;
        private static bool HasProgressBar(IntPtr window) => false;
        private static string[] ButtonCaptions(IntPtr dialog) => Array.Empty<string>();
#endif
    }
}
