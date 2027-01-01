// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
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

        // Every compile asks Unity's ILPP runner whether it is there, and the editor thread waits for the answer. The runner is a
        // windowless child, so Windows keeps it on the efficiency cores: when those are busy the answer took up to 58 s, and no
        // longer than 0.2 s once opted out. It lives as long as the editor, so once per domain is enough.
        // shortcut: the compile that starts the runner is not covered, as nothing tells of a compile before the editor waits
        // for it; worth a poll for new children only if first compiles are seen to stall.
        internal static void OptOutCompilerRunner()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                return;

            using var editor = Process.GetCurrentProcess();
            var id = editor.Id;
            Task.Run(() => OptOutChildren(id, "Unity.ILPP.Runner.exe"));
        }

        internal static void OptOutChildren(int parentId, string name)
        {
            foreach (var id in ChildrenOf(parentId, name))
            {
                var handle = OpenProcess(ProcessSetInformation, false, id);
                if (handle == IntPtr.Zero)
                    continue;

                OptOut(handle);
                CloseHandle(handle);
            }
        }

        // Not Process.GetProcessesByName: under Mono that opens every process on the machine, ~170 ms with 640 running.
        internal static List<int> ChildrenOf(int parentId, string name)
        {
            var children = new List<int>();
            var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (var more = FirstProcess(snapshot, ref entry); more; more = NextProcess(snapshot, ref entry))
                if (entry.ParentId == parentId && string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
                    children.Add(entry.Id);
            CloseHandle(snapshot);
            return children;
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
