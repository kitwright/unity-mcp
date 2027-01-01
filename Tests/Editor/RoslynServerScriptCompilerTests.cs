// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.TestTools;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class RoslynServerScriptCompilerTests
    {
        private const string PidKey = "KitWright.Tests.SnippetServerPid";

        [TearDown]
        public void Restore()
        {
            RoslynServerScriptCompiler.HostOverride = null;
            RoslynServerScriptCompiler.ReferencesOverride = null;
            RoslynServerScriptCompiler.RequestMilliseconds = 5000;
        }

        private static IEnumerator WaitUntilReady()
        {
            var clock = Stopwatch.StartNew();
            var ready = RoslynServerScriptCompiler.ReadyAsync();
            while (!ready.IsCompleted || !RoslynServerScriptCompiler.IsReady)
            {
                Assert.Less(clock.Elapsed.TotalSeconds, 60, "the compile process never answered");
                yield return null;
            }
        }

        private static ScriptCompilationResult Compile(string code) => new RoslynServerScriptCompiler().Compile(code);

        private static object Run(ScriptCompilationResult result, string type = "S") =>
            result.Assembly.GetType(type).GetMethod("Run").Invoke(null, null);

        private static JObject ExecuteNow(string code, out IEnumerator wait)
        {
            var answer = new JObject();
            var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
            IEnumerator Wait()
            {
                var clock = Stopwatch.StartNew();
                while (!task.IsCompleted)
                {
                    Assert.Less(clock.Elapsed.TotalSeconds, 60, "execute_code did not answer");
                    yield return null;
                }

                answer.Merge(JObject.FromObject(task.Result));
            }

            wait = Wait();
            return answer;
        }

        [UnityTest]
        public IEnumerator ItCompilesWhatOnlyCscDidAndReportsErrorsWithTheirLines()
        {
            yield return WaitUntilReady();

            var raw = Compile("public static class S { public static object Run() => \"\"\"\n  raw\n  \"\"\"; }");
            Assert.AreEqual(ScriptCompilationStatus.Success, raw.Status, raw.Message);
            Assert.AreEqual("raw", Run(raw));

            var broken = Compile("public static class S\n{\n    public static object Run() { int x = ; return x; }\n}");
            Assert.AreEqual(ScriptCompilationStatus.CompilationFailed, broken.Status, broken.Message);
            Assert.AreEqual(RoslynServerScriptCompiler.CompilerName, broken.CompilerName);
            Assert.AreEqual("CS1525", broken.Errors[0].code);
            Assert.AreEqual(3, broken.Errors[0].line);

            var warned = Compile("public static class S { public static object Run() { int unused = 1; return 2; } }");
            Assert.AreEqual("CS0219", warned.Warnings.Single().code);
        }

        [UnityTest]
        public IEnumerator ErrorsStopWhereCscStopsThemUnlessAllAreConclusive()
        {
            yield return WaitUntilReady();
            string[] Codes(string code) => Compile(code).Errors.Select(e => e.code).OrderBy(c => c).ToArray();
            const string body = "public static class S { public static object Run() { int x = \"a\"; return x; } }";

            CollectionAssert.AreEqual(new[] { "CS1525" }, Codes("class A { int f = ; }\n" + body));
            CollectionAssert.AreEqual(new[] { "CS0115" }, Codes("class C { public override int Z() => 1; }\n" + body));
            CollectionAssert.AreEqual(new[] { "CS0029", "CS0535" }, Codes("interface I { void M(); }\nclass C : I { }\n" + body));
        }

        [UnityTest]
        public IEnumerator ARepeatedSnippetRunsWithoutTheProcessAndWithItsStaticsUnset()
        {
            yield return WaitUntilReady();
            const string code = "public static class S { static int n; public static object Run() => ++n; }";
            Assert.AreEqual(1, Run(Compile(code)));

            // Any request to the process would now time out.
            RoslynServerScriptCompiler.RequestMilliseconds = 0;
            var again = Compile(code);

            Assert.AreEqual(ScriptCompilationStatus.Success, again.Status, again.Message);
            Assert.AreEqual(1, Run(again));
        }

        [UnityTest]
        public IEnumerator ADllRewrittenWithoutAReloadIsNeverAnsweredFromTheOldOne()
        {
            yield return WaitUntilReady();
            var name = "KwRewritten_" + Guid.NewGuid().ToString("N");
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), name)).FullName;
            var dll = Path.Combine(directory, name + ".dll");

            void Write(int value)
            {
                var builder = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.Save, directory);
                var type = builder.DefineDynamicModule(name, name + ".dll").DefineType(name, System.Reflection.TypeAttributes.Public);
                type.DefineField("V", typeof(int), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static |
                                                   System.Reflection.FieldAttributes.Literal).SetConstant(value);
                type.CreateType();
                builder.Save(name + ".dll");
            }

            Write(1);
            var references = InProcessRoslynScriptCompiler.ReferencePaths().Concat(new[] { dll }).ToArray();
            RoslynServerScriptCompiler.ReferencesOverride = () => references;
            var code = "public static class S { public static object Run() => " + name + ".V; }";
            Assert.AreEqual(1, Run(Compile(code)));

            File.Delete(dll);
            Write(2);
            File.SetLastWriteTimeUtc(dll, DateTime.UtcNow.AddSeconds(5));

            Assert.AreEqual(2, Run(Compile(code)));
            Directory.Delete(directory, true);
        }

        [UnityTest]
        public IEnumerator AKilledProcessLeavesTheCallToTheEditorAndAnotherIsStarted()
        {
            yield return WaitUntilReady();
            var killed = RoslynServerScriptCompiler.ProcessId.Value;
            var process = Process.GetProcessById(killed);
            process.Kill();
            process.WaitForExit(10000);

            var direct = Compile("public static class S { public static object Run() => 1; }");
            Assert.IsTrue(direct.IsHandOff, direct.Message);

            var answer = ExecuteNow("return 40 + 2;", out var wait);
            yield return wait;
            Assert.AreEqual("42", answer["data"]["result"].ToString(), answer.ToString());

            yield return WaitUntilReady();
            Assert.AreNotEqual(killed, RoslynServerScriptCompiler.ProcessId);
            answer = ExecuteNow("return 40 + 3;", out wait);
            yield return wait;
            Assert.AreEqual(RoslynServerScriptCompiler.CompilerName, (string)answer["data"]["compiler"], answer.ToString());
        }

        [UnityTest]
        public IEnumerator ACompileThatTimesOutStopsTheProcessAndHandsTheSnippetOn()
        {
            yield return WaitUntilReady();
            var pid = RoslynServerScriptCompiler.ProcessId.Value;
            var process = Process.GetProcessById(pid);
            RoslynServerScriptCompiler.RequestMilliseconds = 0;

            var result = Compile("public static class S { public static object Run() => 12345; }");

            Assert.IsTrue(result.IsHandOff, result.Message);
            Assert.IsTrue(process.WaitForExit(10000), "a process that did not answer was left running");
            // The other attempts of the same call must not wait for it again, or start another.
            Assert.IsTrue(Compile("public static class S { public static object Run() => 54321; }").IsHandOff);
            Assert.IsFalse(RoslynServerScriptCompiler.IsRunning);
        }

        [UnityTest]
        public IEnumerator WithoutDotnetSnippetsCompileAsBefore()
        {
            RoslynServerScriptCompiler.Stop();
            RoslynServerScriptCompiler.HostOverride = Path.Combine(Path.GetTempPath(), "no-such-dir", "dotnet");

            var answer = ExecuteNow("return 6 * 7;", out var wait);
            yield return wait;

            Assert.AreEqual("42", answer["data"]["result"].ToString(), answer.ToString());
            Assert.IsFalse(RoslynServerScriptCompiler.IsRunning);
            RoslynServerScriptCompiler.Stop();
        }

        [UnityTest]
        public IEnumerator TheProcessIsFoundAgainAfterADomainReload()
        {
            yield return WaitUntilReady();
            SessionState.SetInt(PidKey, RoslynServerScriptCompiler.ProcessId.Value);

            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            yield return WaitUntilReady();
            Assert.AreEqual(SessionState.GetInt(PidKey, 0), RoslynServerScriptCompiler.ProcessId);
            var answer = ExecuteNow("return 7;", out var wait);
            yield return wait;
            Assert.AreEqual(RoslynServerScriptCompiler.CompilerName, (string)answer["data"]["compiler"], answer.ToString());
        }
    }
}
