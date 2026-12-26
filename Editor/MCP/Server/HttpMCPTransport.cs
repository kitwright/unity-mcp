// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server.SSE;
using KitWright.Editor.Settings;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    /// HTTP transport implementation for MCP using a loopback TCP listener.
    /// Listens for JSON-RPC requests over HTTP.
    internal class HttpMCPTransport : IMCPTransport
    {
        // Hot Reload replaces the transport without a domain reload, leaking the old bound
        // listener; the static survives the patch so the next bind can close the orphan.
        private static TcpListener s_activeListener;
        private static readonly object s_activeListenerLock = new object();

        // Reclaiming the active listener steals whatever socket is bound on the port, so a plain
        // restart paths (post-reload / settings change), which know the previous owner is gone or
        // going, arm this for the next start to sweep a listener a hot-patch leaked.
        private static bool s_reclaimOrphanOnNextStart;

        internal static void ArmOrphanReclaim()
        {
            lock (s_activeListenerLock)
                s_reclaimOrphanOnNextStart = true;
        }

        private static bool ConsumeOrphanReclaimArm()
        {
            lock (s_activeListenerLock)
            {
                var armed = s_reclaimOrphanOnNextStart;
                s_reclaimOrphanOnNextStart = false;
                return armed;
            }
        }

        // Peek, so the service can sweep the orphan before it probes ports; StartAsync still
        // consumes the arm, and closing an already-closed listener is a no-op.
        internal static bool IsOrphanReclaimArmed()
        {
            lock (s_activeListenerLock)
                return s_reclaimOrphanOnNextStart;
        }

        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private readonly int _port;
        private readonly string _projectPin;
        private bool _isRunning;
        private const int StartRetryAttempts = 40;
        private const int StartRetryDelayMs = 250;
        private const int MaxHeaderBytes = 64 * 1024;
        private const int MaxBodyBytes = 64 * 1024 * 1024;
        private const int MaxConsecutiveAcceptErrors = 10;
        private const int AcceptErrorRetryDelayMs = 200;
        private const int RequestReadTimeoutMs = 30_000;

        public bool IsRunning => _isRunning;
        public bool IsAttachedToExistingServer => false;
        public event Action<MCPRequest, Action<MCPResponse>> OnRequestReceived;

        public HttpMCPTransport(int port, string expectedProjectIdentity = null, string expectedToken = null)
        {
            _port = port;
            _projectPin = string.IsNullOrEmpty(expectedProjectIdentity) ||
                          expectedProjectIdentity.Length < ProjectIdentity.PinLength
                ? string.Empty
                : expectedProjectIdentity.Substring(0, ProjectIdentity.PinLength);
            _expectedToken = expectedToken ?? string.Empty;
        }

        private readonly string _expectedToken;
        private bool _warnedAboutRefusedToken;

        /// <summary>
        /// A request is served only with this project's token. A MISSING one is refused as well as
        /// a wrong one: serving tokenless configs for compatibility is serving any process on the
        /// machine, and the config sweep already rewrites a pre-token URL on the next editor start.
        /// The refusal is logged once so a user whose client stopped connecting sees why.
        /// </summary>
        private bool ShouldServe(string path, out ServerToken.Verdict verdict)
        {
            verdict = ServerToken.Check(path, _expectedToken);
            if (verdict == ServerToken.Verdict.Ok)
                return true;

            if (!_warnedAboutRefusedToken)
            {
                _warnedAboutRefusedToken = true;
                Debug.LogWarning("[KitWright MCP Server] Refused a client " +
                                 (verdict == ServerToken.Verdict.Missing
                                     ? "that sent no access token. "
                                     : "that sent another access token. ") +
                                 ServerToken.RefusalMessage(verdict));
            }
            return false;
        }

        // A client configured for THIS project posts to /p/<pin>/. Ports are assigned by
        // first-come scan, so a config written when this project held a different port would
        // otherwise reach whichever sibling editor now owns it — and that editor would answer,
        // applying the edits to the wrong project. Refusing a mismatched pin turns that silent
        // wrong-project write into a visible 404.
        // A path with no pin is accepted: configs written before pinning exist in the wild, and the
        // sweep at server start rewrites them, so refusing would only break clients that reconnect
        // before that lands.
        internal bool PathTargetsAnotherProject(string path)
        {
            if (_projectPin.Length == 0)
                return false;

            var pin = ExtractPin(path);
            return pin.Length > 0 && !string.Equals(pin, _projectPin, StringComparison.OrdinalIgnoreCase);
        }

        internal static string ExtractPin(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;

            var query = path.IndexOf('?');
            if (query >= 0)
                path = path.Substring(0, query);

            var segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length - 1; i++)
            {
                // Case-insensitive: the pin comparison below is, so an ordinal marker match here
                // would let "/P/<pin>/" read as pinless and walk straight past the check.
                if (string.Equals(segments[i], "p", StringComparison.OrdinalIgnoreCase))
                    return segments[i + 1];
            }

            return string.Empty;
        }

        public async Task<bool> StartAsync(CancellationToken ct = default)
        {
            if (_isRunning) return true;

            for (var attempt = 1; attempt <= StartRetryAttempts; attempt++)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();

                    if (attempt == 1 && ConsumeOrphanReclaimArm())
                        CloseActiveListener(_listener);

                    _listener = new TcpListener(IPAddress.Loopback, _port);
                    _listener.Server.NoDelay = true;
                    _listener.Start();
                    DisableHandleInheritance(_listener.Server);

                    lock (s_activeListenerLock)
                        s_activeListener = _listener;

                    _cts = new CancellationTokenSource();
                    _isRunning = true;

                    _ = Task.Run(() => ListenLoopAsync(_cts.Token), _cts.Token);

                    PluginDebugLogger.Log($"[KitWright MCP Server] HTTP transport started on http://127.0.0.1:{_port}/");
                    return true;
                }
                catch (OperationCanceledException)
                {
                    CleanupFailedStart();
                    _isRunning = false;
                    return false;
                }
                catch (Exception ex) when (IsAddressInUse(ex))
                {
                    CleanupFailedStart();
                    if (attempt >= StartRetryAttempts)
                    {
                        Debug.LogError($"[KitWright MCP Server] Failed to start HTTP transport: {ex.Message}");
                        _isRunning = false;
                        return false;
                    }

                    if (attempt == 1)
                    {
                        Debug.LogWarning(
                            $"[KitWright MCP Server] Port {_port} is temporarily in use; retrying for up to {(StartRetryAttempts * StartRetryDelayMs) / 1000f:0.#} seconds.");
                    }

                    if (!await DelayBeforeRetryAsync(ct).ConfigureAwait(false))
                        return false;
                }
                catch (Exception ex)
                {
                    CleanupFailedStart();
                    Debug.LogError($"[KitWright MCP Server] Failed to start HTTP transport: {ex.Message}");
                    _isRunning = false;
                    return false;
                }
            }

            _isRunning = false;
            return false;
        }

        public void Stop()
        {
            if (!_isRunning && _listener == null && _cts == null)
                return;

            try
            {
                _isRunning = false;
                _cts?.Cancel();
                CloseListener();
                PluginDebugLogger.Log("[KitWright MCP Server] HTTP transport stopped");
            }
            catch (ObjectDisposedException)
            {
                PluginDebugLogger.Log("[KitWright MCP Server] HTTP transport was already disposed");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Error stopping HTTP transport: {ex.Message}");
            }
            finally
            {
                _listener = null;
                _cts?.Dispose();
                _cts = null;
            }
        }

        private void CleanupFailedStart()
        {
            try
            {
                _isRunning = false;
                CloseListener();
            }
            catch
            {
            }
            finally
            {
                _listener = null;
            }
        }

        private static async Task<bool> DelayBeforeRetryAsync(CancellationToken ct, int delayMs = StartRetryDelayMs)
        {
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        private static bool IsAddressInUse(Exception ex)
        {
            var message = ex?.Message ?? string.Empty;
            if (message.IndexOf("Only one usage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                message.IndexOf("Address already in use", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            // 10013 (WSAEACCES): Windows returns this instead of 10048 when the port is held
            // by a socket bound without SO_REUSEADDR (e.g. HttpListener/http.sys).
            return ex is SocketException socketException &&
                   (socketException.ErrorCode == 48 ||
                    socketException.ErrorCode == 98 ||
                    socketException.ErrorCode == 183 ||
                    socketException.ErrorCode == 10013 ||
                    socketException.ErrorCode == 10048);
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            var consecutiveErrors = 0;
            try
            {
                while (!ct.IsCancellationRequested && _isRunning)
                {
                    try
                    {
                        var client = await _listener.AcceptTcpClientAsync();
                        consecutiveErrors = 0;
                        // No token here: Task.Run drops the delegate when ct is already
                        // cancelled, and then nothing runs the `using` that closes client.
                        _ = Task.Run(() => HandleClientAsync(client, ct));
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.Interrupted ||
                                                     ex.SocketErrorCode == SocketError.OperationAborted)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested || !_isRunning)
                            break;

                        consecutiveErrors++;
                        if (consecutiveErrors >= MaxConsecutiveAcceptErrors)
                        {
                            Debug.LogError($"[KitWright MCP Server] Listen loop aborting after {consecutiveErrors} consecutive accept errors: {ex.Message}");
                            break;
                        }

                        if (!await DelayBeforeRetryAsync(ct, AcceptErrorRetryDelayMs).ConfigureAwait(false))
                            break;
                    }
                }
            }
            finally
            {
                if (!ct.IsCancellationRequested && _isRunning)
                {
                    _isRunning = false;
                    CloseListener();
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            MCPRequest request = null;
            NetworkStream stream = null;
            try
            {
                using (client)
                {
                    stream = client.GetStream();
                    var httpRequest = await ReadRequestWithTimeoutAsync(client, stream, ct);
                    if (httpRequest == null)
                        return;

                    if (!IsValidOrigin(httpRequest.Origin))
                    {
                        await SendHtmlStatusAsync(stream, HttpStatusCode.Forbidden, "Forbidden", "Origin not allowed", ct);
                        return;
                    }

                    // DNS-rebinding defense that does not depend on the Origin header: a rebound name
                    // (evil.example -> 127.0.0.1) arrives with a non-loopback Host. Belt to Origin's suspenders.
                    if (!IsValidHost(httpRequest.Host))
                    {
                        await SendHtmlStatusAsync(stream, HttpStatusCode.Forbidden, "Forbidden", "Host not allowed", ct);
                        return;
                    }

                    if (httpRequest.Method == "OPTIONS")
                    {
                        await SendOptionsResponseAsync(stream, ct);
                        return;
                    }

                    if (PathTargetsAnotherProject(httpRequest.Path))
                    {
                        await SendWrongProjectAsync(stream, httpRequest.Path, ct);
                        return;
                    }

                    if (!ShouldServe(httpRequest.Path, out var tokenVerdict))
                    {
                        await SendHtmlStatusAsync(stream, HttpStatusCode.Unauthorized, "Unauthorized",
                            ServerToken.RefusalMessage(tokenVerdict), ct);
                        return;
                    }

                    if (httpRequest.Method == "GET")
                    {
                        if (httpRequest.AcceptsEventStream)
                        {
                            var attachResult = SSESessionManager.Instance.TryAttachStream(
                                httpRequest.SessionId, stream, out var session);
                            if (attachResult == AttachStreamResult.SessionNotFound)
                            {
                                await SendHtmlStatusAsync(stream, HttpStatusCode.NotFound, "Not Found",
                                    "Session not found or expired. Please re-initialize.", ct);
                                return;
                            }
                            if (attachResult == AttachStreamResult.StreamAlreadyAttached)
                            {
                                await SendHtmlStatusAsync(stream, HttpStatusCode.Conflict, "Conflict",
                                    "Another stream is already connected to this session.", ct);
                                return;
                            }

                            await HandleSseStreamAsync(session, stream, ct);
                            return;
                        }

                        await SendStatusPageAsync(stream, ct);
                        return;
                    }

                    if (httpRequest.Method != "POST")
                    {
                        await SendMethodNotAllowedAsync(stream, "GET, POST, OPTIONS", ct);
                        return;
                    }

                    request = ParseJsonRequest(httpRequest.Body);
                    if (request == null)
                    {
                        await SendErrorResponseAsync(stream, null, -32700, "Parse error", ct);
                        return;
                    }

                    request.SessionId = httpRequest.SessionId;
                    var extraHeaders = string.Empty;

                    if (string.Equals(request.Method, "initialize", StringComparison.Ordinal))
                    {
                        var newSession = SSESessionManager.Instance.CreateSession();
                        // The handler keys the negotiated protocol version off request.SessionId, so
                        // without this the version lands in the sessionless slot and every later call,
                        // which does carry the header, misses it and falls back to the newest revision.
                        request.SessionId = newSession.SessionId;
                        extraHeaders = $"Mcp-Session-Id: {newSession.SessionId}\r\n";
                    }
                    else if (!string.IsNullOrEmpty(httpRequest.SessionId)
                             && !SSESessionManager.Instance.TryGetSession(httpRequest.SessionId, out _))
                    {
                        // Same answer the event-stream GET gives, so a client whose session died with
                        // a domain reload re-runs initialize instead of being served forever on a
                        // dead id while its notification stream 404s.
                        await SendHtmlStatusAsync(stream, HttpStatusCode.NotFound, "Not Found",
                            "Session not found or expired. Please re-initialize.", ct);
                        return;
                    }

                    var requestReceived = OnRequestReceived;
                    if (requestReceived == null)
                    {
                        await SendErrorResponseAsync(stream, request.Id, -32000, "MCP server is stopping or not ready.", ct);
                        return;
                    }

                    var responseTcs = new TaskCompletionSource<MCPResponse>();
                    requestReceived.Invoke(request, r => responseTcs.TrySetResult(r));

                    var budgetSeconds = Tools.ToolRegistry.TimeoutSecondsForRequest(request.Method, request.Params);
                    using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(budgetSeconds)))
                    using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
                    {
                        try
                        {
                            var responseTask = responseTcs.Task;
                            var completedTask = await Task.WhenAny(responseTask, Task.Delay(-1, linkedCts.Token));
                            if (completedTask == responseTask)
                            {
                                var response = await responseTask;
                                if (response == null)
                                {
                                    await SendAcceptedAsync(stream, ct);
                                }
                                else if (httpRequest.AcceptsEventStream &&
                                         !string.Equals(request.Method, "initialize", StringComparison.Ordinal) &&
                                         MCPToolListChangeNotifier.TryConsumePending(request.SessionId))
                                {
                                    await SendSseResponseAsync(stream, response, request.SessionId, ct, extraHeaders);
                                }
                                else
                                {
                                    await SendResponseAsync(stream, response, ct, extraHeaders);
                                }
                            }
                            else
                            {
                                throw new OperationCanceledException();
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            var errResponse = timeoutCts.IsCancellationRequested
                                ? CreateErrorResponse(request.Id, -32000, "Request timeout")
                                : CreateErrorResponse(request.Id, -32000, "Request cancelled");
                            await SendResponseAsync(stream, errResponse, CancellationToken.None);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright MCP Server] Error handling request: {ex.Message}");
                if (stream != null)
                    await SendErrorResponseAsync(stream, request?.Id, -32603, $"Internal error: {ex.Message}", CancellationToken.None);
            }
        }

        // A peer that connects and then sends nothing would otherwise pin this handler task
        // and its socket for the life of the domain. Mono ignores the token on an in-flight
        // NetworkStream read, so closing the socket is what actually unblocks it.
        private async Task<HttpRequestData> ReadRequestWithTimeoutAsync(TcpClient client, NetworkStream stream, CancellationToken ct)
        {
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(RequestReadTimeoutMs);
                using (readCts.Token.Register(() => { try { client.Close(); } catch { } }))
                {
                    try
                    {
                        return await ReadHttpRequestAsync(stream, readCts.Token);
                    }
                    catch when (readCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        return null;
                    }
                }
            }
        }

        private async Task<HttpRequestData> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[8192];
            var rawRequest = new MemoryStream();
            var headerEnd = -1;

            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                if (read == 0)
                    return null;

                rawRequest.Write(buffer, 0, read);
                if (rawRequest.Length > MaxHeaderBytes)
                    throw new InvalidOperationException("HTTP header is too large.");

                headerEnd = FindHeaderEnd(rawRequest.GetBuffer(), (int)rawRequest.Length);
            }

            var requestBytes = rawRequest.ToArray();
            var headerText = Encoding.ASCII.GetString(requestBytes, 0, headerEnd);
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
                return null;

            var requestLineParts = lines[0].Split(' ');
            if (requestLineParts.Length < 1)
                return null;

            var contentLength = 0;
            var chunked = false;
            var acceptsEventStream = false;
            string sessionId = null;
            string origin = null;
            string host = null;
            for (var i = 1; i < lines.Length; i++)
            {
                var separator = lines[i].IndexOf(':');
                if (separator <= 0)
                    continue;

                var name = lines[i].Substring(0, separator).Trim();
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    // A header that will not parse is a malformed request, not a request with no body:
                    // reading it as zero serves the client a parse error about an empty body instead.
                    if (!int.TryParse(lines[i].Substring(separator + 1).Trim(), out contentLength) ||
                        contentLength < 0 || contentLength > MaxBodyBytes)
                        return null;
                }
                else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    chunked = lines[i].Substring(separator + 1)
                        .IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                else if (string.Equals(name, "Accept", StringComparison.OrdinalIgnoreCase))
                {
                    acceptsEventStream = lines[i].Substring(separator + 1)
                        .IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                else if (string.Equals(name, "Mcp-Session-Id", StringComparison.OrdinalIgnoreCase))
                {
                    sessionId = lines[i].Substring(separator + 1).Trim();
                }
                else if (string.Equals(name, "Origin", StringComparison.OrdinalIgnoreCase))
                {
                    origin = lines[i].Substring(separator + 1).Trim();
                }
                else if (string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase))
                {
                    host = lines[i].Substring(separator + 1).Trim();
                }
            }

            var bodyStart = headerEnd + 4;
            byte[] bodyBytes;
            if (chunked)
            {
                // Closing the client, as the read timeout does, ends these blocking reads too.
                bodyBytes = await Task.Run(() => ReadChunkedBody(stream, requestBytes, bodyStart), ct);
                if (bodyBytes == null)
                    return null;
                contentLength = bodyBytes.Length;
            }
            else
            {
                bodyBytes = new byte[contentLength];
            }

            var copied = chunked ? contentLength : Math.Min(contentLength, requestBytes.Length - bodyStart);
            if (copied > 0 && !chunked)
                Buffer.BlockCopy(requestBytes, bodyStart, bodyBytes, 0, copied);

            while (copied < contentLength)
            {
                var read = await stream.ReadAsync(bodyBytes, copied, contentLength - copied, ct);
                if (read == 0)
                    break;
                copied += read;
            }

            // A body cut short is not the request: it would run a tool on half its arguments.
            if (copied < contentLength)
                return null;

            return new HttpRequestData
            {
                Method = requestLineParts[0],
                Path = requestLineParts.Length > 1 ? requestLineParts[1] : "/",
                AcceptsEventStream = acceptsEventStream,
                SessionId = sessionId,
                Origin = origin,
                Host = host,
                Body = Encoding.UTF8.GetString(bodyBytes, 0, copied)
            };
        }

        // Null when the body is cut short, malformed or over the limit. .NET's JsonContent sends no
        // Content-Length, so a client built on it posts every message this way.
        private static byte[] ReadChunkedBody(Stream stream, byte[] head, int offset)
        {
            var body = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var line = ReadBodyLine(stream, head, ref offset);
                int size;
                if (line == null || !int.TryParse(line.Split(';')[0].Trim(), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out size) || size < 0 || size > MaxBodyBytes - body.Length)
                    return null;

                if (size == 0)
                {
                    // Read through the trailers: closing over unread bytes resets the connection.
                    while (!string.IsNullOrEmpty(line = ReadBodyLine(stream, head, ref offset)))
                    {
                    }

                    return line == null ? null : body.ToArray();
                }

                var held = Math.Min(size, head.Length - offset);
                body.Write(head, offset, held);
                offset += held;
                for (var left = size - held; left > 0;)
                {
                    var read = stream.Read(buffer, 0, Math.Min(left, buffer.Length));
                    if (read == 0)
                        return null;
                    body.Write(buffer, 0, read);
                    left -= read;
                }

                if (ReadBodyLine(stream, head, ref offset) != string.Empty)
                    return null;
            }
        }

        // The bytes that came with the header first, then the socket. Null at its end or past 1 KB.
        private static string ReadBodyLine(Stream stream, byte[] head, ref int offset)
        {
            var line = new StringBuilder();
            while (line.Length <= 1024)
            {
                var next = offset < head.Length ? head[offset++] : stream.ReadByte();
                if (next < 0)
                    return null;
                if (next == '\n')
                    return line.ToString().TrimEnd('\r');
                line.Append((char)next);
            }

            return null;
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (var i = 3; i < length; i++)
            {
                if (buffer[i - 3] == '\r' &&
                    buffer[i - 2] == '\n' &&
                    buffer[i - 1] == '\r' &&
                    buffer[i] == '\n')
                {
                    return i - 3;
                }
            }

            return -1;
        }

        private MCPRequest ParseJsonRequest(string json)
        {
            try
            {
                var dict = JsonCodec.Deserialize(json) as Dictionary<string, object>;
                if (dict == null) return null;

                return new MCPRequest
                {
                    JsonRpc = dict.ContainsKey("jsonrpc") ? dict["jsonrpc"]?.ToString() : "2.0",
                    Id = dict.ContainsKey("id") ? dict["id"] : null,
                    Method = dict.ContainsKey("method") ? dict["method"]?.ToString() : null,
                    Params = dict.ContainsKey("params") ? dict["params"] as Dictionary<string, object> : new Dictionary<string, object>()
                };
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright MCP Server] JSON parse error: {ex.Message}");
                return null;
            }
        }

        private async Task SendResponseAsync(NetworkStream stream, MCPResponse mcpResponse, CancellationToken ct, string extraHeaders = "")
        {
            try
            {
                var json = SerializeResponse(mcpResponse);
                await SendRawResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct, extraHeaders);
            }
            catch (Exception ex) when (IsExpectedClientDisconnect(ex, ct))
            {
                PluginDebugLogger.Log($"[KitWright MCP Server] Response not sent because the client disconnected: {ex.Message}");
            }
        }

        /// Streamable-HTTP style response: an SSE body that carries the pending
        /// tools/list_changed notification followed by the JSON-RPC response.
        /// Only used when the client declared Accept: text/event-stream.
        private async Task SendSseResponseAsync(NetworkStream stream, MCPResponse mcpResponse, string sessionId,
            CancellationToken ct, string extraHeaders = "")
        {
            try
            {
                var body = MCPToolListChangeNotifier.BuildSseBody(SerializeResponse(mcpResponse));
                await SendRawResponseAsync(stream, 200, "OK", "text/event-stream", body, ct, extraHeaders);
                PluginDebugLogger.Log("[KitWright MCP Server] Delivered tools/list_changed notification via SSE response.");
            }
            catch (Exception ex) when (IsExpectedClientDisconnect(ex, ct))
            {
                MCPToolListChangeNotifier.RestorePending(sessionId);
                PluginDebugLogger.Log($"[KitWright MCP Server] SSE response not sent because the client disconnected: {ex.Message}");
            }
            catch (Exception ex)
            {
                MCPToolListChangeNotifier.RestorePending(sessionId);
                Debug.LogError($"[KitWright MCP Server] Failed to send response: {ex.Message}");
            }
        }

        /// <summary>
        /// Only a browser sends Origin, and no MCP client is a browser page: the CLI and IDE clients
        /// are native and send none. Loopback origins used to be allowed, which meant any web app the
        /// user happened to have open on localhost could drive this editor — and the wildcard CORS
        /// header alongside it let that page read the answers. The runtime server in the Pro package
        /// has refused every Origin from the start; this is the same rule.
        /// </summary>
        internal static bool IsValidOrigin(string origin) => string.IsNullOrEmpty(origin);

        internal static bool IsValidHost(string hostHeader)
        {
            if (string.IsNullOrEmpty(hostHeader))
                return true; // Absent Host (HTTP/1.0 or a native client); the loopback bind already limits reach.

            var host = hostHeader.Trim();
            if (host.StartsWith("["))
            {
                var end = host.IndexOf(']');
                host = end > 0 ? host.Substring(1, end - 1) : host;
            }
            else
            {
                var colon = host.IndexOf(':');
                if (colon >= 0)
                    host = host.Substring(0, colon);
            }

            return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
        }

        private Task SendHtmlStatusAsync(NetworkStream stream, HttpStatusCode code, string reason, string message, CancellationToken ct)
        {
            var body = $"<html><body><h1>{(int)code} {reason}</h1><p>{WebUtility.HtmlEncode(message)}</p></body></html>";
            return SendRawResponseAsync(stream, (int)code, reason, "text/html; charset=utf-8", body, ct);
        }

        private async Task HandleSseStreamAsync(SSESessionManager.SSESession session, NetworkStream stream, CancellationToken ct)
        {
            try
            {
                var headers = "HTTP/1.1 200 OK\r\n" +
                              "Content-Type: text/event-stream; charset=utf-8\r\n" +
                              "Cache-Control: no-cache, no-transform\r\n" +
                              "Connection: keep-alive\r\n" +
                              $"Mcp-Session-Id: {session.SessionId}\r\n" +
                              "\r\n";

                var headerBytes = Encoding.ASCII.GetBytes(headers);
                await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                // Own token, cancelled the moment either half wins: on ct alone the losing ping loop
                // outlives this connection, and since it sends to whatever stream the session holds
                // at the time, a client reconnecting to the same session gets pinged by both loops.
                using (var connection = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var pingLoop = SSESessionManager.Instance.RunSsePingLoopAsync(session, connection.Token);
                    try
                    {
                        await Task.WhenAny(pingLoop, WaitForClientEofAsync(stream, connection.Token)).ConfigureAwait(false);
                    }
                    finally
                    {
                        connection.Cancel();
                    }
                }
            }
            catch (Exception ex) when (IsExpectedClientDisconnect(ex, ct))
            {
                PluginDebugLogger.Log($"[KitWright MCP Server] SSE client disconnected: {ex.Message}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Error in SSE stream: {ex.Message}");
            }
            finally
            {
                SSESessionManager.Instance.DetachStream(session, stream);
            }
        }

        // FIN stops the peer sending, not receiving, so pings keep succeeding after it. A read does not.
        private static async Task WaitForClientEofAsync(NetworkStream stream, CancellationToken ct)
        {
            var scratch = new byte[1];
            try
            {
                while (await stream.ReadAsync(scratch, 0, 1, ct).ConfigureAwait(false) > 0)
                {
                }
            }
            catch
            {
            }
        }

        private bool IsExpectedClientDisconnect(Exception ex, CancellationToken ct)
        {
            return ct.IsCancellationRequested || !_isRunning || IsClientDisconnectException(ex);
        }

        internal static bool IsClientDisconnectException(Exception ex)
        {
            while (ex != null)
            {
                if (ex is OperationCanceledException ||
                    ex is ObjectDisposedException)
                {
                    return true;
                }

                if (ex is SocketException socketException &&
                    IsClientDisconnectSocketError(socketException.SocketErrorCode))
                {
                    return true;
                }

                var message = ex.Message ?? string.Empty;
                if (message.IndexOf("socket has been shut down", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("broken pipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("connection reset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("connection was aborted", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("cannot access a disposed object", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                ex = ex.InnerException;
            }

            return false;
        }

        private static bool IsClientDisconnectSocketError(SocketError error)
        {
            return error == SocketError.ConnectionReset ||
                   error == SocketError.ConnectionAborted ||
                   error == SocketError.NetworkReset ||
                   error == SocketError.NotConnected ||
                   error == SocketError.Shutdown ||
                   error == SocketError.OperationAborted ||
                   error == SocketError.Interrupted;
        }

        private Task SendOptionsResponseAsync(NetworkStream stream, CancellationToken ct)
        {
            return SendRawResponseAsync(stream, (int)HttpStatusCode.NoContent, "No Content", "text/plain", string.Empty, ct);
        }

        private Task SendMethodNotAllowedAsync(NetworkStream stream, string allowHeader, CancellationToken ct)
        {
            return SendRawResponseAsync(stream, (int)HttpStatusCode.MethodNotAllowed, "Method Not Allowed", "text/plain", string.Empty, ct, "Allow: " + allowHeader + "\r\n");
        }

        // The path is read before the token check, so any web page can choose it, and agents read the console.
        internal static string ShowablePin(string pin) =>
            pin.Length == ProjectIdentity.PinLength &&
            uint.TryParse(pin, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _)
                ? pin
                : "(not a pin)";

        private readonly HashSet<string> _loggedWrongPins = new HashSet<string>();

        internal bool FirstRefusalOf(string pin)
        {
            lock (_loggedWrongPins)
                return _loggedWrongPins.Count < 16 && _loggedWrongPins.Add(pin);
        }

        private Task SendWrongProjectAsync(NetworkStream stream, string path, CancellationToken ct)
        {
            var pin = ShowablePin(ExtractPin(path));
            if (FirstRefusalOf(pin))
                Debug.LogWarning(
                    $"[KitWright MCP Server] Refused a request for project pin '{pin}' — this server " +
                    $"serves pin '{_projectPin}' on port {_port}. The client's MCP config points at the wrong port; " +
                    "re-run Configure in the KitWright MCP window for that project.");

            return SendRawResponseAsync(stream, (int)HttpStatusCode.NotFound, "Not Found", "text/plain",
                $"This KitWright MCP server serves project pin {_projectPin}, not {pin}.", ct);
        }

        private Task SendAcceptedAsync(NetworkStream stream, CancellationToken ct)
        {
            return SendRawResponseAsync(stream, (int)HttpStatusCode.Accepted, "Accepted", "text/plain", string.Empty, ct);
        }

        // MCP clients only POST, so return a plain status page instead of an SSE stream that spins forever.
        private Task SendStatusPageAsync(NetworkStream stream, CancellationToken ct)
        {
            var live = OnRequestReceived != null;
            var status = live ? "RUNNING" : "STARTING";
            var color = live ? "#4ec94e" : "#c9a24e";
            var faviconSvg = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'>" +
                $"<circle cx='16' cy='16' r='12' fill='{color}'/></svg>";
            var favicon = "data:image/svg+xml," + Uri.EscapeDataString(faviconSvg);
            var body =
                "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>KitWright MCP</title>" +
                $"<link rel=\"icon\" href=\"{favicon}\"></head>" +
                "<body style=\"font-family:system-ui;background:#1b1b1e;color:#ddd;text-align:center;padding-top:80px\">" +
                $"<h1 style=\"color:{color}\">KitWright MCP: {status}</h1>" +
                $"<p>Listening on http://127.0.0.1:{_port}/{(_projectPin.Length == 0 ? string.Empty : "p/" + _projectPin + "/")}</p>" +
                "</body></html>";
            return SendRawResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", body, ct);
        }

        private async Task SendErrorResponseAsync(NetworkStream stream, object requestId, int code, string message, CancellationToken ct)
        {
            await SendResponseAsync(stream, CreateErrorResponse(requestId, code, message), ct);
        }

        private static async Task SendRawResponseAsync(
            NetworkStream stream,
            int statusCode,
            string reasonPhrase,
            string contentType,
            string body,
            CancellationToken ct,
            string extraHeaders = "")
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body ?? string.Empty);
            var header =
                $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Connection: close\r\n" +
                // No CORS headers at all: a browser has no business here, and IsValidOrigin already
                // refuses anything that carries an Origin.
                extraHeaders +
                "\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
            if (bodyBytes.Length > 0)
                await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct);
        }

        private MCPResponse CreateErrorResponse(object requestId, int code, string message)
        {
            return new MCPResponse
            {
                JsonRpc = "2.0",
                Id = requestId,
                Error = new MCPError { Code = code, Message = message }
            };
        }

        private string SerializeResponse(MCPResponse response)
        {
            var dict = new Dictionary<string, object>
            {
                ["jsonrpc"] = response.JsonRpc,
                ["id"] = response.Id
            };

            if (response.Error != null)
            {
                var errorDict = new Dictionary<string, object>
                {
                    ["code"] = response.Error.Code,
                    ["message"] = response.Error.Message
                };
                if (response.Error.Data != null) errorDict["data"] = response.Error.Data;
                dict["error"] = errorDict;
            }
            else
            {
                dict["result"] = response.Result;
            }

            return JsonCodec.Serialize(dict);
        }

        public void Dispose()
        {
            Stop();
        }

        private void CloseListener()
        {
            if (_listener == null)
                return;

            lock (s_activeListenerLock)
            {
                if (ReferenceEquals(s_activeListener, _listener))
                    s_activeListener = null;
            }

            try { _listener.Stop(); } catch { }
        }

        [DllImport("kernel32.dll")]
        private static extern void SetHandleInformation(IntPtr handle, int mask, int flags);

        // Mono binds listening sockets with the inherit flag set, so every process Unity spawns
        // afterwards (other MCP servers, compiler workers, node) receives a duplicate of this
        // children lives, and the next editor has to fall forward to a different port.
        // Windows-only on purpose: on macOS/Linux Mono already opens sockets with FD_CLOEXEC,
        // so there is nothing to clear and no portable equivalent worth P/Invoking for.
        internal static void DisableHandleInheritance(Socket socket)
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                return;

            try { SetHandleInformation(socket.Handle, 0x1 /* HANDLE_FLAG_INHERIT */, 0); } catch { }
        }

        // Two callers, same job: a start reclaiming a listener a hot-patch leaked, and a domain
        // reload closing whatever is still bound. The reload path must not go through the service,
        // which reports not-running while a start is mid-flight even though the listener is bound.
        internal static void CloseActiveListener(TcpListener except = null)
        {
            TcpListener orphan;
            lock (s_activeListenerLock)
            {
                orphan = s_activeListener;
                s_activeListener = null;
            }

            if (orphan == null || ReferenceEquals(orphan, except))
                return;

            try
            {
                orphan.Stop();
                Debug.LogWarning("[KitWright MCP Server] Closed a listener left bound by a previous transport.");
            }
            catch { }
        }

        private sealed class HttpRequestData
        {
            public string Method { get; set; }
            public string Path { get; set; }
            public bool AcceptsEventStream { get; set; }
            public string SessionId { get; set; }
            public string Origin { get; set; }
            public string Host { get; set; }
            public string Body { get; set; }
        }
    }
}

