// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.Services.UnityLogs;
using KitWright.Editor.Settings;
using KitWright.Editor.State;
using KitWright.Editor.Threading;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    /// <summary>
    /// Bridges MCP tool calls to KitWright's FunctionInvoker.
    /// Handles thread marshalling and approval workflow.
    /// </summary>
    internal class MCPExecutionBridge
    {
        // Static, so a server restarted mid-call still serializes against the call it left running.
        private static readonly SemaphoreSlim MutatingToolGate = new SemaphoreSlim(1, 1);

        private readonly EditorThreadHelper _threadHelper;
        private readonly SettingsController _settings;
        private readonly StateController _stateController;
        private readonly FunctionInvoker _invoker;
        private readonly MCPInteractionLog _interactionLog;

        // Smallest first, since the choice persists and a bigger list costs every later session; minimal
        // last, as leaving for it drops tools. A saved list replaces a profile's defaults, so ask each one.
        private static readonly string[] HintOrder = { "core", "extended", "full", "minimal" };

        internal static string NotExposedHint(SettingsController settings, string toolName)
        {
            if (!MCPToolExportPolicy.IsToolAllowed("set_tool_profile", settings, out var current))
                return null;

            foreach (var profile in HintOrder)
            {
                if (profile != current && MCPToolExportPolicy.IsToolAllowed(toolName, MCPToolExportPolicy.Parse(profile),
                        settings?.IsProfileConfigured(profile) ?? false, settings?.GetProfileTools(profile)))
                    return $"Call set_tool_profile '{profile}', then retry. The choice persists: switch back to '{current}' afterwards.";
            }

            return "No profile's tool list has it, so switching will not help. " +
                   "Ask the user to enable it in the KitWright MCP window > Tool Exposure.";
        }

        private string WithheldToolError(string toolName, string profileKey) =>
            WithheldToolError(toolName, profileKey, ToolPackageGate.MissingPackageFor(toolName),
                NotExposedHint(_settings, toolName));

        // A tool whose package is missing is withheld under every profile, including full, so telling
        // the caller to switch profile sends it round in a circle: name the package instead.
        internal static string WithheldToolError(
            string toolName, string profileKey, string missingPackage, string notExposedHint)
        {
            if (string.IsNullOrEmpty(missingPackage))
                return ToolResultFormatter.Error("TOOL_NOT_EXPOSED", new { tool = toolName, profile = profileKey }, notExposedHint);

            return ToolResultFormatter.Error("PACKAGE_NOT_INSTALLED", new { tool = toolName, package = missingPackage },
                $"This tool needs the package '{missingPackage}', which is not installed. " +
                $"Install it with install_package (package_id '{missingPackage}') or Window > Package Manager, then retry. " +
                "install_package is not listed under the minimal and core profiles; the extended and full profiles list it. " +
                "A profile alone does not make this tool appear.");
        }

        internal static string UnknownToolError(string toolName)
        {
            var closest = SuggestTool(toolName, ToolRegistry.MethodCache.Keys.Concat(ToolRegistry.ManualTools.Keys));
            return ToolResultFormatter.Error("UNKNOWN_TOOL",
                closest == null ? (object)new { tool = toolName } : new { tool = toolName, did_you_mean = closest },
                "No tool has this name. Use a name from tools/list.");
        }

        // The one name holding every word typed (get_logs, episode_stop), else a near spelling.
        internal static string SuggestTool(string typed, IEnumerable<string> names)
        {
            var words = (typed ?? string.Empty).Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                return null;

            var all = names.ToArray();
            var holding = all.Where(name => words.All(word => name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0))
                .Take(2).ToArray();
            return holding.Length == 1 ? holding[0] : FunctionInvoker.SuggestParameter(typed, all);
        }

        // Null in batch mode, where the root services are not built; tests set their own.
        internal UnityLogsRepository Logs { get; set; }

        public MCPExecutionBridge(
            EditorThreadHelper threadHelper,
            SettingsController settings,
            StateController stateController,
            FunctionInvoker invoker,
            MCPInteractionLog interactionLog)
        {
            _threadHelper = threadHelper ?? throw new ArgumentNullException(nameof(threadHelper));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _stateController = stateController ?? throw new ArgumentNullException(nameof(stateController));
            _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
            _interactionLog = interactionLog;
        }

        public async Task<string> ExecuteToolAsync(
            string toolName,
            Dictionary<string, object> arguments,
            CancellationToken ct,
            string callKey = null)
        {
            // Read before the branch: the off-editor-thread path skips the body below, and a tool the
            // profile withholds must not be reachable just because it answers from another thread.
            // Every call here is a locked in-memory read or a cached lookup, so it is safe off-thread.
            var isAllowed = MCPToolExportPolicy.IsToolAllowed(toolName, _settings, out var profileKey);

            if (ToolRegistry.RunsOffEditorThread(toolName))
            {
                // No interaction log: it writes SessionState, which is main-thread only.
                return isAllowed
                    ? await InvokeOffEditorThreadAsync(toolName, arguments)
                    : WithheldToolError(toolName, profileKey);
            }

            // A refused or unknown call changes nothing, so it must not queue behind a running
            // mutating one just to be told no.
            var method = ToolRegistry.GetMethod(toolName);
            var answersWithoutRunning = !isAllowed || (method == null && !ToolRegistry.IsManualTool(toolName));
            if (answersWithoutRunning || (method != null && RunsBesideChanges(method)))
                return await InvokeOnEditorThreadAsync(toolName, arguments, isAllowed, profileKey, ct);

            // Calls run side by side in both transports, and a tool that awaits lets another one run
            // in the gap: batch_execute's undo collapse would swallow the other call's undo entries.
            // A call the ceiling already answered gives the gate up, as broker mode used to move on to
            // the next request then, so a tool that never returns cannot lock every mutation out
            // until the next domain reload.
            if (MutatingToolGate.CurrentCount == 0)
                DomainReloadHandler.SetWaiting(callKey, true);
            try
            {
                await MutatingToolGate.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // Answered now, so a redelivery must not run what its client gave up on.
                DomainReloadHandler.SetWaiting(callKey, false);
                throw;
            }

            var released = 0;
            void Release()
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                    MutatingToolGate.Release();
            }

            using (RequestCancellation.CeilingFor(ct).Register(Release))
            {
                try
                {
                    return await InvokeOnEditorThreadAsync(toolName, arguments, isAllowed, profileKey, ct, callKey);
                }
                finally
                {
                    Release();
                }
            }
        }

        // Only a success is annotated: a refused edit changed nothing, so there is nothing to lose.
        internal static string AppendPlayModeNote(string resultJson, string toolName, bool playing)
        {
            if (!playing || string.IsNullOrEmpty(resultJson) || !ToolRegistry.SceneEditingTools.Contains(toolName))
                return resultJson;

            try
            {
                var envelope = JsonParse.Object(resultJson);
                var success = envelope["success"];
                var message = envelope["message"];
                if (success == null || success.Type != JTokenType.Boolean || !success.Value<bool>() ||
                    message == null || message.Type != JTokenType.String)
                    return resultJson;

                var text = message.Value<string>();
                var note = KitWright.Editor.Tools.Builtins.SceneFunctions.DiscardedWithPlayMode;
                if (text.Contains(note))
                    return resultJson;

                envelope["message"] = text.Length == 0 ? note : text + " " + note;
                return envelope.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception)
            {
                return resultJson;
            }
        }

        // The Editor console keeps no seqs, so a read of it that lists errors counts as having shown them all. A read
        // of other levels, a text search or a refused call did not.
        internal static bool ConsoleReadShowedErrors(string toolName, Dictionary<string, string> parameters, string resultText) =>
            toolName == "get_console_logs" &&
            parameters.TryGetValue("source", out var source) &&
            string.Equals(source, "console", StringComparison.OrdinalIgnoreCase) &&
            !parameters.ContainsKey("filter_text") &&
            resultText.Contains("[ERROR] ");

        // A new field rather than text in "message": error envelopes have none, and it survives in structuredContent.
        // The errors are taken only once the result is known to have room for them.
        internal static string AppendConsoleErrors(string resultText, UnityLogsRepository logs)
        {
            if (logs == null || string.IsNullOrEmpty(resultText))
                return resultText;

            try
            {
                if (resultText.StartsWith("data:image/", StringComparison.Ordinal))
                {
                    var end = resultText.IndexOf(";base64,", StringComparison.Ordinal);
                    var errors = end < 0 ? null : logs.TakeNewErrors();
                    if (errors == null)
                        return resultText;
                    var header = resultText.Substring(0, end);
                    var joint = header.Contains(";note=") ? "%20" : ";note=";
                    return header + joint + Uri.EscapeDataString(errors) + resultText.Substring(end);
                }

                if (resultText[0] != '{' || !logs.HasNewErrors)
                    return resultText;

                var envelope = JsonParse.Object(resultText);
                var success = envelope.Property("success");
                var note = success == null ? null : logs.TakeNewErrors();
                if (note == null)
                    return resultText;

                // After "success", not at the end: an oversized result is cut to its head.
                success.AddAfterSelf(new JProperty("console_errors", note));
                return envelope.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception)
            {
                return resultText;
            }
        }

        // Results are read by a program: under a comma-decimal culture "F1" turns two coordinates into four
        // numbers and "N0" reads a thousand times too small. Read-only tools alone: game code that another tool
        // runs, a click handler saving a file say, must see the user's culture.
        internal static Task<string> InvokeTool(FunctionInvoker invoker, FunctionCall call)
        {
            var method = ToolRegistry.GetMethod(call.FunctionName);
            return method != null && ToolRegistry.IsReadOnly(method)
                ? InInvariantCulture(() => invoker.InvokeAsync(call))
                : invoker.InvokeAsync(call);
        }

        // An async method keeps the culture it was started under, so the start is all that needs it.
        internal static T InInvariantCulture<T>(Func<T> start)
        {
            var culture = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            try { return start(); }
            finally { Thread.CurrentThread.CurrentCulture = culture; }
        }

        // wait_for and wait_cancel change nothing a changing tool could collide with, and a wait holding the gate blocks
        // the very call that would satisfy it. They are not [ReadOnlyTool]: that would tell clients to auto-approve them.
        internal static bool RunsBesideChanges(MethodInfo method) =>
            ToolRegistry.IsReadOnly(method) ||
            method.DeclaringType == typeof(Tools.Builtins.WaitFunctions) &&
            (method.Name == nameof(Tools.Builtins.WaitFunctions.WaitFor) || method.Name == nameof(Tools.Builtins.WaitFunctions.WaitCancel));

        // Such calls run beside a mutating one, which owns the single pending marker: one that
        // finished would clear it, and a reload would then find nothing interrupted.
        internal static bool MarksPendingFunction(MethodInfo method) =>
            method == null || !RunsBesideChanges(method);

        private Task<string> InvokeOnEditorThreadAsync(string toolName, Dictionary<string, object> arguments,
            bool isAllowed, string profileKey, CancellationToken ct, string callKey = null)
        {
            return _threadHelper.ExecuteAsyncOnEditorThreadAsync(async () =>
            {
                // Outside the try: a call given up on before it ran is not a tool error.
                ct.ThrowIfCancellationRequested();
                if (!RequestCancellation.TryStart(ct))
                    throw new OperationCanceledException(ct);

                var marksPending = false;
                try
                {
                    var functionCall = new FunctionCall
                    {
                        FunctionName = toolName,
                        Parameters = ToParameters(arguments)
                    };

                    ToolRegistry.ManualTools.TryGetValue(toolName, out var manualTool);
                    var method = ToolRegistry.GetMethod(toolName);
                    if (method == null && manualTool == null)
                    {
                        var error = UnknownToolError(toolName);
                        _interactionLog?.Add(toolName, MCPToolCallStatus.Error, error);
                        return error;
                    }

                    if (!isAllowed)
                    {
                        var error = WithheldToolError(toolName, profileKey);
                        _interactionLog?.Add(toolName, MCPToolCallStatus.Error, error);
                        return error;
                    }

                    DomainReloadHandler.ResetResumeCounter();
                    marksPending = MarksPendingFunction(method);
                    if (marksPending)
                    {
                        _stateController.SetState(KitWrightState.ExecutingFunction);
                        DomainReloadHandler.SavePendingFunction(functionCall);
                        // Unity opens a new undo group on user input only, so without this one Ctrl+Z
                        // reverts every call made since the last click.
                        UnityEditor.Undo.FlushUndoRecordObjects();
                        UnityEditor.Undo.IncrementCurrentGroup();
                    }

                    PluginDebugLogger.Log($"[KitWright MCP Server] Executing tool: {toolName}");
                    DomainReloadHandler.SetWaiting(callKey, false);
                    var logs = Logs ??
                               KitWright.Editor.DI.RootScopeServices.Services?.GetService(typeof(UnityLogsRepository)) as UnityLogsRepository;
                    logs?.WatchErrors();
                    Task<string> invocation;
                    using (RequestCancellation.Enter(ct))
                        invocation = InvokeTool(_invoker, functionCall);
                    var result = await invocation;
                    if (marksPending)
                        DomainReloadHandler.CompletePendingFunction(_stateController);

                    var resultText = AppendPlayModeNote(
                        result ?? "Completed successfully", toolName, UnityEditor.EditorApplication.isPlaying);
                    // A call answered as cancelled or timed out drops this result, and the errors with it.
                    if (!ct.IsCancellationRequested)
                    {
                        if (ConsoleReadShowedErrors(toolName, functionCall.Parameters, resultText))
                            logs?.AbsorbErrors();
                        resultText = AppendConsoleErrors(resultText, logs);
                    }
                    _interactionLog?.Add(toolName,
                        ToolResultFormatter.IsError(resultText) ? MCPToolCallStatus.Error : MCPToolCallStatus.Success,
                        resultText);
                    return resultText;
                }
                catch (Exception ex)
                {
                    if (marksPending)
                    {
                        DomainReloadHandler.ClearPendingFunction();
                        _stateController.ClearState();
                    }
                    var exError = ToolResultFormatter.Error("TOOL_EXCEPTION",
                        new { tool = toolName, message = ex.Message });
                    Debug.LogError($"[KitWright MCP Server] Error executing tool '{toolName}': {ex.Message}\n{ex.StackTrace}");
                    _interactionLog?.Add(toolName, MCPToolCallStatus.Error, exError);
                    return exError;
                }
            }, ct);
        }

        // No state bookkeeping, no domain-reload record, no interaction log: all of that writes
        // SessionState, which is main-thread only, and this path exists precisely for when the
        // main thread is stuck inside a modal.
        private async Task<string> InvokeOffEditorThreadAsync(string toolName, Dictionary<string, object> arguments)
        {
            var functionCall = new FunctionCall
            {
                FunctionName = toolName,
                Parameters = ToParameters(arguments)
            };

            try
            {
                return await InvokeTool(_invoker, functionCall) ?? "Completed successfully";
            }
            catch (Exception ex)
            {
                return ToolResultFormatter.Error("TOOL_EXCEPTION", new { tool = toolName, message = ex.Message });
            }
        }

        // A JSON null is an argument left out, so the parameter's default applies; as "" it reached a
        // string parameter as an empty string and a path parameter as the project root.
        internal static Dictionary<string, string> ToParameters(Dictionary<string, object> arguments)
        {
            var parameters = new Dictionary<string, string>();
            foreach (var kvp in arguments)
            {
                if (kvp.Value != null)
                    parameters[kvp.Key] = ConvertArgumentToString(kvp.Value);
            }

            return parameters;
        }

        internal static string ConvertArgumentToString(object value)
        {
            if (value == null) return string.Empty;
            if (value is string strValue) return strValue;
            if (value is bool boolValue) return boolValue ? "true" : "false";
            // FunctionInvoker parses back with InvariantCulture, where a comma-decimal locale's "1,5"
            // reads as the group-separated 15 instead of failing. "R" on top of that: the default
            // format is 15 significant digits, which silently rounds a value the client sent in full.
            if (value is float floatValue) return floatValue.ToString("R", CultureInfo.InvariantCulture);
            if (value is double doubleValue) return doubleValue.ToString("R", CultureInfo.InvariantCulture);
            if (value is int || value is long)
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            if (value is Dictionary<string, object> dict) return JsonCodec.Serialize(dict);
            if (value is System.Collections.IList list)
            {
                var items = new List<object>();
                foreach (var item in list) items.Add(item);
                return JsonCodec.Serialize(items);
            }
            return value.ToString();
        }
    }
}
