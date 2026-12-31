// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using KitWright.Editor.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.WebLink
{
    /// <summary>
    /// The one door of this package that a web page may use: spritelens.com reads whether the Editor is
    /// playing or compiling and hands over a prefab it built. It is a listener of its own, off by
    /// default, and never reaches ToolRegistry: the MCP port keeps refusing every browser.
    /// </summary>
    [InitializeOnLoad]
    internal static class WebLinkServer
    {
        internal const string AllowedOrigin = "https://spritelens.com";
        internal const int FirstPort = 47630;
        internal const int PortCount = 5;
        internal const int MaxBodyBytes = 64 * 1024 * 1024;

        private const int Protocol = 1;
        private const int MaxHeaderBytes = 16 * 1024;
        private const int MaxCodeBytes = 64;
        private const int MinKeyLength = 32;
        private const int ReadTimeoutMs = 30_000;
        private const double StateInterval = 0.25;
        private const string PortKey = "KitWright.WebLink.Port";
        private const string LastSeenKey = "KitWright.WebLink.LastSeen";

        private static TcpListener _listener;
        private static CancellationTokenSource _cts;
        private static EditorThreadHelper _editorThread;
        private static double _nextState;
        private static volatile string _stateJson;
        private static long _lastSeenTicks;
        private static volatile string _trusted = string.Empty;
        private static string _code;
        private static DateTime _codeEnds;

        static WebLinkServer()
        {
            if (Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess())
                return;

            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            // The setting is keyed by the project pin, whose first SHA-256 of a domain takes ~5 ms: hashed here off
            // the editor thread, and read at the first tick.
            var projectRoot = ApplicationPaths.ProjectRoot;
            _ = Task.Run(() => ProjectIdentity.FromProjectPath(projectRoot));
            EditorApplication.update += StartOnFirstTick;
        }

        // Not delayCall: it waits for a GUI tick, which an Editor behind the browser may never get.
        private static void StartOnFirstTick()
        {
            EditorApplication.update -= StartOnFirstTick;
            if (Enabled)
                Start();
        }

        // Per project: the person connects the page to the project whose Editor opened it.
        internal static string EnabledPref => "KitWright.WebLink.Enabled." + Pin;

        internal static string TrustedPref => "KitWright.WebLink.Trusted." + Pin;

        internal static bool Enabled => EditorPrefs.GetBool(EnabledPref, false);

        internal static bool Paired => Enabled && _trusted.Length > 0;

        private static string Pin => ProjectIdentity.PinFromProjectPath(ApplicationPaths.ProjectRoot);

        internal static int Port { get; private set; }

        /// <summary>When the page last read this Editor's state, in local time; null when it never did.</summary>
        internal static DateTime? LastSeen
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastSeenTicks);
                return ticks == 0 ? null : new DateTime(ticks);
            }
        }

        internal static string Status =>
            Port == 0 ? $"Ports {FirstPort}-{FirstPort + PortCount - 1} are taken. Close another Unity Editor, then turn this off and on."
            : _trusted.Length == 0 ? "Not connected yet. Press Open SpriteLens, then Connect on the page."
            : LastSeen is { } seen ? $"Connected to spritelens.com, last seen at {seen:HH:mm}."
            : $"Ready on port {Port}. Open SpriteLens to connect.";

        internal static void SetEnabled(bool enabled)
        {
            EditorPrefs.SetBool(EnabledPref, enabled);
            if (enabled)
            {
                Start();
                return;
            }

            Stop();
            EditorPrefs.DeleteKey(TrustedPref);
        }

        /// <summary>The Studio's address with a one-time code and the project's name, after the hash so the site's server never sees them.</summary>
        internal static string NewConnectUrl()
        {
            var bytes = new byte[16];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);
            _code = Hex(bytes);
            _codeEnds = DateTime.UtcNow.AddMinutes(10);
            return $"{AllowedOrigin}/studio#studio&unity={_code}&product={Uri.EscapeDataString(Application.productName)}" +
                   "&folder=" + Uri.EscapeDataString(Path.GetFileName(ApplicationPaths.ProjectRoot));
        }

        internal static bool Start()
        {
            if (_listener != null)
                return true;

            _listener = Bind();
            if (_listener == null)
            {
                Debug.LogWarning($"[KitWright Web Link] Ports {FirstPort}-{FirstPort + PortCount - 1} are all taken, " +
                                 "so spritelens.com cannot see this Editor.");
                return false;
            }

            _trusted = EditorPrefs.GetString(TrustedPref, string.Empty);
            long.TryParse(SessionState.GetString(LastSeenKey, "0"), out _lastSeenTicks);
            _editorThread = new EditorThreadHelper();
            _cts = new CancellationTokenSource();
            _nextState = 0;
            RefreshState();
            EditorApplication.update += RefreshState;

            var (listener, port, editorThread, ct) = (_listener, Port, _editorThread, _cts.Token);
            _ = Task.Run(() => AcceptAsync(listener, port, editorThread, ct));
            return true;
        }

        internal static void Stop()
        {
            if (_listener == null)
                return;

            SessionState.SetString(LastSeenKey, _lastSeenTicks.ToString());
            EditorApplication.update -= RefreshState;
            _cts.Cancel();
            _listener.Stop();
            _editorThread.Dispose();
            _listener = null;
            _code = null;
            Port = 0;
        }

        // Kept as a hash, so what is stored on this computer cannot be sent back as the key.
        internal static string HashOf(string key)
        {
            using (var sha256 = SHA256.Create())
                return Hex(sha256.ComputeHash(Encoding.UTF8.GetBytes(key)));
        }

        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();

        private static Reply Pair(string code, string key)
        {
            if (_code == null || code != _code || DateTime.UtcNow > _codeEnds)
                return Reply.Error(403, "code");

            _code = null;
            var hash = HashOf(key);
            if (!_trusted.Contains(hash))
            {
                _trusted = _trusted.Length == 0 ? hash : _trusted + "," + hash;
                EditorPrefs.SetString(TrustedPref, _trusted);
            }

            return SeenState();
        }

        private static Reply SeenState()
        {
            Interlocked.Exchange(ref _lastSeenTicks, DateTime.Now.Ticks);
            return new Reply(200, _stateJson);
        }

        // The port held before a domain reload first, so an open page finds the project where it was.
        private static TcpListener Bind()
        {
            var previous = SessionState.GetInt(PortKey, FirstPort);
            for (var i = -1; i < PortCount; i++)
            {
                var port = i < 0 ? previous : FirstPort + i;
                var listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    if (Application.platform == RuntimePlatform.WindowsEditor)
                        listener.ExclusiveAddressUse = true;
                    listener.Start();
                }
                catch (SocketException)
                {
                    listener.Stop();
                    continue;
                }

                HttpMCPTransport.DisableHandleInheritance(listener.Server);
                SessionState.SetInt(PortKey, port);
                Port = port;
                return listener;
            }

            return null;
        }

        private static void RefreshState()
        {
            if (EditorApplication.timeSinceStartup < _nextState)
                return;

            _nextState = EditorApplication.timeSinceStartup + StateInterval;
            _stateJson = JsonUtility.ToJson(new State
            {
                v = Protocol,
                id = Pin,
                product = Application.productName,
                folder = Path.GetFileName(ApplicationPaths.ProjectRoot),
                unity = Application.unityVersion,
                playing = EditorApplication.isPlaying,
                paused = EditorApplication.isPaused,
                compiling = CompilationService.IsActuallyCompiling || EditorApplication.isUpdating,
                scene = SceneManager.GetActiveScene().name
            });
        }

        private static async Task AcceptAsync(TcpListener listener, int port, EditorThreadHelper editorThread, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException)
                {
                    // A peer that reset before it was accepted; the listener itself is still fine.
                    await Task.Delay(50).ConfigureAwait(false);
                    continue;
                }

                _ = Task.Run(() => ServeAsync(client, port, editorThread, ct));
            }
        }

        private static async Task ServeAsync(TcpClient client, int port, EditorThreadHelper editorThread, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    Request request;
                    Reply reply;

                    // Mono ignores the token of a read already waiting: closing the socket is what ends it.
                    using (var reading = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    using (reading.Token.Register(client.Close))
                    {
                        reading.CancelAfter(ReadTimeoutMs);
                        request = await ReadHeadAsync(stream).ConfigureAwait(false);
                        if (request == null)
                            return;

                        reply = Refuse(request, port);
                        if (reply == null && request.Method == "POST")
                            request.Body = await ReadBodyAsync(stream, request).ConfigureAwait(false);
                    }

                    if (reply == null)
                        reply = await AnswerAsync(request, editorThread).ConfigureAwait(false);
                    await SendAsync(stream, reply, request.Origin == AllowedOrigin).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
                {
                    // The page went away, or the Editor is reloading: nobody is left to answer.
                }
            }
        }

        // Everything that can be judged from the headers, so a refused page never gets its body read.
        private static Reply Refuse(Request request, int port)
        {
            if (request.Origin != AllowedOrigin)
                return Reply.Error(403, "origin");
            // A name rebound to 127.0.0.1 arrives with its own Host.
            if (request.Host != "127.0.0.1:" + port)
                return Reply.Error(403, "host");
            if (request.Method == "OPTIONS")
                return new Reply(204, string.Empty);

            var pair = request.Path == "/v1/pair";
            var post = pair || request.Path == "/v1/prefab";
            if (!post && request.Path != "/v1/state" && request.Path != "/v1/free")
                return Reply.Error(404, "route");
            if (request.Method != (post ? "POST" : "GET"))
                return Reply.Error(405, "method");
            // Says nothing about the project to a browser the person has not connected.
            if (request.Key == null || request.Key.Length < MinKeyLength || (!pair && !_trusted.Contains(HashOf(request.Key))))
                return Reply.Error(401, "pair");
            if (post && request.ContentLength > (pair ? MaxCodeBytes : MaxBodyBytes))
                return Reply.Error(413, "size");
            return post && request.ContentLength <= 0 ? Reply.Error(400, "body") : null;
        }

        private static async Task<Reply> AnswerAsync(Request request, EditorThreadHelper editorThread)
        {
            if (request.Path == "/v1/state")
                return SeenState();

            try
            {
                if (request.Path == "/v1/pair")
                {
                    var code = Encoding.ASCII.GetString(request.Body);
                    return await editorThread.ExecuteOnEditorThreadAsync(() => Pair(code, request.Key)).ConfigureAwait(false);
                }

                if (request.Path == "/v1/free")
                {
                    if (!WebLinkPrefab.IsSafeName(request.Name))
                        return Reply.Error(400, "name");
                    var free = await editorThread.ExecuteOnEditorThreadAsync(() => WebLinkPrefab.FreeName(request.Name)).ConfigureAwait(false);
                    return new Reply(200, JsonUtility.ToJson(new Free { free = free }));
                }

                var prefab = WebLinkPrefab.Parse(request.Body);
                return await editorThread.ExecuteOnEditorThreadAsync(() => new Reply(200, prefab.Import())).ConfigureAwait(false);
            }
            catch (WebLinkException ex)
            {
                return Reply.Error(ex.Status, ex.Code, ex.Message);
            }
            catch (EditorNotPumpingException)
            {
                return Reply.Error(503, "blocked");
            }
            catch (OperationCanceledException)
            {
                return Reply.Error(503, "busy");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                return Reply.Error(500, "failed");
            }
        }

        private static async Task<Request> ReadHeadAsync(NetworkStream stream)
        {
            var buffer = new byte[MaxHeaderBytes];
            var length = 0;
            var end = -1;
            while (end < 0)
            {
                if (length == buffer.Length)
                    return null;
                var read = await stream.ReadAsync(buffer, length, buffer.Length - length).ConfigureAwait(false);
                if (read == 0)
                    return null;
                length += read;
                end = Encoding.ASCII.GetString(buffer, 0, length).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }

            var lines = Encoding.ASCII.GetString(buffer, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var start = lines[0].Split(' ');
            if (start.Length != 3)
                return null;

            var query = start[1].IndexOf('?');
            var request = new Request
            {
                Method = start[0],
                Path = query < 0 ? start[1] : start[1].Substring(0, query),
                Name = query < 0 ? null : NameOf(start[1].Substring(query + 1))
            };
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0)
                    return null;
                var value = lines[i].Substring(colon + 1).Trim();
                switch (lines[i].Substring(0, colon).ToLowerInvariant())
                {
                    case "origin":
                        request.Origin = request.Origin == null ? value : string.Empty;
                        break;
                    case "host":
                        request.Host = request.Host == null ? value : string.Empty;
                        break;
                    case "authorization":
                        request.Key = request.Key == null && value.StartsWith("Bearer ", StringComparison.Ordinal) ? value.Substring(7) : string.Empty;
                        break;
                    case "content-length":
                        if (!long.TryParse(value, out request.ContentLength))
                            return null;
                        break;
                }
            }

            var bodyStart = end + 4;
            request.Early = new ArraySegment<byte>(buffer, bodyStart, length - bodyStart);
            return request;
        }

        private static string NameOf(string query)
        {
            foreach (var pair in query.Split('&'))
            {
                if (pair.StartsWith("name=", StringComparison.Ordinal))
                    return Uri.UnescapeDataString(pair.Substring(5));
            }

            return null;
        }

        private static async Task<byte[]> ReadBodyAsync(NetworkStream stream, Request request)
        {
            var body = new byte[request.ContentLength];
            var copied = Math.Min(body.Length, request.Early.Count);
            Buffer.BlockCopy(request.Early.Array, request.Early.Offset, body, 0, copied);
            while (copied < body.Length)
            {
                var read = await stream.ReadAsync(body, copied, body.Length - copied).ConfigureAwait(false);
                if (read == 0)
                    throw new IOException("The page went away in the middle of its request.");
                copied += read;
            }

            return body;
        }

        private static async Task SendAsync(NetworkStream stream, Reply reply, bool allowed)
        {
            var body = Encoding.UTF8.GetBytes(reply.Body);
            var head = $"HTTP/1.1 {reply.Status} {(HttpStatusCode)reply.Status}\r\n" +
                       "Content-Type: application/json; charset=utf-8\r\n" +
                       $"Content-Length: {body.Length}\r\n" +
                       "Cache-Control: no-store\r\n" +
                       "X-Content-Type-Options: nosniff\r\n" +
                       "Connection: close\r\n" +
                       (allowed
                           ? $"Access-Control-Allow-Origin: {AllowedOrigin}\r\n" +
                             "Access-Control-Allow-Methods: GET, POST\r\n" +
                             "Access-Control-Allow-Headers: Content-Type, Authorization\r\n" +
                             "Access-Control-Max-Age: 600\r\n" +
                             "Access-Control-Allow-Private-Network: true\r\n" +
                             "Vary: Origin\r\n"
                           : string.Empty) +
                       "\r\n";
            var bytes = Encoding.ASCII.GetBytes(head);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
        }

        private sealed class Request
        {
            public string Method;
            public string Path;
            public string Name;
            public string Origin;
            public string Host;
            public string Key;
            public long ContentLength;
            public ArraySegment<byte> Early;
            public byte[] Body;
        }

        private sealed class Reply
        {
            public readonly int Status;
            public readonly string Body;

            public Reply(int status, string body)
            {
                Status = status;
                Body = body;
            }

            public static Reply Error(int status, string code, string message = "") =>
                new Reply(status, JsonUtility.ToJson(new Problem { error = code, message = message }));
        }

        [Serializable]
        private sealed class State
        {
            public int v;
            public string id;
            public string product;
            public string folder;
            public string unity;
            public bool playing;
            public bool paused;
            public bool compiling;
            public string scene;
        }

        [Serializable]
        private sealed class Free
        {
            public string free;
        }

        [Serializable]
        private sealed class Problem
        {
            public string error;
            public string message;
        }
    }
}
