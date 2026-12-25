// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Services;
using NUnit.Framework;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace KitWright.Editor.Tests
{
    public sealed class EditorContextBuilderTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        [UnityTest]
        public IEnumerator AHierarchyChange_IsNotRebuiltUntilSomethingReadsIt()
        {
            var builder = new EditorContextBuilder(null, null);
            GameObject spawned = null;

            try
            {
                builder.GetActiveSceneSummary();
                spawned = new GameObject("kw-lazy-context-" + Guid.NewGuid().ToString("N"));

                // The hierarchyChanged handler, called here rather than waited on so the test does
                // not depend on which tick the editor raises the event.
                typeof(EditorContextBuilder).GetMethod("OnHierarchyChanged", Private).Invoke(builder, null);

                // An eagerly scheduled rebuild (delayCall) would have run on one of these ticks.
                for (var i = 0; i < 3; i++)
                    yield return null;

                var cached = (string)typeof(EditorContextBuilder).GetField("_cachedSceneSummary", Private).GetValue(builder);
                Assert.That(cached, Does.Not.Contain(spawned.name),
                    "a hierarchy change must only mark the snapshot stale, not rebuild it");
                Assert.That(builder.GetActiveSceneSummary(), Does.Contain(spawned.name),
                    "the next read rebuilds what went stale");
            }
            finally
            {
                builder.Dispose();
                if (spawned != null)
                    Object.DestroyImmediate(spawned);
            }
        }

        [Test]
        public void CompileErrorContext_ShowsTheLinesAroundAnErrorAsUnityWritesIt()
        {
            var messages = (List<CompilerMessage>)typeof(CompilationService)
                .GetField("LatestMessages", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var backup = messages.ToList();
            var script = Path.Combine(Path.GetTempPath(), "KwContext" + Guid.NewGuid().ToString("N") + ".cs");
            var builder = new EditorContextBuilder(CompilationService.Instance, null);

            try
            {
                File.WriteAllLines(script, Enumerable.Range(1, 9).Select(line => "// line " + line));
                messages.Clear();
                messages.Add(new CompilerMessage
                {
                    message = script + "(5,3): error CS1002: ; expected", file = script, line = 5, type = CompilerMessageType.Error
                });

                var context = builder.GetCompileErrorContext(maxEntries: 5, snippetRadius: 1);
                StringAssert.Contains($"[{script}]", context);
                StringAssert.Contains("   4: // line 4", context);
                StringAssert.Contains("   6: // line 6", context);
                Assert.That(context, Does.Not.Contain("line 7"));
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
                builder.Dispose();
                File.Delete(script);
            }
        }
    }
}
