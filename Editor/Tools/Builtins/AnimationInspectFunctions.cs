// Copyright (C) KitWright. Licensed under MIT.

// com.unity.modules.animation is optional; without it these tools disappear instead of breaking the build.
#if KITWRIGHT_ANIMATION
using System;
using System.Collections.Generic;
using System.Linq;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Animation")]
    internal static class AnimationInspectFunctions
    {
        private const int MaxBindings = 500;
        private const int MaxKeys = 1000;

        [Description("Add a layer to an Animator Controller asset. The layer starts with an empty state machine; " +
                     "fill it with add_animator_state using the new layer's index (get_animator_controller lists it).")]
        public static object AddAnimatorLayer(
            [ToolParam("Path to the .controller asset")] string controller_path,
            [ToolParam("Layer name")] string name,
            [ToolParam("Blending mode: 'Override' or 'Additive'. Default Override.", Required = false)] string blending_mode = "Override",
            [ToolParam("Layer weight, 0 to 1. Default 1.", Required = false)] float weight = 1f)
        {
            if (string.IsNullOrWhiteSpace(name))
                return Response.Error("INVALID_PARAM", new { param = "name", provided = name });

            if (float.IsNaN(weight) || float.IsInfinity(weight) || weight < 0f || weight > 1f)
                return Response.Error("INVALID_PARAM", new { param = "weight", provided = weight.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    "weight must be a finite number from 0 to 1.");

            if (!ValueConverter.TryParseEnum<AnimatorLayerBlendingMode>(blending_mode, out var mode))
                return Response.Error("UNKNOWN_BLENDING_MODE",
                    new { blending_mode, valid = Enum.GetNames(typeof(AnimatorLayerBlendingMode)) });

            var controller = LoadController(controller_path, out var error);
            if (controller == null) return error;

            if (controller.layers.Any(l => l.name == name))
                return Response.Error("LAYER_EXISTS", new { controller_path, name });

            Undo.RecordObject(controller, $"Add layer {name}");
            controller.AddLayer(name);

            // layers hands back a copy, so the weight and blending only land on assignment back.
            var layers = controller.layers;
            var index = layers.Length - 1;
            layers[index].defaultWeight = weight;
            layers[index].blendingMode = mode;
            controller.layers = layers;

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);

            return Response.Success($"Added layer '{name}' (index {index}) to '{controller_path}'.",
                new { controller_path, name, index, blendingMode = mode.ToString(), weight });
        }

        [Description("Read an Animator Controller's full structure: parameters, layers, states (with motion and speed) " +
                     "and transitions (with conditions). States inside sub-state machines are listed with a 'Sub/State' name.")]
        [ReadOnlyTool]
        public static object GetAnimatorController(
            [ToolParam("Path to the .controller asset")] string controller_path)
        {
            var controller = LoadController(controller_path, out var error);
            if (controller == null) return error;

            var parameters = controller.parameters.Select(p => new
            {
                name = p.name,
                type = p.type.ToString(),
                defaultValue = DefaultOf(p)
            }).ToArray();

            var layers = controller.layers.Select((layer, index) => new
            {
                index,
                name = layer.name,
                weight = layer.defaultWeight,
                blendingMode = layer.blendingMode.ToString(),
                defaultState = layer.stateMachine.defaultState != null ? layer.stateMachine.defaultState.name : null,
                states = CollectStates(layer.stateMachine, string.Empty),
                anyStateTransitions = layer.stateMachine.anyStateTransitions.Select(DescribeTransition).ToArray()
            }).ToArray();

            return Response.Success($"Read '{controller_path}' ({parameters.Length} parameter(s), {layers.Length} layer(s)).",
                new { controller_path, name = controller.name, parameters, layers });
        }

        [Description("Read an Animation Clip's metadata and its float curve bindings. Sprite and other object curves are in " +
                     "objectReferenceBindings. include_keys adds keyframes, at most 1000 in total (narrow with filter); " +
                     "a stepped key's tangent is null. At most 500 bindings of each kind are listed.")]
        [ReadOnlyTool]
        public static object GetAnimationClip(
            [ToolParam("Path to the .anim clip asset")] string clip_path,
            [ToolParam("Include every binding's keyframes. Default false.", Required = false)] bool include_keys = false,
            [ToolParam(AnimationFunctions.ClipNameDescription, Required = false)] string clip_name = null,
            [ToolParam("Only bindings whose path or property contains this text", Required = false)] string filter = null)
        {
            var clip = AnimationFunctions.ResolveClip(clip_path, clip_name, out var code, out var detail);
            if (clip == null)
                return Response.Error(code, detail, AnimationFunctions.ClipNameHint);

            var bindings = AnimationUtility.GetCurveBindings(clip);
            var references = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            bool Contains(string text) => text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
            bool Matches(EditorCurveBinding b) => string.IsNullOrEmpty(filter) || Contains(b.path) || Contains(b.propertyName);
            var matched = bindings.Where(Matches).ToArray();
            var matchedReferences = references.Where(Matches).ToArray();

            // shortcut: keys past MaxKeys of one curve cannot be read; add a key offset if that is ever needed.
            var remaining = MaxKeys;
            var omittedKeys = 0;
            int Allow(int count)
            {
                var allowed = Math.Min(count, remaining);
                remaining -= allowed;
                omittedKeys += count - allowed;
                return allowed;
            }

            var listed = matched.Take(MaxBindings).Select(binding =>
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                return new
                {
                    path = binding.path,
                    type = binding.type?.FullName,
                    property = binding.propertyName,
                    keyCount = curve?.length ?? 0,
                    keys = include_keys && curve != null
                        ? curve.keys.Take(Allow(curve.length)).Select(KeyRow).ToArray()
                        : null
                };
            }).ToArray();

            var listedReferences = matchedReferences.Take(MaxBindings).Select(binding =>
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                return new
                {
                    path = binding.path,
                    type = binding.type?.FullName,
                    property = binding.propertyName,
                    keyCount = keys?.Length ?? 0,
                    keys = include_keys && keys != null
                        ? keys.Take(Allow(keys.Length)).Select(k => new
                        {
                            time = k.time,
                            asset = k.value != null ? k.value.name : null,
                            assetPath = k.value != null ? AssetDatabase.GetAssetPath(k.value) : null
                        }).ToArray()
                        : null
                };
            }).ToArray();

            return Response.Success($"Read '{clip_path}' ({bindings.Length + references.Length} curve(s)).", new
            {
                clip_path,
                name = clip.name,
                length = clip.length,
                frameRate = clip.frameRate,
                isLooping = clip.isLooping,
                wrapMode = clip.wrapMode.ToString(),
                legacy = clip.legacy,
                curveCount = bindings.Length,
                truncated = matched.Length > MaxBindings || matchedReferences.Length > MaxBindings || omittedKeys > 0,
                omittedKeys,
                objectReferenceCurveCount = references.Length,
                eventCount = AnimationUtility.GetAnimationEvents(clip).Length,
                bindings = listed,
                objectReferenceBindings = listedReferences
            }, omittedKeys > 0 ? "Pass filter to read the keys of fewer curves at a time." : null);
        }

        [Description("Remove one float curve binding from an Animation Clip. Destructive: requires confirm=true. " +
                     "dry_run reports the binding without removing it. Use get_animation_clip to see the bindings.")]
        public static object RemoveAnimationCurve(
            [ToolParam("Path to the .anim clip asset")] string clip_path,
            [ToolParam("Component type of the binding, e.g. 'Transform'")] string type,
            [ToolParam("Curve property name, e.g. 'm_LocalPosition.x'")] string property,
            [ToolParam("Child path under the animated root. Empty for the root object.", Required = false)] string relative_path = "",
            [ToolParam("Must be true to actually remove the curve", Required = false)] bool confirm = false,
            [ToolParam("Report the curve that would be removed without removing it", Required = false)] bool dry_run = false,
            [ToolParam(AnimationFunctions.ClipNameDescription, Required = false)] string clip_name = null)
        {
            var clip = AnimationFunctions.ResolveClip(clip_path, clip_name, out var code, out var detail);
            if (clip == null)
                return Response.Error(code, detail, AnimationFunctions.ClipNameHint);
            var readOnly = UnityCliAssetFunctions.ReadOnlyClipError(clip, clip_path);
            if (readOnly != null)
                return readOnly;

            var componentType = TypeResolver.Resolve(type);
            if (componentType == null)
                return Response.Error("TYPE_NOT_FOUND", new { type });

            if (string.IsNullOrWhiteSpace(property))
                return Response.Error("INVALID_PARAM", new { param = "property", provided = property });

            var binding = EditorCurveBinding.FloatCurve(relative_path ?? string.Empty, componentType, property);
            var curve = AnimationUtility.GetEditorCurve(clip, binding);
            if (curve == null)
                return Response.Error("CURVE_NOT_FOUND", new { clip_path, type = componentType.FullName, property, relative_path });

            if (dry_run)
                return Response.Success($"Would remove the {curve.length}-key curve on '{property}' from '{clip_path}'.",
                    new { clip_path, property, keyCount = curve.length, dry_run = true });

            if (!confirm)
                return Response.Error("CONFIRM_REQUIRED", new { clip_path, property, keyCount = curve.length },
                    "Removing a curve is destructive. Pass confirm=true to proceed, or dry_run=true to preview.");

            Undo.RecordObject(clip, $"Remove curve {property} from {clip.name}");
            AnimationUtility.SetEditorCurve(clip, binding, null);
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssetIfDirty(clip);

            return Response.Success($"Removed the {curve.length}-key curve on '{property}' from '{clip_path}'.",
                new { clip_path, property, removedKeys = curve.length });
        }

        private static AnimatorController LoadController(string controllerPath, out object error)
        {
            error = null;
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
                error = Response.Error("ANIMATOR_CONTROLLER_NOT_FOUND", new { controller_path = controllerPath });
            return controller;
        }

        private static object DefaultOf(AnimatorControllerParameter p)
        {
            switch (p.type)
            {
                case AnimatorControllerParameterType.Float: return p.defaultFloat;
                case AnimatorControllerParameterType.Int: return p.defaultInt;
                case AnimatorControllerParameterType.Bool: return p.defaultBool;
                default: return null;
            }
        }

        private static List<object> CollectStates(AnimatorStateMachine machine, string prefix)
        {
            var states = new List<object>();
            foreach (var child in machine.states)
            {
                var state = child.state;
                states.Add(new
                {
                    name = prefix + state.name,
                    motion = DescribeMotion(state.motion),
                    speed = state.speed,
                    tag = state.tag,
                    transitions = state.transitions.Select(DescribeTransition).ToArray()
                });
            }

            foreach (var sub in machine.stateMachines)
                states.AddRange(CollectStates(sub.stateMachine, prefix + sub.stateMachine.name + "/"));

            return states;
        }

        private static object DescribeMotion(Motion motion)
        {
            if (motion == null) return null;
            return new { name = motion.name, type = motion.GetType().Name, path = AssetDatabase.GetAssetPath(motion) };
        }

        private static object DescribeTransition(AnimatorStateTransition t)
        {
            var to = t.isExit ? "Exit"
                : t.destinationState != null ? t.destinationState.name
                : t.destinationStateMachine != null ? t.destinationStateMachine.name
                : null;

            return new
            {
                to,
                hasExitTime = t.hasExitTime,
                exitTime = t.exitTime,
                duration = t.duration,
                conditions = t.conditions.Select(c => new { parameter = c.parameter, mode = c.mode.ToString(), threshold = c.threshold }).ToArray()
            };
        }

        // A stepped key has an infinite tangent, shown as the string set_animation_curve takes back.
        private static object Tangent(float value) =>
            float.IsInfinity(value) ? (value > 0 ? "Infinity" : "-Infinity") : (object)value;

        private static object KeyRow(Keyframe k) => k.weightedMode == WeightedMode.None
            ? (object)new { time = k.time, value = k.value, inTangent = Tangent(k.inTangent), outTangent = Tangent(k.outTangent) }
            : new
            {
                time = k.time,
                value = k.value,
                inTangent = Tangent(k.inTangent),
                outTangent = Tangent(k.outTangent),
                weightedMode = k.weightedMode.ToString(),
                inWeight = k.inWeight,
                outWeight = k.outWeight
            };
    }
}
#endif
