// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using KitWright.HotReload.Editor;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public class HotReloadEngineTests
    {
        [Test]
        public void MonoMethodLayoutIsTheOneThePatcherExpects()
        {
            Assert.IsNull(MonoMethodFlags.SelfTest());
        }

        [Test]
        public void ExplainPutsTheReasonAfterTheSubject()
        {
            var text = HotReloadReasons.Explain("RemoveOverride: Derived::Name");
            StringAssert.StartsWith("Derived::Name (", text);
            StringAssert.Contains("virtual table", text);
        }

        [Test]
        public void ExplainLeavesAnUnknownKeyAsItWas()
        {
            Assert.AreEqual("NoSuchKey: x", HotReloadReasons.Explain("NoSuchKey: x"));
        }

        [TestCase("partial", "", false, "EditAsyncMethod: Foo")]
        [TestCase("partial", "", false, "EditAsyncMethod: Foo", "EditCoroutine: Bar")]
        [TestCase("partial", "", true, "EditAsyncMethod: Foo", "AddFieldInitializer: Foo::list")]
        [TestCase("partial", "", true, "EditAsyncMethod: Foo", "Inlined into its callers, which keep the old code: Foo::Small")]
        [TestCase("partial", "", true, "AddLambdaCapture: Foo")]
        [TestCase("partial", "", false, "EditLambdaCapture: Foo")]
        [TestCase("applied", "", false)]
        [TestCase("no_change", "", false)]
        [TestCase("inlined", "", true)]
        [TestCase("not_applied", "", true)]
        [TestCase("compile_error", "full", false)]
        [TestCase("compile_error", "corrected", true)]
        public void OnlyALimitOfCallsAlreadyRunningIsLeftWithoutACompile(string verdict, string mode, bool compiles, params string[] partial)
        {
            Assert.AreEqual(compiles, HotReloadEngine.NeedsRecompile(new Outcome { verdict = verdict, mode = mode, partial = partial }));
        }

        [Test]
        public void AutoRefreshIsHeldOnlyByOtherEditorsThatStillRun()
        {
            var dir = Directory.CreateDirectory(Path.Combine("Temp", "KitWrightHolders")).FullName;
            var dead = Path.Combine(dir, "2147483646");
            File.WriteAllText(dead, "");
            Assert.IsFalse(HotReloadEngine.AnotherEditorHolds(dir));
            Assert.IsFalse(File.Exists(dead), "a crashed Editor's file is cleaned up");

            File.WriteAllText(HotReloadEngine.HoldFile(dir), "");
            Assert.IsTrue(HotReloadEngine.AnotherEditorHolds(dir));
            Directory.Delete(dir, true);
        }

        [Test]
        public void AnAssemblyStampIsTheWriteTimeThePatchServerSends()
        {
            var dir = Directory.CreateDirectory(Path.Combine("Temp", "KitWrightStamps")).FullName;
            var dll = Path.Combine(dir, "Some.Assembly.dll");
            File.WriteAllText(dll, "");
            var stamps = HotReloadEngine.StampsIn(dir);
            Assert.AreEqual(File.GetLastWriteTimeUtc(dll).Ticks.ToString(), stamps["Some.Assembly"]);
            Directory.Delete(dir, true);
        }

        [Test]
        public void OnlyAScriptSavedAfterTheLastAnswerCounts()
        {
            var dir = Directory.CreateDirectory(Path.Combine("Temp", "KitWrightSaved")).FullName;
            var hidden = Directory.CreateDirectory(Path.Combine(dir, "Samples~")).FullName;
            var script = Path.Combine(dir, "A.cs");
            var answered = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(script, "");
            File.WriteAllText(Path.Combine(hidden, "B.cs"), "");
            File.SetLastWriteTimeUtc(script, answered.AddSeconds(-1));
            Assert.IsFalse(HotReloadEngine.ScriptSavedSince(answered, dir));
            File.SetLastWriteTimeUtc(script, answered.AddSeconds(1));
            Assert.IsTrue(HotReloadEngine.ScriptSavedSince(answered, dir));
            Directory.Delete(dir, true);
        }

        [Test]
        public void AServerStateIsDroppedWhenItsProcessIsGone()
        {
            Assert.IsNull(HotReloadEngine.OnlyIfServerAlive("{\"state\":\"busy\",\"pid\":2147483646}"));
            Assert.IsNull(HotReloadEngine.OnlyIfServerAlive("{\"state\":\"busy\",\"pid\": 0}"));
        }

        [Test]
        public void AServerStateWithoutAPidOrWithNothingIsLeftAlone()
        {
            const string json = "{\"state\":\"ready\"}";
            Assert.AreEqual(json, HotReloadEngine.OnlyIfServerAlive(json));
            Assert.IsNull(HotReloadEngine.OnlyIfServerAlive(null));
            Assert.AreEqual("", HotReloadEngine.OnlyIfServerAlive(""));
        }

#if UNITY_EDITOR_WIN
        [Test]
        public void TheFolderWatchTellsWhatChangedBelowIt()
        {
            WatchedFolder((dir, seen) =>
            {
                var file = Path.Combine(dir, "sub", "é a.png");
                File.WriteAllText(file, "1");
                Assert.IsTrue(seen(file, true), "created");
                File.WriteAllText(file, "22");
                Assert.IsTrue(seen(file, false), "written");
                var moved = Path.Combine(dir, "b.png");
                File.Move(file, moved);
                Assert.IsTrue(seen(moved, true), "renamed");
                File.Delete(moved);
                Assert.IsTrue(seen(moved, true), "deleted");
            });
        }

        [Test]
        public void TheFolderWatchSaysWhenItLostChanges()
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-watch-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                using (var watch = new WindowsFolderWatch(dir))
                {
                    var name = new string('n', 120);
                    for (var i = 0; i < 2000; i++) File.WriteAllText(Path.Combine(dir, name + i), "");
                    Assert.IsFalse(watch.Read((_, __, ___) => { }));

                    var after = Path.Combine(dir, "after.txt");
                    File.WriteAllText(after, "");
                    var found = false;
                    for (var clock = Stopwatch.StartNew(); !found && clock.ElapsedMilliseconds < 5000; Thread.Sleep(10))
                        watch.Read((_, path, __) => found |= path == after);
                    Assert.IsTrue(found, "It goes on watching after that.");
                }
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public void TheFolderWatchGoesOnAfterAChangeThatThrows()
        {
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-watch-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                using (var watch = new WindowsFolderWatch(folder))
                {
                    File.WriteAllText(Path.Combine(folder, "a.txt"), "");
                    var complete = true;
                    for (var i = 0; complete && i < 500; i++, Thread.Sleep(10))
                        complete = watch.Read((_, __, ___) => throw new ArgumentException("bad name"));
                    Assert.IsFalse(complete);

                    var after = Path.Combine(folder, "after.txt");
                    File.WriteAllText(after, "");
                    var found = false;
                    for (var i = 0; !found && i < 500; i++, Thread.Sleep(10))
                        watch.Read((_, path, __) => found |= path == after);
                    Assert.IsTrue(found);
                }
            }
            finally { Directory.Delete(folder, true); }
        }

        [Test]
        public void TheLinkedFoldersBelowAWatchedOneAreFound()
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-watch-" + Guid.NewGuid().ToString("N"))).FullName;
            var link = Path.Combine(dir, "sub", "link");
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "sub"));
                Directory.CreateDirectory(Path.Combine(dir, "target~"));
                var mklink = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(dir, "target~")}\"")
                    { UseShellExecute = false, CreateNoWindow = true };
                using (var process = Process.Start(mklink)) process.WaitForExit();
                CollectionAssert.AreEqual(new[] { link }, WindowsFolderWatch.LinkedFolders(dir));


                // The limit holds inside one folder too.
                mklink.Arguments = $"/c for /l %i in (1,1,40) do @mklink /J \"{link}%i\" \"{Path.Combine(dir, "target~")}\"";
                using (var process = Process.Start(mklink)) process.WaitForExit();
                Assert.AreEqual(32, WindowsFolderWatch.LinkedFolders(dir).Count);
            }
            finally
            {
                // The links first: a recursive delete must not go through it.
                if (Directory.Exists(Path.Combine(dir, "sub")))
                    foreach (var child in Directory.GetDirectories(Path.Combine(dir, "sub"))) Directory.Delete(child);
                Directory.Delete(dir, true);
            }
        }

        [Test]
        public void TheFolderWatchWorksOnANetworkShare()
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-watch-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var share = @"\\localhost\" + dir[0] + "$" + dir.Substring(2);
                if (!Directory.Exists(share)) Assert.Ignore("This machine does not share its drive.");
                using (var watch = new WindowsFolderWatch(share))
                {
                    var found = false;
                    for (var i = 0; !found && i < 500; i++, Thread.Sleep(10))
                    {
                        if (i % 50 == 0) File.WriteAllText(Path.Combine(dir, i + ".txt"), "");
                        watch.Read((_, __, ___) => found = true);
                    }
                    Assert.IsTrue(found);
                }
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void WatchedFolder(Action<string, Func<string, bool, bool>> test)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-watch-" + Guid.NewGuid().ToString("N"))).FullName;
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            try
            {
                using (var watch = new WindowsFolderWatch(dir))
                    test(dir, (path, listChanged) =>
                    {
                        var found = false;
                        for (var clock = Stopwatch.StartNew(); !found && clock.ElapsedMilliseconds < 5000; Thread.Sleep(10))
                            Assert.IsTrue(watch.Read((root, changed, list) => found |= root == dir && changed == path && list == listChanged));
                        return found;
                    });
            }
            finally { Directory.Delete(dir, true); }
        }
#endif

        [Test]
        public void DotnetIsFoundInTheOldAndTheNewLayoutOfUnity()
        {
            var dir = Directory.CreateDirectory(Path.Combine("Temp", "KitWrightContents")).FullName;
            Assert.IsNull(HotReloadEngine.FindDotnet(dir));
            var tools = Directory.CreateDirectory(Path.Combine(dir, "Resources", "Scripting", "NetCoreRuntime")).FullName;
            var dotnet = Path.Combine(tools, UnityEngine.Application.platform == UnityEngine.RuntimePlatform.WindowsEditor ? "dotnet.exe" : "dotnet");
            File.WriteAllText(dotnet, "");
            Assert.AreEqual(dotnet, HotReloadEngine.FindDotnet(dir));
            Directory.Delete(dir, true);
            Assert.IsNotNull(HotReloadEngine.FindDotnet(UnityEditor.EditorApplication.applicationContentsPath));
        }

        [Test]
        public void ACopyUnderAssetsIsFoundByItsAsmdef()
        {
            Assert.AreEqual(Path.GetFullPath("Assets/unity-mcp"),
                HotReloadEngine.RootAbove("Assets/unity-mcp/Editor/HotReload/KitWright.HotReload.Editor.asmdef"));
        }

        private sealed class Probe { public int hp = 7; }

        [Test]
        public void AnObjectOlderThanAnAddedFieldStartsFromItsOldSlotOrTheConstant()
        {
            var probe = new Probe();
            var key = typeof(Probe).FullName.Replace('+', '/') + "::hp:System.Int32";
            FieldStore.SetCarryOver(key);
            Assert.AreEqual(7, FieldStore.Get<int>(probe, key));
            FieldStore.Set(probe, 9, key);
            Assert.AreEqual(9, FieldStore.Get<int>(probe, key));
            Assert.AreEqual(7, probe.hp);

            FieldStore.SetDefault("Kw::mask:System.UInt32", "-1");
            Assert.AreEqual(uint.MaxValue, FieldStore.Get<uint>(probe, "Kw::mask:System.UInt32"));
            FieldStore.SetDefault("Kw::on:System.Boolean", "1");
            Assert.IsTrue(FieldStore.Get<bool>(probe, "Kw::on:System.Boolean"));
        }
    }
}
