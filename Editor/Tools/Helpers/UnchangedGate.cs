// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.PackageManager;
using UnityEngine;
#if UNITY_EDITOR_WIN
using KitWright.HotReload.Editor;
#endif

namespace KitWright.Editor.Tools.Helpers
{
    /// <summary>
    /// Proof that no file changed since a full check, so the next one need not stat every script, walk the folders or
    /// refresh. NTFS queues a change record as part of the file operation, so a queue found empty now means nothing has
    /// changed up to now. Windows only; elsewhere, and in any doubt, <see cref="Stamp"/> is -1 and the full path runs.
    /// Not seen, here or by the stat this replaces: a write through a memory mapping. Not seen here alone: a write whose
    /// handle is still open, and one through a hard link made outside the project after the links were last looked for.
    /// </summary>
    internal static class UnchangedGate
    {
        // One small asset of this package: imported again to learn whether imports run at all.
        private const string CanaryName = "/ThirdPartyNotices.txt";

        private static long _stamp;
        private static long _scriptsStamp = -1;
        private static long _scannedStamp = -1;
        private static long _importStamp = -1;
        private static string _canary;
        private static bool _importingCanary;
        private static bool _canaryImported;

        static UnchangedGate()
        {
            CompilationPipeline.compilationStarted += _ => _stamp++;
            CompilationPipeline.compilationFinished += _ => _stamp++;
            EditorApplication.playModeStateChanged += _ => _stamp++;
            Events.registeringPackages += _ => Close();
            Events.registeredPackages += _ => Close();
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
#if UNITY_EDITOR_WIN
                _reloading = true;
#endif
                Close();
            };
        }

        /// <summary>A number that goes up with every change, or -1 when there is no proof to be had now. Main thread.</summary>
        internal static long Stamp()
        {
#if UNITY_EDITOR_WIN
            if (_off || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorUtility.scriptCompilationFailed)
                return -1;

            try
            {
                return ReadStamp();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[KitWright] Scripts are checked in full again: " + e.Message);
                _off = true;
                Close();
                return -1;
            }
#else
            return -1;
#endif
        }

        internal static bool ScriptsVouched(long stamp, bool scanned) => stamp >= 0 && stamp == (scanned ? _scannedStamp : _scriptsStamp);

        /// <summary><paramref name="stamp"/> was taken before the check read anything: a change during it shows at the next look.</summary>
        internal static void VouchScripts(long stamp, bool scanned)
        {
            if (stamp < 0)
                return;

            _scriptsStamp = stamp;
            if (scanned)
                _scannedStamp = stamp;
        }

        internal static bool ImportVouched(long stamp) => stamp >= 0 && stamp == _importStamp;

        /// <summary>After a refresh. One under StartAssetEditing imports nothing, StopAssetEditing does not make up for it,
        /// and no API tells that state: a refresh is only vouched for when an import asked for now runs now.</summary>
        internal static void VouchImport(long stamp)
        {
            if (stamp < 0 || EditorApplication.isCompiling || EditorApplication.isUpdating)
                return;

            if (_canary == null)
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UnchangedGate).Assembly);
                _canary = package != null && File.Exists(package.resolvedPath + CanaryName) ? package.assetPath + CanaryName : "";
            }

            if (_canary.Length == 0)
                return;

            _canaryImported = false;
            _importingCanary = true;
            try
            {
                AssetDatabase.ImportAsset(_canary, ImportAssetOptions.ForceUpdate);
            }
            finally
            {
                _importingCanary = false;
            }

            if (_canaryImported)
                _importStamp = stamp;
        }

        /// <summary>Forgets every proof, and the watches with it.</summary>
        internal static void Close()
        {
            _stamp++;
#if UNITY_EDITOR_WIN
            if (_watches == null)
                return;

            foreach (var watch in _watches)
                watch.Dispose();
            _watches = null;
#endif
        }

        private sealed class Imports : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(
                string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
            {
                if (_importingCanary && deletedAssets.Length == 0 && movedAssets.Length == 0 &&
                    importedAssets.Length == 1 && importedAssets[0] == _canary)
                    _canaryImported = true;
                else
                    _stamp++;
            }
        }

#if UNITY_EDITOR_WIN
        private static List<WindowsFolderWatch> _watches;
        private static string[] _roots;
        private static List<(string path, DateTime written)> _tarballs;
        private static string _defines;
        private static Task<bool> _links;
        private static bool _lookForLinks;
        private static bool _off;
        private static volatile bool _reloading;

        /// <summary>Test seam: the search for links that the gate waits for.</summary>
        internal static Task LinkSearch => _links;

        private static long ReadStamp()
        {
            if (_watches == null && !Open())
                return -1;

            foreach (var watch in _watches)
            {
                if (watch.Read(Record) && watch.StillThere)
                    continue;

                Close();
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

                Close();
                return -1;
            }

            // Started after the records were read, so a link made later asks for another search.
            if (_lookForLinks && (_links == null || _links.IsCompleted))
            {
                _lookForLinks = false;
                var roots = _roots;
                _links = Task.Run(() => HasLinks(roots));
            }

            return !_lookForLinks && _links.Status == TaskStatus.RanToCompletion && !_links.Result ? _stamp : -1;
        }

        private static void Record(string root, string path, bool appearedOrVanished)
        {
            // What Unity ignores changes nothing it imports or compiles; among it the file Unity writes into each
            // watched folder on every refresh.
            if (path[path.Length - 1] == '~' || EditorRefreshPipeline.IsUnityIgnoredScriptPath(path.Substring(root.Length).Replace('\\', '/')))
                return;

            _stamp++;
            if (!_lookForLinks && (appearedOrVanished || Directory.Exists(path)))
                _lookForLinks = true;
        }

        private static bool Open()
        {
            var project = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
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
                    var tarball = Path.GetFullPath(Path.Combine(project, "Packages", package.packageId.Substring(at + 6)));
                    if (at < 0 || !File.Exists(tarball))
                    {
                        _off = true;
                        return false;
                    }

                    _tarballs.Add((tarball, File.GetLastWriteTimeUtc(tarball)));
                }
            }

            _roots = roots.Where(root => !roots.Any(outer => IsBelow(root, outer))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            _watches = new List<WindowsFolderWatch>();
            foreach (var root in _roots)
            {
                var watch = new WindowsFolderWatch(root, WindowsFolderWatch.Attributes);
                _watches.Add(watch);
                if (IsOnLocalNtfs(watch.FinalPath))
                    continue;

                _off = true;
                Close();
                return false;
            }

            _stamp++;
            _links = null;
            _lookForLinks = true;
            _defines = null;
            return true;
        }

        private static bool IsBelow(string path, string folder) =>
            path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        internal static bool IsOnLocalNtfs(string finalPath)
        {
            // \\?\C:\...; a share reads \\?\UNC\..., a volume mounted without a letter \\?\Volume{...}\...
            if (finalPath == null || finalPath.Length < 7 || !finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) || finalPath[5] != ':')
                return false;

            var drive = new DriveInfo(finalPath.Substring(4, 1));
            return drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS";
        }

        // Nothing is reported from behind a junction or a symbolic link, nor for a write through a file's other name.
        // One found, or anything that could not be looked at, keeps the gate shut. Off the main thread: it opens every file.
        internal static bool HasLinks(string[] roots)
        {
            try
            {
                var folders = new Stack<DirectoryInfo>(roots.Select(root => new DirectoryInfo(root)));
                if (folders.Any(folder => (folder.Attributes & FileAttributes.ReparsePoint) != 0))
                    return true;

                while (folders.Count > 0 && !_reloading)
                {
                    foreach (var entry in folders.Pop().EnumerateFileSystemInfos())
                    {
                        if (entry.Name[0] == '.' || entry.Name[entry.Name.Length - 1] == '~')
                            continue;
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            return true;

                        if (entry is DirectoryInfo folder)
                            folders.Push(folder);
                        else if (WindowsFolderWatch.NameCount(entry.FullName) != 1)
                            return true;
                    }
                }

                return _reloading;
            }
            catch
            {
                return true;
            }
        }
#endif
    }
}
