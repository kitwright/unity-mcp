// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.Settings;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    internal sealed class MCPBrokerClientTransport : IMCPTransport
    {
        private const int PullTimeoutMs = 35000;
        private const int PushTimeoutMs = 30000;
        private const int AttachTimeoutMs = 1000;
        private const int DetachTimeoutMs = 750;
        private const int ReconnectBackoffMs = 500;
        // A field so a test need not wait it out.
        internal static int LostBrokerSeconds = 10;
        private const int RequestExecutionTimeoutSeconds = 300;
        private const int MaxConcurrentPushes = 8;

        // Same value as MaxBodyBytes in keepalive-broker.cs.txt: a bigger push is dropped there without an
        // answer, and the client then waits out the hold deadline for a reply that never comes.
        private const int BrokerMaxBodyBytes = 32 * 1024 * 1024;

        private readonly int _port;
        private readonly string _token;
        private readonly string _clientToken;
        private readonly string _sessionId;
        private readonly string _unityPid;
        private CancellationTokenSource _cts;
        private volatile bool _isRunning;

        // Every broker call blocks a thread pool thread inside a native socket wait. A cancellation
        // token cannot end that wait, and Mono cannot abort a thread parked in it -- the editor
        // then hangs in "Reloading Domain" until the socket times out on its own (35s for a pull,
        // 30s for a push). Closing the socket is the only thing that frees the thread, so Stop()
        // needs a handle on whatever is in flight.
        private readonly HashSet<TcpClient> _inFlight = new HashSet<TcpClient>();

        // Handlers run concurrently, and each push parks a thread pool thread in a blocking socket
        // write; the handlers themselves are not gated, or eight slow tools would bring the
        // head-of-line wait back.
        private readonly SemaphoreSlim _pushGate = new SemaphoreSlim(MaxConcurrentPushes);

        /// <summary>
        /// Set while <c>beforeAssemblyReload</c> is tearing the server down, so <see cref="Stop"/>
        /// skips its detach POST. That POST is synchronous on the editor thread, and the broker
        /// answers it under a global lock it also holds while writing to other clients, so a slow
        /// write there can park the editor thread until the detach times out. Nothing is lost by
        /// skipping it: the next domain's
        /// first pull carries a new session id, and the broker requeues the old session's work.
        ///
        /// This is a hazard on the reload path, not the cause of the "Reloading Domain" hang that
        /// prompted it: the hang reproduced unchanged with this in place, and was eventually a
        /// cross-thread SendMessage in the stall probe (see Win32Dialogs.TextOf).
        /// </summary>
        internal static volatile bool SuppressDetach;

        private void Track(TcpClient request)
        {
            lock (_inFlight)
            {
                _inFlight.Add(request);
            }
        }

        private void Untrack(TcpClient request)
        {
            lock (_inFlight)
            {
                _inFlight.Remove(request);
            }

            request.Close();
        }

        private void AbortInFlight()
        {
            lock (_inFlight)
            {
                foreach (var request in _inFlight)
                {
                    try { request.Client.Shutdown(SocketShutdown.Both); } catch { }
                    try { request.Close(); } catch { }
                }

                _inFlight.Clear();
            }
        }

        /// <param name="clientToken">The token MCP clients must present, handed to the broker on every
        /// pull and attach so it can refuse them before anything reaches the editor. Empty asks for none.</param>
        public MCPBrokerClientTransport(int port, string token, string clientToken = null)
        {
            _port = port;
            _token = token ?? string.Empty;
            _clientToken = clientToken ?? string.Empty;
            _sessionId = Guid.NewGuid().ToString("N");
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                _unityPid = process.Id.ToString();
        }

        public bool IsRunning => _isRunning;
        public bool IsAttachedToExistingServer => true;
        public event Action<MCPRequest, Action<MCPResponse>> OnRequestReceived;

        /// <summary>Raised off the editor thread each time the broker has not taken a connection for about
        /// <see cref="LostBrokerSeconds"/> s: it exited or was killed, and nothing else starts another one.</summary>
        public event Action OnBrokerLost;

        public Task<bool> StartAsync(CancellationToken ct = default)
        {
            if (_isRunning)
                return Task.FromResult(true);

            if (string.IsNullOrEmpty(_token))
            {
                Debug.LogError("[KitWright MCP Server] Broker transport cannot start without a broker token.");
                return Task.FromResult(false);
            }

            if (!TryAttach())
            {
                Debug.LogError("[KitWright MCP Server] Broker transport could not attach its Unity backend session.");
                return Task.FromResult(false);
            }

            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _isRunning = true;
            _ = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
            PluginDebugLogger.Log("[KitWright MCP Server] Broker transport attached to http://127.0.0.1:" + _port + "/");
            return Task.FromResult(true);
        }

        public void Stop()
        {
            if (!_isRunning && _cts == null)
                return;

            var wasRunning = _isRunning;
            _isRunning = false;
            try { _cts?.Cancel(); } catch { }
            AbortInFlight();
            if (wasRunning && !SuppressDetach)
                TryDetach();

            try { _cts?.Dispose(); } catch { }
            _cts = null;
            PluginDebugLogger.Log("[KitWright MCP Server] Broker transport stopped");
        }

        public void Dispose()
        {
            Stop();
        }

        private async Task PollLoopAsync(CancellationToken ct)
        {
            DateTime? refusedSince = null;
            while (!ct.IsCancellationRequested && _isRunning)
            {
                BrokerPullResult pull;
                try
                {
                    pull = await Task.Run(() => PullOnce(), ct);
                    refusedSince = null;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (ex is SocketException)
                    {
                        refusedSince = refusedSince ?? DateTime.UtcNow;
                        if (DateTime.UtcNow - refusedSince.Value > TimeSpan.FromSeconds(LostBrokerSeconds))
                        {
                            // Asked again later: the restart this asks for is dropped while the editor is blocked.
                            OnBrokerLost?.Invoke();
                            refusedSince = null;
                        }
                    }
                    else
                        refusedSince = null;

                    await DelaySafe(ReconnectBackoffMs, ct);
                    continue;
                }

                if (pull == null)
                    continue;

                // Pull again right away: awaiting the handler here made every call wait for the one
                // before it, so a ping queued behind a slow tool waited seconds for nothing.
                _ = Task.Run(() => HandleAsync(pull));
            }

            async Task HandleAsync(BrokerPullResult pulled)
            {
                try
                {
                    await HandleAndPushAsync(pulled, ct);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    Debug.LogError("[KitWright MCP Server] Broker request handling failed: " + ex.Message);
                }
            }
        }

        private async Task HandleAndPushAsync(BrokerPullResult pull, CancellationToken ct)
        {
            var responseJson = string.Empty;
            var canPiggybackNotification = false;
            string issuedSessionId = null;
            var clientStatus = 0;
            string clientContentTypeOverride = null;
            object requestId = null;
            try
            {
                var request = ParseJsonRequest(pull.Body);
                requestId = request?.Id;
                if (request != null)
                {
                    request.IsBrokerRedelivery = pull.IsRedelivery;
                    request.BrokerEnqueuedAtUtc = pull.EnqueuedAtUtc;
                    request.SessionId = pull.McpSessionId;
                }

                var handler = OnRequestReceived;
                if (request == null)
                {
                    responseJson = SerializeResponse(CreateError(null, -32700, "Parse error"));
                }
                else if (handler == null)
                {
                    responseJson = SerializeResponse(CreateError(requestId, -32000, "MCP server is stopping or not ready."));
                }
                else if (!TryTakeSession(request, out issuedSessionId))
                {
                    // 404 is the status the MCP spec makes a client re-initialize on, so the refusal
                    // has to reach it as a status rather than as a JSON-RPC error the client has no
                    // rule for. The broker writes the status it is told; this is the same body the
                    // direct transport sends, so both transports look identical from the client.
                    clientStatus = (int)HttpStatusCode.NotFound;
                    clientContentTypeOverride = "text/html; charset=utf-8";
                    responseJson = BuildHtmlStatusBody(
                        clientStatus, "Not Found", "Session not found or expired. Please re-initialize.");
                }
                else
                {
                    var responseTcs = new TaskCompletionSource<MCPResponse>();
                    handler.Invoke(request, response => responseTcs.TrySetResult(response));

                    var budgetSeconds = Tools.ToolRegistry.TimeoutSecondsForRequest(
                        request.Method, request.Params, RequestExecutionTimeoutSeconds);
                    using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(budgetSeconds)))
                    using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
                    {
                        var completed = await Task.WhenAny(responseTcs.Task, Task.Delay(-1, linkedCts.Token));
                        if (completed == responseTcs.Task)
                        {
                            var response = await responseTcs.Task;
                            if (response == null)
                            {
                                responseJson = SerializeResponse(CreateAccepted(request.Id));
                            }
                            else
                            {
                                responseJson = SerializeResponse(response);
                                canPiggybackNotification =
                                    !string.Equals(request.Method, "initialize", StringComparison.Ordinal);
                            }
                        }
                        else
                        {
                            responseJson = SerializeResponse(CreateError(
                                request.Id,
                                -32000,
                                timeoutCts.IsCancellationRequested ? "Request timeout" : "Request cancelled"));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                responseJson = SerializeResponse(CreateError(requestId, -32603, "Internal error: " + ex.Message));
            }

            responseJson = KeepWithinBrokerLimit(responseJson, requestId);

            var contentType = clientContentTypeOverride;
            var notified = canPiggybackNotification && pull.AcceptsSse &&
                           MCPToolListChangeNotifier.TryConsumePending(pull.McpSessionId);
            if (notified)
            {
                responseJson = MCPToolListChangeNotifier.BuildSseBody(responseJson);
                contentType = "text/event-stream";
                PluginDebugLogger.Log("[KitWright MCP Server] Delivering tools/list_changed notification via broker SSE response.");
            }

            try
            {
                await _pushGate.WaitAsync(ct);
                try
                {
                    await Task.Run(() => PushOnce(pull.RequestId, responseJson, contentType, issuedSessionId, clientStatus), ct);
                }
                finally
                {
                    _pushGate.Release();
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Stop closes the socket, which surfaces as an I/O error and not as a cancellation.
                // The broker will make this request available to the next Unity session.
                if (notified)
                    MCPToolListChangeNotifier.RestorePending(pull.McpSessionId);
            }
            catch (Exception ex)
            {
                if (notified)
                    MCPToolListChangeNotifier.RestorePending(pull.McpSessionId);
                Debug.LogError("[KitWright MCP Server] Broker push failed: " + ex.Message);
            }
        }

        private BrokerPullResult PullOnce()
        {
            var request = new TcpClient();
            Track(request);
            if (!_isRunning)
            {
                Untrack(request);
                return null;
            }

            try
            {
                var reply = MCPBrokerHttp.Send(request, _port, "GET", MCPBrokerProtocol.PullPath, PullTimeoutMs, null,
                    SessionHeaders());
                if (reply.Status == (int)HttpStatusCode.NoContent)
                    return null;

                if (reply.Status != (int)HttpStatusCode.OK)
                    throw new InvalidOperationException("Broker pull returned HTTP " + reply.Status);

                var reqIdText = reply.Header(MCPBrokerProtocol.ReqIdHeader);
                if (string.IsNullOrEmpty(reqIdText) || !long.TryParse(reqIdText, out var reqId))
                    throw new InvalidOperationException("Broker pull did not include a request id.");

                return new BrokerPullResult
                {
                    RequestId = reqId,
                    IsRedelivery = reply.Header(MCPBrokerProtocol.RedeliveryHeader) == "1",
                    AcceptsSse = reply.Header(MCPBrokerProtocol.AcceptSseHeader) == "1",
                    EnqueuedAtUtc = long.TryParse(reply.Header(MCPBrokerProtocol.AgeHeader), out var ageMs)
                        ? DateTime.UtcNow.AddMilliseconds(-ageMs)
                        : (DateTime?)null,
                    McpSessionId = reply.Header(MCPBrokerProtocol.McpSessionHeader) ?? string.Empty,
                    Body = reply.Body
                };
            }
            finally
            {
                Untrack(request);
            }
        }

        private (string, string)[] SessionHeaders() => new[]
        {
            (MCPBrokerProtocol.TokenHeader, _token),
            (MCPBrokerProtocol.SessionHeader, _sessionId),
            (MCPBrokerProtocol.ClientTokenHeader, _clientToken),
            (MCPBrokerProtocol.UnityPidHeader, _unityPid)
        };

        /// <summary>
        /// Applies the client's Mcp-Session-Id to the request. An `initialize` mints a new session
        /// and reports its id through <paramref name="issuedSessionId"/> so the broker can return it;
        /// any other method carrying an id the server does not know is refused (false).
        /// </summary>
        internal static bool TryTakeSession(MCPRequest request, out string issuedSessionId)
        {
            issuedSessionId = null;

            if (string.Equals(request.Method, "initialize", StringComparison.Ordinal))
            {
                issuedSessionId = SSE.SSESessionManager.Instance.CreateSession().SessionId;
                request.SessionId = issuedSessionId;
                return true;
            }

            return string.IsNullOrEmpty(request.SessionId) ||
                   SSE.SSESessionManager.Instance.TryGetSession(request.SessionId, out _);
        }

        internal static string KeepWithinBrokerLimit(string responseJson, object requestId)
        {
            if (Encoding.UTF8.GetByteCount(responseJson ?? string.Empty) <= BrokerMaxBodyBytes)
                return responseJson;

            return SerializeResponse(CreateError(requestId, -32000,
                "The reply is larger than the 32 MB the MCP broker accepts. Ask for less: fewer commands " +
                "in one batch_execute, or a smaller max_nodes or max_chars."));
        }

        private void PushOnce(long requestId, string body, string clientContentType = null,
            string issuedSessionId = null, int clientStatus = 0)
        {
            var bytes = Encoding.UTF8.GetBytes(body ?? string.Empty);

            var request = new TcpClient();
            Track(request);
            // Same guard as PullOnce: a request registered after Stop()'s AbortInFlight has already
            // emptied the set is one nothing will ever abort, and it would park a thread pool job past
            // the domain unload, which waits for those jobs with no timeout of its own.
            if (!_isRunning)
            {
                Untrack(request);
                return;
            }

            try
            {
                var reply = MCPBrokerHttp.Send(request, _port, "POST", MCPBrokerProtocol.PushPath, PushTimeoutMs, bytes,
                    (MCPBrokerProtocol.TokenHeader, _token),
                    (MCPBrokerProtocol.SessionHeader, _sessionId),
                    (MCPBrokerProtocol.ReqIdHeader, requestId.ToString()),
                    (MCPBrokerProtocol.ContentTypeHeader, clientContentType),
                    (MCPBrokerProtocol.McpSessionHeader, issuedSessionId),
                    (MCPBrokerProtocol.StatusHeader, clientStatus == 0 ? null : clientStatus.ToString()));
                if (reply.Status != (int)HttpStatusCode.OK)
                    throw new InvalidOperationException("Broker push returned HTTP " + reply.Status);
            }
            finally
            {
                Untrack(request);
            }
        }

        private bool TryAttach()
        {
            return TryPostSession(MCPBrokerProtocol.AttachPath, AttachTimeoutMs);
        }

        private void TryDetach()
        {
            TryPostSession(MCPBrokerProtocol.DetachPath, DetachTimeoutMs);
        }

        private bool TryPostSession(string path, int timeoutMs)
        {
            var request = new TcpClient();
            Track(request);
            try
            {
                return MCPBrokerHttp.Send(request, _port, "POST", path, timeoutMs, null, SessionHeaders()).Status ==
                       (int)HttpStatusCode.OK;
            }
            catch
            {
                // Best effort for detach. Attach callers treat false as startup failure.
                return false;
            }
            finally
            {
                Untrack(request);
            }
        }

        private MCPRequest ParseJsonRequest(string json)
        {
            try
            {
                var dict = JsonCodec.Deserialize(json) as Dictionary<string, object>;
                if (dict == null)
                    return null;

                return new MCPRequest
                {
                    JsonRpc = dict.ContainsKey("jsonrpc") ? dict["jsonrpc"]?.ToString() : "2.0",
                    Id = dict.ContainsKey("id") ? dict["id"] : null,
                    Method = dict.ContainsKey("method") ? dict["method"]?.ToString() : null,
                    Params = dict.ContainsKey("params") ? dict["params"] as Dictionary<string, object> : new Dictionary<string, object>()
                };
            }
            catch
            {
                return null;
            }
        }

        private static string BuildHtmlStatusBody(int code, string reason, string message)
        {
            return "<html><body><h1>" + code + " " + reason + "</h1><p>"
                   + WebUtility.HtmlEncode(message) + "</p></body></html>";
        }

        private static string SerializeResponse(MCPResponse response)
        {
            var dict = new Dictionary<string, object>
            {
                ["jsonrpc"] = response.JsonRpc,
                ["id"] = response.Id
            };

            if (response.Error != null)
            {
                var error = new Dictionary<string, object>
                {
                    ["code"] = response.Error.Code,
                    ["message"] = response.Error.Message
                };
                if (response.Error.Data != null)
                    error["data"] = response.Error.Data;
                dict["error"] = error;
            }
            else
            {
                dict["result"] = response.Result;
            }

            return JsonCodec.Serialize(dict);
        }

        private static MCPResponse CreateError(object requestId, int code, string message)
        {
            return new MCPResponse
            {
                Id = requestId,
                Error = new MCPError { Code = code, Message = message }
            };
        }

        private static MCPResponse CreateAccepted(object requestId)
        {
            return new MCPResponse
            {
                Id = requestId,
                Result = new Dictionary<string, object>
                {
                    ["content"] = new[]
                    {
                        new Dictionary<string, object>
                        {
                            ["type"] = "text",
                            ["text"] = "Accepted."
                        }
                    }
                }
            };
        }

        private static async Task DelaySafe(int ms, CancellationToken ct)
        {
            try { await Task.Delay(ms, ct); }
            catch (OperationCanceledException) { }
        }

        private sealed class BrokerPullResult
        {
            public long RequestId;
            public bool IsRedelivery;
            public bool AcceptsSse;
            public DateTime? EnqueuedAtUtc;
            public string McpSessionId;
            public string Body;
        }
    }
}
