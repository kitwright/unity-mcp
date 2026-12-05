// Copyright (C) KitWright. Licensed under MIT.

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
