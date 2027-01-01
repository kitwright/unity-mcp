// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KitWright.PatchServer
{
    // Windows 11 runs a process without a window under EcoQoS, on the efficiency cores at a low clock: a build took up to
    // three times as long. The Editor does the same for itself (Editor/MCP/Server/PowerThrottling.cs).
    internal static class PowerThrottling
    {
        private const int ProcessPowerThrottling = 4;
        private const uint ExecutionSpeed = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct State
        {
            public uint Version, ControlMask, StateMask;
        }

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref State info, int size);

        [DllImport("kernel32.dll")]
        private static extern bool GetProcessInformation(IntPtr process, int infoClass, ref State info, int size);

        internal static void OptOut()
        {
            if (!OperatingSystem.IsWindows()) return;
            var state = new State { Version = 1, ControlMask = ExecutionSpeed };
            // A Windows without this has no throttling to opt out of.
            try { SetProcessInformation(Process.GetCurrentProcess().Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<State>()); }
            catch (EntryPointNotFoundException) { }
        }

        internal static bool IsOptedOut()
        {
            var state = new State { Version = 1 };
            return GetProcessInformation(Process.GetCurrentProcess().Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<State>())
                   && (state.ControlMask & ExecutionSpeed) != 0 && (state.StateMask & ExecutionSpeed) == 0;
        }
    }
}
