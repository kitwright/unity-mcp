// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        public void OnlyTheNamedProgramsOfTheFolderAreOptedOut()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("Power throttling is Windows-only.");

            using var ping = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false });
            try
            {
                PowerThrottling.OptOut(Environment.SystemDirectory, new[] { "other.exe" });
                PowerThrottling.OptOut(Application.dataPath, null);
                Assert.IsFalse(PowerThrottling.IsOptedOut(ping.Id));

                // The id of a program that ended goes to the next one.
                var others = new HashSet<(int, string)> { (ping.Id, "ended.exe") };
                PowerThrottling.OptOut(Environment.SystemDirectory, new[] { "ping.exe" }, others);
                Assert.IsTrue(PowerThrottling.IsOptedOut(ping.Id));
            }
            finally
            {
                ping.Kill();
            }
        }
    }
}
