// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using KitWright.Editor.MCP.Server;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class UpdateCheckerVersionTests
    {
        // 1.0.0 scripts that were later merged or dropped. A .unitypackage update never deletes a file,
        // so each must keep shipping under its GUID to overwrite the old copy, or the update breaks the compile.
        [TestCase("2182cb21da35b463ba0302746cdc02bb")]
        [TestCase("3440942aa2a314f4cbd3ccbbdce135ec")]
        [TestCase("46f9d7c4e4544c72936b288266f3c797")]
        [TestCase("9875dc04bb61b47fe8d60d0ea3b9aa32")]
        [TestCase("bb12b7b9f1a314c769af0bf24edc6cd6")]
        public void AScriptReleasedIn100_StillShips(string guid)
        {
            Assert.That(UnityEditor.AssetDatabase.GUIDToAssetPath(guid), Does.EndWith(".cs"));
        }

        // A captive portal or a proxy answers 200 with its own page; a throw there left the progress bar up.
        [TestCase("<html><body>Sign in to the network</body></html>")]
        [TestCase("{\"tag_name\":\"v1")]
        [TestCase("{\"message\":\"Not Found\"}")]
        [TestCase("{\"tag_name\":\"\"}")]
        [TestCase("")]
        public void AnAnswerThatIsNoRelease_ParsesToNull(string body)
        {
            Assert.IsNull(UpdateChecker.ParseRelease(body));
        }

        [Test]
        public void AReleaseAnswer_Parses()
        {
            Assert.AreEqual("v1.2.3", UpdateChecker.ParseRelease("{\"tag_name\":\"v1.2.3\",\"other\":1}").tag_name);
        }

        [Test]
        public void FilteredPackage_KeepsTheDependencyManifestAndDropsForeignAssets()
        {
            var text = Filter("Assets/unity-mcp",
                ("packagemanagermanifest/asset", "{\"dependencies\":{}}"),
                ("aaa/pathname", "Assets/unity-mcp/Editor/X.cs"),
                ("bbb/pathname", "Assets/Other/Y.cs"));

            Assert.That(text, Does.Contain("packagemanagermanifest/asset"));
            Assert.That(text, Does.Contain("Assets/unity-mcp/Editor/X.cs"));
            Assert.That(text, Does.Not.Contain("Assets/Other/Y.cs"));
        }

        [Test]
        public void FilteredPackage_FollowsAMovedInstall()
        {
            var text = Filter("Assets/Plugins/unity-mcp", ("aaa/pathname", "Assets/unity-mcp/Editor/X.cs"));

            // One 512-byte header, then the rewritten pathname, whose length the header has to state.
            const string moved = "Assets/Plugins/unity-mcp/Editor/X.cs";
            Assert.AreEqual(moved, text.Substring(512, moved.Length));
            Assert.AreEqual(moved.Length, Convert.ToInt32(text.Substring(124, 11), 8));

            var checksum = 0;
            for (var i = 0; i < 512; i++)
                checksum += i >= 148 && i < 156 ? ' ' : text[i];
            Assert.AreEqual(checksum, Convert.ToInt32(text.Substring(148, 6), 8));
        }

        // Runs the updater's filter over a minimal unitypackage and returns the resulting tar as text.
        private static string Filter(string installRoot, params (string name, string content)[] entries)
        {
            var source = Path.GetTempFileName();
            var destination = Path.GetTempFileName();
            try
            {
                using (var gzip = new GZipStream(File.Create(source), CompressionMode.Compress))
                {
                    foreach (var (name, content) in entries)
                    {
                        var payload = Encoding.UTF8.GetBytes(content);
                        var header = new byte[512];
                        Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
                        Encoding.ASCII.GetBytes(Convert.ToString(payload.Length, 8).PadLeft(11, '0')).CopyTo(header, 124);
                        gzip.Write(header, 0, header.Length);
                        gzip.Write(payload, 0, payload.Length);
                        gzip.Write(new byte[512], 0, (512 - payload.Length % 512) % 512);
                    }

                    gzip.Write(new byte[1024], 0, 1024);
                }

                UpdateChecker.CreateFilteredUnityPackage(source, destination, installRoot);

                using (var gzip = new GZipStream(File.OpenRead(destination), CompressionMode.Decompress))
                using (var plain = new MemoryStream())
                {
                    gzip.CopyTo(plain);
                    return Encoding.UTF8.GetString(plain.ToArray());
                }
            }
            finally
            {
                File.Delete(source);
                File.Delete(destination);
            }
        }

        [TestCase("com.kitwright.unity.mcp@git@github.com:me/unity-mcp.git#main", "git@github.com:me/unity-mcp.git#v1.2.0")]
        [TestCase("com.kitwright.unity.mcp@https://host/me/repo.git?path=/pkg", "https://host/me/repo.git?path=/pkg#v1.2.0")]
        [TestCase(null, "https://github.com/kitwright/unity-mcp.git#v1.2.0")]
        public void BuildGitReference_UpdatesFromTheInstalledRemote(string packageId, string expected)
        {
            Assert.AreEqual(expected, UpdateChecker.BuildGitReference(packageId, "v1.2.0"));
        }

        [Test]
        public void ParseComparableVersion_ReadsTagsWithAndWithoutTheVPrefix()
        {
            Assert.AreEqual(new Version(1, 2, 3), UpdateChecker.ParseComparableVersion("1.2.3"));
            Assert.AreEqual(new Version(1, 2, 3), UpdateChecker.ParseComparableVersion("v1.2.3"));
            Assert.AreEqual(new Version(1, 2, 3), UpdateChecker.ParseComparableVersion("V1.2.3"));
            Assert.AreEqual(new Version(1, 2, 3), UpdateChecker.ParseComparableVersion("  v1.2.3  "));
        }

        [Test]
        public void ParseComparableVersion_CutsPreReleaseAndBuildSuffixes()
        {
            Assert.AreEqual(new Version(1, 2, 3), UpdateChecker.ParseComparableVersion("1.2.3-rc1"));
            Assert.AreEqual(new Version(1, 2, 3), UpdateChecker.ParseComparableVersion("v1.2.3-beta.4"));
            Assert.AreEqual(new Version(1, 2, 3), UpdateChecker.ParseComparableVersion("1.2.3+build.77"));
        }

        [Test]
        public void ParseComparableVersion_FallsBackToZeroInsteadOfThrowing()
        {
            var zero = new Version(0, 0, 0);
            Assert.AreEqual(zero, UpdateChecker.ParseComparableVersion(null));
            Assert.AreEqual(zero, UpdateChecker.ParseComparableVersion(""));
            Assert.AreEqual(zero, UpdateChecker.ParseComparableVersion("   "));
            Assert.AreEqual(zero, UpdateChecker.ParseComparableVersion("not-a-version"));
            Assert.AreEqual(zero, UpdateChecker.ParseComparableVersion("v"));
        }

        [Test]
        public void ParseComparableVersion_OrdersByNumberNotByText()
        {
            // The reason this cannot be a string compare: "10" sorts before "9" as text.
            Assert.IsTrue(UpdateChecker.ParseComparableVersion("v0.10.0") >
                          UpdateChecker.ParseComparableVersion("v0.9.0"));

            Assert.IsTrue(UpdateChecker.ParseComparableVersion("v2.0.0") >
                          UpdateChecker.ParseComparableVersion("v1.99.99"));

            Assert.IsTrue(UpdateChecker.ParseComparableVersion("v1.2.10") >
                          UpdateChecker.ParseComparableVersion("v1.2.9"));

            Assert.AreEqual(0, UpdateChecker.ParseComparableVersion("v1.2.3")
                .CompareTo(UpdateChecker.ParseComparableVersion("1.2.3")));

            // A release candidate is not newer than the release it precedes.
            Assert.AreEqual(0, UpdateChecker.ParseComparableVersion("v1.2.3-rc1")
                .CompareTo(UpdateChecker.ParseComparableVersion("v1.2.3")));

            // Unparseable never wins, so a bad tag cannot advertise itself as an update.
            Assert.IsTrue(UpdateChecker.ParseComparableVersion("v0.0.1") >
                          UpdateChecker.ParseComparableVersion("garbage"));
        }
    }
}
