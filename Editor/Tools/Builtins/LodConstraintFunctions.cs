// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Linq;
using System.Reflection;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;
#if KITWRIGHT_ANIMATION
using UnityEngine.Animations;
#endif

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Rendering")]
    internal static class LodConstraintFunctions
    {
        // ----- LOD -----

        [Description("Create or reconfigure a LODGroup on a GameObject with N evenly-spaced LOD levels. Child Renderers go to LOD0, unless a level above 0 already has renderers: then each level keeps its own.")]
        public static object CreateLodGroup(
            [ToolParam("GameObject name, hierarchy path, or instance ID")] string target,
            [ToolParam("Number of LOD levels (1-8)", Required = false)] int levels = 3)
        {
            var go = ObjectsHelper.FindTarget(target);
            if (go == null) return ObjectsHelper.NotFound("target", target);

            levels = Mathf.Clamp(levels, 1, 8);
            // `== null`, not `??`: a missing component comes back from GetComponent as a stub that
            // Unity's == calls null and reference comparison does not, so ?? never added it.
            var group = go.GetComponent<LODGroup>();
            var existing = group != null ? group.GetLODs() : Array.Empty<LOD>();
            int populated = Array.FindLastIndex(existing, l => l.renderers.Any(r => r != null)) + 1;
            // An imported model's meshes are already split by level; piling them on LOD0 draws them all at once,
            // and a dropped level's mesh would either overlap another or leave the group and always draw.
            bool keep = populated > 1;
            if (keep && levels < populated)
                return Response.Error("LOD_LEVELS_ASSIGNED", new { target, levels, populatedLevels = populated },
                    $"Pass levels={populated} or more, or remove the LODGroup with remove_component to reassign from scratch.");

            if (group == null)
                group = Undo.AddComponent<LODGroup>(go);
            Undo.RecordObject(group, "Configure LODGroup");

            var renderers = go.GetComponentsInChildren<Renderer>(true);
            var lods = new LOD[levels];
            for (int i = 0; i < levels; i++)
            {
                // Transition heights descend geometrically: 0.5, 0.25, ... last level culls at ~0.01.
                // Min, not a flat 0.01: from 8 levels up the geometric run passes under 0.01, and a
                // cull height above the level before it makes Unity reject the whole SetLODs call.
                float geometric = Mathf.Pow(0.5f, i + 1);
                float height = (i == levels - 1) ? Mathf.Min(0.01f, geometric) : geometric;
                lods[i] = keep && i < existing.Length ? existing[i] : new LOD(height, Array.Empty<Renderer>());
                lods[i].screenRelativeTransitionHeight = height;
                if (!keep && i == 0) lods[i].renderers = renderers;
            }
            group.SetLODs(lods);
            group.RecalculateBounds();
            PrefabUtility.RecordPrefabInstancePropertyModifications(group);
            EditorUtility.SetDirty(group);

            return Response.Success($"LODGroup with {levels} level(s) on '{go.name}'.", new
            {
                levels,
                lod0RendererCount = lods[0].renderers.Length,
                keptAssignments = keep,
                transitionHeights = lods.Select(l => l.screenRelativeTransitionHeight).ToArray()
            });
        }

        [Description("Get LODGroup info on a GameObject: level count, per-level transition height and renderer count.")]
        [ReadOnlyTool]
        public static object GetLodGroupInfo(
            [ToolParam("GameObject name, hierarchy path, or instance ID")] string target)
        {
            var go = ObjectsHelper.FindTarget(target);
            if (go == null) return ObjectsHelper.NotFound("target", target);
            var group = go.GetComponent<LODGroup>();
            if (group == null) return Response.Error("NO_LOD_GROUP", new { target });

            var lods = group.GetLODs();
            return Response.Success($"LODGroup on '{go.name}'.", new
            {
                levelCount = lods.Length,
                size = group.size,
                fadeMode = group.fadeMode.ToString(),
                levels = lods.Select((l, i) => new
                {
                    index = i,
                    screenRelativeTransitionHeight = l.screenRelativeTransitionHeight,
                    rendererCount = l.renderers?.Length ?? 0
                }).ToArray()
            });
        }

        // ----- Constraints -----
        // Only this half is gated: the LOD half above does not need the animation module.
#if KITWRIGHT_ANIMATION

        [Description("Add an animation constraint (position, rotation, scale, aim, lookat, parent) to a GameObject, optionally binding a source object and activating it.")]
        public static object AddConstraint(
            [ToolParam("Target GameObject name, hierarchy path, or instance ID")] string target,
            [ToolParam("Constraint type: position, rotation, scale, aim, lookat, parent")] string type,
            [ToolParam("Source GameObject to drive the constraint", Required = false)] string source = null,
            [ToolParam("Activate and lock now; the object keeps its pose (lookat turns to the source)", Required = false)] bool activate = true)
        {
            var go = ObjectsHelper.FindTarget(target);
            if (go == null) return ObjectsHelper.NotFound("target", target);

            var (componentType, canonical) = ResolveConstraintType(type);
            if (componentType == null)
                return Response.Error("INVALID_CONSTRAINT_TYPE", new { type, valid = new[] { "position", "rotation", "scale", "aim", "lookat", "parent" } });

            if (activate && !go.activeInHierarchy && !EditorApplication.isPlaying)
                return Response.Error("TARGET_INACTIVE", new { target },
                    "Unity computes no offset for an inactive object, which would then jump to the source. Activate it first, or pass activate=false.");

            // Resolved before the component is added: doing it after left a dead constraint on the
            // object whenever the source name was a typo, next to an answer that said the call failed.
            Transform sourceTransform = null;
            if (!string.IsNullOrEmpty(source))
            {
                var src = ObjectsHelper.FindTarget(source);
                if (src == null) return Response.Error("SOURCE_NOT_FOUND", new { source });
                sourceTransform = src.transform;
            }

            // Setting constraintActive alone leaves offsets and rest at zero, which snaps the object onto its source.
            // The Inspector's Activate button goes through this internal interface to capture them first.
            var preserveOffset = componentType.GetInterface("UnityEngine.Animations.IConstraintInternal")
                ?.GetMethod("ActivateAndPreserveOffset");
            if (activate && preserveOffset == null)
                return Response.Error("CONSTRAINT_ACTIVATE_UNAVAILABLE", new { type },
                    "This Unity version cannot activate without moving the object. Pass activate=false, then press Activate in the Inspector.");

            var existing = go.GetComponent(componentType);
            var component = existing != null ? existing : Undo.AddComponent(go, componentType);
            var constraint = (IConstraint)component;
            // One snapshot, before the first change: a second one taken after AddSource keeps the source through undo.
            Undo.RegisterCompleteObjectUndo(component, "Add constraint");

            if (sourceTransform != null)
                constraint.AddSource(new ConstraintSource { sourceTransform = sourceTransform, weight = 1f });

            if (activate)
            {
                preserveOffset.Invoke(component, null);
                constraint.locked = true;
                constraint.constraintActive = true;

                // Unity computes the offset in its next editor loop, which a save may not wait for and a hidden window does not have.
                if (!EditorApplication.isPlaying)
                {
                    EditorApplication.QueuePlayerLoopUpdate();
                    typeof(EditorApplication).GetMethod("UpdateSceneIfNeeded", BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null);
                }
            }

            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            EditorUtility.SetDirty(component);
            return Response.Success($"{canonical} constraint on '{go.name}'.", new
            {
                type = canonical,
                sourceCount = constraint.sourceCount,
                active = constraint.constraintActive,
                locked = constraint.locked
            });
        }

        [Description("List all animation constraints on a GameObject with type, active/locked state, weight, and source count.")]
        [ReadOnlyTool]
        public static object GetConstraintInfo(
            [ToolParam("GameObject name, hierarchy path, or instance ID")] string target)
        {
            var go = ObjectsHelper.FindTarget(target);
            if (go == null) return ObjectsHelper.NotFound("target", target);

            var constraints = go.GetComponents<IConstraint>();
            if (constraints.Length == 0) return Response.Error("NO_CONSTRAINTS", new { target });

            var data = constraints.Select(c => new
            {
                type = c.GetType().Name,
                active = c.constraintActive,
                locked = c.locked,
                weight = c.weight,
                sourceCount = c.sourceCount
            }).ToArray();

            return Response.Success($"{data.Length} constraint(s) on '{go.name}'.", new { constraints = data });
        }

        internal static (Type type, string canonical) ResolveConstraintType(string type)
        {
            switch (type?.ToLowerInvariant())
            {
                case "position": return (typeof(PositionConstraint), "Position");
                case "rotation": return (typeof(RotationConstraint), "Rotation");
                case "scale": return (typeof(ScaleConstraint), "Scale");
                case "aim": return (typeof(AimConstraint), "Aim");
                case "lookat": return (typeof(LookAtConstraint), "LookAt");
                case "parent": return (typeof(ParentConstraint), "Parent");
                default: return (null, null);
            }
        }
#endif
    }
}
