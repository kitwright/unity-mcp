// Copyright (C) KitWright. Licensed under MIT.

using System;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Threading;
using KitWright.Editor.Tools.Helpers;

namespace KitWright.Editor.Tools.Builtins
{
    /// <summary>
    /// Read and dismiss the modal dialog holding the editor. Both run off the editor thread,
    /// since a modal is exactly when the editor thread cannot answer.
    /// </summary>
    [ToolProvider("Editor")]
    internal static class EditorDialogFunctions
    {
        [Description("Report the modal dialog blocking the editor: title, message, buttons; open=false if none. Windows only. " +
                     "Answers while the dialog blocks other tools, but not during a recompile or domain reload.")]
        [ReadOnlyTool]
        [OffEditorThread]
        public static object GetEditorDialog()
        {
#if UNITY_EDITOR_WIN
            if (!Win32Dialogs.TryDescribeBlockingDialog(out var title, out var message, out var buttons, out var progress))
                return Response.Success("No modal dialog detected.", new { open = false });

            if (progress)
                return Response.Success($"Unity is showing a progress bar, '{title}': it is working, not asking.",
                    new { open = true, title, message, buttons, progress },
                    "Wait for it to finish. Its buttons cancel the operation: click one only if the user wants that.");

            return Response.Success($"Modal dialog '{title}' is blocking the editor.",
                new { open = true, title, message, buttons },
                buttons.Length > 0
                    ? "Pass one of these captions to dismiss_editor_dialog."
                    : "A Unity window draws its own buttons, so none are listed. " +
                      $"dismiss_editor_dialog accepts button='{Win32Dialogs.CloseCaption}' here, which closes it - the same as Cancel.");
#else
            return Response.Error("PLATFORM_UNSUPPORTED", hint:
                "Dialogs can only be read on Windows, so one may be open. If calls stall, ask the user to check the Unity editor.");
#endif
        }

        [Description("Click a button on the dialog blocking the editor. Call get_editor_dialog first; title and button must " +
                     "match it. You answer for the user: 'Don't Save' discards their work.")]
        [OffEditorThread]
        public static object DismissEditorDialog(
            [ToolParam("Exact dialog title")] string expected_title,
            [ToolParam("Exact button caption, e.g. 'Cancel'")] string button)
        {
            if (string.IsNullOrWhiteSpace(expected_title) || string.IsNullOrWhiteSpace(button))
                return Response.Error("DIALOG_ARGS_REQUIRED",
                    new { hint = "Pass both expected_title and button; call get_editor_dialog to read them." });

            // Closing the progress window of a running build would cancel it.
            if (EditorThreadHelper.BusyWith != null &&
                string.Equals(button.Trim(), Win32Dialogs.CloseCaption, StringComparison.OrdinalIgnoreCase))
                return Response.Error("DIALOG_NOT_DISMISSED", new { expected_title, button }, EditorThreadHelper.BusyWith);

            var refusal = Win32Dialogs.ClickBlockingDialogButton(expected_title, button);
            if (refusal != null)
                return Response.Error("DIALOG_NOT_DISMISSED", new { expected_title, button }, refusal);

            return Response.Success($"Clicked '{button}' on '{expected_title}'.", new { expected_title, button });
        }
    }
}
