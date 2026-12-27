// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using KitWright.Editor.DI;
using KitWright.Editor.Settings;
using KitWright.Editor.Tools;

namespace KitWright.Editor.MCP.Server
{
    internal enum MCPToolExportProfile
    {
        Minimal,
        Core,
        Extended,
        Full
    }

    internal static class MCPToolExportPolicy
    {
        private static readonly HashSet<string> MinimalTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "execute_code",
            "execute_menu_item",
            "get_editor_state",
            "get_scene_info",
            "get_hierarchy",
            "get_console_logs",
            "get_compilation_errors",
            "find_game_objects",
            "set_component_properties",
            "capture_game_view",
            "set_tool_profile"
        };

        private static readonly HashSet<string> CoreTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "execute_code",
            "simulate_key_press",
            "simulate_key_combo",
            "simulate_mouse_click",
            "simulate_mouse_drag",
            "simulate_touch",
            "simulate_touch_drag",
            "simulate_gamepad",
            "get_scene_info",
            "get_hierarchy",
            "get_console_logs",
            "get_performance_snapshot",
            "analyze_scene_complexity",
            "capture_game_view",
            "capture_scene_view",
            "capture_editor_window",
            "raycast_at_point",
            "wait_for_compilation",
            "request_recompile",
            "get_compilation_errors",
            "get_reload_recovery_status",
            "run_tests",
            "get_test_job",
            "cancel_test_run",
            "enter_play_mode",
            "exit_play_mode",
            // Both halves of a basic pair: without open_scene an agent opens a scene from execute_code,
            // which drops unsaved changes without asking.
            "open_scene",
            "save_scene",
            "get_editor_state",
            "get_selection",
            "set_selection",
            "get_prefab_stage",
            "open_prefab_stage",
            "save_prefab_stage",
            "close_prefab_stage",
            "instantiate_prefab",
            "create_canvas",
            "get_asset_import_settings",
            "set_scriptable_object_properties",
            "find_game_objects",
            "get_game_object_info",
            "create_game_object",
            "delete_game_object",
            "add_component",
            "set_transform",
            "set_parent",
            "get_component_properties",
            "set_component_properties",
            "reflect_api",
            "fetch_docs",
            "set_tool_profile",
            "execute_menu_item",

            // Named by EDITOR_NOT_PUMPING, and set_tool_profile cannot run to reveal them behind a dialog.
            "get_editor_dialog",
            "dismiss_editor_dialog",

            // The skills shipped with the add-on (/match, /playtest, /agentplay) are step-by-step tool
            // scripts, and a tool outside the exported set is not merely slower to reach: it is absent
            // from tools/list, so the agent following the skill gets no error to read and improvises.
            // Every name below is one a skill instructs the agent to call.
            "batch_execute",
            "clear_console",
            "create_image",
            "create_prefab",
            "find_assets",
            "get_build_settings",
            "get_scriptable_object",
            "read_file",
            "set_asset_import_settings",
            "set_rect_transform"
        };

        // Extended = core plus every registered tool EXCEPT these niche categories.
        private static readonly HashSet<string> ExtendedExcludedCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Terrain",
            "Addressable",
            "AssemblyDefinition",
            "NavMesh",
            "Lighting",
            "Timeline",
            "Profiling"
        };

        private static readonly string[] ProfileOrder = { "minimal", "core", "extended", "full" };

        public static IReadOnlyList<string> AllProfiles => ProfileOrder;

        public static IReadOnlyCollection<string> DefaultCoreTools => CoreTools;

        public static IReadOnlyCollection<string> DefaultMinimalTools => MinimalTools;

        public static MCPToolExportProfile Parse(string value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case "minimal": return MCPToolExportProfile.Minimal;
                case "extended": return MCPToolExportProfile.Extended;
                case "full": return MCPToolExportProfile.Full;
                default: return MCPToolExportProfile.Core;
            }
        }

        public static string ToSettingValue(MCPToolExportProfile profile)
        {
            switch (profile)
            {
                case MCPToolExportProfile.Minimal: return "minimal";
                case MCPToolExportProfile.Extended: return "extended";
                case MCPToolExportProfile.Full: return "full";
                default: return "core";
            }
        }

        /// Same question asked from the settings object, for call sites that reach the invoker
        /// without going through MCPExecutionBridge. No settings means no policy to enforce.
        internal static bool IsToolExposed(string toolName) =>
            IsToolAllowed(toolName, RootScopeServices.Services?.GetService(typeof(SettingsController)) as SettingsController, out _);

        public static bool IsToolAllowed(string toolName, SettingsController settings, out string profileKey)
        {
            if (settings == null)
            {
                profileKey = null;
                return true;
            }

            var profile = Parse(settings.MCPToolExportProfile);
            profileKey = ToSettingValue(profile);
            return IsToolAllowed(
                toolName, profile, settings.IsProfileConfigured(profileKey), settings.GetProfileTools(profileKey));
        }

        public static bool IsToolAllowed(
            string toolName,
            MCPToolExportProfile profile,
            bool profileConfigured,
            IEnumerable<string> profileTools)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return false;

            // Applies to a hand-picked profile too: a saved list can outlive the package it needs.
            if (ToolPackageGate.IsUnavailable(toolName))
                return false;

            if (profileConfigured)
                return ContainsTool(profileTools, toolName);

            return IsInDefaultSet(toolName, profile) || IsListedAsCustom(toolName, profile);
        }

        private static bool IsListedAsCustom(string toolName, MCPToolExportProfile profile) =>
            ToolRegistry.IsCustomTool(toolName) &&
            IsBypassingProfile(ToolRegistry.GetMethod(toolName)?.DeclaringType?.Assembly.GetName().Name, profile);

        // The add-on counts as custom so that core lists what its skills call. minimal is the profile
        // picked to pay for nothing extra; a project's own tools stay in it.
        internal static bool IsBypassingProfile(string assemblyName, MCPToolExportProfile profile) =>
            profile != MCPToolExportProfile.Minimal || assemblyName != "KitWright.Editor.Pro";

        private static bool IsInDefaultSet(string toolName, MCPToolExportProfile profile)
        {
            switch (profile)
            {
                case MCPToolExportProfile.Minimal:
                    return MinimalTools.Contains(toolName);
                case MCPToolExportProfile.Core:
                    return CoreTools.Contains(toolName);
                case MCPToolExportProfile.Extended:
                    return !IsExtendedExcluded(toolName);
                default:
                    return true;
            }
        }

        private static bool IsExtendedExcluded(string toolName)
        {
            if (CoreTools.Contains(toolName))
                return false;

            var method = ToolRegistry.GetMethod(toolName);
            return method != null && ExtendedExcludedCategories.Contains(ToolProviderAttribute.CategoryOf(method) ?? string.Empty);
        }

        public static IEnumerable<string> DefaultToolsFor(
            MCPToolExportProfile profile,
            IEnumerable<string> allToolNames)
        {
            return (allToolNames ?? Enumerable.Empty<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name)
                               && !ToolPackageGate.IsUnavailable(name)
                               && (IsInDefaultSet(name, profile) || IsListedAsCustom(name, profile)));
        }

        private static bool ContainsTool(IEnumerable<string> tools, string toolName)
        {
            if (tools == null)
                return false;

            foreach (var tool in tools)
            {
                if (string.Equals(tool, toolName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static int GetSortRank(string toolName, MCPToolExportProfile profile)
        {
            if (string.Equals(toolName, "execute_code", StringComparison.OrdinalIgnoreCase))
                return 0;

            if (profile != MCPToolExportProfile.Full && IsInDefaultSet(toolName, profile))
                return 100;

            return 1000;
        }

        // A "[core] " tag used to lead every description under a narrowed profile. It is the same
        // tag on every tool the client is given, so it told the client nothing, and a client that
        // loads the whole schema paid for it once per tool.
        public static string BuildDescriptionPrefix(string toolName)
        {
            return string.Equals(toolName, "execute_code", StringComparison.OrdinalIgnoreCase)
                ? "[primary] "
                : string.Empty;
        }
    }
}
