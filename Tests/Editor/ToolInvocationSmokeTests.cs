// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class ToolInvocationSmokeTests
    {
        private static readonly HashSet<string> CrashCodes = new HashSet<string>(StringComparer.Ordinal)
        {
            "FUNCTION_FAILED",
            "FUNCTION_INVOKE_ERROR",
            "MANUAL_TOOL_FAILED",
            "UNKNOWN_FUNCTION"
        };

        private static readonly Dictionary<string, string> NotRunUnattended = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["show_dialog"] = "opens a modal dialog, which owns the editor loop until someone clicks it",
            ["wait_for_compilation"] = "blocks for its whole budget by design",
            ["fetch_docs"] = "reaches the network",
            ["memory_open_snapshot_in_profiler"] = "opens the Profiler window and loads a snapshot into it",
            ["capture_simulator_view"] = "opens the Device Simulator window and switches the Game View to it",
            ["frame_debugger_get_events"] = "enables the frame debugger, which pins rendering until it is turned off"
        };

        [SetUp]
        public void IgnoreToolLogging()
        {
            LogAssert.ignoreFailingMessages = true;
        }

        [TearDown]
        public void StopIgnoringToolLogging()
        {
            LogAssert.ignoreFailingMessages = false;
        }

        private static bool RefusesAnEmptyCall(MethodInfo method) =>
            method.GetParameters().Any(parameter =>
                !parameter.HasDefaultValue &&
                (parameter.GetCustomAttribute<ToolParamAttribute>()?.Required ?? true));

        private static IEnumerable<KeyValuePair<string, MethodInfo>> Tools() =>
            ToolRegistry.MethodCache.OrderBy(entry => entry.Key, StringComparer.Ordinal);

        [UnityTest]
        public IEnumerator EveryToolMissingAMandatoryArgumentNamesIt()
        {
            var violations = new List<string>();
            var refused = 0;

            foreach (var entry in Tools())
            {
                if (!RefusesAnEmptyCall(entry.Value))
                    continue;

                refused++;
                string answer = null;
                yield return Call(entry.Key, a => answer = a, violations);
                if (answer == null)
                    continue;

                var envelope = Envelope(entry.Key, answer, violations);
                if (envelope == null)
                    continue;

                var code = (string)envelope["code"];
                if ((bool?)envelope["success"] == true)
                    violations.Add($"{entry.Key} reported success on a call with none of its required arguments");
                else if (code != "MISSING_PARAM")
                    violations.Add($"{entry.Key} answered {code} rather than MISSING_PARAM: {Trim(answer)}");
            }

            Assert.Greater(refused, 50, "Almost no tool required an argument, so this swept nothing.");
            AssertNone(violations,
                "tool(s) that did not name their missing argument. An agent gets no way to fix the call, " +
                "and a tool that ran anyway did so on its defaults");
        }

        [UnityTest]
        public IEnumerator EveryToolThatDeclaresARequiredArgumentRefusesACallWithoutIt()
        {
            var violations = new List<string>();
            var examined = 0;

            foreach (var entry in Tools())
            {
                var required = ToolSchemaBuilder.BuildFromMethod(entry.Key, entry.Value).parameters.required;
                if (required.Count == 0)
                    continue;

                if (RefusesAnEmptyCall(entry.Value))
                    continue;
                if (NotRunUnattended.ContainsKey(entry.Key))
                    continue;

                examined++;
                string answer = null;
                yield return Call(entry.Key, a => answer = a, violations);
                if (answer == null)
                    continue;

                var envelope = Envelope(entry.Key, answer, violations);
                if (envelope != null && (bool?)envelope["success"] == true)
                {
                    violations.Add($"{entry.Key} declares [{string.Join(", ", required)}] as required and " +
                                   $"still reported success with none of them: {Trim(answer)}");
                }
            }

            Debug.Log($"[KitWright] Checked {examined} tool(s) whose required argument the invoker does not enforce.");
            AssertNone(violations,
                "tool(s) whose schema demands an argument they do not actually need. Mark the parameter " +
                "Required = false so the schema stops lying, or guard it in the body");
        }

        [UnityTest]
        public IEnumerator EveryReadOnlyToolThatNeedsNoArgumentsRunsWithoutCrashing()
        {
            var violations = new List<string>();
            var invoked = new List<string>();

            foreach (var entry in Tools())
            {
                if (!ToolRegistry.IsReadOnly(entry.Value) || RefusesAnEmptyCall(entry.Value))
                    continue;
                if (NotRunUnattended.ContainsKey(entry.Key))
                    continue;

                string answer = null;
                yield return Call(entry.Key, a => answer = a, violations);
                if (answer == null)
                    continue;

                invoked.Add(entry.Key);

                if (answer.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var envelope = Envelope(entry.Key, answer, violations);
                if (envelope == null)
                    continue;

                var code = (string)envelope["code"];
                if ((bool?)envelope["success"] != true && CrashCodes.Contains(code))
                    violations.Add($"{entry.Key} threw out of its own body ({code}): {Trim(answer)}");
            }

            Debug.Log($"[KitWright] Ran {invoked.Count} read-only tool(s) with no arguments: " +
                      string.Join(", ", invoked));

            Assert.Greater(invoked.Count, 20, "Almost nothing was actually executed, so this proved little.");
            AssertNone(violations, "read-only tool(s) that failed on a plain call");
        }

        [Test]
        public void EveryToolSkippedByThisSweepStillExists()
        {
            var missing = NotRunUnattended.Keys
                .Where(name => ToolRegistry.GetMethod(name) == null)
                .ToList();

            AssertNone(missing,
                "name(s) skipped as unrunnable that are not tools any more. Drop the entry so the sweep " +
                "does not read as covering more than it does");
        }

        private static IEnumerator Call(string tool, Action<string> onAnswer, List<string> violations)
        {
            var invoker = new FunctionInvoker();
            var call = new FunctionCall { FunctionName = tool, Parameters = new Dictionary<string, string>() };

            var task = invoker.InvokeAsync(call);
            var clock = System.Diagnostics.Stopwatch.StartNew();

            while (!task.IsCompleted)
            {
                if (clock.Elapsed.TotalSeconds > 60)
                {
                    violations.Add($"{tool} had not answered after 60s");
                    yield break;
                }

                yield return null;
            }

            if (task.Exception != null)
            {
                violations.Add($"{tool} threw out of InvokeAsync: {task.Exception.GetBaseException().Message}");
                yield break;
            }

            onAnswer(task.Result);
        }

        private static JObject Envelope(string tool, string answer, List<string> violations)
        {
            try
            {
                var parsed = JObject.Parse(answer);
                if (parsed["success"] == null || parsed["success"].Type != JTokenType.Boolean)
                {
                    violations.Add($"{tool} answered JSON with no boolean `success`: {Trim(answer)}");
                    return null;
                }

                return parsed;
            }
            catch (Exception ex)
            {
                violations.Add($"{tool} answered something that is not a JSON envelope ({ex.Message}): {Trim(answer)}");
                return null;
            }
        }

        private static string Trim(string answer) =>
            answer == null ? "(null)" : answer.Length <= 300 ? answer : answer.Substring(0, 300) + "...";

        private static void AssertNone(List<string> violations, string what)
        {
            if (violations.Count == 0)
                return;

            violations.Sort(StringComparer.Ordinal);
            Assert.Fail($"{violations.Count} {what}:{Environment.NewLine}  " +
                        string.Join(Environment.NewLine + "  ", violations));
        }
    }
}
