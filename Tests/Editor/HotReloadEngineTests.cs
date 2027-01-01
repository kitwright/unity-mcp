// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using KitWright.HotReload.Editor;
using NUnit.Framework;
using UnityEngine.TestTools;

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

        // A wait that took "ready" for the last word ran its snippet with "no verdict" after a slow patch.
        [Test]
        public void AServerWhoseOutcomeIsStillToBeReadIsNotIdle()
        {
            Assume.That(HotReloadEngine.Enabled && KitWright.Editor.Interop.KitWrightEngine.ServerIdle(), "needs the engine on and its server at rest");
            var next = HotReloadEngine.NextOutcomePath();
            try
            {
                // Held, so that nothing can take it in.
                using (new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    Assert.IsFalse(KitWright.Editor.Interop.KitWrightEngine.ServerIdle());
            }
            finally { File.Delete(next); }
        }

        // It threw on every pass, so no later outcome was ever taken in.
        [TestCase("{\"seq\":1,\"verdict\":\"appl")]
        [TestCase("")]
        public void AnOutcomeThatCannotBeReadIsSkippedOnce(string content)
        {
            Assume.That(HotReloadEngine.Enabled && KitWright.Editor.Interop.KitWrightEngine.ServerIdle(), "needs the engine on and its server at rest");
            var lastSeq = typeof(HotReloadEngine).GetField("lastSeq", BindingFlags.NonPublic | BindingFlags.Static);
            var process = typeof(HotReloadEngine).GetMethod("ProcessOutcomes", BindingFlags.NonPublic | BindingFlags.Static);
            var before = lastSeq.GetValue(null);
            var broken = HotReloadEngine.NextOutcomePath();
            LogAssert.Expect(UnityEngine.LogType.Warning, new Regex("Skipped " + Path.GetFileName(broken)));
            File.WriteAllText(broken, content);
            try
            {
                process.Invoke(null, new object[] { true });
                process.Invoke(null, new object[] { true });
                Assert.AreNotEqual(broken, HotReloadEngine.NextOutcomePath());
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                File.Delete(broken);
                lastSeq.SetValue(null, before);
            }
        }

        [TestCase(true, "inlined", "inlined")]
        [TestCase(true, "compile_error", "compile_error")]
        [TestCase(false, "applied", "same")]
        public void ASaveOfTheSameTextSaysNothingNewAndKeepsWhatWasFoundOut(bool needsRecompile, string last, string expected)
        {
            var history = (System.Collections.IList)typeof(HotReloadEngine).GetField("history", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var outcomeType = typeof(HotReloadEngine).Assembly.GetType("KitWright.HotReload.Editor.Outcome");
            object Make(string verdict)
            {
                var o = UnityEngine.JsonUtility.FromJson("{\"assembly\":\"KwNoSuchAssembly\",\"baseline\":\"\",\"detours\":[{}]}", outcomeType);
                outcomeType.GetField("verdict").SetValue(o, verdict);
                return o;
            }
            var saved = history.Cast<object>().ToArray();
            try
            {
                var earlier = Make(last);
                outcomeType.GetField("needs_recompile").SetValue(earlier, needsRecompile && last != "compile_error");
                history.Add(earlier);
                var same = Make(HotReloadEngine.SameText);

                typeof(HotReloadEngine).GetMethod("Handle", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new[] { same });

                Assert.AreEqual(expected, outcomeType.GetField("verdict").GetValue(same));
                Assert.AreSame(same, history[history.Count - 1]);
                Assert.IsEmpty((System.Array)outcomeType.GetField("detours").GetValue(same));
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                history.Clear();
                foreach (var o in saved) history.Add(o);
            }
        }

        // Read while the server swaps the file, it counted as no server: idle, and the wait gave up on a patch being built.
        [Test]
        public void AServerStateThatCannotBeReadIsBusyAndAMissingOneIsNot()
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine("Temp", "KitWrightState")).FullName, "server.json");
            File.Delete(path);
            Assert.IsNull(HotReloadEngine.ReadServerState(path));
            File.WriteAllText(path, "{\"state\":\"ready\"}");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.IsFalse(KitWright.Editor.Interop.KitWrightEngine.IsIdle(HotReloadEngine.ReadServerState(path)));
            Assert.IsTrue(KitWright.Editor.Interop.KitWrightEngine.IsIdle(HotReloadEngine.ReadServerState(path)));
            File.Delete(path);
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
        public void ADeletedFolderIsReportedOnceAndWatchedAgainWhenItIsBack([Values] bool junction)
        {
            var temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-watch-" + Guid.NewGuid().ToString("N"))).FullName;
            var target = Directory.CreateDirectory(Path.Combine(temp, "target")).FullName;
            var dir = junction ? Path.Combine(temp, "link") : target;
            try
            {
                if (junction)
                {
                    var mklink = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{dir}\" \"{target}\"")
                        { UseShellExecute = false, CreateNoWindow = true };
                    using (var process = Process.Start(mklink)) process.WaitForExit();
                }

                AssetChanges.Watch(dir);
                Directory.Delete(target);
                Assert.AreEqual(1, Lost(), "gone");
                Directory.CreateDirectory(target);
                Icacls("/deny *S-1-1-0:(RD)");
                Assert.AreEqual(0, Lost(), "back, but it cannot be opened yet");
                Icacls("/remove:d *S-1-1-0");
                Assert.AreEqual(1, Lost(), "back");

                var file = Path.Combine(dir, "a.txt");
                File.WriteAllText(file, "a");
                Lost();
                var seen = (System.Collections.Concurrent.ConcurrentDictionary<string, long>)typeof(AssetChanges)
                    .GetField("lastEvent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
                Assert.IsTrue(seen.TryRemove(file, out _), "a write in the folder that is back is not seen");
            }
            finally
            {
                Icacls("/remove:d *S-1-1-0");
                if (junction && Directory.Exists(dir)) Directory.Delete(dir);
                Directory.Delete(temp, true);
                // Lets go of the folder.
                Lost();
            }

            void Icacls(string change)
            {
                var start = new ProcessStartInfo("icacls.exe", $"\"{target}\" {change}") { UseShellExecute = false, CreateNoWindow = true };
                using (var process = Process.Start(start)) process.WaitForExit();
            }

            int Lost()
            {
                var times = 0;
                for (var i = 0; i < 10; i++)
                {
                    System.Threading.Thread.Sleep(20);
                    if (AssetChanges.ReadWatches()) times++;
                }
                return times;
            }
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
                    Assert.IsTrue(watch.OnShare);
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

        private struct Big { public long A, B, C; }

        private struct Counter
        {
            public int N;
            [MethodImpl(MethodImplOptions.NoInlining)] public int Bump(int by) => 0;
            [MethodImpl(MethodImplOptions.NoInlining)] public Big Wide() => default;
        }

        private class Shapes
        {
            public int X = 7;
            [MethodImpl(MethodImplOptions.NoInlining)] public Big Make(int a) => default;
            [MethodImpl(MethodImplOptions.NoInlining)] public double Mix(float a, double b, int c, int d, int e, float f) => 0;
            [MethodImpl(MethodImplOptions.NoInlining)] public static int Hooked() => 1;
        }

        private static class NewBodies
        {
            public static Big Make(Shapes self, int a) => new Big { A = a, B = self.X, C = a + self.X };
            public static double Mix(Shapes self, float a, double b, int c, int d, int e, float f) => self.X + a + b * 10 + c * 100 + d * 1000 + e * 10000 + f * 100000;
            public static int Bump(ref Counter self, int by) => self.N += by;
            public static Big Wide(ref Counter self) => new Big { A = self.N, B = 2, C = 3 };
            public static int Hooked() => 2;
        }

        private static int hooks;
        private static void CountHook() => hooks++;

        private static void Point(MethodBase from, MethodInfo to) =>
            typeof(PatchApplier).GetMethod("Point", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { from, to });

        private static void Unpoint(MethodBase from)
        {
            typeof(PatchApplier).GetMethod("Restore", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { from });
        }

        // A method patched through Harmony was compiled a second time first, slower with every one already patched.
        [Test]
        public void APatchedMethodIsDetouredStraightToItsNewBody()
        {
            var names = new[] { "Make", "Mix", "Bump", "Wide" };
            var froms = new MethodBase[] { typeof(Shapes).GetMethod("Make"), typeof(Shapes).GetMethod("Mix"), typeof(Counter).GetMethod("Bump"), typeof(Counter).GetMethod("Wide") };
            try
            {
                for (var i = 0; i < names.Length; i++) Point(froms[i], typeof(NewBodies).GetMethod(names[i]));

                Assert.IsNull(HarmonyLib.Harmony.GetPatchInfo(froms[0]));
                var shapes = new Shapes();
                var made = shapes.Make(5);
                Assert.AreEqual((5L, 7L, 12L), (made.A, made.B, made.C));
                Assert.AreEqual(7 + 1 + 20 + 300 + 4000 + 50000 + 600000, shapes.Mix(1, 2, 3, 4, 5, 6));
                var counter = new Counter { N = 40 };
                Assert.AreEqual(42, counter.Bump(2));
                Assert.AreEqual(42, counter.N);
                Assert.AreEqual(42L, counter.Wide().A);
            }
            finally
            {
                foreach (var from in froms) Unpoint(from);
            }

            Assert.AreEqual(0, new Shapes().Make(5).A);
            Assert.AreEqual(0, new Counter().Bump(2));
        }

        [Test]
        public void AMethodSomeoneElsePatchedKeepsTheirPatch()
        {
            var theirs = new HarmonyLib.Harmony("kitwright.tests.theirs");
            var from = typeof(Shapes).GetMethod("Hooked");
            try
            {
                theirs.Patch(from, postfix: new HarmonyLib.HarmonyMethod(typeof(HotReloadEngineTests).GetMethod(nameof(CountHook), BindingFlags.NonPublic | BindingFlags.Static)));
                Point(from, typeof(NewBodies).GetMethod("Hooked"));
                hooks = 0;

                Assert.AreEqual(2, Shapes.Hooked());
                Assert.AreEqual(1, hooks);
            }
            finally
            {
                Unpoint(from);
                theirs.UnpatchAll("kitwright.tests.theirs");
            }
        }

        private static class Patched
        {
            [MethodImpl(MethodImplOptions.NoInlining)] public static int One() => 1;
            [MethodImpl(MethodImplOptions.NoInlining)] public static int Two() => 2;
        }

        private static readonly string PatchedAssembly = typeof(Patched).Assembly.GetName().Name;

        private static DetourInfo Detour(string method, string holder) =>
            new DetourInfo { token = typeof(Patched).GetMethod(method).MetadataToken, original = $"System.Int32 Patched::{method}()", holder = holder };

        // A patch as the server writes it: a dll with a static method for each of these, which returns the number.
        private static Outcome PatchOf(params (string name, int returns, int args)[] methods)
        {
            var name = "KitWrightTestPatch" + Guid.NewGuid().ToString("N");
            var dir = Directory.CreateDirectory(Path.Combine("Temp", "KitWrightPatches")).FullName;
            var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.RunAndSave, dir);
            var holder = assembly.DefineDynamicModule(name, name + ".dll").DefineType("Holder", TypeAttributes.Public);
            foreach (var m in methods)
            {
                var il = holder.DefineMethod(m.name, MethodAttributes.Public | MethodAttributes.Static, typeof(int), Enumerable.Repeat(typeof(object), m.args).ToArray()).GetILGenerator();
                il.Emit(OpCodes.Ldc_I4, m.returns);
                il.Emit(OpCodes.Ret);
            }
            holder.CreateType();
            assembly.Save(name + ".dll");
            return new Outcome
            {
                assembly = PatchedAssembly, patch = Path.Combine(dir, name + ".dll"), holder = "Holder",
                detours = methods.Where(m => typeof(Patched).GetMethod(m.name) != null).Select(m => Detour(m.name, m.name)).ToArray(),
            };
        }

        // The compiler writes a static and an instance method under one name; the copy in the patch takes `this` as one more argument.
        [Test]
        public void ANewMethodThatIsNoLongerStaticIsPatchedAgain()
        {
            var copies = new MethodInfo[3];
            int Call(int copy) => (int)copies[copy].Invoke(null, new object[copies[copy].GetParameters().Length]);
            try
            {
                var shapes = new[] { 1, 2, 1 };
                for (var i = 0; i < shapes.Length; i++)
                {
                    var patch = PatchOf(("One", 11 + i, 0), ("Added", 100 + i, shapes[i]));
                    patch.new_methods = new[] { "System.Int32 Patched::Added(System.Object)\tAdded" };
                    PatchApplier.Apply(patch);
                    Assert.AreEqual(11 + i, Patched.One());
                    copies[i] = AppDomain.CurrentDomain.GetAssemblies().Last(a => a.GetName().Name == Path.GetFileNameWithoutExtension(patch.patch)).GetType("Holder").GetMethod("Added");
                }
                Assert.AreEqual(102, Call(0), "a copy of the same shape hands over to the newest");
                Assert.AreEqual(101, Call(1), "one of another shape keeps its own code");
            }
            finally
            {
                PatchApplier.Revert(PatchedAssembly);
            }
        }

        private static int oldSlot = 1, newSlot = 2;
        [MethodImpl(MethodImplOptions.NoInlining)] private static ref int Slot() => ref oldSlot;
        private static ref int NewSlot() => ref newSlot;
        [MethodImpl(MethodImplOptions.NoInlining)] private static int HookedLater() => 1;
        private static int NewHookedLater() => 2;

        // No DynamicMethod can return a `ref`: one such method in a patch failed all of it.
        [Test]
        public void AMethodThatReturnsARefIsPatched()
        {
            var from = typeof(HotReloadEngineTests).GetMethod(nameof(Slot), BindingFlags.NonPublic | BindingFlags.Static);
            try
            {
                Point(from, typeof(HotReloadEngineTests).GetMethod(nameof(NewSlot), BindingFlags.NonPublic | BindingFlags.Static));
                Assert.AreEqual(2, Slot());
            }
            finally
            {
                Unpoint(from);
            }

            Assert.AreEqual(1, Slot());
        }

        [Test]
        public void InAProjectWithItsOwnHarmonyALaterPatchOfTheirsKeepsTheEdit()
        {
            var theirs = new HarmonyLib.Harmony("kitwright.tests.later");
            var onlyHarmony = typeof(PatchApplier).GetField("onlyHarmony", BindingFlags.NonPublic | BindingFlags.Static);
            var from = typeof(HotReloadEngineTests).GetMethod(nameof(HookedLater), BindingFlags.NonPublic | BindingFlags.Static);
            var before = onlyHarmony.GetValue(null);
            onlyHarmony.SetValue(null, false);
            try
            {
                Point(from, typeof(HotReloadEngineTests).GetMethod(nameof(NewHookedLater), BindingFlags.NonPublic | BindingFlags.Static));
                theirs.Patch(from, postfix: new HarmonyLib.HarmonyMethod(typeof(HotReloadEngineTests).GetMethod(nameof(CountHook), BindingFlags.NonPublic | BindingFlags.Static)));
                hooks = 0;
                Assert.AreEqual((2, 1), (HookedLater(), hooks));
                Unpoint(from);
                Assert.AreEqual((1, 2), (HookedLater(), hooks));
            }
            finally
            {
                onlyHarmony.SetValue(null, before);
                Unpoint(from);
                theirs.UnpatchAll("kitwright.tests.later");
            }
        }

        private static int initsRan;
        private static class Counting { public static readonly int Value = ++initsRan; }
        private static class Throwing { public static readonly int Value = int.Parse("x"); }
        [MethodImpl(MethodImplOptions.NoInlining)] private static int ReadsNothing() => 1;
        private static int ReadsCounting() => Counting.Value;
        private static int ReadsThrowing() => Throwing.Value;

        // Compiling code runs the static initializers of the types it touches: on a save that made their objects, or
        // failed the whole patch, before anybody had called the method.
        [Test]
        public void APatchRunsNoStaticInitializerBeforeTheNewCodeIsCalled()
        {
            MethodInfo Own(string name) => typeof(HotReloadEngineTests).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            var from = Own(nameof(ReadsNothing));
            try
            {
                Point(from, Own(nameof(ReadsCounting)));
                Assert.AreEqual(0, initsRan);
                Assert.AreEqual(1, ReadsNothing());
                Assert.AreEqual(1, initsRan);

                Point(from, Own(nameof(ReadsThrowing)));
                Assert.Throws<TypeInitializationException>(() => ReadsNothing());
            }
            finally
            {
                Unpoint(from);
            }

            Assert.AreEqual(1, ReadsNothing());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void APatchThatFailsLeavesTheOneBeforeItInPlace(bool inInitializer)
        {
            const string field = "Kw::list:System.Int32";
            Outcome Failing()
            {
                var patch = PatchOf(("One", 21, 0), ("Init", 5, 0));
                patch.field_initializers = new[] { field + "\tInit" };
                if (inInitializer) patch.static_inits = new[] { "NoSuchType::field\thash\tInit" };
                else patch.detours = patch.detours.Append(Detour("Two", "NoSuchMethod")).ToArray();
                return patch;
            }
            try
            {
                Assert.Catch(() => PatchApplier.Apply(Failing()));
                Assert.AreEqual((1, 2), (Patched.One(), Patched.Two()), "nothing before it: the compiled code");

                var good = PatchOf(("One", 11, 0), ("Two", 12, 0), ("Init", 4, 0));
                good.field_initializers = new[] { field + "\tInit" };
                PatchApplier.Apply(good);
                Assert.Catch(() => PatchApplier.Apply(Failing()));
                Assert.AreEqual((11, 12), (Patched.One(), Patched.Two()));
                Assert.AreEqual(4, FieldStore.Get<int>(new Probe(), field));

                PatchApplier.Apply(PatchOf(("One", 31, 0)));
                Assert.AreEqual((31, 2), (Patched.One(), Patched.Two()), "the next one replaces the good one as a whole");
            }
            finally
            {
                PatchApplier.Revert(PatchedAssembly);
            }
            Assert.AreEqual((1, 2), (Patched.One(), Patched.Two()));
        }
    }
}
