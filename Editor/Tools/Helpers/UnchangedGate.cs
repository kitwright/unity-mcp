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
    /// <summary>
    /// Proof that no file changed since a full check, so the next one need not stat every script, walk the folders or
    /// refresh. NTFS queues a change record as part of the file operation, so a queue found empty now means nothing has
    /// changed up to now. Windows only; elsewhere, and in any doubt, <see cref="Stamp"/> is -1 and the full path runs.
    /// A proof is good for 30 s, which bounds what no record tells: a write whose handle is still open, a custom asset
    /// dependency registered by code, and a write through a link that was never looked for (made while the watches were
    /// closed, or from outside the project). A write through a memory mapping is not seen by the full check either.
    /// </summary>
    internal static class UnchangedGate
    {
        private static readonly long MaxAge = 30 * Stopwatch.Frequency;

        private static long _stamp;
        private static long _scriptsStamp = -1, _scannedStamp = -1, _importStamp = -1;
        private static long _scriptsAt, _scannedAt, _importAt;
        private static int _refreshes;

        /// <summary>Test seam. Monotonic.</summary>
        internal static Func<long> Clock = Stopwatch.GetTimestamp;

        static UnchangedGate()
        {
            CompilationPipeline.compilationStarted += _ => _stamp++;
            CompilationPipeline.compilationFinished += _ => _stamp++;
            EditorApplication.playModeStateChanged += _ => _stamp++;
            // No reload need follow, and a link made before the watches open again leaves no record.
            Events.registeringPackages += _ => Close(lost: true);
            Events.registeredPackages += _ => Close(lost: true);
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
#if UNITY_EDITOR_WIN
                Harvest();
                _reloading = true;
                // Nobody has watched since the domain loaded, or since a Close: a link made meanwhile left no record here.
                if (_watches == null)
                    SearchAllAgain();
#endif
                Close();
            };
        }

        /// <summary>A number that goes up with every change, or -1 when there is no proof to be had now. Main thread.</summary>
        internal static long Stamp()
        {
#if UNITY_EDITOR_WIN
            // While a failed compile is on record the callers differ on whether its scripts are pending.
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

        /// <summary>Something that leaves no record may have changed what the next check would find.</summary>
        internal static void Moved() => _stamp++;

        internal static bool ScriptsVouched(long stamp, bool scanned) =>
            scanned ? Holds(stamp, _scannedStamp, _scannedAt) : Holds(stamp, _scriptsStamp, _scriptsAt);

        /// <summary><paramref name="stamp"/> was taken before the check read anything: a change during it shows at the next look.</summary>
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

        /// <summary>How many times Unity's own file showed up in a watched folder. Taken before a refresh, for <see cref="VouchImport"/>.</summary>
        internal static int RefreshesSeen => _refreshes;

        /// <summary>
        /// After a refresh. One under StartAssetEditing does nothing, StopAssetEditing does not make up for it, and no API
        /// tells that state. A refresh that is carried out writes ~UnityDirMonSyncFile~ into the watched folders before it
        /// returns, so it is only vouched for when that record arrived.
        /// </summary>
        internal static void VouchImport(long stamp, int refreshesBefore)
        {
            // Reads what the refresh queued.
            if (stamp < 0 || Stamp() < 0 || _refreshes == refreshesBefore)
                return;

            _importStamp = stamp;
            _importAt = Clock();
        }

        /// <summary>Forgets every proof, and the watches with it.</summary>
        internal static void Close() => Close(lost: false);

        // lost: what changed may not all be known.
        private static void Close(bool lost)
        {
            _stamp++;
#if UNITY_EDITOR_WIN
            if (_watches == null)
                return;

            // What is still queued goes with the handles: it is read first, and kept for the next Open.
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

            // A link may be among what is unknown, and a search under way started before that.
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
        // Looking for links opens every file, so it is done once an Editor session and kept here across reloads:
        // "linked", or the roots that were looked through and hold none. After that only what arrives is looked at.
        // "Arrived" holds what came in and was not looked at when the watches closed.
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

        /// <summary>Test seams: the search for links that the gate waits for, and what the last one was given.</summary>
        internal static Task LinkSearch => _links;
        internal static string[] LastLookedAt { get => _looking; set => _looking = value; }

        /// <summary>Test seam: folders watched as a local package's are.</summary>
        internal static string[] ExtraRoots;

        private static void SearchAllAgain()
        {
            if (SessionState.GetString(LinksKey, "") != Linked)
                SessionState.EraseString(LinksKey);
        }

        /// <summary>Test seam: as in a new Editor session.</summary>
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

        // True once everything that arrived has been looked at and no link was found.
        private static bool LookForLinks()
        {
            Harvest();
            if (_links == null && _arrived.Count > 0 && !_off)
            {
                var paths = _looking = _arrived.ToArray();
                _arrived.Clear();
                _links = Task.Run(() => HasLinks(paths));
                // A few new files are looked at in no time, which spares this call the full check.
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

            // A link: shut for the session. Could not look: shut until the next reload, which looks again.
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

            // What Unity ignores changes nothing it imports or compiles, and neither does what it writes into its own
            // folders, seen by a package folder that holds the project.
            if (path[path.Length - 1] == '~' || EditorRefreshPipeline.IsUnityIgnoredScriptPath(path.Substring(root.Length).Replace('\\', '/')) ||
                (root.Length <= _project.Length && IsEditorFolder(path)))
                return;

            _stamp++;
            // A folder turned into a junction is reported as changed, nothing more.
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
                    // name@file:path, the path relative to Packages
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

            // A root inside another one keeps its own watch: the outer one reads its paths as ignored ones ("pkg~/x.cs").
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
            // \\?\C:\...; a share reads \\?\UNC\..., a volume mounted without a letter \\?\Volume{...}\...
            if (finalPath == null || finalPath.Length < 7 || !finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) || finalPath[5] != ':')
                return false;

            return WindowsFolderWatch.IsFixedNtfs(finalPath.Substring(4, 3));
        }

        // Nothing is reported from behind a junction or a symbolic link, nor for a write through a file's other name.
        // True when one is at or below a path, null when something there could not be looked at. Off the main thread:
        // it opens every file.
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
                    // Gone since it was listed: that is a record of its own.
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
