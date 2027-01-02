// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using KitWright.Editor.Settings;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;

namespace KitWright.Editor.MCP.Server
{
    internal static class MCPToolListChangeNotifier
    {
        private const string HashKey = "KitWright.MCP.ExposedToolsHash";
        private const string VersionKey = "KitWright.MCP.ToolListVersion";
        private const string SeenKey = "KitWright.MCP.ToolListVersionSeen";

        private const long Unseen = -1;

        internal const string NotificationJson =
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}";

        private static long _version;
        private static readonly ConcurrentDictionary<string, long> _seen =
            new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static readonly SessionRecency _recency = new SessionRecency();

        private static volatile bool _persistedFlagDirty;
        private static bool _loaded;
        private static bool _updateHooked;

        public static void CheckForChanges(MCPToolExporter toolExporter)
        {
            try
            {
                LoadPersistedState();

                var hash = ComputeToolListHash(toolExporter);
                var previous = SessionState.GetString(HashKey, null);

                if (string.IsNullOrEmpty(previous))
                {
                    SessionState.SetString(HashKey, hash);
                }
                else if (!string.Equals(previous, hash, StringComparison.Ordinal))
                {
                    SessionState.SetString(HashKey, hash);
                    MarkChanged();
                    PluginDebugLogger.Log(
                        "[KitWright MCP Server] Exposed tool list changed; clients will be notified via tools/list_changed.");
                }

                if (!_updateHooked)
                {
                    _updateHooked = true;
                    EditorApplication.update += SyncPersistedFlag;
                }
            }
            catch (Exception ex)
            {
                PluginDebugLogger.Log("[KitWright MCP Server] Tool list change check failed: " + ex.Message);
            }
        }

        internal static void MarkChanged()
        {
            LoadPersistedState();
            SessionState.SetInt(VersionKey, (int)Interlocked.Increment(ref _version));
        }

        public static void Observe(string sessionId)
        {
            var key = Key(sessionId);
            _seen[key] = Interlocked.Read(ref _version);
            Track(key);
            _persistedFlagDirty = true;
        }

        public static bool TryConsumePending(string sessionId = null)
        {
            var key = Key(sessionId);
            var current = Interlocked.Read(ref _version);
            var seen = _seen.GetOrAdd(key, 0L);
            Track(key);
            if (seen >= current || !_seen.TryUpdate(key, current, seen))
                return false;

            _persistedFlagDirty = true;
            return true;
        }

        public static void RestorePending(string sessionId = null)
        {
            var key = Key(sessionId);
            _seen[key] = Unseen;
            Track(key);
            _persistedFlagDirty = true;
        }

        public static string BuildSseBody(string responseJson)
        {
            return "data: " + NotificationJson + "\n\n" +
                   "data: " + (responseJson ?? string.Empty) + "\n\n";
        }

        private static string Key(string sessionId) => sessionId ?? string.Empty;

        private static void Track(string key)
        {
            _recency.Touch(key);
            if (_recency.Evict(_seen, SessionRecency.MaxSessions) > 0)
                _persistedFlagDirty = true;
        }

        private static void LoadPersistedState()
        {
            if (_loaded)
                return;

            _loaded = true;
            Interlocked.Exchange(ref _version, SessionState.GetInt(VersionKey, 0));
            foreach (var line in SessionState.GetString(SeenKey, string.Empty).Split('\n'))
            {
                var tab = line.IndexOf('\t');
                if (tab >= 0 && long.TryParse(line.Substring(tab + 1), out var seen) && _seen.TryAdd(line.Substring(0, tab), seen))
                    _recency.Touch(line.Substring(0, tab));
            }

            if (_recency.Evict(_seen, SessionRecency.MaxSessions) > 0)
                _persistedFlagDirty = true;
        }

        private static void SyncPersistedFlag()
        {
            if (!_persistedFlagDirty)
                return;

            _persistedFlagDirty = false;
            var lines = new StringBuilder();
            foreach (var entry in _seen)
                lines.Append(entry.Key).Append('\t').Append(entry.Value).Append('\n');
            SessionState.SetString(SeenKey, lines.ToString());
        }

        private static string ComputeToolListHash(MCPToolExporter toolExporter)
        {
            var tools = new List<string>();
            foreach (var tool in toolExporter.ExportToolsJson())
                tools.Add(tool.Text);
            tools.Sort(StringComparer.Ordinal);

            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", tools)));
                return Convert.ToBase64String(bytes);
            }
        }
    }
}
