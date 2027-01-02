// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Diagnostics;
using System.IO;
using KitWright.Editor.Settings;
using Newtonsoft.Json;

namespace KitWright.Editor.MCP.Server
{
    internal static class MCPInstanceRegistry
    {
        internal static string RootOverride;

        internal sealed class InstanceEntry
        {
            public int port;
            public string projectPath;
            public string projectName;
            public string projectIdentity;
            public int pid;
        }

        public static void Publish(int port, string projectPath, string projectName, string projectIdentity)
        {
            try
            {
                var path = EntryPath(projectPath);
                if (path == null)
                    return;

                Directory.CreateDirectory(RootDirectory);
                PruneDeadEntries();

                var entry = new InstanceEntry
                {
                    port = port,
                    projectPath = projectPath,
                    projectName = projectName,
                    projectIdentity = projectIdentity,
                    pid = Process.GetCurrentProcess().Id
                };

                File.WriteAllText(path, ServerJson.Serialize(entry, Formatting.Indented));
            }
            catch (Exception ex)
            {
                PluginDebugLogger.Log($"[KitWright] Could not publish instance registry entry: {ex.Message}");
            }
        }

        public static void Remove(string projectPath)
        {
            try
            {
                var path = EntryPath(projectPath);
                if (path != null && File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                PluginDebugLogger.Log($"[KitWright] Could not remove instance registry entry: {ex.Message}");
            }
        }

        internal static string RootDirectory =>
            RootOverride ?? Path.Combine(UserRoot(), "KitWright", "instances");

        private static string UserRoot()
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local))
                return local;

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        private static string EntryPath(string projectPath)
        {
            var pin = ProjectIdentity.PinFromProjectPath(projectPath);
            return string.IsNullOrEmpty(pin) ? null : Path.Combine(RootDirectory, pin + ".json");
        }

        private static void PruneDeadEntries()
        {
            foreach (var file in Directory.GetFiles(RootDirectory, "*.json"))
            {
                var entry = TryRead(file);
                if (entry == null || IsProcessAlive(entry.pid))
                    continue;

                try { File.Delete(file); }
                catch (Exception ex) { PluginDebugLogger.Log($"[KitWright] Could not prune {file}: {ex.Message}"); }
            }
        }

        private static InstanceEntry TryRead(string file)
        {
            try
            {
                var entry = ServerJson.Deserialize<InstanceEntry>(File.ReadAllText(file));
                return entry != null && entry.pid > 0 && entry.port > 0 ? entry : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsProcessAlive(int pid)
        {
            try
            {
                using (Process.GetProcessById(pid))
                    return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }
}
