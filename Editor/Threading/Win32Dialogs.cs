// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace KitWright.Editor.Threading
{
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

        private const uint TextTimeoutMs = 250;

        private const uint ClickTimeoutMs = 5000;
#endif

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

        internal static string ClickBlockingDialogButton(string expectedTitle, string caption)
        {
#if UNITY_EDITOR_WIN
            var dialog = FindBlockingDialog(out var title);
            if (dialog == IntPtr.Zero)
                return "No modal dialog is open, or more than one editor window is enabled so it cannot be identified.";

            if (!string.Equals(title, expectedTitle, StringComparison.Ordinal))
                return $"The open dialog is '{title}', not '{expectedTitle}'. Refusing to click a dialog the caller did not expect.";

            var buttons = ButtonCaptions(dialog);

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

            SendMessageTimeoutPtr(
                target, BM_CLICK, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, ClickTimeoutMs, out _);
            if (WaitUntilClosed(dialog))
                return null;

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

        internal struct DialogWindow
        {
            public bool IsDialog;
            public bool Visible;
            public bool Enabled;
            public bool OwnerDisabled;
            public bool OwnerMinimized;
        }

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

                if (window.IsDialog && window.Enabled && window.OwnerDisabled)
                    return i;

                if (!window.Enabled)
                    anyDisabled = true;
                else if (enabled++ == 0)
                    only = i;
            }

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

        private static void ForEachChild(IntPtr dialog, Func<IntPtr, bool> visit)
        {
            EnumChildWindows(dialog, (child, _) => visit(child), IntPtr.Zero);
        }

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
