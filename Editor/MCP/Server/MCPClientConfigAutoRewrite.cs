// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    internal static class MCPClientConfigAutoRewrite
    {
        public static void Schedule(int port)
        {
            Threading.EditorThreadHelper.OnNextUpdate(() => Run(ClientConfigPanel.BuildServerUrl(port)));
        }

        public static void Run(string serverUrl)
        {
            var rewritten = new List<string>();

            foreach (var target in ClientConfigPanel.GetAllTargets())
            {
                foreach (var path in new[] { target.ProjectConfigPath, target.GlobalConfigPath })
                {
                    try
                    {
                        if (string.IsNullOrEmpty(path) || !File.Exists(path))
                            continue;

                        var serverName = ClientConfigPanel.ServerEntryName;

                        var global = string.Equals(path, target.GlobalConfigPath, StringComparison.OrdinalIgnoreCase);

                        var changed = target.IsToml
                            ? RewriteToml(path, serverName, serverUrl, global)
                            : RewriteJson(path, target.RootKey, serverName, serverUrl, global,
                                global && target.GlobalHoldsProjectEntries ? ApplicationPaths.ProjectRoot : null);

                        if (changed)
                            rewritten.Add($"{target.Name} ({path})");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[KitWright MCP Server] Config auto-rewrite failed for {target.Name} ({path}): {ex.Message}");
                    }
                }
            }

            if (rewritten.Count > 0)
                Debug.Log($"[KitWright MCP Server] Updated stale MCP config URL to {ServerToken.Redact(serverUrl)} for:\n{string.Join("\n", rewritten)}\nRestart or reload the client(s) to reconnect.");

            WarnAboutCommittableTokenCarriers(serverUrl);
        }

        private static void WarnAboutCommittableTokenCarriers(string serverUrl)
        {
            var token = ServerToken.ExtractToken(serverUrl);
            if (token.Length == 0)
                return;

            var carriers = TokenCarrierCandidates()
                .Where(path => Carries(path, token))
                .Where(path => FirstThisSession("committable|" + path))
                .ToList();

            if (carriers.Count > 0)
                System.Threading.Tasks.Task.Run(() => carriers.ForEach(ServerToken.WarnIfGitWouldCommit));
        }

        internal static IEnumerable<string> TokenCarrierCandidates()
        {
            var root = ApplicationPaths.ProjectRoot;
            return ClientConfigPanel.GetAllTargets()
                .Select(target => target.ProjectConfigPath)
                .Where(path => !string.IsNullOrEmpty(path))
                .Concat(new[] { Path.Combine(root, ".codebuddy", "settings.json"), Path.Combine(root, ".kilocode", "mcp.json") })
                .SelectMany(path => new[] { path, path + ".bak" })
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        internal static bool Carries(string path, string token)
        {
            try
            {
                return File.Exists(path) && File.ReadAllText(path).Contains(token);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        internal static bool RewriteJson(
            string configPath, string targetRootKey, string serverName, string serverUrl,
            bool leaveOtherProjectsAlone = false, string localProjectPath = null)
        {
            var json = ClientConfigPanel.ReadExistingConfig(configPath);
            if (json == null)
                return false;

            if (!(JsonCodec.Deserialize(JsonCodec.StripComments(json)) is Dictionary<string, object> root))
                return false;

            var rootKey = string.IsNullOrEmpty(targetRootKey) ? "mcpServers" : targetRootKey;
            var spans = StaleUrlSpans(
                configPath, json, root, serverUrl, leaveOtherProjectsAlone, rootKey, serverName);

            if (localProjectPath != null &&
                root.TryGetValue("projects", out var projectsObj) && projectsObj is Dictionary<string, object> projects)
            {
                var ours = ProjectIdentity.PinFromProjectPath(localProjectPath);
                foreach (var key in projects.Keys.Where(key => ProjectIdentity.PinFromProjectPath(key) == ours))
                    spans.AddRange(StaleUrlSpans(
                        configPath, json, root, serverUrl, false, "projects", key, rootKey, serverName));
            }

            if (spans.Count == 0)
                return false;

            var replacement = Newtonsoft.Json.JsonConvert.ToString(serverUrl);
            var updated = json;
            foreach (var span in spans.OrderByDescending(span => span.Start))
                updated = updated.Substring(0, span.Start) + replacement + updated.Substring(span.Start + span.Length);

            return WriteIfUnchanged(configPath, json, updated);
        }

        private static List<(int Start, int Length)> StaleUrlSpans(
            string configPath, string json, Dictionary<string, object> root, string serverUrl,
            bool leaveOtherProjectsAlone, params string[] entryPath)
        {
            var none = new List<(int Start, int Length)>();
            var entry = root;
            foreach (var key in entryPath)
            {
                if (!(entry.TryGetValue(key, out var child) && child is Dictionary<string, object> next))
                    return none;
                entry = next;
            }

            var stale = new List<string>();
            foreach (var key in ClientConfigPanel.UrlProperties)
            {
                if (entry.TryGetValue(key, out var value) &&
                    value is string existing &&
                    !UrlsEqual(existing, serverUrl))
                {
                    if (leaveOtherProjectsAlone && TargetsAnotherProject(existing))
                    {
                        WarnLeftAlone(configPath, existing);
                        continue;
                    }

                    stale.Add(existing);
                }
            }

            if (stale.Count == 0)
                return none;

            var urlSpans = JsonCodec.FindStringValues(json, entryPath.Select(EscapeKey).ToArray())
                .Where(span => ClientConfigPanel.UrlProperties.Contains(span.Key))
                .Select(span => (Start: span.Start, Length: span.Length, Text: json.Substring(span.Start, span.Length)))
                .ToList();

            var staleLiterals = stale.Distinct().Select(staleUrl => Newtonsoft.Json.JsonConvert.ToString(staleUrl)).ToList();
            if (staleLiterals.Any(literal => !urlSpans.Any(span => span.Text == literal)))
            {
                Debug.LogWarning($"[KitWright MCP Server] Config auto-rewrite left {configPath} alone: its URL is written in a form this rewrite cannot replace in place.");
                return none;
            }

            return urlSpans.Where(span => staleLiterals.Contains(span.Text))
                .Select(span => (span.Start, span.Length)).ToList();
        }

        private static string EscapeKey(string key)
        {
            var literal = Newtonsoft.Json.JsonConvert.ToString(key);
            return literal.Substring(1, literal.Length - 2);
        }

        internal static bool RewriteToml(
            string path, string serverName, string serverUrl, bool leaveOtherProjectsAlone = false)
        {
            var content = ClientConfigPanel.ReadExistingConfig(path);
            if (content == null || !ClientConfigPanel.TryFindMcpServerTable(content, serverName, out var start, out var end))
                return false;

            var section = content.Substring(start, end - start);
            if (leaveOtherProjectsAlone)
            {
                var current = ClientConfigPanel.TomlUrlValue(section);
                if (current != null && TargetsAnotherProject(current))
                {
                    WarnLeftAlone(path, current);
                    return false;
                }
            }

            var updated = ClientConfigPanel.SetTomlUrl(section, serverUrl);
            if (updated == section)
                return false;

            return WriteIfUnchanged(path, content, content.Substring(0, start) + updated + content.Substring(end));
        }

        internal static bool WriteIfUnchanged(string path, string original, string updated)
        {
            if (ClientConfigPanel.ReadExistingConfig(path) != original)
            {
                Debug.LogWarning($"[KitWright MCP Server] Config auto-rewrite left {path} alone: it changed while it was being edited. The next server start tries again.");
                return false;
            }

            AtomicFile.WriteAllText(path, updated);
            return true;
        }

        private static void WarnLeftAlone(string configPath, string existingUrl)
        {
            if (!FirstThisSession(configPath + "|" + ServerToken.Redact(existingUrl)))
                return;

            Debug.LogWarning(
                $"[KitWright MCP Server] Left the '{ClientConfigPanel.ServerEntryName}' entry in '{configPath}' alone: " +
                $"'{ServerToken.Redact(existingUrl)}' is pinned to a different project. If this project moved, press Configure to claim " +
                "the entry for its current path.");
        }

        internal static bool FirstThisSession(string warning)
        {
            var key = "KitWright.MCP.ConfigWarned." + warning;
            if (SessionState.GetBool(key, false))
                return false;

            SessionState.SetBool(key, true);
            return true;
        }

        private static bool TargetsAnotherProject(string url)
        {
            var pin = HttpMCPTransport.ExtractPin(url);
            if (pin.Length == 0)
                return false;

            var ours = ProjectIdentity.PinFromProjectPath(ApplicationPaths.ProjectRoot);
            return !string.Equals(pin, ours, StringComparison.OrdinalIgnoreCase);
        }

        private static bool UrlsEqual(string a, string b)
        {
            return string.Equals(
                a?.Trim().TrimEnd('/'),
                b?.Trim().TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);
        }
    }
}
