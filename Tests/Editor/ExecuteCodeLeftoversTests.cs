// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public class KwHiddenMembers
    {
        private int secret = 7;
        private static string Label { get; } = "label";
        private void Reset() => secret++;

        private int total = 1;
        public int Total => total;
    }

    public sealed class KwHiddenMembersChild : KwHiddenMembers { }

    public sealed class ExecuteCodeLeftoversTests
    {
        private static ParameterInfo Parameter(string method, string name) =>
            typeof(ScriptExecutionFunctions).GetMethod(method).GetParameters().FirstOrDefault(parameter => parameter.Name == name);

        // A replay of a read-only snippet otherwise always refreshes the AssetDatabase, which can
        // reload the domain on a shared editor, and its loops keep the 20 s budget.
        [TestCase("skip_refresh")]
        [TestCase("timeout_seconds")]
        public void ReplayTakesTheRefreshAndTimeoutParametersExecuteCodeHas(string name)
        {
            var execute = Parameter("ExecuteCode", name);
            var replay = Parameter("ReplayExecuteCode", name);

            Assert.IsNotNull(replay, name);
            Assert.AreEqual(execute.ParameterType, replay.ParameterType, name);
            Assert.AreEqual(execute.DefaultValue, replay.DefaultValue, name);
            Assert.IsFalse(replay.GetCustomAttribute<ToolParamAttribute>().Required, name);
        }

        // The wrapper's own trailing return after a body ending in return is unreachable (CS0162); that line is
        // not the caller's, so only the snippet's own warning may come back.
        [UnityTest]
        public IEnumerator Warnings_PointAtTheSnippetLine_AndOnlyTheSnippets()
        {
            var task = ScriptExecutionFunctions.ExecuteCode("int unused = 1;\nreturn 2;", skip_refresh: true);
            yield return WaitForTask(task);

            var data = JObject.FromObject(task.Result)["data"];
            var warning = data["warnings"].Single();
            Assert.AreEqual("CS0219", (string)warning["code"]);
            Assert.AreEqual(1, (int)warning["line"]);
        }

        [UnityTest]
        public IEnumerator Warnings_AreLeftOutOfACleanSnippetsAnswer()
        {
            var task = ScriptExecutionFunctions.ExecuteCode("return 2;", skip_refresh: true);
            yield return WaitForTask(task);

            Assert.IsNull(JObject.FromObject(task.Result)["data"]["warnings"]);
        }

        [UnityTest]
        public IEnumerator ABareBody_MayOpenWithUsingDirectives()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "using System.Globalization;\nusing static System.Math; // Abs\nusing Map = System.Collections.Generic.Dictionary<string, int>;\n\n" +
                "var map = new Map { [\"a\"] = Abs(-2) };\nreturn map[\"a\"].ToString(CultureInfo.InvariantCulture);", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            Assert.AreEqual("2", (string)answer["data"]["result"], answer.ToString());
        }

        private const string HistoryKey = "KitWright.MCP.ExecuteCode.History";

        [Test]
        public void History_KeepsTheLatestFiftyAndDropsTheKeysOfTheRest()
        {
            var live = UnityEditor.SessionState.GetString(HistoryKey, string.Empty);
            // What the version before wrote, one entry from before ids existed among it.
            UnityEditor.SessionState.SetString(HistoryKey,
                "{\"entries\":[{\"code\":\"old\",\"success\":true},{\"id\":900000001,\"code\":\"return \\\"a\\\";\"}],\"lastId\":900000001}");
            try
            {
                Assert.AreEqual(new[] { 900000002, 900000001 }, ScriptExecutionFunctions.LoadHistory().entries.Select(e => e.id));

                for (var i = 0; i < 50; i++)
                    ScriptExecutionFunctions.AppendHistory("snippet " + i, true, "ok");

                var box = ScriptExecutionFunctions.LoadHistory();
                Assert.AreEqual(50, box.entries.Count);
                Assert.AreEqual("snippet 0", box.entries[0].code);
                Assert.AreEqual("snippet 49", box.entries[49].code);
                Assert.AreEqual(box.lastId, box.entries[49].id);
                Assert.IsEmpty(UnityEditor.SessionState.GetString(HistoryKey + ".900000001", string.Empty));

                ScriptExecutionFunctions.ClearExecuteCodeHistory();
                Assert.IsEmpty(ScriptExecutionFunctions.LoadHistory().entries);
                Assert.IsEmpty(UnityEditor.SessionState.GetString(HistoryKey + "." + box.lastId, string.Empty));
                Assert.AreEqual(box.lastId, ScriptExecutionFunctions.LoadHistory().lastId);
            }
            finally
            {
                ScriptExecutionFunctions.ClearExecuteCodeHistory();
                UnityEditor.SessionState.SetString(HistoryKey, live);
            }
        }

        // The references stay bound from one snippet to the next, so an assembly loaded in between has to rebind them.
        [UnityTest]
        public IEnumerator ASnippetSeesAnAssemblyLoadedAfterTheOneBefore()
        {
            var name = "KwLate_" + Guid.NewGuid().ToString("N");
            var code = "return typeof(" + name + ").Name;";

            var before = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
            yield return WaitForTask(before);
            Assert.IsFalse((bool)JObject.FromObject(before.Result)["success"]);

            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), name)).FullName;
            var builder = AppDomain.CurrentDomain.DefineDynamicAssembly(
                new AssemblyName(name), System.Reflection.Emit.AssemblyBuilderAccess.Save, directory);
            builder.DefineDynamicModule(name, name + ".dll")
                .DefineType(name, System.Reflection.TypeAttributes.Public).CreateType();
            builder.Save(name + ".dll");
            Assembly.LoadFrom(Path.Combine(directory, name + ".dll"));

            var after = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
            yield return WaitForTask(after);
            var answer = JObject.FromObject(after.Result);
            Assert.AreEqual(name, (string)answer["data"]["result"], answer.ToString());
        }

        [UnityTest]
        public IEnumerator ASnippetRunAgain_StartsWithItsStaticsUnset()
        {
            const string code = "public static class Counter { static int n; public static object Run() => ++n; }";
            for (var run = 0; run < 3; run++)
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                yield return WaitForTask(task);

                var answer = JObject.FromObject(task.Result);
                Assert.AreEqual("1", answer["data"]["result"].ToString(), answer.ToString());
            }
        }

        [Test]
        public void RuntimeStack_EndsAtTheSnippetsLastFrame()
        {
            const string own = "  at System.Int32.Parse (System.String s) \n  at W+<>c.<Run>b__0 () in snippet:4 \n  at W.Run ()";
            const string below = "\n  at (wrapper managed-to-native) System.Reflection.RuntimeMethodInfo.InternalInvoke()" +
                                 "\n  at Wrapper.Execute ()";

            Assert.AreEqual(own, ScriptExecutionFunctions.CutBelowSnippet(own + below, new[] { "W" }));
            Assert.AreEqual("  at Other.Call ()", ScriptExecutionFunctions.CutBelowSnippet("  at Other.Call () " + below, new[] { "W" }).TrimEnd());
            Assert.IsNull(ScriptExecutionFunctions.CutBelowSnippet(below.TrimStart('\n'), new[] { "W" }));
        }

        [TestCase(31, 31)]
        [TestCase(500, 31)]
        public void ALongRuntimeStack_KeepsItsEnds(int frames, int expected)
        {
            var stack = string.Join("\n", Enumerable.Range(0, frames).Select(i => "at W.R () " + i));

            var lines = ScriptExecutionFunctions.CutBelowSnippet(stack, new[] { "W" }).Split('\n');

            Assert.AreEqual(expected, lines.Length);
            Assert.AreEqual("at W.R () 0", lines[0]);
            Assert.AreEqual("at W.R () " + (frames - 1), lines[lines.Length - 1]);
        }

        // The read line the hint gives is run, so it stays one the safety check allows.
        [UnityTest]
        public IEnumerator ANonPublicMember_IsNamedWithALineThatRuns()
        {
            const string type = "KitWright.Editor.Tests.KwHiddenMembers";
            foreach (var (code, typed, value) in new[]
            {
                ($"return new {type}().secret;", "secret", "7"),
                ($"return new {type}Child().secret;", "secret", "7"),
                ($"return {type}.Label;", "Label", "label"),
            })
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                yield return WaitForTask(task);

                var answer = JObject.FromObject(task.Result).ToString();
                StringAssert.Contains(typed + " exists but is not public", answer);
                var hint = (string)JObject.FromObject(task.Result).SelectToken("$..hint");
                var line = System.Text.RegularExpressions.Regex.Match(hint
                    ?? "", @"Read it with (.+?\.GetValue\(\w+\))").Groups[1].Value
                    .Replace("(obj)", $"(new {type}Child())");

                var read = ScriptExecutionFunctions.ExecuteCode("return " + line + ";", skip_refresh: true);
                yield return WaitForTask(read);

                var result = JObject.FromObject(read.Result);
                Assert.AreEqual(value, (string)result["data"]["result"], line + "\n" + result);
            }

            // A public member in another casing is what was meant, not the private one behind it.
            var miscased = ScriptExecutionFunctions.ExecuteCode($"return new {type}().total;", skip_refresh: true);
            yield return WaitForTask(miscased);

            StringAssert.Contains("It has: Total", JObject.FromObject(miscased.Result).ToString());

            var call = ScriptExecutionFunctions.ExecuteCode($"new {type}().Reset();", skip_refresh: true);
            yield return WaitForTask(call);

            StringAssert.Contains("safety_checks blocks calling it", JObject.FromObject(call.Result).ToString());
        }

        [Test]
        public void RuntimeStack_NamesTheSnippetsOwnLine()
        {
            var placement = ScriptExecutionFunctions.SnippetPlacement.Of("a();\nb();", "class W\n{\n    a();\nb();\n}");

            Assert.AreEqual("at W.Run () in snippet:2", placement.ToSnippetStack("at W.Run () in snippet:4"));
            Assert.AreEqual("at W.Run ()", placement.ToSnippetStack("at W.Run () in snippet:5"));
            Assert.AreEqual("at W.Run () in snippet:2", placement.ToSnippetStack(@"at W.Run () in C:\P\Temp/KwExec\0a1b\Snippet.cs:4"));
            const string projectFile = "at Game.Snippet.Cut () in /p/Assets/Snippet.cs:4";
            Assert.AreEqual(projectFile, placement.ToSnippetStack(projectFile));
        }

        // Without debug code optimization the stack has no line at all, which passes too.
        [Test]
        public void RuntimeStackOfAFileEntry_DoesNotCountTheDefinesAboveIt()
        {
            var path = Path.GetFullPath("Temp/KwEntryLineProbe.cs");
            File.WriteAllText(path, "public static class KwEntryLineProbe\n{\n" +
                "    public static void Boom() => throw new System.Exception(\"boom\");\n}\n");
            try
            {
                var reply = JObject.FromObject(EditorUtilityFunctions.ExecuteCodeFile(path,
                    entry: "KwEntryLineProbe.Boom", defines: "[\"A\",\"B\"]").GetAwaiter().GetResult());

                Assert.AreEqual("RUN_FAILED", (string)reply["code"]);
                StringAssert.DoesNotContain("snippet:5", (string)reply["data"]["stack"]);
            }
            finally { File.Delete(path); }
        }

        [Test]
        public void CompileFailure_IsSaidInStaleCodeUnlessAPatchNoteAlreadyIs()
        {
            StringAssert.Contains("last build", ScriptExecutionFunctions.WithCompileFailure(null, compileFailed: true));
            Assert.IsNull(ScriptExecutionFunctions.WithCompileFailure(null, compileFailed: false));
            Assert.AreEqual("patch", ScriptExecutionFunctions.WithCompileFailure("patch", compileFailed: true));
        }

        [Test]
        public void LeadingUsings_LeaveTheRestOfTheBodyWhereItWas()
        {
            const string rest = "\nusing (var x = Open()) { }\nusing var y = Open();";

            Assert.AreEqual(new string(' ', "using System.Text;".Length) + rest,
                ScriptExecutionFunctions.WithoutLeadingUsings("using System.Text;" + rest, out var directives));
            CollectionAssert.AreEqual(new[] { "using System.Text;" }, directives);
        }

        // Before, the answer was the type name of the task, sent while the work was still going on.
        [UnityTest]
        public IEnumerator AnAwaitingSnippet_AnswersWithWhatItReturnsAtTheEnd()
        {
            foreach (var code in new[]
            {
                "await System.Threading.Tasks.Task.Delay(20);\nreturn 40 + 2;",
                "public class Snippet { public static async System.Threading.Tasks.Task<int> Run() { await System.Threading.Tasks.Task.Yield(); return 42; } }",
                "public class Snippet { public static System.Threading.Tasks.ValueTask<int> Run() => new System.Threading.Tasks.ValueTask<int>(42); }",
                "async Task<int> F() { await Task.Yield(); return 42; }\nreturn F();",
                "return $\"{await Task.FromResult(42)}\";",
                "var six = 6;\nreturn $@\"{six * 7:0}{await Task.FromResult(\"\")}\";"
            })
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                yield return WaitForTask(task);

                var answer = JObject.FromObject(task.Result);
                Assert.AreEqual("42", (string)answer["data"]["result"], answer.ToString());
            }
        }

        [UnityTest]
        public IEnumerator ASnippet_ThatThrowsAfterRunReturned_IsARuntimeError()
        {
            foreach (var code in new[]
            {
                "await System.Threading.Tasks.Task.Yield();\nthrow new InvalidOperationException(\"too late\");",
                "async Task<int> F() { await Task.Yield(); throw new InvalidOperationException(\"too late\"); }\nreturn F();",
                "return new[] { 0 }.Select(x => x == 0 ? throw new InvalidOperationException(\"too late\") : x);"
            })
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                yield return WaitForTask(task);

                var answer = JObject.FromObject(task.Result);
                Assert.AreEqual("RUNTIME_ERROR", (string)answer["code"], answer.ToString());
                Assert.AreEqual("too late", (string)answer["data"]["message"]);
            }
        }

        [UnityTest]
        public IEnumerator ACommandsTask_IsWaitedForToo()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(@"
public class Snippet : IKitWrightCommand
{
    public void Execute(ExecutionContext ctx) => ctx.ReturnValue = Work(ctx);
    static async System.Threading.Tasks.Task Work(ExecutionContext ctx) { await System.Threading.Tasks.Task.Yield(); ctx.Log(""after the await""); }
}", skip_refresh: true);
            yield return WaitForTask(task);

            var data = JObject.FromObject(task.Result)["data"];
            Assert.AreEqual("after the await", (string)data["logs"].Single()["Message"]);
        }

        [UnityTest]
        public IEnumerator Run_IsFoundInAnyClassOfTheSnippet()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "public class Helper { public int Value = 7; }\nnamespace Mine { public static class Entry { public static object Run() => new Helper().Value; } }",
                skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            Assert.AreEqual("7", (string)answer["data"]["result"], answer.ToString());
        }

        // Each of these used to cost the caller a second call with the using it had left out.
        [UnityTest]
        public IEnumerator AMissingUsing_IsAddedWhenOnlyOneNamespaceFits()
        {
            foreach (var (code, usings, result) in new[]
            {
                ("public class Snippet { public static object Run() => new[] { 3, 1 }.OrderBy(x => x).First() + (int)Vector3.one.x; }",
                    "System.Linq UnityEngine", "2"),
                ("using System;\npublic class Snippet { public static object Run() => Object.ReferenceEquals(null, GameObject.Find(\"no such object\")) ? 1 : 0; }",
                    "UnityEngine", "1"),
                ("using System.Collections.Generic;\npublic class Snippet { static IEnumerator Steps() { yield return 5; }\n" +
                 "public static object Run() { var steps = Steps(); steps.MoveNext(); return steps.Current; } }",
                    "System.Collections", "5"),
                ("return Regex.Replace(\"a1\", \"[a-z]\", \"\") + typeof(string).GetProperty(\"Length\", BindingFlags.Instance | BindingFlags.Public).Name;",
                    "System.Reflection System.Text.RegularExpressions", "1Length"),
                // Each using added here also brings a second Debug or Random.
                ("return Stopwatch.StartNew().IsRunning && Debug.unityLogger != null ? 1 : 0;",
                    "System.Diagnostics", "1"),
                ("using UnityEngine;\npublic class Snippet { public static object Run() => Math.Abs(-1) + Random.Range(0, 1); }",
                    "System", "1")
            })
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                yield return WaitForTask(task);

                var answer = JObject.FromObject(task.Result);
                Assert.AreEqual(result, (string)answer["data"]["result"], answer.ToString());
                CollectionAssert.AreEquivalent(usings.Split(' '), answer["data"]["added_usings"].Values<string>(), answer.ToString());
            }
        }

        [UnityTest]
        public IEnumerator AnErrorLeftAfterAddingAUsing_KeepsTheCallersLine()
        {
            foreach (var code in new[]
            {
                "public class Snippet {\npublic static object Run() { var o = GameObject.Find(\"x\");\n  return nothing; } }",
                "var r = new Regex(\"x\");\n\n  return nothing;"
            })
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                yield return WaitForTask(task);

                var data = JObject.FromObject(task.Result)["data"];
                Assert.AreEqual(1, data["added_usings"].Count(), data.ToString());
                var error = data["errors"].Single();
                Assert.AreEqual("CS0103 3:10", $"{error["code"]} {error["line"]}:{error["column"]}", data.ToString());
            }
        }

        [UnityTest]
        public IEnumerator ACompileError_SaysWhichNamesThereAre()
        {
            foreach (var (code, expected) in new[]
            {
                ("return new GameObject().tranform;", new[] { "GameObject has no tranform", "transform" }),
                ("return new List<int>().Length;", new[] { "List<int> has no Length", "Count" }),
                ("GateFitMode mode = 0; return mode;", new[] { "UnityEngine.Camera.GateFitMode" }),
                ("ctx.Log(\"x\");", new[] { "IKitWrightCommand" })
            })
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                yield return WaitForTask(task);

                var answer = JObject.FromObject(task.Result);
                Assert.AreEqual("COMPILATION_FAILED", (string)answer["code"], answer.ToString());
                Assert.IsNull(answer["data"]["added_usings"], answer.ToString());
                foreach (var part in expected)
                    StringAssert.Contains(part, (string)answer["hint"], answer.ToString());
            }
        }

        [Test]
        public void CompileErrorHint_NamesTheCommandSignature_AndStaysQuietAboutAVariable()
        {
            StringAssert.Contains("void Execute(ExecutionContext ctx)", CompileErrorHelp.Hint(string.Empty, new[]
            {
                new ScriptCompilationError
                {
                    code = "CS0738",
                    text = "'A' does not implement interface member 'IKitWrightCommand.Execute(ExecutionContext)'."
                }
            }));
            Assert.IsNull(CompileErrorHelp.Hint("return GameObject.Find(name);", new[]
            {
                new ScriptCompilationError { code = "CS0117", text = "'GameObject' does not contain a definition for 'Find'" }
            }), "the loaded type still has what its edited script lost");
            Assert.IsNull(CompileErrorHelp.Hint("return x;", new[]
            {
                new ScriptCompilationError { code = "CS0103", text = "The name 'x' does not exist", line = 1, column = 8 }
            }));
        }

        public enum KwFifteenMembers { Kv00, Kv01, Kv02, Kv03, Kv04, Kv05, Kv06, Kv07, Kv08, Kv09, Kv10, Kv11, Kv12, Kv13, Kv14 }

        public enum KwSixteenMembers { Kv00, Kv01, Kv02, Kv03, Kv04, Kv05, Kv06, Kv07, Kv08, Kv09, Kv10, Kv11, Kv12, Kv13, Kv14, Kv15 }

        [Test]
        public void CompileErrorHint_ListsFifteenMembersAndCountsTheRest()
        {
            string Hint(string type) => CompileErrorHelp.Hint(string.Empty, new[]
            {
                new ScriptCompilationError { code = "CS0117", text = $"'{type}' does not contain a definition for 'Zz'" }
            });

            var all = Hint(nameof(KwFifteenMembers));
            StringAssert.Contains("Kv14.", all);
            StringAssert.DoesNotContain("more, see reflect_api", all);

            var cut = Hint(nameof(KwSixteenMembers));
            StringAssert.Contains("Kv14 (+1 more, see reflect_api).", cut);
            StringAssert.DoesNotContain("Kv15", cut);
        }

        [UnityTest]
        public IEnumerator ACleanCommandsAnswer_HoldsNothingEmptyButWhatItReturned()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "public class Snippet : IKitWrightCommand { public void Execute(ExecutionContext ctx) => ctx.ReturnValue = new int[0]; }",
                skip_refresh: true);
            yield return WaitForTask(task);

            var data = (JObject)JObject.FromObject(task.Result)["data"];
            CollectionAssert.AreEquivalent(new[] { "returnValue", "compiler" }, data.Properties().Select(p => p.Name), data.ToString());
            Assert.AreEqual(0, data["returnValue"].Count());
        }

        [UnityTest]
        public IEnumerator ReturnedKeysThatPrintAlike_AreAllKept()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "return new System.Collections.Generic.Dictionary<System.Text.StringBuilder, int> " +
                "{ { new System.Text.StringBuilder(\"a\"), 1 }, { new System.Text.StringBuilder(\"a\"), 2 } };",
                skip_refresh: true);
            yield return WaitForTask(task);

            var result = (JObject)JObject.FromObject(task.Result)["data"]["result"];
            CollectionAssert.AreEquivalent(new[] { "a", "a #2" }, result.Properties().Select(p => p.Name), result.ToString());
        }

        private static Task<object> Finish(Task<object> work, double limitSeconds, double loopBudgetSeconds,
            System.Threading.CancellationToken cancellation = default) =>
            ScriptExecutionFunctions.FinishAsync(
                new ScriptExecutionFunctions.PendingRun { Work = work, Answer = value => value, Fail = ex => ex },
                TimeSpan.FromSeconds(limitSeconds), TimeSpan.FromSeconds(loopBudgetSeconds), cancellation);

        private static bool LoopGuardArmed() =>
            (long)typeof(LoopBudgetGuard).GetField("_deadlineTimestamp", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null) != 0;

        // Bounded, so an unguarded loop fails the test instead of freezing the Editor.
        private static async Task<object> LoopsAfter(Task gate)
        {
            await gate;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (LoopBudgetGuard.Check(clock.Elapsed.TotalSeconds < 5)) { }
            return "ran to the end";
        }

        [UnityTest]
        public IEnumerator ACancelledAwaitingSnippet_IsWaitedFor_AndStoppedAtItsNextLoop()
        {
            using (var cancel = new System.Threading.CancellationTokenSource())
            {
                var gate = new TaskCompletionSource<bool>();
                var task = Finish(LoopsAfter(gate.Task), 60, 60, cancel.Token);
                cancel.Cancel();
                yield return null;
                yield return null;
                var answeredEarly = task.IsCompleted;
                gate.SetResult(true);
                yield return WaitForTask(task);

                Assert.IsFalse(answeredEarly, "the call's end frees the edit gate, so it may not end before the snippet");
                Assert.IsInstanceOf<OperationCanceledException>(task.Result);
            }
        }

        [UnityTest]
        public IEnumerator ASnippetPastItsTimeLimit_HasItsLaterLoopsStoppedStill()
        {
            var gate = new TaskCompletionSource<bool>();
            var work = LoopsAfter(gate.Task);
            var task = Finish(work, 0.05, 0.1);
            yield return WaitForTask(task);
            yield return null;
            gate.SetResult(true);
            // Not WaitForTask, which rethrows the fault this test expects.
            while (!work.IsCompleted) yield return null;

            Assert.IsInstanceOf<TimeoutException>(work.Exception?.GetBaseException(), "the loop ran unguarded");
            yield return null;
            yield return null;
            Assert.IsFalse(LoopGuardArmed(), "the task has ended, so nothing is left to guard");
        }

        [UnityTest]
        public IEnumerator ATimedOutTaskThatEnds_LeavesALaterRunsGuardArmed()
        {
            var gate = new TaskCompletionSource<bool>();
            ScriptExecutionFunctions.EndLoopGuard(gate.Task, TimeSpan.FromSeconds(1));
            LoopBudgetGuard.Begin(TimeSpan.FromSeconds(60));
            gate.SetResult(true);
            yield return null;
            yield return null;
            var armed = LoopGuardArmed();
            LoopBudgetGuard.End();

            Assert.IsTrue(armed);
        }

        [UnityTest]
        public IEnumerator ACancelledCallsDetachedTask_DoesNotCancelLoopsOfOthers()
        {
            var never = new TaskCompletionSource<object>();
            Exception thrown = null;
            using (var cancel = new System.Threading.CancellationTokenSource())
            {
                cancel.Cancel();
                var task = Finish(never.Task, 0.05, 30, cancel.Token);
                yield return WaitForTask(task);
                yield return null;
                try { for (var i = 0; LoopBudgetGuard.Check(i < 1000); i++) { } }
                catch (OperationCanceledException ex) { thrown = ex; }
                never.SetResult(null);
                yield return null;
                yield return null;
            }

            Assert.IsNull(thrown, "a task that never ends would stop every later loop as cancelled");
        }

        [UnityTest]
        public IEnumerator AFileEntryPastItsTimeLimit_KeepsItsLoopGuardUntilItsTaskEnds()
        {
            var path = Path.GetFullPath("KwDetachedEntryProbe.cs");
            File.WriteAllText(path, "public static class KwDetachedEntryProbe\n{\n" +
                "    public static async System.Threading.Tasks.Task Run() => await System.Threading.Tasks.Task.Delay(3000);\n}\n");
            try
            {
                var task = EditorUtilityFunctions.ExecuteCodeFile(path, timeout_seconds: 1, entry: "KwDetachedEntryProbe.Run");
                yield return WaitForTask(task);
                Assert.AreEqual("RUN_TIMEOUT", (string)JObject.FromObject(task.Result)["code"]);
                yield return null;
                Assert.IsTrue(LoopGuardArmed(), "the entry's task goes on, so its loops must stay guarded");

                var start = Time.realtimeSinceStartup;
                while (LoopGuardArmed() && Time.realtimeSinceStartup - start < 30) yield return null;
                Assert.IsFalse(LoopGuardArmed(), "the task has ended");
            }
            finally { File.Delete(path); }
        }

        [UnityTest]
        public IEnumerator AnAwaitingSnippet_ThatDoesNotFinish_IsAnsweredBeforeTheCallIsCutOff()
        {
            var never = new TaskCompletionSource<object>();
            var task = Finish(never.Task, 0.05, 1);
            yield return WaitForTask(task);
            never.SetResult(null);
            Assert.AreEqual("RUN_TIMEOUT", (string)JObject.FromObject(task.Result)["code"]);

            double Limit(int timeoutSeconds, int elapsedSeconds) =>
                ScriptExecutionFunctions.TaskLimitFor(timeoutSeconds, TimeSpan.FromSeconds(elapsedSeconds)).TotalSeconds;
            Assert.AreEqual(160, Limit(0, 0));
            Assert.AreEqual(60, Limit(30, 100));
            Assert.AreEqual(600, Limit(600, 100));
            Assert.AreEqual(1, Limit(0, 300));
        }

        [UnityTest]
        public IEnumerator TheLoopBudget_LetsALoopThatAwaitsGoOn_AndStopsOneThatDoesNot()
        {
            async Task<object> Polls()
            {
                for (var turn = 0; turn < 12; turn++)
                {
                    await Task.Delay(100);
                    for (var i = 0; i < 300; i++)
                        LoopBudgetGuard.Check(true);
                }

                return "polled";
            }

            async Task<object> Spins()
            {
                await Task.Yield();
                while (LoopBudgetGuard.Check(true)) { }
                return null;
            }

            var polling = Finish(Polls(), 60, 1);
            yield return WaitForTask(polling);
            Assert.AreEqual("polled", polling.Result);

            var spinning = Finish(Spins(), 60, 0.05);
            yield return WaitForTask(spinning);
            Assert.IsInstanceOf<TimeoutException>(spinning.Result);
        }

        [UnityTest]
        public IEnumerator AnEditorOnlyBlock_IsCompiled()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "#if UNITY_EDITOR\nreturn \"editor\";\n#endif", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            Assert.AreEqual("editor", (string)answer["data"]["result"], answer.ToString());
        }

        [UnityTest]
        public IEnumerator AReturnedNull_IsNotAnsweredAsNothing()
        {
            var task = ScriptExecutionFunctions.ExecuteCode("object found = null;\nreturn found;", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            Assert.AreEqual(JTokenType.Null, answer["data"]["result"]?.Type, answer.ToString());
        }

        [UnityTest]
        public IEnumerator ABareReturn_MayLeaveABodyEarly()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "var n = 1;\nif (n > 0) return;\nreturn n;", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            Assert.AreEqual("OK", (string)answer["data"]["result"], answer.ToString());
        }

        [UnityTest]
        public IEnumerator Task_InABareBody_IsTheThreadingOne()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "await Task.Delay(1);\nreturn \"after\";", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            Assert.AreEqual("after", (string)answer["data"]["result"], answer.ToString());
        }

        [UnityTest]
        public IEnumerator ARuntimeError_NamesItsTypeAndCause()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "throw new System.ApplicationException(\"outer\", new System.ArgumentException(\"inner\"));", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            Assert.AreEqual("ApplicationException <- ArgumentException: inner", (string)answer["data"]["exception"], answer.ToString());
            StringAssert.DoesNotContain("System.Reflection.", (string)answer["data"]["stack"]);
        }

        [UnityTest]
        public IEnumerator ARecordInABareBody_SaysHowToDeclareOne()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "record P(int A);\nreturn new P(1);", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            IgnoreIfCscTimedOut(answer);
            StringAssert.Contains("full script", answer.ToString());
        }

        [UnityTest]
        public IEnumerator ARecordInAFullScript_SaysWhatUnityLacks()
        {
            var task = ScriptExecutionFunctions.ExecuteCode(
                "record P(int A); public static class S { public static object Run() { return new P(1).A; } }", skip_refresh: true);
            yield return WaitForTask(task);

            var answer = JObject.FromObject(task.Result);
            IgnoreIfCscTimedOut(answer);
            Assert.IsNotNull((string)answer["hint"], answer.ToString());
            StringAssert.Contains("class IsExternalInit", (string)answer["hint"], answer.ToString());
        }

        [TestCase("return GameObject.Find(\"Player\").transform.position;", false)]
        [TestCase("var updated = 3; return updated;", false)]
        [TestCase("var text = new System.Text.StringBuilder(); return text.ToString();", false)]
        [TestCase("await Task.Delay(500); return 1;", true)]
        [TestCase("return Loader.LoadAsync();", true)]
        [TestCase("EditorApplication.delayCall += Later;", true)]
        [TestCase("EditorApplication.EnterPlaymode();", true)]
        [TestCase("BuildPipeline.BuildPlayer(options);", true)]
        [TestCase("EditorUtility.RequestScriptReload();", true)]
        public void OnlyASnippetThatAReloadCutsShortWaitsForTheCompile(string code, bool waits) =>
            Assert.AreEqual(waits, ScriptExecutionFunctions.OutlivesTheCall.IsMatch(code));

        // Only csc knows records, and on a loaded machine it can run out of time.
        private static void IgnoreIfCscTimedOut(JObject answer)
        {
            if (answer.ToString().Contains(RoslynCscScriptCompiler.TimedOut))
                Assert.Ignore("csc timed out on this machine.");
        }

        private static IEnumerator WaitForTask(Task task, float timeoutSeconds = 30f)
        {
            var start = Time.realtimeSinceStartup;
            while (!task.IsCompleted)
            {
                if (Time.realtimeSinceStartup - start > timeoutSeconds)
                    throw new TimeoutException("Timed out waiting for execute_code.");

                yield return null;
            }

            if (task.IsFaulted)
                throw task.Exception;
        }
    }
}
