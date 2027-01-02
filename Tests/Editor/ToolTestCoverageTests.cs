// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using KitWright.Editor.Tools;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class ToolTestCoverageTests
    {
        private static readonly string[] KnownUntestedTools =
        {
            "bake_lightmaps",
            "frame_debugger_enable",
            "delete_all_player_prefs"
        };

        private static string ThisFile([CallerFilePath] string path = null) => path;

        private static string TestsRoot() => Path.GetDirectoryName(ThisFile());

        private static string TestSources()
        {
            var root = TestsRoot();
            if (root == null || !Directory.Exists(root))
                Assert.Ignore($"The test sources are not on disk at '{root}', so coverage cannot be read.");

            var self = ThisFile();
            var text = new StringBuilder();

            foreach (var file in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                if (string.Equals(file, self, StringComparison.OrdinalIgnoreCase))
                    continue;

                text.Append(File.ReadAllText(file)).Append('\n');
            }

            return text.ToString();
        }

        private static List<string> UncoveredTools(string sources)
        {
            var uncovered = new List<string>();

            foreach (var entry in ToolRegistry.MethodCache.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (ToolRegistry.IsCustomTool(entry.Key))
                    continue;

                var qualified = $"{entry.Value.DeclaringType?.Name}.{entry.Value.Name}";
                if (sources.Contains(qualified) || sources.Contains($"\"{entry.Key}\""))
                    continue;

                uncovered.Add(entry.Key);
            }

            return uncovered;
        }

        [Test]
        public void NoToolArrivesWithoutATestNamingIt()
        {
            var uncovered = UncoveredTools(TestSources());
            var baseline = new HashSet<string>(KnownUntestedTools, StringComparer.Ordinal);
            var unlisted = uncovered.Where(name => !baseline.Contains(name)).ToList();

            if (unlisted.Count == 0)
                return;

            Assert.Fail($"{unlisted.Count} tool(s) that no test names, and that the baseline does not " +
                        $"account for. Write a test, or - if it genuinely cannot be tested here - paste " +
                        $"these into KnownUntestedTools:{Environment.NewLine}" +
                        string.Join(Environment.NewLine, unlisted.Select(name => $"            \"{name}\",")));
        }

        [Test]
        public void TheUntestedBaselineHasNoStaleEntries()
        {
            var sources = TestSources();
            var uncovered = new HashSet<string>(UncoveredTools(sources), StringComparer.Ordinal);
            var stale = new List<string>();

            foreach (var name in KnownUntestedTools)
            {
                if (ToolRegistry.GetMethod(name) == null)
                    stale.Add($"'{name}' is not a registered tool any more");
                else if (!uncovered.Contains(name))
                    stale.Add($"'{name}' is covered now - delete the line");
            }

            if (stale.Count == 0)
                return;

            stale.Sort(StringComparer.Ordinal);
            Assert.Fail($"{stale.Count} stale baseline entry/entries:{Environment.NewLine}  " +
                        string.Join(Environment.NewLine + "  ", stale));
        }

        [Test]
        public void TheCoverageReaderFindsTheTestSources()
        {
            var sources = TestSources();

            Assert.Greater(sources.Length, 10000, "Read almost no test source, so coverage below is meaningless.");
            StringAssert.Contains("HierarchyFunctions.GetHierarchy", sources,
                "A known call is missing from the sources read, so the coverage signal is broken.");
        }
    }
}
