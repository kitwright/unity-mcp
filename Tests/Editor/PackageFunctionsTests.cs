// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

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

        private static JToken Age(object reply) => JObject.FromObject(reply)["data"]["cached_age_seconds"];

        private static void Remember(string query, bool offline, DateTime at) =>
            PackageFunctions.RememberSearch(query, offline, 0, new object[0], "stamp", at);

        private static bool Remembers(string query, bool offline) => PackageFunctions.RecallSearch(query, offline, "stamp") != null;

        [Test]
        public void ARememberedSearchSaysItsAge()
        {
            Remember("kw.age", false, DateTime.UtcNow.AddSeconds(-90));
            var age = (int)Age(PackageFunctions.RecallSearch("kw.age", false, "stamp"));
            Assert.That(age, Is.InRange(90, 100));
            PackageFunctions.OnPackagesRegistered(null);
        }

        [Test]
        public void ARegistrationOfPackagesAndAResolveForgetEverySearch()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var type = typeof(PackageFunctions);
            var fields = new[] { "lastRequest", "lastRequestWhat", "resolveRequestedUtc", "resolveCompletedUtc" };
            var backup = Array.ConvertAll(fields, name => type.GetField(name, hidden).GetValue(null));
            var resolve = PackageFunctions.Resolve;
            var resolved = 0;
            PackageFunctions.Resolve = () => resolved++;
            try
            {
                Remember("kw.a", false, DateTime.UtcNow);
                Assert.IsTrue(Remembers("kw.a", false));
                PackageFunctions.OnPackagesRegistered(null);
                Assert.IsFalse(Remembers("kw.a", false), "registeredPackages");

                Remember("kw.a", false, DateTime.UtcNow);
                PackageFunctions.PackageResolve();
                Assert.AreEqual(1, resolved);
                Assert.IsFalse(Remembers("kw.a", false), "package_resolve");
            }
            finally
            {
                PackageFunctions.Resolve = resolve;
                for (var i = 0; i < fields.Length; i++)
                    type.GetField(fields[i], hidden).SetValue(null, backup[i]);
            }
        }

        [Test]
        public void AnOnlineSearchForgetsTheOfflineOnes()
        {
            Remember("kw.local", true, DateTime.UtcNow);
            Remember("kw.other", false, DateTime.UtcNow);
            Assert.IsFalse(Remembers("kw.local", true));

            Remember("kw.local", true, DateTime.UtcNow);
            Assert.IsTrue(Remembers("kw.other", false), "an offline search refills nothing");
            PackageFunctions.OnPackagesRegistered(null);
        }

        [UnityTest]
        public IEnumerator ASearchIsRepeatedUntilThePackagesChangeOrItIsTooOld()
        {
            var stamp = PackageFunctions.SearchStamp;
            var lifetime = PackageFunctions.SearchLifetime;
            var packages = "before";
            PackageFunctions.SearchStamp = () => packages;
            try
            {
                Task<object> task = null;
                IEnumerator Search()
                {
                    task = PackageFunctions.PackageSearch("com.unity.test-framework", true);
                    while (!task.IsCompleted) yield return null;
                }

                yield return Search();
                var first = task.Result;
                Assert.IsTrue((bool)JObject.FromObject(first)["success"], JObject.FromObject(first).ToString());
                Assert.IsNull(Age(first), "a reply from the Package Manager has no age");
                yield return Search();
                Assert.AreEqual(0, (int)Age(task.Result));
                var repeated = JObject.FromObject(task.Result);
                ((JObject)repeated["data"]).Remove("cached_age_seconds");
                Assert.AreEqual(JObject.FromObject(first).ToString(), repeated.ToString());

                packages = "after";
                yield return Search();
                Assert.IsNull(Age(task.Result));

                PackageFunctions.SearchLifetime = TimeSpan.Zero;
                yield return Search();
                Assert.IsNull(Age(task.Result));
            }
            finally
            {
                PackageFunctions.SearchStamp = stamp;
                PackageFunctions.SearchLifetime = lifetime;
            }
        }

        [Test]
        public void ListManifestNamesEmbeddedPackagesBesideTheManifest()
        {
            var folder = Path.Combine(Path.GetTempPath(), "kw-manifest-" + Guid.NewGuid().ToString("N"));
            var manifest = Path.Combine(folder, "manifest.json");
            void Package(string dir, string json)
            {
                Directory.CreateDirectory(Path.Combine(folder, dir));
                File.WriteAllText(Path.Combine(folder, dir, "package.json"), json);
            }

            try
            {
                Directory.CreateDirectory(Path.Combine(folder, "not-a-package"));
                File.WriteAllText(manifest, "{\"dependencies\":{}}");
                StringAssert.DoesNotContain("Embedded", PackageFunctions.ListManifest(manifest));

                Package("some-folder", "{\"name\":\"com.test.embedded\"}");
                Package("broken", "{");
                Package("ignored~", "{\"name\":\"com.test.tilde\"}");
                Package(".hidden", "{\"name\":\"com.test.dot\"}");
                var listed = PackageFunctions.ListManifest(manifest);

                StringAssert.Contains("com.test.embedded", listed);
                StringAssert.Contains("broken", listed);
                StringAssert.DoesNotContain("not-a-package", listed);
                StringAssert.DoesNotContain("com.test.tilde", listed);
                StringAssert.DoesNotContain("com.test.dot", listed);
            }
            finally
            {
                Directory.Delete(folder, true);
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
