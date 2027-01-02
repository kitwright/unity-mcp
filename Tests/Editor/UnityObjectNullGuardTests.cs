// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using KitWright.Editor.Tools.Scripting;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class UnityObjectNullGuardTests
    {
        private static readonly Regex Coalesced = new Regex(
            @"\bGetComponent(InChildren|InParent)?\s*(<[^<>()]*>)?\s*\([^()]*\)\s*(\?\?|\?\.)",
            RegexOptions.Compiled);

        private static string ThisFile([CallerFilePath] string path = null) => path;

        private static string PackageRoot() =>
            Directory.GetParent(Path.GetDirectoryName(ThisFile()))?.Parent?.FullName;

        [Test]
        public void NoUnityLookupIsNullCoalescedOrNullConditioned()
        {
            var root = PackageRoot();
            if (root == null || !Directory.Exists(Path.Combine(root, "Editor")))
                Assert.Ignore($"The package source is not on disk at '{root}', so it cannot be scanned.");

            var violations = new List<string>();

            foreach (var file in Directory.GetFiles(Path.Combine(root, "Editor"), "*.cs", SearchOption.AllDirectories))
            {
                var source = File.ReadAllText(file);

                var masked = CSharpMemberEditor.Mask(source).Split('\n');

                for (var i = 0; i < masked.Length; i++)
                {
                    if (!Coalesced.IsMatch(masked[i]))
                        continue;

                    violations.Add($"{Path.GetFileName(file)}:{i + 1} -- {masked[i].Trim()}");
                }
            }

            Assert.IsEmpty(violations,
                "A Unity lookup was combined with ?? or ?. Neither honours UnityEngine.Object's own " +
                "== operator, so the fallback never runs and the stub is used as if it were the real " +
                "thing. Assign to a local and compare it with == null instead:\n" +
                string.Join("\n", violations));
        }
    }
}
