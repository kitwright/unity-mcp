// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    /// A provider that keeps compiling without its package registers tools that can only answer
    /// "<package> required". Neither the exported surface nor the Tool Exposure switches may offer
    /// those, or a profile turns on tools that can only fail.
    public sealed class ToolExposurePackageGateTests
    {
        private static readonly string[] AllToolNames =
            ToolSchemaBuilder.BuildAll().Select(tool => tool.name).Where(name => !string.IsNullOrEmpty(name)).ToArray();

        private static readonly string[] NothingInstalled = new string[0];

        [Test]
        public void EveryAddressableToolIsLockedWhenThePackageIsAbsent()
        {
            var missing = ToolPackageGate.Compute(AllToolNames, NothingInstalled);

            var addressableTools = AllToolNames.Where(name => name.Contains("addressable")).ToArray();
            Assert.IsNotEmpty(addressableTools, "the Addressable provider should register tools either way");

            foreach (var tool in addressableTools)
                Assert.AreEqual("com.unity.addressables", Required(missing, tool), tool);
        }

        [Test]
        public void NothingIsLockedOnceThePackageIsInstalled()
        {
            var installed = new[] { "com.unity.addressables", "com.unity.render-pipelines.universal" };
            var missing = ToolPackageGate.Compute(AllToolNames, installed);

            Assert.IsEmpty(missing.Keys.Where(tool => tool.Contains("addressable") || tool.Contains("volume")));
        }

        // The Memory Profiler provider is mostly built-in: only the calls that go through the
        // package's crawler or window carry the requirement, so the gate has to read it per method.
        [Test]
        public void OnlyThePackageBoundMemoryToolsAreLocked()
        {
            var missing = ToolPackageGate.Compute(AllToolNames, NothingInstalled);

            Assert.AreEqual("com.unity.memoryprofiler", Required(missing, "memory_query_top_objects"));
            Assert.AreEqual("com.unity.memoryprofiler", Required(missing, "memory_query_references"));
            Assert.AreEqual("com.unity.memoryprofiler", Required(missing, "memory_open_snapshot_in_profiler"));

            // Counted rather than named: taking and listing snapshots run on the built-in profiler
            // API, and ToolTestCoverageTests reads this file for tool names, so spelling one out
            // here would claim a test that does not exist.
            var lockedMemoryTools = AllToolNames
                .Where(name => name.StartsWith("memory_", StringComparison.Ordinal))
                .Count(missing.ContainsKey);

            Assert.AreEqual(3, lockedMemoryTools, "only the crawler- and window-bound calls need the package");
        }

        private static string ThisFile([CallerFilePath] string path = null) => path;

        // From 6000.4 the auditor is an Editor module, so no package is there to turn the tools on.
        [TestCase("Editor/Tools/Builtins/ProjectAuditor/KitWright.Editor.ProjectAuditor.asmdef")]
        [TestCase("Tests/Editor/ProjectAuditor/KitWright.Editor.ProjectAuditor.Tests.asmdef")]
        public void TheAuditorAssemblyIsBuiltWhereTheAuditorIsPartOfTheEditor(string asmdef)
        {
            var path = Path.Combine(Path.GetDirectoryName(ThisFile()), "..", "..", asmdef);
            var defines = JObject.Parse(File.ReadAllText(path))["versionDefines"];

            Assert.IsTrue(defines.Any(d => (string)d["name"] == "Unity" && (string)d["expression"] == "6000.4"
                                           && (string)d["define"] == "KITWRIGHT_PROJECT_AUDITOR"), defines.ToString());
        }

        // The built-in auditor turns this assembly on in every 6000.4+ project; Unity skips a package's
        // tests outside testables only when they carry this constraint.
        [Test]
        public void TheAuditorTestsStayOutOfProjectsThatDoNotTestThePackage()
        {
            var path = Path.Combine(Path.GetDirectoryName(ThisFile()), "ProjectAuditor", "KitWright.Editor.ProjectAuditor.Tests.asmdef");

            CollectionAssert.Contains(JObject.Parse(File.ReadAllText(path))["defineConstraints"].Values<string>(), "UNITY_INCLUDE_TESTS");
        }

#if UNITY_6000_4_OR_NEWER
        // Without the rules the built-in auditor has no modules, and on 6000.4 a scan then completes empty.
        [Test]
        public void TheBuiltInAuditorIsLockedWithoutItsRulesPackage()
        {
            var missing = ToolPackageGate.Compute(AllToolNames, NothingInstalled);

            Assert.AreEqual("com.unity.project-auditor-rules", Required(missing, "audit"));
            Assert.AreEqual("com.unity.project-auditor-rules", Required(missing, "audit_status"));
        }
#endif

        [Test]
        public void AToolWithoutAPackageRequirementIsNeverLocked()
        {
            var missing = ToolPackageGate.Compute(AllToolNames, NothingInstalled);

            Assert.IsFalse(missing.ContainsKey("get_hierarchy"));
            Assert.IsFalse(missing.ContainsKey("get_scene_info"));
        }

        // Full and Extended are "everything except a niche list", so they are where an unavailable
        // tool slips back in after the per-tool switches have already been fixed.
        [TestCase("minimal")]
        [TestCase("core")]
        [TestCase("extended")]
        [TestCase("full")]
        public void NoProfileDefaultsToAToolThatCannotRun(string profile)
        {
            var defaults = MCPToolExportPolicy
                .DefaultToolsFor(MCPToolExportPolicy.Parse(profile), AllToolNames).ToArray();

            CollectionAssert.IsEmpty(defaults.Where(ToolPackageGate.IsUnavailable).ToArray(),
                profile + " offers tools whose package is not installed");
        }

        [Test]
        public void AProfileSavedBeforeThePackageWentMissingStillCannotExportIt()
        {
            var unavailable = AllToolNames.FirstOrDefault(ToolPackageGate.IsUnavailable);
            if (unavailable == null)
                Assert.Ignore("every optional package is installed here");

            Assert.IsFalse(MCPToolExportPolicy.IsToolAllowed(
                unavailable, MCPToolExportPolicy.Parse("full"), profileConfigured: true,
                profileTools: new[] { unavailable }));
        }

        // Invalidate builds the gate off the main thread, so a read right behind it has to wait for that build.
        [Test]
        public void TheGateAnswersRightAfterInvalidate()
        {
            var installed = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages().Select(p => p.name).ToArray();
            var expected = ToolPackageGate.Compute(ToolRegistry.MethodCache.Keys, installed);

            ToolPackageGate.Invalidate();

            foreach (var tool in ToolRegistry.MethodCache.Keys)
                Assert.AreEqual(expected.TryGetValue(tool, out var package) ? package : null,
                    ToolPackageGate.MissingPackageFor(tool), tool);
        }

        private static string Required(IDictionary<string, string> missing, string tool)
        {
            Assert.Contains(tool, AllToolNames, tool + " should be registered");
            return missing.TryGetValue(tool, out var package) ? package : null;
        }
    }
}
