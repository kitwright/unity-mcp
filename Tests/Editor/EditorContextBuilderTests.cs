// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace KitWright.Editor.Tests
{
    public sealed class EditorContextBuilderTests
    {
        private EditorContextBuilder _builder;
        private Object[] _selection;

        [SetUp]
        public void SetUp()
        {
            _builder = new EditorContextBuilder(null, null);
            _selection = Selection.objects;
        }

        [TearDown]
        public void TearDown()
        {
            Selection.objects = _selection;
        }

        // Unity raises hierarchyChanged a tick after the change, and a client's next request can come first.
        [Test]
        public void ARead_ShowsWhatChangedSinceTheReadBefore()
        {
            GameObject spawned = null;
            try
            {
                _builder.GetContextBlock();

                spawned = new GameObject("kw-context-" + Guid.NewGuid().ToString("N"));
                Assert.That(_builder.GetActiveSceneSummary(), Does.Contain("- " + spawned.name));

                spawned.AddComponent<Light>();
                Assert.That(_builder.GetActiveSceneSummary(), Does.Contain(spawned.name + " [Light]"));

                spawned.SetActive(false);
                Assert.That(_builder.GetActiveSceneSummary(), Does.Contain(spawned.name + " [inactive] [Light]"));

                Selection.activeGameObject = spawned;
                Assert.That(_builder.GetSelectionSummary(), Does.Contain(spawned.name));

                spawned.name = "kw-renamed-" + Guid.NewGuid().ToString("N");
                Assert.That(_builder.GetSelectionSummary(), Does.Contain(spawned.name));
                Assert.That(_builder.GetContextBlock(), Does.Contain(spawned.name));
            }
            finally
            {
                if (spawned != null)
                    Object.DestroyImmediate(spawned);
            }
        }

        [Test]
        public void SceneSummary_SaysWhetherTheSceneIsDirtyNow()
        {
            var scene = EditorSceneManager.GetActiveScene();
            var wasDirty = scene.isDirty;
            try
            {
                HierarchyFunctionsTests.ClearSceneDirtiness(scene);
                Assert.That(_builder.GetActiveSceneSummary(), Does.Contain("Is Dirty: False"));

                EditorSceneManager.MarkSceneDirty(scene);
                Assert.That(_builder.GetActiveSceneSummary(), Does.Contain("Is Dirty: True"));
            }
            finally
            {
                if (!wasDirty)
                    HierarchyFunctionsTests.ClearSceneDirtiness(scene);
            }
        }

        [TestCase(2, "Selection (2 item(s)):")]
        [TestCase(5, "Selection (5 item(s)):")]
        [TestCase(7, "Selection (7 item(s), the first 5):")]
        public void SelectionSummary_CountsEverythingSelected(int count, string expected)
        {
            var objects = Enumerable.Range(0, count).Select(i => new GameObject("kw-selected-" + i)).ToArray<Object>();
            try
            {
                Selection.objects = objects;

                var lines = _builder.GetSelectionSummary().Split('\n').Select(line => line.Trim()).ToArray();

                Assert.AreEqual(expected, lines[0]);
                Assert.AreEqual(Math.Min(count, 5), lines.Length - 1);
            }
            finally
            {
                foreach (var item in objects)
                    Object.DestroyImmediate(item);
            }
        }

        [Test]
        public void CompileErrorContext_ShowsTheLinesAroundAnErrorAsUnityWritesIt()
        {
            var messages = (List<CompilerMessage>)typeof(CompilationService)
                .GetField("LatestMessages", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var backup = messages.ToList();
            var script = Path.Combine(Path.GetTempPath(), "KwContext" + Guid.NewGuid().ToString("N") + ".cs");

            try
            {
                File.WriteAllLines(script, Enumerable.Range(1, 9).Select(line => "// line " + line));
                messages.Clear();
                messages.Add(new CompilerMessage
                {
                    message = script + "(5,3): error CS1002: ; expected", file = script, line = 5, type = CompilerMessageType.Error
                });

                var context = new EditorContextBuilder(CompilationService.Instance, null)
                    .GetCompileErrorContext(maxEntries: 5, snippetRadius: 1);
                StringAssert.Contains($"[{script}]", context);
                StringAssert.Contains("   4: // line 4", context);
                StringAssert.Contains("   6: // line 6", context);
                Assert.That(context, Does.Not.Contain("line 7"));
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
                File.Delete(script);
            }
        }

        [Test]
        public void ProjectContextResource_ShowsWhatChangedAMomentAgo()
        {
            var spawned = new GameObject("kw-context-resource-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var provider = new MCPResourceProvider(_builder, null))
                {
                    Selection.activeGameObject = null;
                    Assert.That(McpServerTests.ReadText(provider, "unity://project/context"), Does.Contain("No active selection."));

                    Selection.activeGameObject = spawned;
                    Assert.That(McpServerTests.ReadText(provider, "unity://project/context"), Does.Not.Contain("No active selection."));
                }
            }
            finally
            {
                Object.DestroyImmediate(spawned);
            }
        }
    }
}
