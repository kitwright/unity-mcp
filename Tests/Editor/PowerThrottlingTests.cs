// Copyright (C) KitWright. Licensed under MIT.

using System.Diagnostics;
using System.Linq;
using System.Threading;
using KitWright.Editor.MCP.Server;
using NUnit.Framework;
using UnityEngine;

namespace KitWright.Editor
{
    public sealed class PowerThrottlingTests
    {
        [Test]
        public void TheEditorOptsOutOfPowerThrottling()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Power throttling is Windows-only.");

            PowerThrottling.OptOut();

            Assert.IsTrue(PowerThrottling.IsOptedOut(), "Windows still decides whether to throttle the editor.");
        }

        [Test]
        public void OnlyTheNamedChildrenOfTheParentAreOptedOut()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Power throttling is Windows-only.");

            using var shell = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false });
            var ping = 0;
            try
            {
                for (var wait = 0; ping == 0 && wait < 200; wait++, Thread.Sleep(50))
                    ping = PowerThrottling.ChildrenOf(shell.Id, "ping.exe").FirstOrDefault();
                Assert.AreNotEqual(0, ping, "ping did not start");

                // ping is the shell's child, not this process's.
                PowerThrottling.OptOutChildren(Process.GetCurrentProcess().Id, "ping.exe");
                Assert.IsFalse(PowerThrottling.IsOptedOut(ping));

                PowerThrottling.OptOutChildren(shell.Id, "ping.exe");
                Assert.IsTrue(PowerThrottling.IsOptedOut(ping));
            }
            finally
            {
                if (ping != 0)
                    Process.GetProcessById(ping).Kill();
                else
                    shell.Kill();
            }
        }
    }
}
