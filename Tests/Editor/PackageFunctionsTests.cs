// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Reflection;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class PackageFunctionsTests
    {
        [Test]
        public void AResolveThatChangesNothingDoesNotStayInProgress()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var type = typeof(PackageFunctions);
            var fields = new[] { "lastRequest", "lastRequestWhat", "resolveRequestedUtc", "resolveCompletedUtc" };
            var backup = Array.ConvertAll(fields, name => type.GetField(name, hidden).GetValue(null));

            try
            {
                type.GetField("lastRequest", hidden).SetValue(null, null);
                type.GetField("lastRequestWhat", hidden).SetValue(null, "resolve");
                type.GetField("resolveRequestedUtc", hidden).SetValue(null, (DateTime?)DateTime.UtcNow.AddMinutes(-3));
                type.GetField("resolveCompletedUtc", hidden).SetValue(null, null);

                var response = JObject.FromObject(PackageFunctions.PackageStatus());

                Assert.AreEqual("no_change_seen", (string)response["data"]["status"], response.ToString());
            }
            finally
            {
                for (var i = 0; i < fields.Length; i++)
                    type.GetField(fields[i], hidden).SetValue(null, backup[i]);
            }
        }

        [Test]
        public void ARegistryIdIsNotARemoteSource()
        {
            Assert.IsFalse(PackageFunctions.IsRemoteSource("com.unity.textmeshpro"));
            Assert.IsFalse(PackageFunctions.IsRemoteSource("com.unity.cinemachine@2.9.7"));
            Assert.IsFalse(PackageFunctions.IsRemoteSource(""));
            Assert.IsFalse(PackageFunctions.IsRemoteSource(null));
        }

        [Test]
        public void AnythingUnityWouldFetchAndCompileIsARemoteSource()
        {
            // Client.Add writes this straight into manifest.json, so it survives restarts and goes
            // into version control - that persistence is why it asks rather than just doing it.
            Assert.IsTrue(PackageFunctions.IsRemoteSource("https://github.com/x/y.git"));
            Assert.IsTrue(PackageFunctions.IsRemoteSource("git@github.com:x/y.git"));
            Assert.IsTrue(PackageFunctions.IsRemoteSource("ssh://git@host/x.git"));
            Assert.IsTrue(PackageFunctions.IsRemoteSource("file:../LocalPackage"));
            Assert.IsTrue(PackageFunctions.IsRemoteSource("../SomeFolder"));
            Assert.IsTrue(PackageFunctions.IsRemoteSource(@"C:\pkgs\thing.tgz"));
        }

        [Test]
        public void InstallRefusesARemoteSourceUntilItIsAskedFor()
        {
            var refused = PackageFunctions.InstallPackage("https://github.com/x/y.git").GetAwaiter().GetResult();

            StringAssert.Contains("REMOTE_PACKAGE_SOURCE", refused);
        }

        [TestCase("com.kitwright.unity.mcp")]
        [TestCase(" COM.KitWright.Unity.MCP@1.2.3 ")]
        public void RemoveRefusesThePackageThatRunsTheServer(string name) =>
            StringAssert.Contains("PACKAGE_PROTECTED", PackageFunctions.RemovePackage(name).GetAwaiter().GetResult());

        [TestCase("")]
        [TestCase("   ")]
        public void RemoveRefusesAnEmptyName(string name) =>
            StringAssert.Contains("INVALID_PARAM", PackageFunctions.RemovePackage(name).GetAwaiter().GetResult());
    }
}
