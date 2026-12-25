// Copyright (C) KitWright. Licensed under MIT.
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Editor")]
    internal static class UndoFunctions
    {
        [Description("Perform a single Undo step. NOTE: operates on the shared Editor's global undo stack — this reverts whatever was last done in the Editor, including the user's own actions; use with care.")]
        public static object Undo() => Step(redo: false);

        [Description("Perform a single Redo step. NOTE: operates on the shared Editor's global undo stack — this reapplies whatever was last undone in the Editor, including the user's own actions; use with care.")]
        public static object Redo() => Step(redo: true);

        private static object Step(bool redo)
        {
            // PerformUndo returns nothing; the event is the only word on what, if anything, was reverted.
            string undoName = null;
            var stepped = false;
            UnityEditor.Undo.UndoRedoEventCallback record = (in UndoRedoInfo info) =>
            {
                stepped = true;
                undoName = info.undoName;
            };
            UnityEditor.Undo.undoRedoEvent += record;
            try
            {
                if (redo) UnityEditor.Undo.PerformRedo();
                else UnityEditor.Undo.PerformUndo();
            }
            finally
            {
                UnityEditor.Undo.undoRedoEvent -= record;
            }

            var verb = redo ? "redo" : "undo";
            if (!stepped)
                return Response.Error(redo ? "NOTHING_TO_REDO" : "NOTHING_TO_UNDO", new { performed = false },
                    $"The {verb} stack is empty; nothing changed.");

            return Response.Success($"Performed {verb}: '{undoName}'.", new
            {
                performed = true,
                undoName,
                currentGroupName = UnityEditor.Undo.GetCurrentGroupName()
            });
        }

        [Description("Read the current state of the Editor's undo stack (top group name and index). NOTE: this reflects the shared Editor's global undo stack, which includes whatever the user last did too; use with care.")]
        [ReadOnlyTool]
        public static object GetUndoState()
        {
            return Response.Success("Current undo state.", new
            {
                currentGroupName = UnityEditor.Undo.GetCurrentGroupName(),
                currentGroup = UnityEditor.Undo.GetCurrentGroup()
            });
        }
    }
}
