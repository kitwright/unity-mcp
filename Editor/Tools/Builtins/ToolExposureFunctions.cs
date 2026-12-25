// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Linq;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.DI;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Settings;
using KitWright.Editor.Tools.Helpers;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("MCP")]
    internal static class ToolExposureFunctions
    {
        [Description("Switch the listed tool set to reach a hidden tool: minimal, core (default), extended (most tools) " +
                     "or full (also terrain, profiler, addressables, asmdef, navmesh, lighting, timeline). Clients are " +
                     "notified, nothing restarts. The choice persists for later sessions, so switch back to the result's " +
                     "'previous' when done. Not an access control: restrict a tool through the client's tool-approval prompt.")]
        public static object SetToolProfile(
            [ToolParam("Profile to expose: minimal, core, extended or full")] string profile)
        {
            if (string.IsNullOrWhiteSpace(profile))
                return Response.Error("EMPTY_PROFILE", new { valid = MCPToolExportPolicy.AllProfiles });

            var requested = profile.Trim().ToLowerInvariant();
            if (!MCPToolExportPolicy.AllProfiles.Contains(requested, StringComparer.OrdinalIgnoreCase))
                return Response.Error("UNKNOWN_PROFILE", new { requested = profile, valid = MCPToolExportPolicy.AllProfiles });

            var settings = RootScopeServices.Services?.GetService(typeof(SettingsController)) as SettingsController;
            if (settings == null)
                return Response.Error("SETTINGS_UNAVAILABLE", new { hint = "The MCP server is not running with a settings scope." });

            var previous = MCPToolExportPolicy.ToSettingValue(MCPToolExportPolicy.Parse(settings.MCPToolExportProfile));
            settings.MCPToolExportProfile = requested;

            var exporter = new MCPToolExporter(settings);
            var toolCount = exporter.ExportTools().Count;
            MCPToolListChangeNotifier.CheckForChanges(exporter);

            return Response.Success(
                $"Tool profile '{requested}' now exposes {toolCount} tools (was '{previous}').",
                new
                {
                    previous,
                    current = requested,
                    tool_count = toolCount,
                    changed = !string.Equals(previous, requested, StringComparison.OrdinalIgnoreCase),
                    hint = "Re-read tools/list to pick up the new set."
                });
        }
    }
}
