// Copyright (C) KitWright. Licensed under MIT.

using System.IO;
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
    }
}
