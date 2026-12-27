// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Text;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("GameObject")]
    internal static class HierarchyFunctions
    {
        [Description("Tree of the loaded scenes' GameObjects (in Prefab Mode, the open prefab) as 'Name #instanceId' with " +
                     "components, active state and tags; the id works wherever a target is asked.")]
        [ReadOnlyTool]
        public static string GetHierarchy(
            [ToolParam("Start object (name, path or ID), inactive too; empty = everything.", Required = false)] string root_name = "",
            [ToolParam("1-10, default 3.", Required = false)] int depth = 3,
            [ToolParam("Default true.", Required = false)] bool include_components = true,
            [ToolParam("Default true.", Required = false)] bool include_inactive = true,
            [ToolParam("Default true.", Required = false)] bool include_ids = true,
            [ToolParam("1-5000, default 500.", Required = false)] int max_nodes = 500,
            [ToolParam("next_cursor from a previous call.", Required = false)] int cursor = 0)
        {
            try
            {
                depth = Mathf.Clamp(depth, 1, 10);
                max_nodes = Mathf.Clamp(max_nodes, 1, 5000);
                cursor = Mathf.Max(cursor, 0);
                var walk = new Walk { Budget = max_nodes, Cursor = cursor };
                var sb = new StringBuilder();

                if (!string.IsNullOrEmpty(root_name))
                {
                    // ObjectsHelper already searches every loaded scene (additively loaded ones
                    // included) plus the open prefab stage, and finds inactive objects.
                    var root = ObjectsHelper.FindTarget(root_name);
                    if (root == null)
                        return ObjectsHelper.NotFoundText("root_name", root_name);

                    PrintNode(sb, root.transform, 0, depth, include_components, include_inactive, include_ids, walk);
                }
                else if (PrefabStageUtility.GetCurrentPrefabStage() is { } stage)
                {
                    // The scenes are behind the stage: listing them invites edits to the wrong object.
                    walk.PendingHeader = $"Prefab Mode: {stage.assetPath} (scenes are hidden until close_prefab_stage)";
                    foreach (var root in stage.scene.GetRootGameObjects())
                        PrintNode(sb, root.transform, 0, depth, include_components, include_inactive, include_ids, walk);
                }
                else
                {
                    // Through the helper so play mode's DontDestroyOnLoad scene comes with it.
                    var activeScene = SceneManager.GetActiveScene();
                    foreach (var scene in ObjectsHelper.EnumerateLoadedScenes())
                    {
                        // Held back rather than written: a page that starts inside a later scene
                        // would otherwise be preceded by the headers of scenes it skipped past.
                        walk.PendingHeader = scene == activeScene ? $"Scene: {scene.name}" : $"Scene: {scene.name} (additive)";
                        foreach (var root in scene.GetRootGameObjects())
                        {
                            if (!include_inactive && !root.activeSelf) continue;
                            PrintNode(sb, root.transform, 0, depth, include_components, include_inactive, include_ids, walk);
                        }
                    }
                }

                if (walk.Truncated)
                    sb.AppendLine($"... truncated at max_nodes={max_nodes}. next_cursor={cursor + walk.Printed}");
                else if (walk.Printed == 0 && cursor > 0)
                    sb.AppendLine($"cursor={cursor} is past the end; the walk holds {walk.Visited} objects.");
                else if (walk.Visited == 0)
                    sb.AppendLine($"No {(include_inactive ? "" : "active ")}GameObjects to show.");

                return sb.ToString();
            }
            catch (Exception ex) when (!(ex is AmbiguousTargetException))
            {
                return ToolResultFormatter.Exception(ex);
            }
        }

        // --- Helpers ---

        // Depth-first order is stable across calls, so a plain visit index is enough to resume:
        // page two fast-forwards over the same nodes page one printed and picks up after them.
        private sealed class Walk
        {
            public int Budget;
            public int Cursor;
            public int Visited;
            public int Printed;
            public string PendingHeader;
            public bool Truncated;
        }

        private static void PrintNode(StringBuilder sb, Transform t, int indent, int maxDepth,
            bool includeComponents, bool includeInactive, bool includeIds, Walk walk)
        {
            if (!includeInactive && !t.gameObject.activeSelf) return;
            if (walk.Truncated) return;

            var index = walk.Visited++;
            if (index < walk.Cursor)
            {
                // Descend under the same depth rule as the printing pass, or the indices would
                // not line up with the ones the previous page counted.
                if (indent < maxDepth)
                {
                    for (int i = 0; i < t.childCount; i++)
                        PrintNode(sb, t.GetChild(i), indent + 1, maxDepth, includeComponents, includeInactive, includeIds, walk);
                }
                return;
            }

            if (walk.Budget <= 0) { walk.Truncated = true; return; }
            walk.Budget--;

            if (walk.PendingHeader != null)
            {
                sb.AppendLine(walk.PendingHeader);
                walk.PendingHeader = null;
            }

            // A page that opens in the middle of a subtree is indented under a parent the reader
            // cannot see, so name it once rather than leave the indentation dangling.
            if (walk.Printed == 0 && walk.Cursor > 0 && indent > 0 && t.parent != null)
                sb.AppendLine($"(resuming under {ObjectsHelper.GetGameObjectPath(t.parent.gameObject)})");

            walk.Printed++;

            string prefix = indent > 0 ? new string(' ', indent * 2) + "|- " : "";
            string id = includeIds ? $" #{ObjectIdCodec.GetSerializableId(t.gameObject)}" : "";
            string active = t.gameObject.activeSelf ? "" : " [INACTIVE]";
            string tag = t.tag != "Untagged" ? $" tag={t.tag}" : "";

            if (includeComponents)
            {
                string comps = GetComponentSummary(t.gameObject);
                sb.AppendLine($"{prefix}{t.name}{id}{active}{tag} [{comps}]");
            }
            else
            {
                sb.AppendLine($"{prefix}{t.name}{id}{active}{tag}");
            }

            if (indent < maxDepth)
            {
                for (int i = 0; i < t.childCount; i++)
                {
                    PrintNode(sb, t.GetChild(i), indent + 1, maxDepth, includeComponents, includeInactive, includeIds, walk);
                }
            }
            else if (t.childCount > 0)
            {
                string childPrefix = new string(' ', (indent + 1) * 2) + "|- ";
                sb.AppendLine($"{childPrefix}... ({t.childCount} children)");
            }
        }

        private static string GetComponentSummary(GameObject go)
        {
            var names = new System.Collections.Generic.List<string>();
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                string name = comp.GetType().Name;
                if (name == "Transform" || name == "RectTransform") continue; // Always present, skip
                names.Add(name);
            }
            return names.Count > 0 ? string.Join(", ", names) : "-";
        }
    }
}
