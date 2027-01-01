// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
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
        private static readonly List<IDisposable> watchers = new List<IDisposable>();
        // serverWatches: the patch server only sees Assets and the project's own Packages folder.
        private static readonly List<(string dir, string prefix, bool serverWatches)> roots = new List<(string, string, bool)>();
        private static bool started;
#if UNITY_EDITOR_WIN
        private static Task<List<string>> linked;
#endif

        // A file that vanished is only deleted from the asset database once it stays away: tools that save by deleting
        // and writing again, slowly, would otherwise cost the asset its .meta and every reference to it.
        private static readonly Dictionary<string, long> missing = new Dictionary<string, long>();
        private static volatile bool lostEvents;
        private static int scriptListStamp = 1;
        private const string LeftKey = "KitWright.HotReload.ChangesLeft";

        /// <summary>
        /// A number that changes once a script may have come or gone: up to this moment on Windows, elsewhere up to the
        /// last event the system has passed on. Main thread.
        /// </summary>
        internal static int ScriptListStamp()
        {
            if (!started) Start();
#if UNITY_EDITOR_WIN
            if (ReadWatches()) lostEvents = true;
#endif
            return Volatile.Read(ref scriptListStamp);
        }

        /// <summary>Whether something other than a script changed on disk that Unity has not imported. Main thread.</summary>
        internal static bool ImportsWait()
        {
            ScriptListStamp();
            return lostEvents || lastEvent.Keys.Concat(missing.Keys).Any(IsUnimported);
        }

        internal static bool IsUnimported(string fullPath)
        {
            if (!started) Start();
            var extension = Path.GetExtension(fullPath).ToLowerInvariant();
            var asset = ToAssetPath(fullPath);
            if (asset == null || extension == ".cs" || Skipped.Contains(extension)) return false;
            return Directory.Exists(fullPath) || extension.Length == 0
                ? Directory.Exists(fullPath) != AssetDatabase.IsValidFolder(asset)
                : File.Exists(fullPath) || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(asset));
        }

        public static void Poll()
        {
            if (!started) Start();
#if UNITY_EDITOR_WIN
            if (linked != null && linked.IsCompleted)
            {
                var found = linked;
                linked = null;
                foreach (var dir in found.Result) Watch(dir);
            }
            if (ReadWatches()) lostEvents = true;
#endif
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;

            var now = Stopwatch.GetTimestamp();
            // A refresh compiles the patched scripts too, and the reload would end the game being played: it waits.
            if (lostEvents && !EditorApplication.isPlayingOrWillChangePlaymode)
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
                lostEvents = true;
                return;
            }
            foreach (var path in due) Apply(path, now);
        }

#if UNITY_EDITOR_WIN
        /// <summary>True when changes went unreported since the last call.</summary>
        internal static bool ReadWatches()
        {
            var lost = false;
            for (var i = watchers.Count - 1; i >= 0; i--)
            {
                var watch = (WindowsFolderWatch)watchers[i];
                if (!watch.Read(Record)) lost = true;
                if (watch.Listening) continue;
                // A folder that went (a branch switch) is watched again once it is back, and holds no handle until
                // then. Not Directory.Exists: a junction whose target went still passes that. Not on a share: asking for
                // one whose server went holds the main thread for up to 20 s.
                watch.Dispose();
                if (watch.OnShare || WindowsFolderWatch.NameCount(watch.Dir) == 0) continue;
                try
                {
                    watchers[i] = new WindowsFolderWatch(watch.Dir);
                    lost = true;
                }
                catch (Win32Exception) { } // Something still holds it: tried again on the next call.
            }
            if (lost) scriptListStamp++;
            return lost;
        }
#endif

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

            var dirs = roots.Select(r => r.dir).Distinct().Where(Directory.Exists).ToList();
            foreach (var dir in dirs) Watch(dir);
            foreach (var path in SessionState.GetString(LeftKey, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                lastEvent[path] = 0;
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) scriptListChanged[path] = true;
            }
            SessionState.EraseString(LeftKey);
#if UNITY_EDITOR_WIN
            // Off the main thread: listing every folder of a large project takes most of a second.
            linked = Task.Run(() => dirs.SelectMany(WindowsFolderWatch.LinkedFolders).ToList());
#endif
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                // Nothing is imported while Unity compiles, so what changed meanwhile is still to do in the next domain.
                ScriptListStamp();
                SessionState.SetString(LeftKey, string.Join("\n", lastEvent.Keys.Concat(missing.Keys).Distinct()));
                foreach (var watcher in watchers) watcher.Dispose();
                watchers.Clear();
            };
        }

        internal static void Watch(string dir)
        {
            try
            {
#if UNITY_EDITOR_WIN
                watchers.Add(new WindowsFolderWatch(dir));
                scriptListStamp++;
#else
                var watcher = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
                };
                watcher.Error += (_, __) => { lostEvents = true; Interlocked.Increment(ref scriptListStamp); };
                var watched = dir;
                watcher.Changed += (_, e) => Record(watched, e.FullPath, false);
                watcher.Created += (_, e) => Record(watched, e.FullPath, true);
                watcher.Deleted += (_, e) => Record(watched, e.FullPath, true);
                watcher.Renamed += (_, e) => { Record(watched, e.OldFullPath, true); Record(watched, e.FullPath, true); };
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
#endif
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[KitWright Hot Reload] Not watching {dir} for asset changes: {e.Message}");
            }
        }

        private static void Record(string root, string fullPath, bool listChanged)
        {
            if (IsHidden(root, fullPath)) return;
            lastEvent[fullPath] = Stopwatch.GetTimestamp();
            if (!listChanged) return;
            var isScript = fullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            if (isScript) scriptListChanged[fullPath] = true;
            // A folder renamed is one event for all that is in it.
            if (isScript || Path.GetExtension(fullPath).Length == 0) Interlocked.Increment(ref scriptListStamp);
        }

        // Unity ignores a folder or file that starts with a dot or ends with a tilde, and editors leave such temp files.
        // Only the part below the watched folder counts: the project itself may live under a folder like that.
        internal static bool IsHidden(string root, string fullPath)
        {
            var relative = fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? fullPath.Substring(root.Length) : fullPath;
            return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(IsHiddenName);
        }

        internal static bool IsHiddenName(string part) =>
            part.Length > 0 && (part[0] == '.' || part[0] == '~' || part[part.Length - 1] == '~');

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
                var patched = ServerWatches(fullPath);
                if (listChanged || !patched) HotReloadEngine.RequestRecompile(forNewScript: patched && File.Exists(fullPath));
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

        /// <summary>A script on disk that Unity has not imported, so no compile of it has it. Main thread.</summary>
        internal static bool IsUnseen(string path)
        {
            if (!started) Start();
            var fullPath = Path.GetFullPath(path);
            return File.Exists(fullPath) && DiffersFromUnity(fullPath);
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

#if UNITY_EDITOR_WIN
    /// <summary>
    /// Changes under a folder, collected by Windows and read when asked, with no thread of its own. Mono's FileSystemWatcher
    /// does not use that service: its thread lists every file under the folder over and over, hidden ones included, which
    /// kept a whole CPU core busy in an idle Editor whose package folder held a node_modules.
    /// </summary>
    internal sealed unsafe class WindowsFolderWatch : IDisposable
    {
        // A network share refuses a larger request than the small one, and says so only when the request ends.
        private const int BufferBytes = 256 * 1024, ShareBufferBytes = 64 * 1024;
        private const uint ListDirectory = 0x1, ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000, Overlapped = 0x40000000;
        private const uint NamesSizesAndWrites = 0x1 | 0x2 | 0x8 | 0x10;
        // Turning a folder into a junction changes no name, size or time.
        internal const uint Attributes = 0x4;
        private const int ErrorInvalidParameter = 87, ErrorIoIncomplete = 996;
        private const int ActionModified = 3;

        private readonly string dir;
        private readonly IntPtr handle;
        private byte* buffer;
        private NativeOverlapped* pending;
        private bool listening;
        private int size = BufferBytes;
        private readonly uint filter;
        private readonly (uint, uint, uint) identity;
        private readonly bool onShare;

        public WindowsFolderWatch(string dir, uint more = 0)
        {
            this.dir = dir;
            filter = NamesSizesAndWrites | more;
            handle = CreateFileW(dir, ListDirectory, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | Overlapped, IntPtr.Zero);
            if (handle == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            uint* info = stackalloc uint[InfoWords];
            if (GetFileInformationByHandle(handle, info)) identity = Identity(info);
            onShare = FinalPath?.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ?? true;
            buffer = (byte*)Marshal.AllocHGlobal(BufferBytes);
            pending = (NativeOverlapped*)Marshal.AllocHGlobal(sizeof(NativeOverlapped));
            Listen();
            if (listening) return;
            var error = Marshal.GetLastWin32Error();
            Dispose();
            throw new Win32Exception(error);
        }

        public string Dir => dir;

        /// <summary>On a network share, or where Windows cannot say.</summary>
        public bool OnShare => onShare;

        /// <summary>False once a request could not be made again: nothing is reported from then on.</summary>
        public bool Listening => listening;

        /// <summary>False when the path no longer leads to the watched folder: Windows says nothing when that folder, or
        /// one above it, is renamed away.</summary>
        public bool StillThere
        {
            get
            {
                uint* info = stackalloc uint[InfoWords];
                return Information(dir, info) && Identity(info).Equals(identity);
            }
        }

        /// <summary>Where the watched folder really is, as \\?\C:\..., or \\?\UNC\... on a share. Null when Windows cannot say.</summary>
        public string FinalPath
        {
            get
            {
                var text = new char[1024];
                uint length;
                fixed (char* first = text) length = GetFinalPathNameByHandleW(handle, first, (uint)text.Length, 0);
                return length == 0 || length >= text.Length ? null : new string(text, 0, (int)length);
            }
        }

        /// <summary>How many names the file has (more than one: hard links); 0 when it cannot be read.</summary>
        public static int NameCount(string path)
        {
            uint* info = stackalloc uint[InfoWords];
            return Information(path, info) ? (int)info[10] : 0;
        }

        /// <summary>A fixed drive formatted NTFS, by its root "C:\". DriveInfo costs milliseconds a call in the Editor.</summary>
        public static bool IsFixedNtfs(string root)
        {
            const uint Fixed = 3, Names = 261;
            var format = stackalloc char[(int)Names];
            return GetDriveTypeW(root) == Fixed && GetVolumeInformationW(root, null, 0, null, null, null, format, Names) &&
                   new string(format) == "NTFS";
        }

        // BY_HANDLE_FILE_INFORMATION: thirteen 32-bit fields, the volume at 7, the link count at 10, the file's id at 11 and 12.
        private const int InfoWords = 13;

        private static (uint, uint, uint) Identity(uint* info) => (info[7], info[11], info[12]);

        private static bool Information(string path, uint* info)
        {
            var file = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (file == new IntPtr(-1)) return false;
            try { return GetFileInformationByHandle(file, info); }
            finally { CloseHandle(file); }
        }

        /// <summary>
        /// The junctions and symbolic links below a folder. Windows reports nothing from behind one, so each needs its own watch.
        /// </summary>
        public static List<string> LinkedFolders(string root)
        {
            // shortcut: links inside a link's target are not looked for, and 32 bounds what the buffers take.
            var links = new List<string>();
            var folders = new Stack<DirectoryInfo>();
            folders.Push(new DirectoryInfo(root));
            while (folders.Count > 0 && links.Count < 32)
            {
                try
                {
                    foreach (var child in folders.Pop().EnumerateDirectories())
                    {
                        if (AssetChanges.IsHiddenName(child.Name)) continue;
                        if ((child.Attributes & FileAttributes.ReparsePoint) == 0) folders.Push(child);
                        else if (links.Count < 32) links.Add(child.FullName);
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
            return links;
        }

        /// <summary>
        /// Calls <paramref name="changed"/> with (watched folder, full path, whether the file appeared or vanished) for each
        /// change since the last call. False when some changes are unknown: there were too many, or the folder itself has gone.
        /// </summary>
        public bool Read(Action<string, string, bool> changed)
        {
            var complete = true;
            // Bounded: a folder that is written to without a pause must not keep the main thread here.
            for (var turn = 0; listening && turn < 16; turn++)
            {
                var ended = GetOverlappedResult(handle, pending, out var bytes, false);
                var error = ended ? 0 : Marshal.GetLastWin32Error();
                if (error == ErrorIoIncomplete) break;
                if (error == ErrorInvalidParameter) size = ShareBufferBytes;
                if (ended && bytes > 0)
                {
                    // Listen must still follow, or every later call would read this buffer and throw again.
                    try { Report(changed); }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[KitWright Hot Reload] A change under {dir} could not be read: {e.Message}");
                        complete = false;
                    }
                }
                else complete = false;
                Listen();
            }
            return complete;
        }

        private void Report(Action<string, string, bool> changed)
        {
            // Each record: offset of the next one, action, length of the name in bytes, the name.
            for (var at = buffer; ; at += *(int*)at)
            {
                var name = new string((char*)(at + 12), 0, *(int*)(at + 8) / sizeof(char));
                changed(dir, Path.Combine(dir, name), *(int*)(at + 4) != ActionModified);
                if (*(int*)at == 0) return;
            }
        }

        private void Listen()
        {
            *pending = default;
            listening = ReadDirectoryChangesW(handle, buffer, size, true, filter, IntPtr.Zero, pending, IntPtr.Zero);
        }

        public void Dispose()
        {
            if (buffer == null) return;
            // Windows writes into both blocks until the request has ended, so they are only freed after that.
            if (listening)
            {
                CancelIoEx(handle, pending);
                GetOverlappedResult(handle, pending, out _, true);
            }
            listening = false;
            CloseHandle(handle);
            Marshal.FreeHGlobal((IntPtr)buffer);
            Marshal.FreeHGlobal((IntPtr)pending);
            buffer = null;
            pending = null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string root);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetVolumeInformationW(string root, char* label, uint labelSize, uint* serial, uint* longestName, uint* flags, char* format, uint formatSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadDirectoryChangesW(IntPtr folder, byte* buffer, int size, bool subtree, uint filter, IntPtr bytes, NativeOverlapped* overlapped, IntPtr completion);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(IntPtr file, NativeOverlapped* overlapped, out int bytes, bool wait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(IntPtr file, NativeOverlapped* overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(IntPtr file, uint* info);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr file, char* path, uint length, uint flags);
    }
#endif
}
