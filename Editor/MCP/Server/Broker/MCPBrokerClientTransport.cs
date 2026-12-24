// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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
        private const int LostBrokerSeconds = 10;
        private const int RequestExecutionTimeoutSeconds = 300;
        private const int MaxConcurrentPushes = 8;

        // Same value as MaxBodyBytes in keepalive-broker.cs.txt: a bigger push is dropped there without an
        // answer, and the client then waits out the hold deadline for a reply that never comes.
        private const int BrokerMaxBodyBytes = 32 * 1024 * 1024;

        private readonly int _port;
        private readonly string _token;
        private readonly string _clientToken;
        private readonly string _baseUrl;
        private readonly string _sessionId;
        private readonly string _unityPid;
        private CancellationTokenSource _cts;
        private volatile bool _isRunning;

        // Every broker call blocks a thread pool thread inside a native socket wait. A cancellation
        // token cannot end that wait, and Mono cannot abort a thread parked in it -- the editor
        // then hangs in "Reloading Domain" until the socket times out on its own (35s for a pull,
        // 30s for a push). Aborting the request is the only thing that frees the thread, so Stop()
        // needs a handle on whatever is in flight.
        private readonly HashSet<HttpWebRequest> _inFlight = new HashSet<HttpWebRequest>();

        // Handlers run concurrently, and each push parks a thread pool thread in a blocking socket
        // write; the handlers themselves are not gated, or eight slow tools would bring the
        // head-of-line wait back.
        private readonly SemaphoreSlim _pushGate = new SemaphoreSlim(MaxConcurrentPushes);

        /// <summary>
        /// Set while <c>beforeAssemblyReload</c> is tearing the server down, so <see cref="Stop"/>
        /// skips its detach POST. That POST is synchronous on the editor thread, and the broker
        /// answers it under a global lock it also holds while writing to other clients, so a slow
        /// write there can park the editor thread for as long as the broker takes -- the response
        /// read has no timeout Mono honours. Nothing is lost by skipping it: the next domain's
        /// first pull carries a new session id, and the broker requeues the old session's work.
        ///
        /// This is a hazard on the reload path, not the cause of the "Reloading Domain" hang that
        /// prompted it: the hang reproduced unchanged with this in place, and was eventually a
        /// cross-thread SendMessage in the stall probe (see Win32Dialogs.TextOf).
        /// </summary>
        internal static volatile bool SuppressDetach;

        private HttpWebRequest Track(HttpWebRequest request)
        {
            lock (_inFlight)
            {
                _inFlight.Add(request);
            }

            return request;
        }

        private void Untrack(HttpWebRequest request)
        {
            lock (_inFlight)
            {
                _inFlight.Remove(request);
            }
        }

        private void AbortInFlight()
        {
            lock (_inFlight)
            {
                foreach (var request in _inFlight)
                {
                    try { request.Abort(); } catch { }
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
            _baseUrl = "http://127.0.0.1:" + _port;
            _sessionId = Guid.NewGuid().ToString("N");
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                _unityPid = process.Id.ToString();
        }

        public bool IsRunning => _isRunning;
        public bool IsAttachedToExistingServer => true;
        public event Action<MCPRequest, Action<MCPResponse>> OnRequestReceived;

        /// <summary>Raised once, off the editor thread, when the broker has not taken a connection for about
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
            PluginDebugLogger.Log("[KitWright MCP Server] Broker transport attached to " + _baseUrl + "/");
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
                    if (ex is WebException web && web.Status == WebExceptionStatus.ConnectFailure)
                    {
                        refusedSince = refusedSince ?? DateTime.UtcNow;
                        if (DateTime.UtcNow - refusedSince.Value > TimeSpan.FromSeconds(LostBrokerSeconds))
                        {
                            OnBrokerLost?.Invoke();
                            return;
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
                if (request == null || handler == null)
                {
                    responseJson = SerializeResponse(CreateError(null, -32000, "MCP server is stopping or not ready."));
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
                responseJson = SerializeResponse(CreateError(null, -32603, "Internal error: " + ex.Message));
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
                // Stop aborts the push, which surfaces as a WebException and not as a cancellation.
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
            var request = (HttpWebRequest)WebRequest.Create(_baseUrl + MCPBrokerProtocol.PullPath);
            request.Method = "GET";
            request.Timeout = PullTimeoutMs;
            request.ReadWriteTimeout = PullTimeoutMs;
            request.KeepAlive = false;
            request.ServicePoint.ConnectionLimit = MCPBrokerProtocol.ConnectionLimit;
            request.Headers[MCPBrokerProtocol.TokenHeader] = _token;
            request.Headers[MCPBrokerProtocol.SessionHeader] = _sessionId;
            request.Headers[MCPBrokerProtocol.ClientTokenHeader] = _clientToken;
            request.Headers[MCPBrokerProtocol.UnityPidHeader] = _unityPid;

            Track(request);
            if (!_isRunning)
            {
                Untrack(request);
                return null;
            }

            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode == HttpStatusCode.NoContent)
                        return null;

                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new InvalidOperationException("Broker pull returned HTTP " + (int)response.StatusCode);

                    var reqIdText = response.Headers[MCPBrokerProtocol.ReqIdHeader];
                    if (string.IsNullOrEmpty(reqIdText) || !long.TryParse(reqIdText, out var reqId))
                        throw new InvalidOperationException("Broker pull did not include a request id.");

                    var redeliveryText = response.Headers[MCPBrokerProtocol.RedeliveryHeader];
                    var acceptsSseText = response.Headers[MCPBrokerProtocol.AcceptSseHeader];
                    var enqueuedAtUtc = long.TryParse(response.Headers[MCPBrokerProtocol.AgeHeader], out var ageMs)
                        ? DateTime.UtcNow.AddMilliseconds(-ageMs)
                        : (DateTime?)null;
                    using (var stream = response.GetResponseStream())
                    using (var reader = new StreamReader(stream ?? Stream.Null, Encoding.UTF8))
                    {
                        return new BrokerPullResult
                        {
                            RequestId = reqId,
                            IsRedelivery = string.Equals(redeliveryText, "1", StringComparison.Ordinal),
                            AcceptsSse = string.Equals(acceptsSseText, "1", StringComparison.Ordinal),
                            EnqueuedAtUtc = enqueuedAtUtc,
                            McpSessionId = response.Headers[MCPBrokerProtocol.McpSessionHeader] ?? string.Empty,
                            Body = reader.ReadToEnd()
                        };
                    }
                }
            }
            finally
            {
                Untrack(request);
            }
        }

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
            var request = (HttpWebRequest)WebRequest.Create(_baseUrl + MCPBrokerProtocol.PushPath);
            request.Method = "POST";
            request.Timeout = PushTimeoutMs;
            request.ReadWriteTimeout = PushTimeoutMs;
            request.ContentType = "application/json; charset=utf-8";
            request.KeepAlive = false;
            request.ServicePoint.ConnectionLimit = MCPBrokerProtocol.ConnectionLimit;
            request.Headers[MCPBrokerProtocol.TokenHeader] = _token;
            request.Headers[MCPBrokerProtocol.SessionHeader] = _sessionId;
            request.Headers[MCPBrokerProtocol.ReqIdHeader] = requestId.ToString();
            if (!string.IsNullOrEmpty(clientContentType))
                request.Headers[MCPBrokerProtocol.ContentTypeHeader] = clientContentType;
            if (!string.IsNullOrEmpty(issuedSessionId))
                request.Headers[MCPBrokerProtocol.McpSessionHeader] = issuedSessionId;
            if (clientStatus != 0)
                request.Headers[MCPBrokerProtocol.StatusHeader] = clientStatus.ToString();

            var bytes = Encoding.UTF8.GetBytes(body ?? string.Empty);
            request.ContentLength = bytes.Length;

            Track(request);
            // Same guard as PullOnce: a request registered after Stop()'s AbortInFlight has already
            // emptied the set is one nothing will ever abort, and the response read below has no
            // timeout Mono honours -- so it would park a thread pool job past the domain unload,
            // which waits for those jobs with no timeout of its own.
            if (!_isRunning)
            {
                Untrack(request);
                return;
            }

            try
            {
                using (var requestStream = request.GetRequestStream())
                    requestStream.Write(bytes, 0, bytes.Length);

                using (var response = (HttpWebResponse)request.GetResponse())
                using (var stream = response.GetResponseStream())
                using (var reader = new StreamReader(stream ?? Stream.Null, Encoding.UTF8))
                    reader.ReadToEnd();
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
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(_baseUrl + path);
                request.Method = "POST";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.ContentLength = 0;
                request.KeepAlive = false;
                request.ServicePoint.ConnectionLimit = MCPBrokerProtocol.ConnectionLimit;
                request.Headers[MCPBrokerProtocol.TokenHeader] = _token;
                request.Headers[MCPBrokerProtocol.SessionHeader] = _sessionId;
                request.Headers[MCPBrokerProtocol.ClientTokenHeader] = _clientToken;
                request.Headers[MCPBrokerProtocol.UnityPidHeader] = _unityPid;

                Track(request);
                try
                {
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        using (var stream = response.GetResponseStream())
                        using (var reader = new StreamReader(stream ?? Stream.Null, Encoding.UTF8))
                            reader.ReadToEnd();
                        return response.StatusCode == HttpStatusCode.OK;
                    }
                }
                finally
                {
                    Untrack(request);
                }
            }
            catch
            {
                // Best effort for detach. Attach callers treat false as startup failure.
                return false;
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
