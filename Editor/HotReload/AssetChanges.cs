// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using Debug = UnityEngine.Debug;

namespace KitWright.HotReload.Editor
{
    /// <summary>
    /// The engine turns Unity's auto refresh off, so a texture, prefab or asmdef saved outside the Editor would
    /// never be noticed: this imports what changed (or asks for a recompile when the change is to the build itself).
    /// </summary>
    internal static class AssetChanges
    {
        // A burst of events (a branch switch) is cheaper as one refresh than as one import each.
        private const int RefreshAbove = 50;

        // Scenes the user may have open, debug files, and the leftovers editors and browsers write while they save.
        private static readonly HashSet<string> Skipped = new HashSet<string>
        {
            ".meta", ".unity", ".pdb", ".mdb", ".tmp", ".temp", ".part", ".crdownload", ".swp", ".swx", ".bak", ".orig", ".lock",
        };
        private static readonly HashSet<string> BuildFiles = new HashSet<string> { ".asmdef", ".asmref", ".rsp", ".additionalfile" };
        private static readonly HashSet<string> Plugins = new HashSet<string> { ".dll", ".bundle", ".dylib", ".so", ".aar", ".jar", ".a", ".java", ".cpp" };

        private static readonly ConcurrentDictionary<string, long> lastEvent = new ConcurrentDictionary<string, long>();
        // A script that appeared or vanished needs Unity to import it; an edit of one is the patch server's.
        private static readonly ConcurrentDictionary<string, bool> scriptListChanged = new ConcurrentDictionary<string, bool>();
        private static readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        // serverWatches: the patch server only sees Assets and the project's own Packages folder.
        private static readonly List<(string dir, string prefix, bool serverWatches)> roots = new List<(string, string, bool)>();
        private static bool started;

        // A file that vanished is only deleted from the asset database once it stays away: tools that save by deleting
        // and writing again, slowly, would otherwise cost the asset its .meta and every reference to it.
        private static readonly Dictionary<string, long> missing = new Dictionary<string, long>();
        private static volatile bool lostEvents;

        public static void Poll()
        {
            if (!started) Start();
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;

            var now = Stopwatch.GetTimestamp();
            if (lostEvents)
            {
                // A full watcher buffer drops events without saying which: ask Unity to look at everything.
                lostEvents = false;
                AssetDatabase.Refresh();
                return;
            }
            if (missing.Count > 0) SettleMissing(now);
            if (lastEvent.IsEmpty) return;

            var quiet = Stopwatch.Frequency / 3;
            var due = lastEvent.Where(e => now - e.Value >= quiet).Select(e => e.Key).ToList();
            if (due.Count == 0) return;
            foreach (var path in due) lastEvent.TryRemove(path, out _);

            if (due.Count > RefreshAbove)
            {
                AssetDatabase.Refresh();
                return;
            }
            foreach (var path in due) Apply(path, now);
        }

        private static void SettleMissing(long now)
        {
            foreach (var pair in missing.Where(m => now - m.Value >= Stopwatch.Frequency * 3).ToList())
            {
                missing.Remove(pair.Key);
                var asset = ToAssetPath(pair.Key);
                if (asset == null || File.Exists(pair.Key)) continue;
                try { AssetDatabase.DeleteAsset(asset); }
                catch (Exception e) { Debug.LogWarning($"[KitWright Hot Reload] Could not remove {asset}: {e.Message}"); }
            }
        }

        private static void Start()
        {
            started = true;
            roots.Add((Path.GetFullPath("Assets"), "Assets", true));
            try
            {
                var projectPackages = Path.GetFullPath("Packages") + Path.DirectorySeparatorChar;
                foreach (var package in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
                    if (package.source == PackageSource.Embedded || package.source == PackageSource.Local)
                    {
                        var dir = Path.GetFullPath(package.resolvedPath);
                        roots.Add((dir, "Packages/" + package.name, dir.StartsWith(projectPackages, StringComparison.OrdinalIgnoreCase)));
                    }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[KitWright Hot Reload] Could not list the packages whose files are watched: " + e.Message);
            }

            foreach (var dir in roots.Select(r => r.dir).Distinct())
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    var watcher = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
                    };
                    watcher.Error += (_, __) => lostEvents = true;
                    var watched = dir;
                    watcher.Changed += (_, e) => Record(watched, e.FullPath, false);
                    watcher.Created += (_, e) => Record(watched, e.FullPath, true);
                    watcher.Deleted += (_, e) => Record(watched, e.FullPath, true);
                    watcher.Renamed += (_, e) => { Record(watched, e.OldFullPath, true); Record(watched, e.FullPath, true); };
                    watcher.EnableRaisingEvents = true;
                    watchers.Add(watcher);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[KitWright Hot Reload] Not watching {dir} for asset changes: {e.Message}");
                }
            }
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                foreach (var watcher in watchers) watcher.Dispose();
                watchers.Clear();
            };
        }

        private static void Record(string root, string fullPath, bool listChanged)
        {
            if (IsHidden(root, fullPath)) return;
            lastEvent[fullPath] = Stopwatch.GetTimestamp();
            if (listChanged && fullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) scriptListChanged[fullPath] = true;
        }

        // Unity ignores a folder or file that starts with a dot or ends with a tilde, and editors leave such temp files.
        // Only the part below the watched folder counts: the project itself may live under a folder like that.
        private static bool IsHidden(string root, string fullPath)
        {
            var relative = fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? fullPath.Substring(root.Length) : fullPath;
            return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part.Length > 0 && (part[0] == '.' || part[0] == '~' || part[part.Length - 1] == '~'));
        }

        private static void Apply(string fullPath, long now)
        {
            var extension = Path.GetExtension(fullPath).ToLowerInvariant();
            if (extension.Contains("___jb_")) return;
            // A folder moved, renamed or removed from outside: only a refresh knows what that did to the assets inside.
            // One Unity made itself is already in its database, and a refresh would compile the edits it has not seen.
            if (extension.Length == 0)
            {
                var folder = ToAssetPath(fullPath);
                if (folder != null && Directory.Exists(fullPath) != AssetDatabase.IsValidFolder(folder)) lostEvents = true;
                return;
            }
            if (extension == ".cs")
            {
                // No patch server behind a file: package, so Unity has to compile its edits.
                var listChanged = scriptListChanged.TryRemove(fullPath, out _) && DiffersFromUnity(fullPath);
                if (listChanged || !ServerWatches(fullPath)) HotReloadEngine.RequestRecompile();
                return;
            }
            if (Skipped.Contains(extension) || Directory.Exists(fullPath)) return;
            if (BuildFiles.Contains(extension) || Plugins.Contains(extension))
            {
                HotReloadEngine.RequestRecompile();
                return;
            }

            var asset = ToAssetPath(fullPath);
            if (asset == null) return;
            try
            {
                if (File.Exists(fullPath))
                {
                    missing.Remove(fullPath);
                    AssetDatabase.ImportAsset(asset);
                }
                else missing[fullPath] = now;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[KitWright Hot Reload] Could not refresh {asset}: {e.Message}");
            }
        }

        // Some editors save by writing a temp file and renaming it over the script, which looks like a new file.
        private static bool DiffersFromUnity(string fullPath)
        {
            var asset = ToAssetPath(fullPath);
            if (asset == null) return false;
            return File.Exists(fullPath) != !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(asset));
        }

        private static bool ServerWatches(string fullPath)
        {
            foreach (var (dir, _, serverWatches) in roots)
                if (fullPath.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return serverWatches;
            return true;
        }

        private static string ToAssetPath(string fullPath)
        {
            foreach (var (dir, prefix, _) in roots)
            {
                if (!fullPath.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                return prefix + "/" + fullPath.Substring(dir.Length + 1).Replace('\\', '/');
            }
            return null;
        }
    }
}
