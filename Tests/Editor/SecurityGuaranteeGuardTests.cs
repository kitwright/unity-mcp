// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using KitWright.Editor.Tools.Scripting;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class SecurityGuaranteeGuardTests
    {
        private static readonly string[] OffHostBinds =
        {
            @"IPAddress\.Any",
            @"IPAddress\.IPv6Any",
            @"IPAddress\.Broadcast",
            @"IPAddress\.Parse\s*\(",
        };

        private static readonly string[] TokenBearingSources =
        {
            "Editor/MCP/Server/Broker/keepalive-broker.cs.txt",
            "Editor/MCP/Server/Broker/MCPBrokerProcessManager.cs",
            "Editor/MCP/Server/Broker/MCPBrokerClientTransport.cs",
        };

        [Test]
        public void Readmes_ShowNoClientUrlWithoutTheAccessToken()
        {
            foreach (var relative in new[] { "README.md", "README_CN.md" })
                Assert.That(File.ReadAllText(Path.Combine(OptionalModuleGuardTests.PackageRoot(), relative)),
                    Does.Not.Match(@"(""url""\s*:|url\s*=)\s*""http://127\.0\.0\.1:\d+/?"""), relative);
        }

        [Test]
        public void SecurityPolicy_PromisesTheAccessToken()
        {
            var policy = File.ReadAllText(Path.Combine(OptionalModuleGuardTests.PackageRoot(), "SECURITY.md"));

            StringAssert.Contains("access token", policy);
            StringAssert.DoesNotContain("authenticates no client", policy);
        }

        [Test]
        public void ShippedListenerBinds_AreLoopbackOnly()
        {
            var violations = new List<string>();

            foreach (var source in ShippedSources())
            {
                var lines = source.Masked.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    foreach (var pattern in OffHostBinds)
                        if (Regex.IsMatch(lines[i], pattern))
                            violations.Add($"{source.Name}:{i + 1} binds off-host -- {lines[i].Trim()}");

                    if (Regex.IsMatch(lines[i], @"new\s+(?:[\w.]+\.)?TcpListener\s*\(") &&
                        !lines[i].Contains("IPAddress.Loopback"))
                        violations.Add(
                            $"{source.Name}:{i + 1} constructs a TcpListener with no IPAddress.Loopback " +
                            $"on the same line -- {lines[i].Trim()}");
                }
            }

            Assert.IsEmpty(violations,
                "SECURITY.md promises loopback only, so anything reachable off-host is a bug:\n"
                + string.Join("\n", violations));
        }

        [Test]
        public void ShippedCode_IntroducesNoHttpListener()
        {
            foreach (var source in ShippedSources())
                Assert.That(source.Masked, Does.Not.Match(@"new\s+(?:[\w.]+\.)?HttpListener\s*\("),
                    source.Name + " introduces HttpListener, whose bind address "
                    + nameof(ShippedListenerBinds_AreLoopbackOnly) + " cannot see.");
        }

        [Test]
        public void NoLogCall_CarriesTheBrokerToken()
        {
            var violations = new List<string>();

            foreach (var relative in TokenBearingSources)
            {
                var path = Path.Combine(OptionalModuleGuardTests.PackageRoot(), relative);
                Assert.IsTrue(File.Exists(path),
                    "A token-bearing source moved, so this scan no longer covers it: " + path);

                var lines = CSharpMemberEditor.Mask(File.ReadAllText(path)).Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!Regex.IsMatch(lines[i], @"\b(Debug\.Log\w*|Log)\s*\("))
                        continue;
                    if (!Regex.IsMatch(lines[i],
                            @"(?<![\w.])_?[Tt]oken\b|BuildSpawnArguments|\bArguments\b"))
                        continue;

                    violations.Add($"{Path.GetFileName(path)}:{i + 1} -- {lines[i].Trim()}");
                }
            }

            Assert.IsEmpty(violations,
                "SECURITY.md promises broker tokens never reach a log. Log the pid and the port "
                + "instead:\n" + string.Join("\n", violations));
        }

        private static IEnumerable<(string Name, string Masked)> ShippedSources()
        {
            var root = OptionalModuleGuardTests.PackageRoot();

            foreach (var file in Directory.GetFiles(
                         Path.Combine(root, "Editor"), "*.cs", SearchOption.AllDirectories))
                yield return (Path.GetFileName(file), CSharpMemberEditor.Mask(File.ReadAllText(file)));

            var broker = Path.Combine(root, "Editor/MCP/Server/Broker/keepalive-broker.cs.txt");
            Assert.IsTrue(File.Exists(broker),
                "The broker source moved, so the listener scan no longer covers it: " + broker);
            yield return (Path.GetFileName(broker), CSharpMemberEditor.Mask(File.ReadAllText(broker)));
        }
    }
}
