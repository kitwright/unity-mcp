// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.PackageManager;
using UnityEngine;
using Debug = UnityEngine.Debug;
#if UNITY_EDITOR_WIN
using KitWright.HotReload.Editor;
#endif

namespace KitWright.Editor.Tools.Helpers
{
    internal static class UnchangedGate
    {
        private static readonly long MaxAge = 30 * Stopwatch.Frequency;

        private static long _stamp;
        private static long _scriptsStamp = -1, _scannedStamp = -1, _importStamp = -1;
        private static long _scriptsAt, _scannedAt, _importAt;
        private static int _refreshes;

        internal static Func<long> Clock = Stopwatch.GetTimestamp;

        static UnchangedGate()
        {
            CompilationPipeline.compilationStarted += _ => _stamp++;
            CompilationPipeline.compilationFinished += _ => _stamp++;
            EditorApplication.playModeStateChanged += _ => _stamp++;
            Events.registeringPackages += _ => Close(lost: true);
            Events.registeredPackages += _ => Close(lost: true);
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
#if UNITY_EDITOR_WIN
                Harvest();
                _reloading = true;
                if (_watches == null)
                    SearchAllAgain();
#endif
                Close();
            };
        }

        internal static long Stamp()
        {
#if UNITY_EDITOR_WIN
            if (_off || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorUtility.scriptCompilationFailed ||
                Services.CompilationService.FailedCompileUtc != default)
                return -1;

            try
            {
                return ReadStamp();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[KitWright] Scripts are checked in full again: " + e.Message);
                _off = true;
                Close(lost: true);
                return -1;
            }
#else
            return -1;
#endif
        }

        internal static void Moved() => _stamp++;

        internal static bool ScriptsVouched(long stamp, bool scanned) =>
            scanned ? Holds(stamp, _scannedStamp, _scannedAt) : Holds(stamp, _scriptsStamp, _scriptsAt);

        internal static void VouchScripts(long stamp, bool scanned)
        {
            if (stamp < 0)
                return;

            _scriptsStamp = stamp;
            _scriptsAt = Clock();
            if (!scanned)
                return;

            _scannedStamp = stamp;
            _scannedAt = _scriptsAt;
        }

        internal static bool ImportVouched(long stamp) => Holds(stamp, _importStamp, _importAt);

        private static bool Holds(long stamp, long vouched, long at) => stamp >= 0 && stamp == vouched && Clock() - at < MaxAge;

        internal static int RefreshesSeen => _refreshes;

        internal static void VouchImport(long stamp, int refreshesBefore)
        {
            if (stamp < 0 || Stamp() < 0 || _refreshes == refreshesBefore)
                return;

            _importStamp = stamp;
            _importAt = Clock();
        }

        internal static void Close() => Close(lost: false);

        private static void Close(bool lost)
        {
            _stamp++;
#if UNITY_EDITOR_WIN
            if (_watches == null)
                return;

            var watches = _watches;
            _watches = null;
            foreach (var watch in watches)
            {
                lost |= !(watch.Read(Record) && watch.Listening && watch.StillThere);
                watch.Dispose();
            }

            if (!lost)
            {
                var waiting = _links == null ? _arrived : _arrived.Union(_looking);
                SessionState.SetString(ArrivedKey, string.Join("\n", waiting));
                return;
            }

            SearchAllAgain();
            _arrived.Clear();
            _links = null;
#endif
        }

        private sealed class Imports : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(
                string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths) => _stamp++;
        }

#if UNITY_EDITOR_WIN
        private const string LinksKey = "KitWright.UnchangedGate.Links";
        private const string ArrivedKey = "KitWright.UnchangedGate.Arrived";
        private const string Linked = "linked";
        private static readonly string[] EditorFolders = { "Library", "Temp", "Logs", "obj" };

        private static List<WindowsFolderWatch> _watches;
        private static string[] _roots;
        private static string _project;
        private static List<(string path, DateTime written)> _tarballs;
        private static string _defines;
        private static readonly List<string> _arrived = new List<string>();
        private static string[] _looking;
        private static Task<bool?> _links;
        private static bool _off;
        private static volatile bool _reloading;

        internal static Task LinkSearch => _links;
        internal static string[] LastLookedAt { get => _looking; set => _looking = value; }

        internal static string[] ExtraRoots;

        private static void SearchAllAgain()
        {
            if (SessionState.GetString(LinksKey, "") != Linked)
                SessionState.EraseString(LinksKey);
        }

        internal static void ForgetLinks()
        {
            Close();
            SessionState.EraseString(LinksKey);
            SessionState.EraseString(ArrivedKey);
            _arrived.Clear();
            _links = null;
            _off = false;
        }

        private static long ReadStamp()
        {
            if (_watches == null && !Open())
                return -1;

            foreach (var watch in _watches)
            {
                if (watch.Read(Record) && watch.Listening && watch.StillThere)
                    continue;

                Close(lost: true);
                return -1;
            }

            var defines = string.Join(";", EditorUserBuildSettings.activeScriptCompilationDefines);
            if (defines != _defines)
            {
                _defines = defines;
                _stamp++;
            }

            foreach (var (path, written) in _tarballs)
            {
                if (File.GetLastWriteTimeUtc(path) == written)
                    continue;

                Close(lost: true);
                return -1;
            }

            return LookForLinks() ? _stamp : -1;
        }

        private static bool LookForLinks()
        {
            Harvest();
            if (_links == null && _arrived.Count > 0 && !_off)
            {
                var paths = _looking = _arrived.ToArray();
                _arrived.Clear();
                _links = Task.Run(() => HasLinks(paths));
                _links.Wait(2);
                Harvest();
            }

            return !_off && _links == null && _arrived.Count == 0;
        }

        private static void Harvest()
        {
            if (_links == null || !_links.IsCompleted)
                return;

            var found = _links.Result;
            _links = null;
            if (found == false)
            {
                var clean = SessionState.GetString(LinksKey, "").Split('\n').Union(_looking.Intersect(_roots));
                SessionState.SetString(LinksKey, string.Join("\n", clean));
                return;
            }

            SessionState.SetString(LinksKey, found == true ? Linked : "");
            _off = true;
            Close();
        }

        private static void Record(string root, string path, bool appearedOrVanished)
        {
            if (Path.GetFileName(path).StartsWith("~UnityDirMonSyncFile~", StringComparison.Ordinal))
            {
                _refreshes++;
                return;
            }

            if (path[path.Length - 1] == '~' || EditorRefreshPipeline.IsUnityIgnoredScriptPath(path.Substring(root.Length).Replace('\\', '/')) ||
                (root.Length <= _project.Length && IsEditorFolder(path)))
                return;

            _stamp++;
            if (appearedOrVanished || (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                _arrived.Add(path);
        }

        private static bool IsEditorFolder(string path) => EditorFolders.Any(name =>
        {
            var folder = _project + Path.DirectorySeparatorChar + name;
            return IsBelow(path, folder) || path.Equals(folder, StringComparison.OrdinalIgnoreCase);
        });

        private static bool Open()
        {
            var known = SessionState.GetString(LinksKey, "");
            if (known == Linked)
            {
                _off = true;
                return false;
            }

            var project = _project = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
            var roots = new List<string>
            {
                Path.Combine(project, "Assets"), Path.Combine(project, "Packages"), Path.Combine(project, "ProjectSettings"),
            };
            var cache = Path.Combine(project, "Library", "PackageCache");
            if (Directory.Exists(cache))
                roots.Add(cache);

            _tarballs = new List<(string, DateTime)>();
            foreach (var package in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
            {
                if (package.source == PackageSource.Embedded || package.source == PackageSource.Local)
                    roots.Add(Path.GetFullPath(package.resolvedPath));
                else if (package.source == PackageSource.LocalTarball)
                {
                    var at = package.packageId.IndexOf("@file:", StringComparison.Ordinal);
                    var tarball = at < 0 ? null : Path.GetFullPath(Path.Combine(project, "Packages", package.packageId.Substring(at + 6)));
                    if (tarball == null || !File.Exists(tarball))
                    {
                        _off = true;
                        return false;
                    }

                    _tarballs.Add((tarball, File.GetLastWriteTimeUtc(tarball)));
                }
            }

            if (ExtraRoots != null)
                roots.AddRange(ExtraRoots);

            _roots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            _watches = new List<WindowsFolderWatch>();
            foreach (var root in _roots)
            {
                var watch = new WindowsFolderWatch(root, WindowsFolderWatch.Attributes);
                _watches.Add(watch);
                if (IsOnLocalNtfs(watch.FinalPath))
                    continue;

                _off = true;
                Close(lost: true);
                return false;
            }

            _stamp++;
            _defines = null;
            var done = known.Split('\n');
            var waiting = SessionState.GetString(ArrivedKey, "").Split('\n').Where(path => path.Length > 0);
            _arrived.AddRange(_roots.Where(root => !done.Contains(root)).Union(waiting)
                .Where(path => !_arrived.Contains(path) && (_links == null || !_looking.Contains(path))).ToArray());
            return true;
        }

        private static bool IsBelow(string path, string folder) =>
            path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        internal static bool IsOnLocalNtfs(string finalPath)
        {
            if (finalPath == null || finalPath.Length < 7 || !finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) || finalPath[5] != ':')
                return false;

            return WindowsFolderWatch.IsFixedNtfs(finalPath.Substring(4, 3));
        }

        internal static bool? HasLinks(string[] paths)
        {
            try
            {
                var entries = new Stack<FileSystemInfo>();
                foreach (var path in paths)
                {
                    var entry = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
                    if (entry.Exists)
                        entries.Push(entry);
                }

                while (entries.Count > 0 && !_reloading)
                {
                    var entry = entries.Pop();
                    try
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            return true;

                        if (entry is DirectoryInfo folder)
                        {
                            foreach (var child in folder.EnumerateFileSystemInfos())
                            {
                                if (child.Name[0] != '.' && child.Name[child.Name.Length - 1] != '~')
                                    entries.Push(child);
                            }

                            continue;
                        }

                        var names = WindowsFolderWatch.NameCount(entry.FullName);
                        if (names > 1)
                            return true;
                        if (names == 0 && File.Exists(entry.FullName))
                            return null;
                    }
                    catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                    {
                    }
                }

                return _reloading ? (bool?)null : false;
            }
            catch
            {
                return null;
            }
        }
#endif
    }
}
