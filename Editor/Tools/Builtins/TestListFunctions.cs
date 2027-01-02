// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Testing")]
    internal static class TestListFunctions
    {
        private const int MaxLimit = 5000;
        private const int RetrieveTimeoutSeconds = 30;

        [Description("List the available tests (EditMode and/or PlayMode) by class, without running them. run_tests takes " +
                     "'<class>' or '<class>.<test>'. May wait for a compile to finish.")]
        [ReadOnlyTool]
        public static async Task<object> ListTests(
            [ToolParam("'all', 'EditMode' or 'PlayMode'. Default all.", Required = false)] string mode = "all",
            [ToolParam("Keep only tests whose full name contains this text (case-insensitive)", Required = false)] string name_filter = null,
            [ToolParam("Most tests to list, 1 to 5000. Default 200.", Required = false)] int limit = 200)
        {
            var wanted = new List<TestMode>();
            switch ((mode ?? "all").Trim().ToLowerInvariant())
            {
                case "all": wanted.Add(TestMode.EditMode); wanted.Add(TestMode.PlayMode); break;
                case "editmode": wanted.Add(TestMode.EditMode); break;
                case "playmode": wanted.Add(TestMode.PlayMode); break;
                default:
                    return Response.Error("INVALID_MODE", new { mode, accepted = new[] { "all", "EditMode", "PlayMode" } });
            }

            if (limit < 1 || limit > MaxLimit)
                return Response.Error("INVALID_PARAM", new { param = "limit", provided = limit },
                    $"limit must be from 1 to {MaxLimit}.");

            var classes = new Dictionary<string, JObject>();
            var listed = 0;
            var total = 0;
            foreach (var testMode in wanted)
            {
                var root = await Retrieve(testMode);
                if (root == null)
                    return Response.Error("TEST_LIST_TIMEOUT", new { mode = testMode.ToString() },
                        $"Unity did not return the {testMode} test list within {RetrieveTimeoutSeconds}s; it may still be compiling.");

                foreach (var assembly in root.Children)
                    foreach (var test in Leaves(assembly))
                    {
                        if (!string.IsNullOrEmpty(name_filter) &&
                            test.FullName.IndexOf(name_filter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        total++;
                        if (listed >= limit)
                            continue;

                        listed++;
                        Add(classes, testMode, assembly, test);
                    }
            }

            var narrow = total > listed ? " Narrow with name_filter or mode." : string.Empty;
            return Response.Success($"{total} test(s) match; {listed} listed.{narrow}",
                new { total, truncated = total > listed, classes = classes.Values });
        }

        private static void Add(Dictionary<string, JObject> classes, TestMode mode, ITestAdaptor assembly, ITestAdaptor test)
        {
            var categories = test.Categories.Where(category => category != "Uncategorized").ToArray();
            var (type, name) = SplitName(test.FullName);
            var key = string.Join("|", mode, assembly.Name, type, string.Join(",", categories));
            if (!classes.TryGetValue(key, out var row))
            {
                row = new JObject
                {
                    ["class"] = type,
                    ["mode"] = mode.ToString(),
                    ["assembly"] = TestRunnerFunctions.BareAssemblyName(assembly.Name),
                    ["tests"] = new JArray()
                };
                if (categories.Length > 0)
                    row["categories"] = new JArray(categories);
                classes.Add(key, row);
            }

            ((JArray)row["tests"]).Add(name);
        }

        internal static (string Class, string Test) SplitName(string fullName)
        {
            var dot = -1;
            var depth = 0;
            var quoted = '\0';
            for (var i = 0; i < fullName.Length; i++)
            {
                var c = fullName[i];
                if (quoted != '\0')
                {
                    if (c == '\\')
                        i++;
                    else if (c == quoted)
                        quoted = '\0';
                }
                else if (depth > 0 && (c == '"' || c == '\''))
                    quoted = c;
                else if (c == '(')
                    depth++;
                else if (c == ')')
                    depth--;
                else if (c == '.' && depth == 0)
                    dot = i;
            }

            return dot < 0 ? (null, fullName) : (fullName.Substring(0, dot), fullName.Substring(dot + 1));
        }

        private static readonly Dictionary<TestMode, ITestAdaptor> s_lists = new Dictionary<TestMode, ITestAdaptor>();

        private static async Task<ITestAdaptor> Retrieve(TestMode mode)
        {
            if (s_lists.TryGetValue(mode, out var cached))
                return cached;

            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            var done = new TaskCompletionSource<ITestAdaptor>();
            try
            {
                api.RetrieveTestList(mode, root => done.TrySetResult(root));
                var first = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(RetrieveTimeoutSeconds)));
                if (first != done.Task)
                    return null;

                return s_lists[mode] = done.Task.Result;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(api);
            }
        }

        private static IEnumerable<ITestAdaptor> Leaves(ITestAdaptor node)
        {
            if (!node.IsSuite)
            {
                yield return node;
                yield break;
            }

            foreach (var child in node.Children)
                foreach (var leaf in Leaves(child))
                    yield return leaf;
        }
    }
}
