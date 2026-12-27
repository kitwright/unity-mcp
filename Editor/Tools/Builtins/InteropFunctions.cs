// Copyright (C) KitWright. Licensed under MIT.

using System;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Compilation")]
    internal static class InteropFunctions
    {
        [Description("Report whether saved .cs edits are patched into the running code: the status of KitWright's own patch engine (off, idle, busy, " +
                     "patched, needs_recompile or compile_error, plus why_off and the last verdict) and of SingularityGroup Hot Reload. " +
                     "The Hot Reload entry has loaded, server health, compile_detour_installed and its recent timeline: an AppliedChange naming your " +
                     "member means the edit is live; PartiallySupportedChange, UnsupportedChange or CompileError means it is not, and the plugin " +
                     "normally runs a full recompile of its own next. It patches method bodies, not const values, signatures, new types, lambda " +
                     "closures, attributes or field initializers. With compile_detour_installed true, request_recompile and execute_code do not " +
                     "wait for a Unity compile, since none can start.")]
        [ReadOnlyTool]
        public static object GetCodePatchingStatus()
        {
            try
            {
                var hotReload = Interop.HotReload.IsSuppressingCompilation;
                var engine = Interop.KitWrightEngine.GetStatus();
                var engineOn = engine?.Value<bool>("suppresses_compilation") == true;
                var plugins = engine == null ? new object[] { Interop.HotReload.GetStatus() } : new object[] { Interop.HotReload.GetStatus(), engine };
                return Response.Success(
                    hotReload
                        ? "A code-patching plugin is active: it detours refresh/compile, so editor scripts cannot start a Unity compilation. Ordinary method-body edits are hot-patched; for a change it cannot patch (const values, signatures, new types, lambda closures, attributes, field initializers) it runs its own full recompile, so read the timeline below rather than assuming either outcome."
                        : engineOn
                            ? "The KitWright patch engine is active: saved script edits are patched into the running code and the asset refresh after an edit is skipped, so Unity does not compile them. request_recompile answers the engine's verdict and, outside Play Mode, falls back to a full compile for a change it cannot patch."
                            : "No code-patching plugin is suppressing the Unity compile pipeline.",
                    new { compile_pipeline_suppressed = hotReload || engineOn, plugins });
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Exception(ex);
            }
        }
    }
}
