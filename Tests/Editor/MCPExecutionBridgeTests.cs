// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Api.Models;
using KitWright.Editor.Settings;
using KitWright.Editor.State;
using KitWright.Editor.Threading;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    // Two tools that stay mid-call until the test lets them go, one of them read-only.
    [ToolProvider("Test")]
    public static class ToolGateProbeProvider
    {
        internal static TaskCompletionSource<bool> Finish = new TaskCompletionSource<bool>();
        internal static int WritesStarted;
        internal static int ReadsStarted;

        public static bool HasWritten => WritesStarted > 0;

        [Description("Test-only probe: a mutating tool that waits until the test lets it finish.")]
        public static async Task<object> ToolGateWriteProbe()
        {
            Interlocked.Increment(ref WritesStarted);
            await Finish.Task;
            return "write done";
        }

        [Description("Test-only probe: a read-only tool that waits until the test lets it finish.")]
        [ReadOnlyTool]
        public static async Task<object> ToolGateReadProbe()
        {
            Interlocked.Increment(ref ReadsStarted);
            await Finish.Task;
            return "read done";
        }
    }

    /// <summary>
    /// Integration tests that exercise <see cref="FunctionInvoker"/> end-to-end
    /// with manual tool registration, unknown function handling, parameter validation,
    /// and result serialization (structured object vs legacy string).
    /// </summary>
    public sealed class MCPExecutionBridgeTests
    {
        // ------------------------------------------------------------------
        //  1. Unknown function → UNKNOWN_FUNCTION error
        // ------------------------------------------------------------------

        [Test]
        public void Invoke_UnknownFunction_ReturnsUnknownFunctionError()
        {
            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(new FunctionCall
            {
                FunctionName = "totally_nonexistent_tool_" + Guid.NewGuid().ToString("N")
            });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"UNKNOWN_FUNCTION\"", result);
        }

        [Test]
        public void Invoke_NullFunctionCall_ReturnsNullFunctionCallError()
        {
            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(null);

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"NULL_FUNCTION_CALL\"", result);
        }

        [Test]
        public void Invoke_EmptyFunctionName_ReturnsFunctionNameRequiredError()
        {
            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(new FunctionCall { FunctionName = "" });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"FUNCTION_NAME_REQUIRED\"", result);
        }

        [Test]
        public void Invoke_WhitespaceFunctionName_ReturnsFunctionNameRequiredError()
        {
            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(new FunctionCall { FunctionName = "   " });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"FUNCTION_NAME_REQUIRED\"", result);
        }

        // ------------------------------------------------------------------
        //  2. Invalid typed parameter → INVALID_PARAM error
        // ------------------------------------------------------------------

        [TestCase("not-a-number", "depth")]
        [TestCase("abc", "depth")]
        [TestCase("1.5.3", "depth")]
        public void Invoke_GetHierarchy_InvalidDepth_ReturnsInvalidParamError(string depthValue, string expectedParam)
        {
            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(new FunctionCall
            {
                FunctionName = "get_hierarchy",
                Parameters = new Dictionary<string, string> { ["depth"] = depthValue }
            });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"INVALID_PARAM\"", result);
            StringAssert.Contains($"\"param\":\"{expectedParam}\"", result);
        }

        [TestCase("not-a-bool", "include_components")]
        [TestCase("maybe", "include_inactive")]
        public void Invoke_GetHierarchy_InvalidBoolParam_ReturnsInvalidParamError(string boolValue, string paramName)
        {
            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(new FunctionCall
            {
                FunctionName = "get_hierarchy",
                Parameters = new Dictionary<string, string> { [paramName] = boolValue }
            });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"INVALID_PARAM\"", result);
            StringAssert.Contains($"\"param\":\"{paramName}\"", result);
        }

        // ------------------------------------------------------------------
        //  3. Manual tool registration → invoke → structured response
        // ------------------------------------------------------------------

        [Test]
        public void ManualTool_RegisterAndInvoke_ReturnsStructuredSuccessResponse()
        {
            var toolName = "test_integration_manual_" + Guid.NewGuid().ToString("N");
            var definition = new ToolDefinition
            {
                name = toolName,
                description = "Integration test manual tool",
                parameters = new ToolParametersDef
                {
                    required = new List<string> { "input" }
                }
            };

            ToolRegistry.Register(toolName, definition, parameters =>
                "echo:" + parameters["input"]);

            try
            {
                var invoker = new FunctionInvoker();
                var result = invoker.Invoke(new FunctionCall
                {
                    FunctionName = toolName,
                    Parameters = new Dictionary<string, string> { ["input"] = "hello_world" }
                });

                StringAssert.Contains("\"success\":true", result);
                StringAssert.Contains("echo:hello_world", result);
            }
            finally
            {
                ToolRegistry.Unregister(toolName);
            }
        }

        [Test]
        public void ManualTool_MissingRequiredParam_ReturnsMissingParamError()
        {
            var toolName = "test_missing_param_" + Guid.NewGuid().ToString("N");
            var definition = new ToolDefinition
            {
                name = toolName,
                description = "Tool with required params",
                parameters = new ToolParametersDef
                {
                    required = new List<string> { "alpha", "beta" }
                }
            };

            ToolRegistry.Register(toolName, definition, parameters => "ok");

            try
            {
                var invoker = new FunctionInvoker();

                // Send only alpha, missing beta
                var result = invoker.Invoke(new FunctionCall
                {
                    FunctionName = toolName,
                    Parameters = new Dictionary<string, string> { ["alpha"] = "1" }
                });

                StringAssert.Contains("\"success\":false", result);
                StringAssert.Contains("\"code\":\"MISSING_PARAM\"", result);
                StringAssert.Contains("beta", result);
            }
            finally
            {
                ToolRegistry.Unregister(toolName);
            }
        }

        [Test]
        public void ManualTool_NoParams_WhenNoneRequired_ReturnsSuccess()
        {
            var toolName = "test_no_params_" + Guid.NewGuid().ToString("N");
            var definition = new ToolDefinition
            {
                name = toolName,
                description = "Tool with no required params",
                parameters = new ToolParametersDef()
            };

            ToolRegistry.Register(toolName, definition, parameters => "no-params-ok");

            try
            {
                var invoker = new FunctionInvoker();
                var result = invoker.Invoke(new FunctionCall
                {
                    FunctionName = toolName,
                    Parameters = new Dictionary<string, string>()
                });

                StringAssert.Contains("\"success\":true", result);
                StringAssert.Contains("no-params-ok", result);
            }
            finally
            {
                ToolRegistry.Unregister(toolName);
            }
        }

        [Test]
        public void ManualTool_HandlerThrowsException_ReturnsManualToolFailedError()
        {
            var toolName = "test_throws_" + Guid.NewGuid().ToString("N");
            var definition = new ToolDefinition
            {
                name = toolName,
                description = "Tool that throws",
                parameters = new ToolParametersDef()
            };

            ToolRegistry.Register(toolName, definition,
                parameters => throw new InvalidOperationException("boom"));

            try
            {
                // A warning: Error Pause would stop the game on a failure the client already has.
                LogAssert.Expect(LogType.Warning, $"[KitWright] Manual tool '{toolName}' failed: boom");

                var invoker = new FunctionInvoker();
                var result = invoker.Invoke(new FunctionCall
                {
                    FunctionName = toolName,
                    Parameters = new Dictionary<string, string>()
                });

                StringAssert.Contains("\"success\":false", result);
                StringAssert.Contains("\"code\":\"MANUAL_TOOL_FAILED\"", result);
                StringAssert.Contains("boom", result);
            }
            finally
            {
                ToolRegistry.Unregister(toolName);
            }
        }

        // ------------------------------------------------------------------
        //  4. Tool returning object (via Response.Success) → serialized JSON
        // ------------------------------------------------------------------

        [Test]
        public void Invoke_GetHierarchy_DefaultParams_ReturnsSuccessEnvelope()
        {
            // get_hierarchy returns a string that gets wrapped via WrapLegacyStringResult
            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(new FunctionCall
            {
                FunctionName = "get_hierarchy"
            });

            StringAssert.Contains("\"success\":true", result);
            StringAssert.Contains("\"message\":", result);
        }

        // ------------------------------------------------------------------
        //  5. WrapLegacyStringResult edge cases
        // ------------------------------------------------------------------

        [Test]
        public void WrapLegacyStringResult_NullInput_ReturnsSuccessOK()
        {
            var result = FunctionInvoker.WrapLegacyStringResult(null);

            StringAssert.Contains("\"success\":true", result);
            StringAssert.Contains("OK", result);
        }

        [Test]
        public void WrapLegacyStringResult_PlainString_WrapsInSuccessEnvelope()
        {
            var result = FunctionInvoker.WrapLegacyStringResult("Hello World");

            StringAssert.Contains("\"success\":true", result);
            StringAssert.Contains("Hello World", result);
        }

        [Test]
        public void WrapLegacyStringResult_DataUri_PassesThroughUnchanged()
        {
            const string dataUri = "data:image/png;base64,iVBOR==";
            var result = FunctionInvoker.WrapLegacyStringResult(dataUri);

            Assert.AreEqual(dataUri, result);
        }

        [Test]
        public void WrapLegacyStringResult_ExistingSuccessEnvelope_PassesThroughUnchanged()
        {
            const string envelope = "{\"success\":true,\"message\":\"already wrapped\"}";
            var result = FunctionInvoker.WrapLegacyStringResult(envelope);

            Assert.AreEqual(envelope, result);
        }

        [Test]
        public void WrapLegacyStringResult_ExistingErrorEnvelope_PassesThroughUnchanged()
        {
            const string errorEnvelope = "{\"success\":false,\"code\":\"SOME_ERROR\",\"error\":\"SOME_ERROR\"}";
            var result = FunctionInvoker.WrapLegacyStringResult(errorEnvelope);

            Assert.AreEqual(errorEnvelope, result);
        }

        [Test]
        public void WrapLegacyStringResult_JsonWithoutSuccessField_WrapsInEnvelope()
        {
            const string json = "{\"count\":42,\"items\":[]}";
            var result = FunctionInvoker.WrapLegacyStringResult(json);

            StringAssert.Contains("\"success\":true", result);
            StringAssert.Contains(json, result);
        }

        [Test]
        public void WrapLegacyStringResult_EmptyString_WrapsInSuccessEnvelope()
        {
            var result = FunctionInvoker.WrapLegacyStringResult("");

            StringAssert.Contains("\"success\":true", result);
        }

        // ------------------------------------------------------------------
        //  6. ToolResultFormatter integration
        // ------------------------------------------------------------------

        [Test]
        public void ToolResultFormatter_ErrorWithData_ContainsCodeAndData()
        {
            var result = ToolResultFormatter.Error("TEST_CODE", new { detail = "value" });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"TEST_CODE\"", result);
            StringAssert.Contains("\"detail\":\"value\"", result);
        }

        [Test]
        public void ToolResultFormatter_ErrorMessage_ContainsCodeAndMessage()
        {
            var result = ToolResultFormatter.ErrorMessage("MY_CODE", "my message");

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"MY_CODE\"", result);
            StringAssert.Contains("my message", result);
        }

        [Test]
        public void ToolResultFormatter_IsError_ReturnsFalseForNullOrEmpty()
        {
            Assert.IsFalse(ToolResultFormatter.IsError(null));
            Assert.IsFalse(ToolResultFormatter.IsError(""));
        }

        [Test]
        public void ToolResultFormatter_IsError_ReturnsFalseForMalformedJson()
        {
            Assert.IsFalse(ToolResultFormatter.IsError("not json at all"));
            Assert.IsFalse(ToolResultFormatter.IsError("{broken json"));
        }

        // ------------------------------------------------------------------
        //  7. Manual tool registration edge cases
        // ------------------------------------------------------------------

        [Test]
        public void ManualTool_RegisterWithNullParams_ReturnsSuccess()
        {
            var toolName = "test_null_params_" + Guid.NewGuid().ToString("N");
            var definition = new ToolDefinition
            {
                name = toolName,
                description = "Tool with null parameters def"
                // parameters intentionally null
            };

            ToolRegistry.Register(toolName, definition, parameters => "null-params-ok");

            try
            {
                var invoker = new FunctionInvoker();
                var result = invoker.Invoke(new FunctionCall
                {
                    FunctionName = toolName,
                    Parameters = new Dictionary<string, string>()
                });

                StringAssert.Contains("\"success\":true", result);
                StringAssert.Contains("null-params-ok", result);
            }
            finally
            {
                ToolRegistry.Unregister(toolName);
            }
        }

        [Test]
        public void ManualTool_UnregisterThenInvoke_ReturnsUnknownFunction()
        {
            var toolName = "test_unregister_" + Guid.NewGuid().ToString("N");
            var definition = new ToolDefinition
            {
                name = toolName,
                description = "Tool to unregister"
            };

            ToolRegistry.Register(toolName, definition, _ => "ok");
            ToolRegistry.Unregister(toolName);

            var invoker = new FunctionInvoker();
            var result = invoker.Invoke(new FunctionCall { FunctionName = toolName });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"UNKNOWN_FUNCTION\"", result);
        }

        [Test]
        public void ToolRegistry_RegisterNullName_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() =>
                ToolRegistry.Register(null, new ToolDefinition(), _ => "ok"));
        }

        [Test]
        public void ToolRegistry_RegisterNullDefinition_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() =>
                ToolRegistry.Register("some_tool", null, _ => "ok"));
        }

        [Test]
        public void ToolRegistry_RegisterNullHandler_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() =>
                ToolRegistry.Register("some_tool", new ToolDefinition(), null));
        }

        // A comma-decimal locale formatting 1.5 as "1,5" survives the round trip only because both
        // ends speak invariant: the parser reads that comma as a group separator, so 1.5 lands as 15.
        [Test]
        public void ConvertArgumentToString_CommaDecimalLocale_RoundTripsThroughInvoker()
        {
            var previous = System.Threading.Thread.CurrentThread.CurrentCulture;
            try
            {
                System.Threading.Thread.CurrentThread.CurrentCulture =
                    new System.Globalization.CultureInfo("de-DE");

                var formatted = MCP.Server.MCPExecutionBridge.ConvertArgumentToString(1.5d);

                Assert.AreEqual("1.5", formatted);
                Assert.AreEqual(1.5f,
                    float.Parse(formatted, System.Globalization.CultureInfo.InvariantCulture),
                    0.0001f);
            }
            finally
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = previous;
            }
        }

        // Broker mode used to run one call at a time, so nothing could interleave with a mutating
        // tool that awaits - batch_execute collapsing its undo group, say. Serving calls side by side
        // keeps that for everything not marked [ReadOnlyTool], and only for that.
        [UnityTest]
        public IEnumerator MutatingToolsRunOneAtATimeWhileReadOnlyToolsDoNotWait()
        {
            const string writeProbe = "tool_gate_write_probe";
            const string readProbe = "tool_gate_read_probe";
            var tempRoot = Path.Combine(Path.GetTempPath(), "kitwright-bridge-" + Guid.NewGuid().ToString("N"));
            var threadHelper = new EditorThreadHelper();
            ToolGateProbeProvider.Finish = new TaskCompletionSource<bool>();
            ToolGateProbeProvider.WritesStarted = 0;
            ToolGateProbeProvider.ReadsStarted = 0;

            try
            {
                // The ambient scan leaves test assemblies out, so the probes are scanned deliberately.
                ToolRegistry.ScanAssemblies(new[] { typeof(ToolRegistry).Assembly, typeof(ToolGateProbeProvider).Assembly });
                var bridge = new MCP.Server.MCPExecutionBridge(
                    threadHelper, new SettingsController(tempRoot), new StateController(), new FunctionInvoker(), null);
                var noArgs = new Dictionary<string, object>();

                var first = bridge.ExecuteToolAsync(writeProbe, noArgs, CancellationToken.None);
                var second = bridge.ExecuteToolAsync(writeProbe, noArgs, CancellationToken.None);
                var read = bridge.ExecuteToolAsync(readProbe, noArgs, CancellationToken.None);

                Assert.AreEqual(1, ToolGateProbeProvider.WritesStarted,
                    "a second mutating call started while the first was still awaiting");
                Assert.AreEqual(1, ToolGateProbeProvider.ReadsStarted,
                    "a read-only call queued behind a mutating one");

                ToolGateProbeProvider.Finish.SetResult(true);
                var all = Task.WhenAll(first, second, read);
                var startedAt = Time.realtimeSinceStartup;
                while (!all.IsCompleted && Time.realtimeSinceStartup - startedAt < 5f)
                    yield return null;

                Assert.IsTrue(all.IsCompleted, "the waiting mutating call never ran after the first one finished");
                Assert.AreEqual(2, ToolGateProbeProvider.WritesStarted);
                StringAssert.Contains("write done", second.Result);
                StringAssert.Contains("read done", read.Result);
            }
            finally
            {
                ToolGateProbeProvider.Finish.TrySetResult(true);
                threadHelper.Dispose();
                ToolRegistry.ScanAssemblies();
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        // What a reload leaves for the next domain to run: the call that still waits for its turn, and only that one.
        [UnityTest]
        public IEnumerator AMutatingCallCountsAsNotStartedOnlyUntilItStarts()
        {
            const string writeProbe = "tool_gate_write_probe";
            const string runningKey = "kw-test|1", waitingKey = "kw-test|2";
            var tempRoot = Path.Combine(Path.GetTempPath(), "kitwright-bridge-" + Guid.NewGuid().ToString("N"));
            var threadHelper = new EditorThreadHelper();
            ToolGateProbeProvider.Finish = new TaskCompletionSource<bool>();
            var runningCall = new CancellationTokenSource();
            var waitingCall = new CancellationTokenSource();
            var registrations = new[]
            {
                MCP.Server.RequestCancellation.Register("kw-test", 1L, runningCall, runningCall.Token, runningCall.Token),
                MCP.Server.RequestCancellation.Register("kw-test", 2L, waitingCall, waitingCall.Token, waitingCall.Token)
            };

            try
            {
                ToolRegistry.ScanAssemblies(new[] { typeof(ToolRegistry).Assembly, typeof(ToolGateProbeProvider).Assembly });
                var bridge = new MCP.Server.MCPExecutionBridge(
                    threadHelper, new SettingsController(tempRoot), new StateController(), new FunctionInvoker(), null);
                var noArgs = new Dictionary<string, object>();
                DomainReloadHandler.SetWaiting(runningKey, true);
                DomainReloadHandler.SetWaiting(waitingKey, true);

                var first = bridge.ExecuteToolAsync(writeProbe, noArgs, runningCall.Token, runningKey);
                var second = bridge.ExecuteToolAsync(writeProbe, noArgs, waitingCall.Token, waitingKey);

                Assert.That(MCP.Server.RequestCancellation.KeysNotStarted(), Does.Not.Contain(runningKey));
                Assert.That(MCP.Server.RequestCancellation.KeysNotStarted(), Does.Contain(waitingKey));
                Assert.IsFalse(DomainReloadHandler.IsWaiting(runningKey), "the mark an earlier reload left goes once the call starts");
                Assert.IsTrue(DomainReloadHandler.IsWaiting(waitingKey), "and stays until then");

                ToolGateProbeProvider.Finish.SetResult(true);
                var all = Task.WhenAll(first, second);
                var startedAt = Time.realtimeSinceStartup;
                while (!all.IsCompleted && Time.realtimeSinceStartup - startedAt < 5f)
                    yield return null;

                Assert.IsTrue(all.IsCompleted);
                Assert.That(MCP.Server.RequestCancellation.KeysNotStarted(), Does.Not.Contain(waitingKey),
                    "it has run, so a redelivery must not run it again");
                Assert.IsFalse(DomainReloadHandler.IsWaiting(waitingKey));
            }
            finally
            {
                ToolGateProbeProvider.Finish.TrySetResult(true);
                DomainReloadHandler.SetWaiting(runningKey, false);
                DomainReloadHandler.SetWaiting(waitingKey, false);
                foreach (var registration in registrations)
                    registration.Dispose();
                threadHelper.Dispose();
                ToolRegistry.ScanAssemblies();
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        // The choice persists, so the hint names the smallest list that has the tool, and no list that lacks it.
        [Test]
        public void NotExposedHint_NamesTheSmallestProfileThatHasTheTool()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "kitwright-hint-" + Guid.NewGuid().ToString("N"));
            try
            {
                var settings = new SettingsController(tempRoot);
                settings.MCPToolExportProfile = "minimal";

                StringAssert.Contains("set_tool_profile 'core'",
                    MCP.Server.MCPExecutionBridge.NotExposedHint(settings, "create_game_object"));
                StringAssert.Contains("switch back to 'minimal'",
                    MCP.Server.MCPExecutionBridge.NotExposedHint(settings, "create_game_object"));
                StringAssert.Contains("set_tool_profile 'extended'",
                    MCP.Server.MCPExecutionBridge.NotExposedHint(settings, "get_execute_code_history"));

                settings.SetProfileTools("full", new[] { "set_tool_profile" });
                settings.MCPToolExportProfile = "full";

                StringAssert.DoesNotContain("set_tool_profile 'full'",
                    MCP.Server.MCPExecutionBridge.NotExposedHint(settings, "delete_asset"));
                StringAssert.Contains("set_tool_profile 'extended'",
                    MCP.Server.MCPExecutionBridge.NotExposedHint(settings, "delete_asset"));
                settings.SetProfileTools("core", new[] { "set_tool_profile" });
                settings.SetProfileTools("extended", new[] { "set_tool_profile" });
                StringAssert.Contains("Tool Exposure",
                    MCP.Server.MCPExecutionBridge.NotExposedHint(settings, "delete_asset"));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [UnityTest]
        public IEnumerator ACallCancelledWhileQueuedNeverRunsAndLogsNoError()
        {
            const string writeProbe = "tool_gate_write_probe";
            var tempRoot = Path.Combine(Path.GetTempPath(), "kitwright-bridge-" + Guid.NewGuid().ToString("N"));
            var threadHelper = new EditorThreadHelper();
            var resourceProvider = new MCP.Server.MCPResourceProvider(null, null);
            var cancel = new CancellationTokenSource();
            ToolGateProbeProvider.Finish = new TaskCompletionSource<bool>();
            ToolGateProbeProvider.WritesStarted = 0;

            try
            {
                ToolRegistry.ScanAssemblies(new[] { typeof(ToolRegistry).Assembly, typeof(ToolGateProbeProvider).Assembly });
                var settings = new SettingsController(tempRoot);
                var bridge = new MCP.Server.MCPExecutionBridge(
                    threadHelper, settings, new StateController(), new FunctionInvoker(), null);
                var handler = new MCP.Server.MCPRequestHandler(new MCP.Server.MCPToolExporter(settings), bridge,
                    resourceProvider, new MCP.Server.MCPPromptProvider("Test", tempRoot), "Test", "0.0.0", "pin");

                var first = bridge.ExecuteToolAsync(writeProbe, new Dictionary<string, object>(), CancellationToken.None);
                var queued = handler.HandleRequestAsync(new MCP.Server.MCPRequest
                {
                    JsonRpc = "2.0",
                    Id = 2,
                    Method = "tools/call",
                    Params = new Dictionary<string, object> { ["name"] = writeProbe }
                }, cancel.Token);
                cancel.Cancel();

                var startedAt = Time.realtimeSinceStartup;
                while (!queued.IsCompleted && Time.realtimeSinceStartup - startedAt < 5f)
                    yield return null;

                Assert.IsTrue(queued.IsCompleted, "the cancelled call never answered");
                Assert.AreEqual(-32800, queued.Result.Error.Code);

                ToolGateProbeProvider.Finish.SetResult(true);
                while (!first.IsCompleted && Time.realtimeSinceStartup - startedAt < 10f)
                    yield return null;

                Assert.AreEqual(1, ToolGateProbeProvider.WritesStarted, "the cancelled call ran");
            }
            finally
            {
                ToolGateProbeProvider.Finish.TrySetResult(true);
                cancel.Dispose();
                resourceProvider.Dispose();
                threadHelper.Dispose();
                ToolRegistry.ScanAssemblies();
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        // What a foreground wait is waiting for is usually brought about by a changing call sent after it.
        [UnityTest]
        public IEnumerator AForegroundWaitDoesNotHoldBackTheCallThatWouldSatisfyIt()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "kitwright-bridge-" + Guid.NewGuid().ToString("N"));
            var threadHelper = new EditorThreadHelper();
            ToolGateProbeProvider.Finish = new TaskCompletionSource<bool>();
            ToolGateProbeProvider.Finish.SetResult(true);
            ToolGateProbeProvider.WritesStarted = 0;

            try
            {
                ToolRegistry.ScanAssemblies(new[] { typeof(ToolRegistry).Assembly, typeof(ToolGateProbeProvider).Assembly });
                // wait_for is outside the default core profile.
                var settings = new SettingsController(tempRoot) { MCPToolExportProfile = "full" };
                var bridge = new MCP.Server.MCPExecutionBridge(
                    threadHelper, settings, new StateController(), new FunctionInvoker(), null);

                var wait = bridge.ExecuteToolAsync("wait_for", new Dictionary<string, object>
                {
                    ["member"] = "KitWright.Editor.Tests.ToolGateProbeProvider.HasWritten",
                    ["value"] = "true",
                    ["timeout_seconds"] = 5
                }, CancellationToken.None);
                var write = bridge.ExecuteToolAsync("tool_gate_write_probe", new Dictionary<string, object>(), CancellationToken.None);

                var all = Task.WhenAll(wait, write);
                var startedAt = Time.realtimeSinceStartup;
                while (!all.IsCompleted && Time.realtimeSinceStartup - startedAt < 15f)
                    yield return null;

                Assert.IsTrue(all.IsCompleted);
                StringAssert.Contains("met the condition", wait.Result);
            }
            finally
            {
                threadHelper.Dispose();
                ToolRegistry.ScanAssemblies();
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Test]
        public void NumbersInResultsDoNotFollowACommaDecimalCulture()
        {
            var thread = System.Threading.Thread.CurrentThread;
            var previous = thread.CurrentCulture;
            try
            {
                thread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

                Assert.AreEqual("1.5 12,345", MCP.Server.MCPExecutionBridge.InInvariantCulture(
                    () => $"{1.5f:F1} {12345:N0}"));
                Assert.AreEqual("de-DE", thread.CurrentCulture.Name, "the user's culture comes back");
                Assert.AreEqual("1.5", KitWright.Editor.Tools.Builtins.ScriptExecutionFunctions.DescribeReturnValue(1.5f));
            }
            finally
            {
                thread.CurrentCulture = previous;
            }
        }

        [Test]
        public void AnUnknownToolNameIsAnsweredWithTheOneItMostLikelyMeant()
        {
            var names = new[] { "get_console_logs", "clear_console", "get_hierarchy", "probe_episode_stop", "probe_episode_start" };

            Assert.AreEqual("get_console_logs", MCP.Server.MCPExecutionBridge.SuggestTool("get_console_log", names));
            Assert.AreEqual("get_console_logs", MCP.Server.MCPExecutionBridge.SuggestTool("get_logs", names));
            Assert.AreEqual("probe_episode_stop", MCP.Server.MCPExecutionBridge.SuggestTool("episode_stop", names));
            Assert.AreEqual("get_hierarchy", MCP.Server.MCPExecutionBridge.SuggestTool("get_hierachy", names));
            Assert.IsNull(MCP.Server.MCPExecutionBridge.SuggestTool("build_player_now", names));

            var error = MCP.Server.MCPExecutionBridge.UnknownToolError("get_console_log");
            StringAssert.Contains("\"did_you_mean\":\"get_console_logs\"", error);
            StringAssert.Contains("tools/list", error);
        }

        // The default numeric format keeps 15 significant digits, so a double the client sent in full
        // came back rounded - a silent edit of the caller's own value.
        [Test]
        public void ConvertArgumentToString_ADoubleNeedingEveryDigit_SurvivesTheRoundTrip()
        {
            const double precise = 0.1d + 0.2d;

            var formatted = MCP.Server.MCPExecutionBridge.ConvertArgumentToString(precise);

            Assert.AreEqual(precise,
                double.Parse(formatted, System.Globalization.CultureInfo.InvariantCulture),
                "the value handed to the tool must be the value the client sent");
        }
    }
}
