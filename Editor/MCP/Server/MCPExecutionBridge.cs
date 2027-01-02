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
    internal class MCPExecutionBridge
    {
        private static readonly SemaphoreSlim MutatingToolGate = new SemaphoreSlim(1, 1);

        private readonly EditorThreadHelper _threadHelper;
        private readonly SettingsController _settings;
        private readonly StateController _stateController;
        private readonly FunctionInvoker _invoker;
        private readonly MCPInteractionLog _interactionLog;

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
            var isAllowed = MCPToolExportPolicy.IsToolAllowed(toolName, _settings, out var profileKey);

            if (ToolRegistry.RunsOffEditorThread(toolName))
            {
                return isAllowed
                    ? await InvokeOffEditorThreadAsync(toolName, arguments)
                    : WithheldToolError(toolName, profileKey);
            }

            var method = ToolRegistry.GetMethod(toolName);
            var answersWithoutRunning = !isAllowed || (method == null && !ToolRegistry.IsManualTool(toolName));
            if (answersWithoutRunning || (method != null && RunsBesideChanges(method)))
                return await InvokeOnEditorThreadAsync(toolName, arguments, isAllowed, profileKey, ct, callKey);

            await MutatingToolGate.WaitAsync(ct);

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

        internal static bool ConsoleReadShowedErrors(string toolName, Dictionary<string, string> parameters, string resultText) =>
            toolName == "get_console_logs" &&
            parameters.TryGetValue("source", out var source) &&
            string.Equals(source, "console", StringComparison.OrdinalIgnoreCase) &&
            !parameters.ContainsKey("filter_text") &&
            resultText.Contains("[ERROR] ");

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

                success.AddAfterSelf(new JProperty("console_errors", note));
                return envelope.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception)
            {
                return resultText;
            }
        }

        internal static Task<string> InvokeTool(FunctionInvoker invoker, FunctionCall call)
        {
            var method = ToolRegistry.GetMethod(call.FunctionName);
            return method != null && ToolRegistry.IsReadOnly(method)
                ? InInvariantCulture(() => invoker.InvokeAsync(call))
                : invoker.InvokeAsync(call);
        }

        internal static T InInvariantCulture<T>(Func<T> start)
        {
            var culture = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            try { return start(); }
            finally { Thread.CurrentThread.CurrentCulture = culture; }
        }

        internal static bool RunsBesideChanges(MethodInfo method) =>
            ToolRegistry.IsReadOnly(method) ||
            method.IsDefined(typeof(Tools.SimulatesInputAttribute), false) ||
            method.DeclaringType == typeof(Tools.Builtins.WaitFunctions) &&
            (method.Name == nameof(Tools.Builtins.WaitFunctions.WaitFor) || method.Name == nameof(Tools.Builtins.WaitFunctions.WaitCancel));

        internal static bool MarksPendingFunction(MethodInfo method) =>
            method == null || !RunsBesideChanges(method);

        private Task<string> InvokeOnEditorThreadAsync(string toolName, Dictionary<string, object> arguments,
            bool isAllowed, string profileKey, CancellationToken ct, string callKey)
        {
            return _threadHelper.ExecuteAsyncOnEditorThreadAsync(async () =>
            {
                ct.ThrowIfCancellationRequested();
                if (!RequestCancellation.TryStart(ct))
                    throw new OperationCanceledException(ct);
                DomainReloadHandler.SetWaiting(callKey, false);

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
                        UnityEditor.Undo.FlushUndoRecordObjects();
                        UnityEditor.Undo.IncrementCurrentGroup();
                    }

                    PluginDebugLogger.Log($"[KitWright MCP Server] Executing tool: {toolName}");
                    var logs = Logs ??
                               KitWright.Editor.DI.RootScopeServices.Services?.GetService(typeof(UnityLogsRepository)) as UnityLogsRepository;
                    logs?.WatchErrors();
                    Task<string> invocation;
                    using (RequestCancellation.Enter(ct, callKey))
                        invocation = InvokeTool(_invoker, functionCall);
                    var result = await invocation;
                    if (marksPending)
                        DomainReloadHandler.CompletePendingFunction(_stateController);

                    var resultText = AppendPlayModeNote(
                        result ?? "Completed successfully", toolName, UnityEditor.EditorApplication.isPlaying);
                    if (!ct.IsCancellationRequested)
                    {
                        if (ConsoleReadShowedErrors(toolName, functionCall.Parameters, resultText))
                            logs?.AbsorbErrors();
                        logs?.AbsorbCompileErrorsIn(resultText);
                        resultText = AppendConsoleErrors(resultText, logs);
                    }
                    _interactionLog?.Add(toolName,
                        ToolResultFormatter.IsError(resultText) ? MCPToolCallStatus.Error : MCPToolCallStatus.Success,
                        resultText);
                    if (!UnityEditor.EditorApplication.isCompiling &&
                        MCPToolExportPolicy.IsToolAllowed(ToolRegistry.ExecuteCodeToolName, _settings, out _))
                        Tools.Scripting.RoslynServerScriptCompiler.StartAhead();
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
                    Debug.LogWarning($"[KitWright MCP Server] Error executing tool '{toolName}': {ex.Message}\n{ex.StackTrace}");
                    _interactionLog?.Add(toolName, MCPToolCallStatus.Error, exError);
                    return exError;
                }
            }, ct);
        }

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
