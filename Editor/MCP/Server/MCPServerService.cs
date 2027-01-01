// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP;
using KitWright.Editor.Services;
using KitWright.Editor.Settings;
using KitWright.Editor.State;
using KitWright.Editor.Threading;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    /// <summary>
    /// Main MCP server service singleton.
    /// Manages server lifecycle, coordinates transport, handler, exporter, and bridge.
    /// </summary>
    internal class MCPServerService : IDisposable
    {
        // The effective ceiling for one tool call: high enough to honour the longest timeout a tool
        // advertises and can reach (CompilationFunctions' 120s cap), still under the transport's own
        // 180s give-up (HttpMCPTransport) and the broker's 300s, so our error wins and names the cause.
        internal const int ToolCallTimeoutMs = 170_000;

        private readonly SettingsController _settings;
        private readonly EditorThreadHelper _threadHelper;
        private readonly StateController _stateController;
        private readonly EditorContextBuilder _contextBuilder;
        private readonly CompilationService _compilationService;
        private readonly FunctionInvoker _invoker;
        private readonly object _lifecycleLock = new object();

        private IMCPTransport _transport;
        private MCPRequestHandler _requestHandler;
        private MCPResourceProvider _resourceProvider;
        private Task<bool> _startTask;
        private Task _publishing;
        private CancellationTokenSource _startCts;
        private int _lifecycleVersion;
        private bool _isRunning;
        private bool _disposed;
        private bool _recoveryChecked;
        private bool _restartScheduled;
        private bool _restartInProgress;
        private string _toolExposureSetting;
        private string _transportSetting;
        // Reconnect hint for the next start only, set by the post-reload restart.
        internal static int PreferredStartupPort;

        public bool IsRunning
        {
            get
            {
                lock (_lifecycleLock)
                {
                    return _isRunning;
                }
            }
        }
        public bool IsAttachedToExistingTransport
        {
            get
            {
                lock (_lifecycleLock)
                {
                    return _transport?.IsAttachedToExistingServer == true;
                }
            }
        }
        /// <summary>
        /// True while a start or a settings-driven restart is in flight; still reports
        /// <see cref="IsRunning"/> until the restart reaches StopAsync. The scheduled flag is the
        /// only one set synchronously with the settings write -- the others land a frame later.
        /// </summary>
        public bool IsTransitioning
        {
            get
            {
                lock (_lifecycleLock)
                {
                    return _startTask != null || _restartInProgress || _restartScheduled;
                }
            }
        }
        public int Port { get; private set; }
        public MCPInteractionLog InteractionLog { get; }

        public MCPServerService(
            SettingsController settings,
            EditorThreadHelper threadHelper,
            StateController stateController,
            EditorContextBuilder contextBuilder,
            CompilationService compilationService,
            FunctionInvoker invoker)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _threadHelper = threadHelper ?? throw new ArgumentNullException(nameof(threadHelper));
            _stateController = stateController ?? throw new ArgumentNullException(nameof(stateController));
            _contextBuilder = contextBuilder;
            _compilationService = compilationService ?? throw new ArgumentNullException(nameof(compilationService));
            _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));

            Port = _settings.MCPServerPort;
            _toolExposureSetting = BuildToolExposureSetting();
            _transportSetting = BuildTransportSetting();
            InteractionLog = new MCPInteractionLog(_settings.ActivityLogCapacity);
            AssemblyReloadEvents.beforeAssemblyReload += InteractionLog.PersistForReload;
            _settings.OnSettingsChanged += () => InteractionLog?.SetCapacity(_settings.ActivityLogCapacity);
            _settings.OnSettingsChanged += HandleSettingsChanged;
            DomainReloadHandler.Register(_stateController);
        }

        public Task<bool> StartAsync(CancellationToken ct = default)
        {
            if (Application.isBatchMode)
            {
                Debug.LogWarning("[KitWright MCP Server] Skipping server start in Unity batch mode process.");
                return Task.FromResult(false);
            }

            bool cleanupStaleState;
            lock (_lifecycleLock)
            {
                if (TryFastPathStart(out var beforeCleanup))
                    return beforeCleanup;

                cleanupStaleState = _isRunning || _transport != null || _requestHandler != null || _resourceProvider != null;
            }

            if (cleanupStaleState)
            {
                Debug.LogWarning("[KitWright MCP Server] Server lifecycle state was stale; cleaning up before restart.");
                StopSync();
            }

            lock (_lifecycleLock)
            {
                // Re-checked because StopSync above runs with the lock released.
                if (TryFastPathStart(out var afterCleanup))
                    return afterCleanup;

                _lifecycleVersion++;
                _startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var startCts = _startCts;
                var startTask = StartCoreAsync(_lifecycleVersion, startCts);
                _startTask = startTask;
                _ = startTask.ContinueWith(
                    _ => ClearCompletedStartTask(startTask, startCts),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return startTask;
            }
        }

        private async Task<bool> StartCoreAsync(int lifecycleVersion, CancellationTokenSource startCts)
        {
            IMCPTransport transport = null;
            MCPResourceProvider resourceProvider = null;
            var assigned = false;
            try
            {
                // The type scan and the schemas the notifier below hashes, built while the editor thread is elsewhere:
                // after a reload the await for the broker returns only at the first tick, most of a second later.
                var warmExporter = new MCPToolExporter(_settings);
                _ = Task.Run(warmExporter.Warm);

                // Sweep a listener a hot patch leaked before probing, or the probe reads our own
                // orphan as "in use by another process" and falls forward to base+1 for nothing.
                if (HttpMCPTransport.IsOrphanReclaimArmed())
                    HttpMCPTransport.CloseActiveListener();

                var startupPort = ResolveStartupPort(SelectStartupBasePort(_settings.MCPServerPort));
                var toolExposureSetting = BuildToolExposureSetting();
                PluginDebugLogger.Log("[KitWright MCP Server] Starting server...");

                var projectName = Application.productName;
                var serverName = "KitWright MCP Server - " + projectName;
                var projectIdentity = ProjectIdentity.FromProjectPath(ApplicationPaths.ProjectRoot);
                transport = await CreateTransportAsync(startupPort, projectIdentity);
                var toolExporter = new MCPToolExporter(_settings);
                MCPToolListChangeNotifier.CheckForChanges(toolExporter);
                var executionBridge = new MCPExecutionBridge(_threadHelper, _settings, _stateController, _invoker, InteractionLog);
                resourceProvider = new MCPResourceProvider(_contextBuilder, InteractionLog);
                var promptProvider = new MCPPromptProvider(Application.productName, ApplicationPaths.ProjectRoot);
                var requestHandler = new MCPRequestHandler(
                    toolExporter,
                    executionBridge,
                    resourceProvider,
                    promptProvider,
                    serverName,
                    PackageVersion.Current,
                    projectIdentity);

                transport.OnRequestReceived += HandleRequestReceived;

                lock (_lifecycleLock)
                {
                    if (!_disposed && lifecycleVersion == _lifecycleVersion)
                    {
                        Port = startupPort;
                        _toolExposureSetting = toolExposureSetting;
                        _transportSetting = BuildTransportSetting();
                        _transport = transport;
                        _resourceProvider = resourceProvider;
                        _requestHandler = requestHandler;
                        assigned = true;
                    }
                }

                if (!assigned)
                {
                    DisposeTransportState(transport, resourceProvider);
                    return false;
                }

                var started = await transport.StartAsync(startCts.Token);
                if (started)
                {
                    var shouldDisposeStartedTransport = false;
                    lock (_lifecycleLock)
                    {
                        if (_disposed || lifecycleVersion != _lifecycleVersion || !ReferenceEquals(_transport, transport))
                            shouldDisposeStartedTransport = true;
                        else
                            _isRunning = true;
                    }

                    if (shouldDisposeStartedTransport)
                    {
                        CleanupServerState(transport);
                        return false;
                    }

                    if (transport.IsAttachedToExistingServer)
                    {
                        PluginDebugLogger.Log($"[KitWright] MCP Server attached to existing listener on http://127.0.0.1:{Port}/");
                    }
                    else
                    {
                        PluginDebugLogger.Log($"[KitWright] MCP Server started on http://127.0.0.1:{Port}/ If this tool saves you time, please consider giving it a Star on GitHub: https://github.com/kitwright/unity-mcp");
                    }
                    PowerThrottling.OptOut();
                    PowerThrottling.OptOutCompilerRunner();
                    // Off the editor thread: the domain's first Newtonsoft serialization is compiled here, ~80 ms.
                    var port = Port;
                    var projectRoot = ApplicationPaths.ProjectRoot;
                    _publishing = Task.Run(() => MCPInstanceRegistry.Publish(port, projectRoot, projectName, projectIdentity));
                    MCPClientConfigAutoRewrite.Schedule(Port);
                    ExternalSyncRecoveryTracker.TryCompletePendingRecovery();
                    CheckForInterruptedExecution();
                    // The type index, which the domain's first component call would wait ~230 ms for. Only now: built
                    // during the reload it holds Mono's loader lock and makes the reload that much longer.
                    _ = Task.Run(ReflectionFunctions.WarmIndex);
                    return true;
                }

                CleanupServerState(transport);
                Debug.LogError("[KitWright MCP Server] Failed to start transport");
                return false;
            }
            catch (OperationCanceledException)
            {
                if (assigned)
                    CleanupServerState(transport);
                else
                    DisposeTransportState(transport, resourceProvider);
                return false;
            }
            catch (Exception ex)
            {
                if (assigned)
                    CleanupServerState(transport);
                else
                    DisposeTransportState(transport, resourceProvider);
                Debug.LogError($"[KitWright MCP Server] Failed to start: {ex.Message}\n{ex.StackTrace}");
                return false;
            }
        }

        /// <summary>Caller must hold <see cref="_lifecycleLock"/>. True when the start is already
        /// settled and <paramref name="result"/> is what StartAsync should return.</summary>
        private bool TryFastPathStart(out Task<bool> result)
        {
            if (_disposed)
            {
                Debug.LogWarning("[KitWright MCP Server] Cannot start: service is disposed");
                result = Task.FromResult(false);
                return true;
            }

            if (_isRunning && _transport?.IsRunning == true)
            {
                PluginDebugLogger.Log("[KitWright MCP Server] Server is already running");
                result = Task.FromResult(true);
                return true;
            }

            if (_startTask != null)
            {
                PluginDebugLogger.Log("[KitWright MCP Server] Server start is already in progress");
                result = _startTask;
                return true;
            }

            result = null;
            return false;
        }

        private void ClearCompletedStartTask(Task<bool> completedTask, CancellationTokenSource startCts)
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_startTask, completedTask))
                    _startTask = null;

                if (ReferenceEquals(_startCts, startCts))
                    _startCts = null;
            }

            startCts.Dispose();
        }

        public Task StopAsync()
        {
            StopSync();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Synchronously stop the server. Required during
        /// <c>AssemblyReloadEvents.beforeAssemblyReload</c> and from <see cref="Dispose"/>:
        /// Unity unloads the AppDomain immediately after these callbacks return and does not
        /// await fire-and-forget tasks, which would leave the transport bound to the port.
        /// </summary>
        public void StopSync()
        {
            CancellationTokenSource startCtsToCancel;
            lock (_lifecycleLock)
            {
                _lifecycleVersion++;
                startCtsToCancel = _startCts;
                _startCts = null;
                _startTask = null;
            }

            startCtsToCancel?.Cancel();

            if (!CleanupServerState())
                return;

            try
            {
                PluginDebugLogger.Log("[KitWright] MCP Server stopped");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Error stopping server: {ex.Message}");
            }
        }

        private bool CleanupServerState(IMCPTransport expectedTransport = null)
        {
            IMCPTransport transportToDispose;
            MCPResourceProvider resourceProviderToDispose;
            bool hadState;

            lock (_lifecycleLock)
            {
                if (expectedTransport != null &&
                    _transport != null &&
                    !ReferenceEquals(_transport, expectedTransport))
                {
                    return false;
                }

                transportToDispose = _transport ?? expectedTransport;
                resourceProviderToDispose = _resourceProvider;
                hadState = _isRunning || _transport != null || _requestHandler != null || _resourceProvider != null || expectedTransport != null;

                _transport = null;
                _requestHandler = null;
                _resourceProvider = null;
                _isRunning = false;
            }

            DisposeTransportState(transportToDispose, resourceProviderToDispose);

            // A publish still running would write the entry back after the remove.
            _publishing?.Wait();

            if (hadState)
                MCPInstanceRegistry.Remove(ApplicationPaths.ProjectRoot);

            return hadState;
        }

        private void DisposeTransportState(IMCPTransport transport, MCPResourceProvider resourceProvider)
        {
            if (transport != null)
            {
                transport.OnRequestReceived -= HandleRequestReceived;
                transport.Stop();
                transport.Dispose();
            }

            resourceProvider?.Dispose();
        }

        private async void HandleRequestReceived(MCPRequest request, Action<MCPResponse> sendResponse)
        {
            try
            {
                MCPRequestHandler requestHandler;
                lock (_lifecycleLock)
                {
                    requestHandler = _requestHandler;
                }

                if (requestHandler == null)
                {
                    sendResponse(new MCPResponse
                    {
                        Id = request?.Id,
                        Error = new MCPError { Code = -32000, Message = "MCP server is stopping or not ready." }
                    });
                    return;
                }

                // Metadata requests skip the editor thread so reconnect works while it's throttled.
                if (!RequiresEditorThread(request?.Method) || CallsOffEditorThreadTool(request))
                {
                    var metaResponse = await requestHandler.HandleRequestAsync(request, default);
                    sendResponse(metaResponse);
                    return;
                }

                using (var clientCts = new CancellationTokenSource())
                using (var ceilingCts = new CancellationTokenSource())
                using (var callCts = CancellationTokenSource.CreateLinkedTokenSource(clientCts.Token, ceilingCts.Token))
                using (RequestCancellation.Register(request?.SessionId, request?.Id, clientCts, callCts.Token, ceilingCts.Token,
                           request?.IsBrokerRedelivery == true))
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var editorThreadTask = _threadHelper.ExecuteAsyncOnEditorThreadAsync(
                        async () =>
                        {
                            var redeliveryResponse = await TryCreateBrokerRedeliveryResponseAsync(request);
                            if (redeliveryResponse != null)
                                return redeliveryResponse;

                            return await requestHandler.HandleRequestAsync(request, callCts.Token);
                        },
                        callCts.Token);

                    // This layer sits inside both transports, so a [LongRunningTool] budget only
                    // means anything if the ceiling here widens with it.
                    var ceilingMs = ToolRegistry.TimeoutSecondsForRequest(
                        request?.Method, request?.Params, ToolCallTimeoutMs / 1000) * 1000;

                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(clientCts.Token);
                    var completed = await Task.WhenAny(editorThreadTask, Task.Delay(ceilingMs, delayCts.Token));
                    delayCts.Cancel();
                    if (clientCts.IsCancellationRequested)
                    {
                        sendResponse(new MCPResponse
                        {
                            Id = request?.Id,
                            Error = new MCPError { Code = -32800, Message = CancelledMessage }
                        });

                        // The call may still be running: it keeps the mutation gate until it ends or the
                        // ceiling passes, so the client's next edit cannot land inside a batch's rollback.
                        await ExpireCeilingAsync(ceilingCts, ceilingMs - (int)clock.ElapsedMilliseconds);
                        return;
                    }

                    if (completed != editorThreadTask)
                    {
                        // Cancelling drops a work item still waiting in the queue; one already mid-flight
                        // keeps running (a sync method.Invoke can't be aborted), but the client stops
                        // hanging on a request that will never return in time.
                        // Claimed before the cancel, which frees the gate and would let a waiting call start.
                        var started = MayHaveStarted(request, callCts.Token);
                        ceilingCts.Cancel();
                        sendResponse(new MCPResponse
                        {
                            Id = request?.Id,
                            Error = new MCPError { Code = -32001, Message = ToolTimeoutMessage(GetToolName(request), ceilingMs,
                                MCPToolExportPolicy.IsToolAllowed("get_execute_code_history", _settings, out _), started) }
                        });
                        return;
                    }

                    // A domain reload cancels every queued editor-thread item. Reading .Result
                    // then throws, and the generic catch below turns a routine reload into
                    // "-32603 Internal error: A task was canceled" -- which reads like a crash
                    // and says nothing about whether the tool ran.
                    if (editorThreadTask.IsCanceled)
                    {
                        sendResponse(new MCPResponse
                        {
                            Id = request?.Id,
                            Error = new MCPError
                            {
                                Code = -32001,
                                Message = "Tool call was interrupted by a domain reload and was not re-run automatically. " +
                                          "Call get_reload_recovery_status for the outcome."
                            }
                        });
                        return;
                    }

                    var notPumping = EditorNotPumpingResponse(request, editorThreadTask, callCts.Token, ceilingCts);
                    if (notPumping != null)
                    {
                        sendResponse(notPumping);
                        // Still set only for a call that had already started.
                        if (!ceilingCts.IsCancellationRequested)
                            await ExpireCeilingAsync(ceilingCts, ceilingMs - (int)clock.ElapsedMilliseconds);
                        return;
                    }

                    sendResponse(editorThreadTask.Result);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright MCP Server] Error handling request: {ex.Message}");
                sendResponse(new MCPResponse
                {
                    Id = request?.Id,
                    Error = new MCPError { Code = -32603, Message = $"Internal error: {ex.Message}" }
                });
            }
        }

        // For a call answered early. Its task says nothing about the tool, which may still be running, so
        // only the clock frees its mutation gate; a tool that finished has dropped the registration.
        internal static async Task ExpireCeilingAsync(CancellationTokenSource ceiling, int leftMs)
        {
            if (leftMs > 0)
                await Task.Delay(leftMs);
            ceiling.Cancel();
        }

        internal const string CancelledMessage =
            "Request cancelled. A call still waiting did not run; one already running stops at its next loop check or batch " +
            "step, and what it did before that stays.";

        // A redelivered call may have run before the reload, so it is never reported as not run.
        internal static bool MayHaveStarted(MCPRequest request, CancellationToken token) =>
            request?.Method != "tools/call" || request.IsBrokerRedelivery || !RequestCancellation.TryAbandon(token);

        // A bare "timed out" read as "nothing happened", so agents ran the same work a second time
        // behind the first.
        internal static string ToolTimeoutMessage(string toolName, int ceilingMs, bool historyExposed = true, bool started = true)
        {
            if (!started)
                return $"Tool call timed out after {ceilingMs}ms while still waiting behind other work, so it did not run " +
                       "and will not. Call it again once that work has finished.";

            var message = $"Tool call timed out after {ceilingMs}ms. A call already running in the editor cannot be cancelled (execute_code and batch_execute stop at their next check) " +
                          "and may still finish, so check what it did before running it again.";

            return string.Equals(toolName, "execute_code", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(toolName, ToolRegistry.ReplayExecuteCodeToolName, StringComparison.OrdinalIgnoreCase)
                ? message + " For work that legitimately takes longer, pass timeout_seconds (up to " +
                  $"{ToolRegistry.MaxExecuteCodeTimeoutSeconds}); " +
                  (historyExposed
                      ? "get_execute_code_history shows whether it finished."
                      : "set_tool_profile 'extended' exposes get_execute_code_history, which shows whether it finished.")
                : message;
        }

        // The stall watchdog's verdict is an answer, not a crash: left to the generic catch it
        // reads "-32603 Internal error: One or more errors occurred" and logs an error.
        internal static MCPResponse EditorNotPumpingResponse(MCPRequest request, Task editorThreadTask,
            CancellationToken callToken = default, CancellationTokenSource ceiling = null)
        {
            if (editorThreadTask.Exception?.InnerException is not EditorNotPumpingException notPumping)
                return null;

            // A call waiting for the mutation gate has left the queue the watchdog drops from, so it
            // would still run once the dialog closes. One already running is left to finish.
            if (RequestCancellation.TryAbandon(callToken))
                ceiling?.Cancel();

            return new MCPResponse
            {
                Id = request?.Id,
                Error = new MCPError { Code = -32001, Message = notPumping.Message }
            };
        }

        // Only tools/call touches live scene/asset state; metadata requests skip the editor thread.
        private static bool RequiresEditorThread(string method)
        {
            return string.Equals(method, "tools/call", StringComparison.Ordinal)
                || string.Equals(method, "resources/read", StringComparison.Ordinal);
        }

        // Tools marked [OffEditorThread] exist to answer while a modal owns the editor loop, so
        // they must not be queued behind it.
        private static bool CallsOffEditorThreadTool(MCPRequest request)
        {
            if (!string.Equals(request?.Method, "tools/call", StringComparison.Ordinal))
                return false;

            if (request.Params == null || !request.Params.TryGetValue("name", out var name))
                return false;

            return ToolRegistry.RunsOffEditorThread(name as string);
        }

        private void HandleSettingsChanged()
        {
            if (_disposed) return;

            var toolExposureSetting = BuildToolExposureSetting();
            var transportSetting = BuildTransportSetting();
            var toolExposureChanged = !string.Equals(toolExposureSetting, _toolExposureSetting, StringComparison.Ordinal);
            var transportChanged = !string.Equals(transportSetting, _transportSetting, StringComparison.Ordinal);

            if (!_isRunning)
                return;

            if (transportChanged)
            {
                PluginDebugLogger.Log("[KitWright MCP Server] Server settings changed, restarting MCP transport...");
                _toolExposureSetting = toolExposureSetting;
                _transportSetting = transportSetting;
                ScheduleRestart();
                return;
            }

            // The exporter and the execution bridge read the profile live from settings, so a new
            // exposure only needs clients told to re-read tools/list - a restart would refuse
            // requests for a frame or two and drop the reply to set_tool_profile itself.
            if (toolExposureChanged)
            {
                _toolExposureSetting = toolExposureSetting;
                MCPToolListChangeNotifier.CheckForChanges(new MCPToolExporter(_settings));
            }
        }

        private const int PortFallbackRange = 10;

        // Reconnect hint for the next start only. Persisting a fallback port into settings
        // instead would ratchet the configured port upward on every reload that had to fall
        // forward, so the base port must stay whatever the user configured.
        internal static int SelectStartupBasePort(int configuredPort)
        {
            var preferred = PreferredStartupPort;
            PreferredStartupPort = 0;
            return preferred > 0 ? preferred : NormalizePort(configuredPort);
        }

        // Multi-editor support: when the configured port is held by another process
        // (another Unity editor's MCP server, or an orphaned listener from a previous
        // domain), fall forward to the next free port instead of failing to start.
        private int ResolveStartupPort(int basePort)
        {
            var port = PickStartupPort(basePort, NormalizePort(_settings.MCPServerPort),
                candidate => _settings.MCPBrokerModeEnabled && MCPBrokerProcessManager.HoldsPort(candidate),
                IsPortBindable);

            if (port != basePort)
            {
                Debug.LogWarning(
                    $"[KitWright MCP Server] Port {basePort} is in use by another process; " +
                    $"using port {port} instead. Update your MCP client configuration if needed.");
            }

            return port;
        }

        // basePort is the port last served, or the configured one. Our own broker holds a port as much as a free
        // one does, also after a fall-forward; once basePort is lost, the configured port gets the first try again.
        internal static int PickStartupPort(int basePort, int configuredPort,
            Func<int, bool> holdsOurBroker, Func<int, bool> bindable)
        {
            if (holdsOurBroker(basePort) || bindable(basePort))
                return basePort;

            for (var offset = 0; offset < PortFallbackRange; offset++)
            {
                var candidate = configuredPort + offset;
                if (holdsOurBroker(candidate) || bindable(candidate))
                    return candidate;
            }

            return basePort;
        }

        private static bool IsPortBindable(int port)
        {
            try
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                probe.Start();
                HttpMCPTransport.DisableHandleInheritance(probe.Server);
                probe.Stop();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task<IMCPTransport> CreateTransportAsync(int startupPort, string projectIdentity)
        {
            if (_settings.MCPBrokerModeEnabled)
            {
                var broker = await MCPBrokerProcessManager
                    .ConnectAsync(startupPort, _settings.MCPBrokerMonoPath)
                    .ConfigureAwait(true);

                if (broker != null)
                {
                    var transport = new MCPBrokerClientTransport(startupPort, broker.Token, ServerToken.Get());
                    transport.OnBrokerLost += () => _threadHelper.ExecuteOnEditorThreadAsync(() => RestartAfterLosingTheBroker(transport));
                    return transport;
                }

                Debug.LogWarning(
                    "[KitWright MCP Server] Broker mode requested but broker could not start (" +
                    (MCPBrokerProcessManager.LastError ?? "unknown error") +
                    "); falling back to in-process HTTP transport.");
            }
            else
            {
                MCPBrokerProcessManager.Stop();
            }

            return new HttpMCPTransport(startupPort, projectIdentity, ServerToken.Get());
        }

        private string BuildToolExposureSetting()
        {
            var parts = new List<string> { _settings.MCPToolExportProfile ?? string.Empty, _settings.MCPCompactSchemaEnabled ? "compact" : "full-schema" };
            foreach (var profile in MCPToolExportPolicy.AllProfiles)
            {
                var configured = _settings.IsProfileConfigured(profile);
                parts.Add($"{profile}={(configured ? "custom" : "default")}");
                parts.Add(string.Join(",", _settings.GetProfileTools(profile) ?? Array.Empty<string>()));
            }
            return string.Join("|", parts);
        }

        private string BuildTransportSetting()
        {
            // Carries the configured port, not the bound one: a fallback start leaves Port ahead
            // of the setting, and restarting on that difference would fire on every settings write.
            return string.Join("|",
                _settings.MCPBrokerModeEnabled ? "broker=on" : "broker=off",
                _settings.MCPBrokerMonoPath ?? string.Empty,
                _settings.MCPServerPort.ToString());
        }

        private static readonly TimeSpan RecompileRecoveryMaxWait = TimeSpan.FromSeconds(30);

        // The record a recompile leaves is written only once compiling ends, which can be after the
        // reload; answering before that would hand back the stub, or an older recompile's record.
        internal static async Task<MCPResponse> TryCreateBrokerRedeliveryResponseAsync(MCPRequest request, TimeSpan? maxWait = null)
        {
            if (request != null && request.IsBrokerRedelivery &&
                string.Equals(GetToolName(request), "request_recompile", StringComparison.OrdinalIgnoreCase))
            {
                await CompilationFunctions.WaitForHotReloadOutcomeAsync(
                    () => !CompilationFunctions.HasPendingExternalSync(), maxWait ?? RecompileRecoveryMaxWait);
            }

            return TryCreateBrokerRedeliveryResponse(request);
        }

        internal static MCPResponse TryCreateBrokerRedeliveryResponse(MCPRequest request)
        {
            if (request == null ||
                !request.IsBrokerRedelivery ||
                !string.Equals(request.Method, "tools/call", StringComparison.Ordinal))
            {
                return null;
            }

            var toolName = GetToolName(request);
            if (ToolRegistry.IsReplaySafe(toolName))
                return null;

            // It was still queued when the domain went: it changed nothing, and any record is another call's.
            // The bridge takes the mark off as it starts the call, so one more reload before that still runs it.
            if (DomainReloadHandler.IsWaiting(RequestCancellation.CallKey(request.SessionId, request.Id)))
                return null;

            var recovery = DomainReloadHandler.GetLastRecoveryInfo(false);
            string summary;
            bool isError;

            if (recovery != null &&
                (string.IsNullOrEmpty(toolName) ||
                 string.Equals(recovery.ToolName, toolName, StringComparison.OrdinalIgnoreCase)) &&
                (DateTime.Now - recovery.Timestamp).TotalMinutes <= 10 &&
                !(recovery.TimestampUtc < request.BrokerEnqueuedAtUtc))
            {
                summary = "The domain reload came before '" + recovery.ToolName + "' could answer; this is its recorded outcome (" +
                          recovery.Status + "):\n" + recovery.Summary;
                isError = !string.Equals(recovery.Status, MCPToolCallStatus.Success.ToString(), StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var method = string.IsNullOrEmpty(toolName) ? null : ToolRegistry.GetMethod(toolName);
                summary = DescribeInterruptedCall(toolName, method != null && !MCPExecutionBridge.MarksPendingFunction(method),
                    method != null && method.IsDefined(typeof(SimulatesInputAttribute), false));
                isError = true;
            }

            return new MCPResponse
            {
                Id = request.Id,
                Result = new Dictionary<string, object>
                {
                    ["content"] = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["type"] = "text",
                            ["text"] = summary
                        }
                    },
                    ["isError"] = isError
                }
            };
        }

        // A read-only call saves no pending marker, so the recovery status has nothing to say about it.
        internal static string DescribeInterruptedCall(string toolName, bool readOnly, bool simulatesInput = false)
        {
            var name = string.IsNullOrEmpty(toolName) ? "unknown" : toolName;
            if (simulatesInput)
            {
                return "Tool '" + name + "' was interrupted by Unity domain reload before it could answer and was not re-run " +
                       "automatically: the input may have reached the game, fully or in part. It left no recovery record: " +
                       "check the game, and send it again only if nothing happened.";
            }

            if (readOnly)
            {
                return "Tool '" + name + "' is read-only and was interrupted by Unity domain reload before it could send a response. " +
                       "It changed nothing and left no recovery record, so there is no need to call get_reload_recovery_status: just call it again.";
            }

            return "Tool '" + name + "' was interrupted by Unity domain reload before it could answer and was not re-run " +
                   "automatically: it may have run, fully or in part. Call get_reload_recovery_status or check its effect, " +
                   "and call it again only if that effect is missing.";
        }

        private static string GetToolName(MCPRequest request)
        {
            if (request?.Params == null)
                return string.Empty;

            return request.Params.TryGetValue("name", out var value) ? value?.ToString() ?? string.Empty : string.Empty;
        }


        private static int NormalizePort(int port)
        {
            return port > 0 && port <= 65535 ? port : 8765;
        }

        private bool RestartAfterLosingTheBroker(IMCPTransport lost)
        {
            lock (_lifecycleLock)
            {
                if (_disposed || !ReferenceEquals(_transport, lost))
                    return false;
            }

            Debug.LogWarning("[KitWright MCP Server] The broker process has gone, starting another one.");
            PreferredStartupPort = Port;
            ScheduleRestart();
            return true;
        }

        private void ScheduleRestart()
        {
            if (_disposed || _restartScheduled)
                return;

            _restartScheduled = true;
            EditorApplication.update -= RestartTransportAfterSettingsChange;
            EditorApplication.delayCall -= RestartTransportAfterSettingsChange;
            EditorApplication.delayCall += RestartTransportAfterSettingsChange;
            EditorApplication.update += RestartTransportAfterSettingsChange;
        }

        private async void RestartTransportAfterSettingsChange()
        {
            EditorApplication.update -= RestartTransportAfterSettingsChange;
            EditorApplication.delayCall -= RestartTransportAfterSettingsChange;
            _restartScheduled = false;

            if (_disposed)
                return;

            if (_restartInProgress)
            {
                ScheduleRestart();
                return;
            }

            _restartInProgress = true;
            try
            {
                await StopAsync();

                if (_disposed)
                    return;

                ScheduleStartAfterSettingsChange();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Failed while restarting after settings change: {ex.Message}");
                _restartInProgress = false;
            }
        }

        private void ScheduleStartAfterSettingsChange()
        {
            EditorApplication.update -= StartTransportAfterSettingsChange;
            EditorApplication.delayCall -= StartTransportAfterSettingsChange;
            EditorApplication.delayCall += StartTransportAfterSettingsChange;
            EditorApplication.update += StartTransportAfterSettingsChange;
        }

        private async void StartTransportAfterSettingsChange()
        {
            EditorApplication.update -= StartTransportAfterSettingsChange;
            EditorApplication.delayCall -= StartTransportAfterSettingsChange;

            try
            {
                if (!_disposed)
                {
                    HttpMCPTransport.ArmOrphanReclaim();
                    await StartAsync();
                }
            }
            finally
            {
                _restartInProgress = false;
                if (_restartScheduled && !_disposed)
                    EditorApplication.delayCall += RestartTransportAfterSettingsChange;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _settings.OnSettingsChanged -= HandleSettingsChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= InteractionLog.PersistForReload;
            StopSync();
            InteractionLog.PersistForReload();
        }

        private void CheckForInterruptedExecution()
        {
            if (_recoveryChecked)
                return;

            _recoveryChecked = true;

            var interrupted = DomainReloadHandler.ConsumeInterruptedState();
            if (interrupted == null)
                return;

            // A call that reported no progress: all that is known is that it started and never returned.
            var advice = interrupted.PendingFunction?.Progress == null
                ? " It had started and not returned, so it may be partly applied: check its effect before calling it again."
                : string.Empty;

            if (!DomainReloadHandler.CanAutoResume())
            {
                var summary = interrupted.GetDescription() + advice +
                              " Auto-recovery paused after too many consecutive recompilations.";
                PublishRecoverySummary(interrupted, summary, MCPToolCallStatus.Error);
                DomainReloadHandler.ResetResumeCounter();
                return;
            }

            DomainReloadHandler.RecordAutoResume();
            WaitForCompilationThen(() =>
            {
                _stateController.ClearState();

                var summary = interrupted.GetDescription();
                if (IsSyncExternalChanges(interrupted))
                {
                    var compilationSummary = BuildSyncExternalChangesRecoverySummary();
                    if (IsTransientNotCompiled(ExternalSyncRecoveryTracker.IsWaiting, compilationSummary.Summary))
                        return;

                    summary += "\n" + compilationSummary.Summary;
                    PublishRecoverySummary(interrupted, summary, compilationSummary.Status);
                    return;
                }

                summary += advice;
                PublishRecoverySummary(interrupted, summary, MCPToolCallStatus.Interrupted);
            });
        }

        private bool IsSyncExternalChanges(DomainReloadHandler.InterruptedState interrupted)
        {
            return string.Equals(
                interrupted?.PendingFunction?.FunctionName,
                "request_recompile",
                StringComparison.OrdinalIgnoreCase);
        }

        // While the tracker still waits for the compile it records the real outcome itself; a "not compiled" read
        // taken now is only the state before that compile and must not be stored or warned about.
        internal static bool IsTransientNotCompiled(bool trackerWaiting, string recoveredSummary) =>
            trackerWaiting && CompilationFunctions.IsNotCompiledOutcome(recoveredSummary);

        private (string Summary, MCPToolCallStatus Status) BuildSyncExternalChangesRecoverySummary()
        {
            return CompilationFunctions.DescribeRecoveredCompile(
                _compilationService.GetCompilationErrors(),
                CompilationFunctions.PendingScriptFileCount());
        }

        private void PublishRecoverySummary(
            DomainReloadHandler.InterruptedState interrupted,
            string summary,
            MCPToolCallStatus status)
        {
            var toolName = interrupted.PendingFunction?.FunctionName;
            if (string.IsNullOrEmpty(toolName))
                toolName = "domain_reload";

            if (!DomainReloadHandler.IsRecordedSince(
                    DomainReloadHandler.GetLastRecoveryInfo(false), toolName, interrupted.ReloadedAt))
                DomainReloadHandler.StoreRecoveryInfo(toolName, status.ToString(), summary);
            InteractionLog.Add(toolName, status, summary);

            if (status == MCPToolCallStatus.Success || status == MCPToolCallStatus.Interrupted)
                PluginDebugLogger.Log($"[KitWright MCP Server] Recovery completed for '{toolName}'. {summary}");
            else
                Debug.LogWarning($"[KitWright MCP Server] Recovery detected for '{toolName}'. {summary}");
        }

        // At once when nothing compiles: the redelivered call that needs the record is already on its way.
        internal static void WaitForCompilationThen(Action onReady)
        {
            void CheckCompilation()
            {
                if (CompilationService.IsActuallyCompiling)
                    return;

                EditorApplication.update -= CheckCompilation;
                onReady();
            }

            EditorApplication.update += CheckCompilation;
            CheckCompilation();
        }
    }
}
