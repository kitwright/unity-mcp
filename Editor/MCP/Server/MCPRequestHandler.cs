// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.Services;
using KitWright.Editor.Settings;
using KitWright.Editor.Tools.Helpers;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    /// <summary>
    /// Handles MCP protocol requests (initialize, tools/list, tools/call, etc.)
    /// </summary>
    internal class MCPRequestHandler
    {
        // structuredContent only exists from this revision on.
        internal const string ProtocolVersion = "2025-06-18";

        private static readonly string[] SupportedProtocolVersions = { "2024-11-05", "2025-03-26", ProtocolVersion };

        // A client that gets back a version it does not speak is expected to drop the connection,
        // so echo what it asked for whenever we can serve it.
        internal static string NegotiateProtocolVersion(string requested) =>
            Array.IndexOf(SupportedProtocolVersions, requested) >= 0 ? requested : ProtocolVersion;

        private readonly MCPToolExporter _toolExporter;
        private readonly MCPExecutionBridge _executionBridge;
        private readonly MCPResourceProvider _resourceProvider;
        private readonly MCPPromptProvider _promptProvider;
        private readonly string _serverName;
        private readonly string _serverVersion;
        private readonly string _projectIdentity;
        private readonly string _spillDirectory;

        // Claude Code refuses a tool result over MAX_MCP_OUTPUT_TOKENS (25K tokens by default,
        // ~100 KB), and a refused result is a failed call. 64K chars is ~16K tokens, which leaves
        // the rest of the response room under the default cap.
        internal const int MaxInlineTextChars = 64 * 1024;
        // Claude Code saves a long successful result to a file, but keeps only both ends of an error past about 11k.
        internal const int MaxInlineErrorChars = 10 * 1024;
        internal const int SpillPreviewChars = 4 * 1024;
        internal const int SpilledOutputsKept = 20;
        private const string SpillDirRelative = "Library/KitWrightMcp/Outputs";

        // structuredContent only exists from 2025-06-18 on, so a client that negotiated an older
        // revision must not receive it. Kept per session: one handler serves every client, and a
        // single old client must not silently strip the field from everyone else's results. Requests
        // with no session id (plain HTTP POST) share the sessionless slot.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _negotiatedBySession
            = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        private readonly SessionRecency _negotiatedRecency = new SessionRecency();

        private static string SessionKey(MCPRequest request) =>
            string.IsNullOrEmpty(request?.SessionId) ? string.Empty : request.SessionId;

        private string NegotiatedFor(MCPRequest request)
        {
            var key = SessionKey(request);
            if (!_negotiatedBySession.TryGetValue(key, out var version))
                return ProtocolVersion;

            _negotiatedRecency.Touch(key);
            return version;
        }

        public MCPRequestHandler(
            MCPToolExporter toolExporter,
            MCPExecutionBridge executionBridge,
            MCPResourceProvider resourceProvider,
            MCPPromptProvider promptProvider,
            string serverName,
            string serverVersion,
            string projectIdentity)
        {
            _toolExporter = toolExporter ?? throw new ArgumentNullException(nameof(toolExporter));
            _executionBridge = executionBridge ?? throw new ArgumentNullException(nameof(executionBridge));
            _resourceProvider = resourceProvider ?? throw new ArgumentNullException(nameof(resourceProvider));
            _promptProvider = promptProvider ?? throw new ArgumentNullException(nameof(promptProvider));
            _serverName = string.IsNullOrWhiteSpace(serverName) ? "KitWright MCP Server" : serverName;
            _serverVersion = string.IsNullOrWhiteSpace(serverVersion) ? "0.0.0" : serverVersion;
            _projectIdentity = projectIdentity ?? string.Empty;
            // Resolved here, on the editor thread: a spill can run on a request thread, and Unity's
            // API is only guaranteed on the editor thread.
            _spillDirectory = Path.Combine(ApplicationPaths.ProjectRoot, SpillDirRelative);
        }

        public async Task<MCPResponse> HandleRequestAsync(MCPRequest request, CancellationToken ct)
        {
            try
            {
                if (request == null)
                    return CreateErrorResponse(null, -32600, "Invalid Request");

                if (request.JsonRpc != "2.0")
                    return CreateErrorResponse(request.Id, -32600, "Invalid Request: jsonrpc must be '2.0'");

                if (ShouldLogRequest(request.Method))
                    PluginDebugLogger.Log($"[KitWright MCP Server] Handling request: {request.Method}");

                return request.Method switch
                {
                    "initialize" => HandleInitialize(request),
                    // Spec MUST: a ping is answered with an empty result, never -32601.
                    "ping" => new MCPResponse { Id = request.Id, Result = new Dictionary<string, object>() },
                    "notifications/initialized" => null,
                    "notifications/cancelled" => HandleCancelled(request),
                    "logging/setLevel" => HandleLoggingSetLevel(request),
                    "tools/list" => HandleToolsList(request),
                    "tools/call" => await HandleToolsCallAsync(request, ct),
                    "prompts/list" => HandlePromptsList(request),
                    "prompts/get" => HandlePromptsGet(request),
                    "resources/list" => HandleResourcesList(request),
                    "resources/read" => HandleResourcesRead(request),
                    "resources/templates/list" => HandleResourceTemplatesList(request),
                    _ when request.Method != null && request.Method.StartsWith("notifications/") => null,
                    _ => CreateErrorResponse(request.Id, -32601, $"Method not found: {request.Method}")
                };
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright MCP Server] Error handling request: {ex.Message}\n{ex.StackTrace}");
                return CreateErrorResponse(request?.Id, -32603, $"Internal error: {ex.Message}");
            }
        }

        private MCPResponse HandleLoggingSetLevel(MCPRequest request)
        {
            if (request.Params != null && request.Params.TryGetValue("level", out var levelObj) && levelObj is string levelName)
            {
                SSE.SSESessionManager.Instance.SetLoggingLevel(request.SessionId, levelName);
                return new MCPResponse { Id = request.Id, Result = new Dictionary<string, object>() };
            }

            return CreateErrorResponse(request.Id, -32602, "Invalid params: 'level' is required");
        }

        private MCPResponse HandleInitialize(MCPRequest request)
        {
            var requested = request.Params != null && request.Params.TryGetValue("protocolVersion", out var versionObj)
                ? versionObj as string
                : null;

            var negotiated = NegotiateProtocolVersion(requested);
            var sessionKey = SessionKey(request);
            _negotiatedBySession[sessionKey] = negotiated;
            _negotiatedRecency.Touch(sessionKey);
            _negotiatedRecency.Evict(_negotiatedBySession, SessionRecency.MaxSessions);
            MCPToolListChangeNotifier.Observe(request.SessionId);

            var result = new Dictionary<string, object>
            {
                ["protocolVersion"] = negotiated,
                ["serverInfo"] = new Dictionary<string, object>
                {
                    ["name"] = _serverName,
                    ["version"] = _serverVersion
                },
                ["kitwright"] = new Dictionary<string, object>
                {
                    ["projectIdentity"] = _projectIdentity,
                    ["projectIdentityVersion"] = ProjectIdentity.IdentityVersion
                },
                ["capabilities"] = new Dictionary<string, object>
                {
                    // listChanged: the server piggybacks notifications/tools/list_changed
                    // onto the next POST response (SSE) after the exposed tool set changes.
                    ["tools"] = new Dictionary<string, object> { ["listChanged"] = true },
                    ["resources"] = new Dictionary<string, object>(),
                    ["prompts"] = new Dictionary<string, object>(),
                    ["logging"] = new Dictionary<string, object>()
                },
                ["instructions"] = _toolExporter.BuildInstructions()
            };

            PluginDebugLogger.Log("[KitWright MCP Server] Initialized successfully");
            return new MCPResponse { Id = request.Id, Result = result };
        }

        private MCPResponse HandleToolsList(MCPRequest request)
        {
            var tools = _toolExporter.ExportToolsJson();
            PluginDebugLogger.Log($"[KitWright MCP Server] Returning {tools.Count} tools");

            return new MCPResponse
            {
                Id = request.Id,
                Result = new Dictionary<string, object> { ["tools"] = tools }
            };
        }

        private static MCPResponse HandleCancelled(MCPRequest request)
        {
            if (request.Params != null && request.Params.TryGetValue("requestId", out var requestId))
                RequestCancellation.Cancel(request.SessionId, requestId);
            return null;
        }

        private async Task<MCPResponse> HandleToolsCallAsync(MCPRequest request, CancellationToken ct)
        {
            try
            {
                if (!request.Params.TryGetValue("name", out var nameObj) || !(nameObj is string toolName))
                    return CreateErrorResponse(request.Id, -32602, "Invalid params: 'name' is required");

                // Running on defaults what was sent in the wrong shape can do what the caller ruled out (save: false).
                request.Params.TryGetValue("arguments", out var raw);
                if (raw != null && !(raw is Dictionary<string, object>) && !"".Equals(raw) &&
                    !(raw is System.Collections.ICollection empty && empty.Count == 0))
                    return CreateErrorResponse(request.Id, -32602, "Invalid params: 'arguments' must be an object");

                var arguments = raw as Dictionary<string, object> ?? new Dictionary<string, object>();

                PluginDebugLogger.Log($"[KitWright MCP Server] Calling tool: {toolName}");
                var result = await _executionBridge.ExecuteToolAsync(
                    toolName, arguments, ct, RequestCancellation.CallKey(request.SessionId, request.Id));

                // Version strings are ISO dates, so ordinal compare is a revision compare.
                var structured = string.CompareOrdinal(NegotiatedFor(request), ProtocolVersion) >= 0;

                return new MCPResponse
                {
                    Id = request.Id,
                    Result = BuildCallResult(result, structured, toolName, _spillDirectory)
                };
            }
            // The service answers a cancelled or timed out call itself; a queued one ending here is not an error.
            catch (OperationCanceledException)
            {
                return CreateErrorResponse(request.Id, -32800, MCPServerService.CancelledMessage);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright MCP Server] Error executing tool: {ex.Message}");
                return CreateErrorResponse(request.Id, -32603, $"Tool execution failed: {ex.Message}");
            }
        }

        internal static Dictionary<string, object> BuildCallResult(string result, bool structured, string toolName, string spillDirectory)
        {
            var content = BuildContentFromResult(result);
            var limit = result?.Length > MaxInlineErrorChars && ToolResultFormatter.IsError(result)
                ? MaxInlineErrorChars
                : MaxInlineTextChars;
            var spilled = SpillOversizedText(content, toolName, spillDirectory, limit);
            var callResult = new Dictionary<string, object> { ["content"] = content };

            // structuredContent is the same payload again, so a spilled result drops it. So does one
            // with an image block: Codex shows the model structuredContent alone when it is there.
            if (structured && !spilled && content.Count == 1 && TryParseEnvelope(result, out var envelope, out var isError))
            {
                callResult["structuredContent"] = envelope;
                if (isError)
                    callResult["isError"] = true;
            }
            else if (ToolResultFormatter.IsError(result))
            {
                callResult["isError"] = true;
            }

            return callResult;
        }

        // Only text spills: an image block is sized by the capture tools and is not read as tokens.
        internal static bool SpillOversizedText(List<Dictionary<string, object>> content, string toolName, string directory,
            int limit = MaxInlineTextChars)
        {
            var spilled = false;
            foreach (var block in content)
            {
                if (!block.TryGetValue("type", out var type) || !"text".Equals(type) ||
                    !block.TryGetValue("text", out var value) || !(value is string text) ||
                    text.Length <= limit)
                    continue;

                string path;
                try
                {
                    path = WriteSpillFile(text, toolName, directory);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Inline is what the call returned before spilling existed: a client may still
                    // refuse it, but that beats losing the result to a disk error.
                    Debug.LogWarning($"[KitWright MCP Server] Could not spill the {text.Length}-char result of {toolName}: {ex.Message}");
                    continue;
                }

                var preview = char.IsHighSurrogate(text[SpillPreviewChars - 1]) ? SpillPreviewChars - 1 : SpillPreviewChars;
                var shown = text.Substring(0, preview);
                var which = $"The first {preview} characters follow.";
                if (limit == MaxInlineErrorChars)
                {
                    // An error envelope ends with its hint.
                    var tail = text.Length - SpillPreviewChars;
                    if (char.IsLowSurrogate(text[tail]))
                        tail++;
                    which = $"The first {preview} and last {text.Length - tail} characters follow.";
                    shown += "\n\n[...]\n\n" + text.Substring(tail);
                }

                block["text"] =
                    $"This result is {text.Length} characters, over the {limit}-character inline limit, so all of it was written to {path}. " +
                    "Read that file with your own file tools (read_file returns only the start of a long file), " +
                    "or repeat the call with the tool's paging or max_* parameters for a smaller answer. " +
                    which + "\n\n" + shown;
                spilled = true;
            }

            return spilled;
        }

        private static string WriteSpillFile(string text, string toolName, string directory)
        {
            Directory.CreateDirectory(directory);
            var safeName = Regex.Replace(toolName ?? string.Empty, "[^A-Za-z0-9_-]", "_");
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
            var path = Path.Combine(directory, $"{stamp}_{safeName}.txt");
            File.WriteAllText(path, text);

            // Name order is creation order unless the clock went back, and the answer names the new file.
            foreach (var stale in Directory.GetFiles(directory, "*.txt")
                         .Where(file => Path.GetFileName(file) != Path.GetFileName(path))
                         .OrderByDescending(file => file, StringComparer.Ordinal)
                         .Skip(SpilledOutputsKept - 1))
            {
                try
                {
                    File.Delete(stale);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A reader still holds it open; the next spill deletes it.
                }
            }

            return path;
        }

        private MCPResponse HandlePromptsList(MCPRequest request)
        {
            return new MCPResponse
            {
                Id = request.Id,
                Result = new Dictionary<string, object>
                {
                    ["prompts"] = _promptProvider.ListPrompts()
                }
            };
        }

        private MCPResponse HandlePromptsGet(MCPRequest request)
        {
            if (request.Params == null ||
                !request.Params.TryGetValue("name", out var nameObj) ||
                !(nameObj is string promptName) ||
                string.IsNullOrWhiteSpace(promptName))
            {
                return CreateErrorResponse(request.Id, -32602, "Invalid params: 'name' is required");
            }

            var arguments = request.Params.ContainsKey("arguments") && request.Params["arguments"] is Dictionary<string, object> args
                ? args
                : new Dictionary<string, object>();

            var prompt = _promptProvider.GetPrompt(promptName, arguments);
            if (prompt == null)
                return CreateErrorResponse(request.Id, -32602, $"Invalid params: no prompt '{promptName}'. Prompts: " +
                    string.Join(", ", _promptProvider.ListPrompts().Select(known => known["name"])));

            return new MCPResponse { Id = request.Id, Result = prompt };
        }

        private MCPResponse HandleResourcesList(MCPRequest request)
        {
            return new MCPResponse
            {
                Id = request.Id,
                Result = new Dictionary<string, object>
                {
                    ["resources"] = _resourceProvider.ListResources()
                }
            };
        }

        private MCPResponse HandleResourcesRead(MCPRequest request)
        {
            if (request.Params == null ||
                !request.Params.TryGetValue("uri", out var uriObj) ||
                !(uriObj is string uri) ||
                string.IsNullOrWhiteSpace(uri))
            {
                return CreateErrorResponse(request.Id, -32602, "Invalid params: 'uri' is required");
            }

            var resource = _resourceProvider.ReadResource(uri);
            return resource == null
                ? CreateErrorResponse(request.Id, -32002, "Resource not found: " + uri)
                : new MCPResponse { Id = request.Id, Result = resource };
        }

        private MCPResponse HandleResourceTemplatesList(MCPRequest request)
        {
            return new MCPResponse
            {
                Id = request.Id,
                Result = new Dictionary<string, object>
                {
                    ["resourceTemplates"] = _resourceProvider.ListResourceTemplates()
                }
            };
        }

        private const string ImageDataUriPrefix = "data:image/";
        private const string Base64Marker = ";base64,";

        // A capture run inside batch_execute is not a bare data URI but a string value in its JSON,
        // which the client would otherwise receive as hundreds of KB of base64 text. The lookbehind
        // leaves a URI quoted inside another string alone. Base64 carries no quote or backslash, so
        // the closing quote is the end of the value.
        private static readonly System.Text.RegularExpressions.Regex EmbeddedImageDataUri =
            new System.Text.RegularExpressions.Regex(
                "(?<!\\\\)\"data:(image/[A-Za-z0-9.+-]+)(?:;note=([^;,\"\\\\]*))?;base64,([A-Za-z0-9+/=]*)\"",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        internal static List<Dictionary<string, object>> BuildContentFromResult(string result)
        {
            var content = new List<Dictionary<string, object>>();

            // Any base64 image, not only PNG: a screenshot that crossed a wire arrives JPEG-encoded
            // because a downscaled PNG is still an order of magnitude larger, and pinning the prefix to
            // one format silently turned those into half a megabyte of base64 text in the transcript.
            var marker = result != null && result.StartsWith(ImageDataUriPrefix, StringComparison.Ordinal)
                ? result.IndexOf(Base64Marker, StringComparison.Ordinal)
                : -1;

            if (marker > 0)
            {
                var header = result.Substring("data:".Length, marker - "data:".Length).Split(new[] { ";note=" }, StringSplitOptions.None);
                content.Add(ImageBlock(header[0], result.Substring(marker + Base64Marker.Length)));
                content.Add(new Dictionary<string, object>
                {
                    ["type"] = "text",
                    ["text"] = "Screenshot captured successfully." +
                               (header.Length > 1 ? " " + Uri.UnescapeDataString(header[1]) : string.Empty)
                });
            }
            else
            {
                var images = new List<Dictionary<string, object>>();
                content.Add(new Dictionary<string, object>
                {
                    ["type"] = "text", ["text"] = LiftEmbeddedImages(result, images)
                });
                content.AddRange(images);
            }

            return content;
        }

        // Each embedded image becomes {"image_index": N}, N counting this response's image blocks from 0.
        // structuredContent goes through the same pass, so the two agree on N.
        internal static string LiftEmbeddedImages(string result, List<Dictionary<string, object>> images)
        {
            if (result == null || result.IndexOf("\"" + ImageDataUriPrefix, StringComparison.Ordinal) < 0)
                return result;

            var index = 0;
            return EmbeddedImageDataUri.Replace(result, match =>
            {
                images?.Add(ImageBlock(match.Groups[1].Value, match.Groups[3].Value));
                var note = match.Groups[2].Success
                    ? ",\"note\":" + Newtonsoft.Json.JsonConvert.ToString(Uri.UnescapeDataString(match.Groups[2].Value))
                    : string.Empty;
                return "{\"image_index\":" + index++ + note + "}";
            });
        }

        private static Dictionary<string, object> ImageBlock(string mimeType, string base64Data) =>
            new Dictionary<string, object>
            {
                ["type"] = "image",
                ["data"] = base64Data,
                ["mimeType"] = mimeType
            };

        // Only the {success, ...} envelope is promoted to structuredContent, so free-form JSON
        // (or JSON-looking text) from a tool never lands there unvalidated.
        internal static bool TryParseEnvelope(string result, out object envelope, out bool isError)
        {
            envelope = null;
            isError = false;
            result = LiftEmbeddedImages(result, null);

            if (string.IsNullOrEmpty(result) || result[0] != '{')
                return false;

            try
            {
                var parsed = KitWright.Editor.Tools.Helpers.JsonParse.Object(result);
                if (parsed["success"]?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean)
                    return false;

                // JsonCodec only understands plain dictionaries/lists, not JTokens.
                envelope = ToPlainObject(parsed);
                isError = !parsed.Value<bool>("success");
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static object ToPlainObject(Newtonsoft.Json.Linq.JToken token)
        {
            switch (token.Type)
            {
                case Newtonsoft.Json.Linq.JTokenType.Object:
                    var dict = new Dictionary<string, object>();
                    foreach (var property in ((Newtonsoft.Json.Linq.JObject)token).Properties())
                        dict[property.Name] = ToPlainObject(property.Value);
                    return dict;
                case Newtonsoft.Json.Linq.JTokenType.Array:
                    var list = new List<object>();
                    foreach (var item in (Newtonsoft.Json.Linq.JArray)token)
                        list.Add(ToPlainObject(item));
                    return list;
                case Newtonsoft.Json.Linq.JTokenType.Integer:
                    return token.ToObject<long>();
                case Newtonsoft.Json.Linq.JTokenType.Float:
                    return token.ToObject<double>();
                case Newtonsoft.Json.Linq.JTokenType.Boolean:
                    return token.ToObject<bool>();
                case Newtonsoft.Json.Linq.JTokenType.Null:
                    return null;
                default:
                    return token.ToString();
            }
        }

        private MCPResponse CreateErrorResponse(object requestId, int code, string message)
        {
            return new MCPResponse
            {
                Id = requestId,
                Error = new MCPError { Code = code, Message = message }
            };
        }

        private static bool ShouldLogRequest(string method)
        {
            switch (method)
            {
                case null:
                case "initialize":
                case "ping":
                case "notifications/initialized":
                case "notifications/cancelled":
                case "resources/list":
                case "resources/read":
                case "resources/templates/list":
                case "tools/list":
                case "prompts/list":
                    return false;
                default:
                    return !method.StartsWith("notifications/", StringComparison.Ordinal);
            }
        }
    }
}
