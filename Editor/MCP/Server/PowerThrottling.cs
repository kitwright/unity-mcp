// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    /// <summary>
    /// Keeps Windows from running the editor under EcoQoS while it serves requests. Windows 11
    /// throttles a process whose window is not in front: its threads move to the efficiency cores at
    /// a lower clock. That is exactly when the server works, with the user in their agent's window;
    /// a Sprite Finder scan measured 7.0-8.6 s throttled and 2.1-2.6 s opted out. The opt-out lives
    /// as long as the process, so an editor that quits hands the decision back to Windows.
    /// </summary>
    internal static class PowerThrottling
    {
        private const int ProcessPowerThrottling = 4;
        private const uint ExecutionSpeed = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct State
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
        private static extern bool FirstProcess(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
        private static extern bool NextProcess(IntPtr snapshot, ref ProcessEntry entry);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public int Size, Usage, Id;
            public IntPtr HeapId;
            public int ModuleId, Threads, ParentId, BasePriority, Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        }

        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref int length);

        private const uint SnapshotProcesses = 0x2;
        private const uint ProcessSetInformation = 0x200;
        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref State info, int size);

        [DllImport("kernel32.dll")]
        private static extern bool GetProcessInformation(IntPtr process, int infoClass, ref State info, int size);

        // A Windows older than 10 1709 refuses the class; it has no throttling to opt out of.
        internal static void OptOut()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                return;

            OptOut(GetCurrentProcess());
        }

        // What a compile runs on: the C# compile server, and the ILPP runner that the editor thread asks for an answer as each
        // compile starts. They have no window, so Windows keeps them on the efficiency cores: compiling one small assembly took
        // 2.3 s and takes 0.85 s opted out; the runner took up to 58 s to answer and now 0.2 s. Import workers and the shader
        // compiler were no faster.
        private static readonly string[] Compilers = { "dotnet.exe", "Unity.ILPP.Runner.exe" };

        private static volatile bool _compiling;
        private static volatile bool _building;
        private static string _unity;

        internal static void OptOutCompilers()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                return;

            _unity = Path.GetFullPath(EditorApplication.applicationContentsPath) + Path.DirectorySeparatorChar;
            Task.Run(() => OptOut(_unity, Compilers));
            CompilationPipeline.compilationFinished += _ => _compiling = false;
            CompilationPipeline.compilationStarted += _ =>
            {
                if (_compiling)
                    return;

                _compiling = true;
                // The compile server quits when idle, so any compile can be the one that starts it.
                Task.Run(() =>
                {
                    for (; _compiling; Thread.Sleep(200))
                        OptOut(_unity, Compilers);
                });
            };
        }

        // A player build runs some 450 short-lived programs (il2cpp, clang, the linkers, Java), none with a window: an Android
        // IL2CPP build took 3.9 minutes and takes 2.7 opted out.
        private sealed class DuringBuilds : IPreprocessBuildWithReport
        {
            public int callbackOrder => int.MinValue;

            public void OnPreprocessBuild(BuildReport report)
            {
                if (_unity == null || _building)
                    return;

                _building = true;
                EditorApplication.update += EndWithTheBuild;
                Task.Run(() =>
                {
                    for (var others = new HashSet<(int, string)>(); _building; Thread.Sleep(50))
                        OptOut(_unity, null, others);
                });
            }

            // On update, however the build ended: Unity makes no delayCall while the screen is locked.
            private static void EndWithTheBuild()
            {
                if (BuildPipeline.isBuildingPlayer)
                    return;

                EditorApplication.update -= EndWithTheBuild;
                _building = false;
            }
        }

        // No names: every program of the folder. `others` holds the programs of elsewhere, which are not looked at again: with the
        // name, as Windows gives the id of a program that ended to the next one.
        // Not Process.GetProcessesByName: under Mono that opens every process on the machine, ~170 ms with 640 running.
        internal static void OptOut(string folder, string[] names, HashSet<(int, string)> others = null)
        {
            var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            var path = new StringBuilder(1024);
            for (var more = FirstProcess(snapshot, ref entry); more; more = NextProcess(snapshot, ref entry))
            {
                if ((names != null && !names.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)) || others?.Contains((entry.Id, entry.Name)) == true)
                    continue;

                var process = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, entry.Id);
                if (process == IntPtr.Zero)
                    continue;

                var length = path.Capacity;
                if (QueryFullProcessImageName(process, 0, path, ref length))
                {
                    if (path.ToString().StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                        OptOut(process);
                    else
                        others?.Add((entry.Id, entry.Name));
                }
                CloseHandle(process);
            }

            CloseHandle(snapshot);
        }

        private static void OptOut(IntPtr process)
        {
            var state = new State { Version = 1, ControlMask = ExecutionSpeed, StateMask = 0 };
            SetProcessInformation(process, ProcessPowerThrottling, ref state, Marshal.SizeOf<State>());
        }

        internal static bool IsOptedOut() => IsOptedOut(GetCurrentProcess());

        internal static bool IsOptedOut(int processId)
        {
            var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (handle == IntPtr.Zero)
                return false;

            var optedOut = IsOptedOut(handle);
            CloseHandle(handle);
            return optedOut;
        }

        private static bool IsOptedOut(IntPtr process)
        {
            var state = new State { Version = 1 };
            return GetProcessInformation(process, ProcessPowerThrottling, ref state, Marshal.SizeOf<State>())
                   && (state.ControlMask & ExecutionSpeed) != 0 && (state.StateMask & ExecutionSpeed) == 0;
        }
    }
}
