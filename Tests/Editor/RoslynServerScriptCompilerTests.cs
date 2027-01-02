// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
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

        private static void NeedsDotnet()
        {
            new RoslynCscScriptCompiler().TryResolveToolchain(out var host, out _, out _, out _);
            if (Path.GetFileNameWithoutExtension(host) != "dotnet")
                Assert.Ignore("This Unity's csc predates C# 10, so there is no compile process.");
        }

        private static IEnumerator WaitUntilReady()
        {
            NeedsDotnet();
            var clock = Stopwatch.StartNew();
            var ready = RoslynServerScriptCompiler.ReadyAsync();
            while (!ready.IsCompleted || !RoslynServerScriptCompiler.IsReady)
            {
                Assert.Less(clock.Elapsed.TotalSeconds, 60, "the compile process never answered");
                yield return null;
            }
        }

        private static ScriptCompilationResult Compile(string code) => new RoslynServerScriptCompiler().Compile(code);

        private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;

        private static string[] State() => SessionState.GetString("KitWright.SnippetServer", "").Split('|');

        [DllImport("ntdll.dll")]
        private static extern int NtSuspendProcess(IntPtr handle);

        [DllImport("ntdll.dll")]
        private static extern int NtResumeProcess(IntPtr handle);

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
            var references = InProcessRoslynScriptCompiler.ReferencePaths();
            RoslynServerScriptCompiler.ReferencesOverride = () => references;
            const string code = "public static class S { static int n; public static object Run() => ++n; }";
            Assert.AreEqual(1, Run(Compile(code)));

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
        public IEnumerator TheProcessIsStartedAheadOfTheFirstSnippetAndOnlyOnce()
        {
            IEnumerator KilledThenAhead()
            {
                yield return WaitUntilReady();
                var process = Process.GetProcessById(RoslynServerScriptCompiler.ProcessId.Value);
                process.Kill();
                process.WaitForExit(10000);
                RoslynServerScriptCompiler.StartAhead();
                for (var frame = 0; frame < 5; frame++)
                    yield return null;
            }

            typeof(RoslynServerScriptCompiler).GetField("_startedAhead", Private).SetValue(null, false);
            yield return KilledThenAhead();
            Assert.IsTrue(RoslynServerScriptCompiler.IsRunning);

            yield return KilledThenAhead();
            Assert.IsFalse(RoslynServerScriptCompiler.IsRunning);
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
            Assert.IsTrue(Compile("public static class S { public static object Run() => 54321; }").IsHandOff);
            Assert.IsFalse(RoslynServerScriptCompiler.IsRunning);
        }

        [UnityTest]
        public IEnumerator ASyntaxErrorIsSaidOnce()
        {
            yield return WaitUntilReady();

            var errors = Compile("public static class S { public static object Run() { return dfault(int?); } }").Errors;

            CollectionAssert.AreEqual(new[] { "CS1525", "CS1525", "CS1003" }, errors.Select(e => e.code));
        }

        [UnityTest]
        public IEnumerator ABigSnippetInWorkIsNotTakenForAHang()
        {
            yield return WaitUntilReady();
            Compile("public static class S { public static object Run() => 1; }");

            var result = Compile("using System.Linq;\npublic static class S { public static object Run() { var x = 0;\n" +
                                 string.Concat(Enumerable.Range(0, 8000).Select(i => $"x += Enumerable.Range(0, {i % 7}).Select(v => v * {i}).Sum(v => v);\n")) +
                                 "return x; } }");

            Assert.AreEqual(ScriptCompilationStatus.Success, result.Status, result.Message);
        }

        [UnityTest]
        public IEnumerator AProcessThatHangsAcrossAReloadIsReplaced()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("suspends the process the Windows way");

            yield return WaitUntilReady();
            var settle = Stopwatch.StartNew();
            while (settle.Elapsed.TotalSeconds < 5)
                yield return null;
            var hung = RoslynServerScriptCompiler.ProcessId.Value;
            SessionState.SetInt(PidKey, hung);
            NtSuspendProcess(Process.GetProcessById(hung).Handle);

            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            hung = SessionState.GetInt(PidKey, 0);
            var clock = Stopwatch.StartNew();
            while (!RoslynServerScriptCompiler.IsReady || RoslynServerScriptCompiler.ProcessId == hung)
            {
                if (clock.Elapsed.TotalSeconds > 30)
                {
                    RoslynServerScriptCompiler.Stop();
                    Assert.Fail("a hung process was never replaced");
                }

                var ready = RoslynServerScriptCompiler.ReadyAsync();
                while (!ready.IsCompleted)
                    yield return null;
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator ACompileNobodyWaitsForDoesNotOutliveAHungProcess()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("suspends the process the Windows way");

            yield return WaitUntilReady();
            var process = Process.GetProcessById(RoslynServerScriptCompiler.ProcessId.Value);
            var server = typeof(RoslynServerScriptCompiler).GetField("_server", Private).GetValue(null);
            NtSuspendProcess(process.Handle);
            var compile = Task.Run(() => typeof(RoslynServerScriptCompiler).GetMethod("FirstCompile", Private)
                .Invoke(null, new[] { server }));

            var clock = Stopwatch.StartNew();
            while (!compile.IsCompleted && clock.Elapsed.TotalSeconds < 30)
                yield return null;
            var ended = compile.IsCompleted;
            RoslynServerScriptCompiler.Stop();

            Assert.IsTrue(ended, "the read never ended");
        }

        [UnityTest]
        public IEnumerator AReloadDoesNotWaitForAHungProcess()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("suspends the process the Windows way");

            yield return WaitUntilReady();
            var process = Process.GetProcessById(RoslynServerScriptCompiler.ProcessId.Value);
            var server = typeof(RoslynServerScriptCompiler).GetField("_server", Private).GetValue(null);
            NtSuspendProcess(process.Handle);
            server.GetType().GetField("Ready").SetValue(server, false);
            var confirming = (Task)typeof(RoslynServerScriptCompiler).GetMethod("ConfirmAsync", Private).Invoke(null, new[] { server, 15000 });
            typeof(RoslynServerScriptCompiler).GetField("_confirming", Private).SetValue(null, confirming);

            RoslynServerScriptCompiler.EndReads();
            var killed = process.WaitForExit(2000);
            var ended = confirming.Wait(2000);
            RoslynServerScriptCompiler.Stop();

            Assert.IsTrue(killed, "the process still holds the read");
            Assert.IsTrue(ended, "the read never ended");
        }

        [Test]
        public void OneGivenUpOnABusyMachineIsTriedAgainLater()
        {
            NeedsDotnet();
            RoslynServerScriptCompiler.Stop();
            typeof(RoslynServerScriptCompiler).GetMethod("Disable", Private).Invoke(null, new object[] { "busy", true });
            RoslynServerScriptCompiler.ReadyAsync();
            var early = RoslynServerScriptCompiler.IsRunning;
            typeof(RoslynServerScriptCompiler).GetField("_retryAt", Private).SetValue(null, DateTime.UtcNow);
            RoslynServerScriptCompiler.ReadyAsync();
            var later = RoslynServerScriptCompiler.IsRunning;
            RoslynServerScriptCompiler.Stop();

            Assert.IsFalse(early);
            Assert.IsTrue(later);
        }

        [UnityTest]
        public IEnumerator AnEarlierProcessGivenUpDoesNotSwitchOffThisOne()
        {
            yield return WaitUntilReady();
            var type = typeof(RoslynServerScriptCompiler).GetNestedType("Server", BindingFlags.NonPublic);
            var earlier = Activator.CreateInstance(type, true);
            type.GetField("Process").SetValue(earlier, Process.GetProcessById(RoslynServerScriptCompiler.ProcessId.Value));
            type.GetField("Pipe").SetValue(earlier, "");
            var confirming = (Task)typeof(RoslynServerScriptCompiler).GetMethod("ConfirmAsync", Private).Invoke(null, new[] { earlier, 5000 });
            var ended = confirming.Wait(5000);
            var disabled = typeof(RoslynServerScriptCompiler).GetField("_disabled", Private).GetValue(null);
            RoslynServerScriptCompiler.Stop();

            Assert.IsTrue(ended);
            Assert.IsNull(disabled);
        }

        [UnityTest]
        public IEnumerator AProcessSlowToItsFirstAnswerIsNotTakenForAHang()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore("suspends the process the Windows way");

            RoslynServerScriptCompiler.Stop();
            RoslynServerScriptCompiler.ReadyAsync();
            var server = typeof(RoslynServerScriptCompiler).GetField("_server", Private).GetValue(null);
            var process = (Process)server.GetType().GetField("Process").GetValue(server);
            var pipe = (string)server.GetType().GetField("Pipe").GetValue(server);
            while (!Directory.GetFiles(@"\\.\pipe\").Any(name => name.EndsWith(pipe)))
                yield return null;
            NtSuspendProcess(process.Handle);
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 7;)
                yield return null;
            NtResumeProcess(process.Handle);

            for (var clock = Stopwatch.StartNew(); !RoslynServerScriptCompiler.IsReady && clock.Elapsed.TotalSeconds < 15;)
                yield return null;
            var ready = RoslynServerScriptCompiler.IsReady;
            RoslynServerScriptCompiler.Stop();
            Assert.IsTrue(ready);
        }

        [UnityTest]
        public IEnumerator CallersThatLeaveAtOnceDoNotStopTheProcess()
        {
            yield return WaitUntilReady();
            var process = Process.GetProcessById(RoslynServerScriptCompiler.ProcessId.Value);
            for (var i = 0; i < 2000 && !process.HasExited; i++)
            {
                try
                {
                    using (var pipe = new NamedPipeClientStream(".", State()[2], PipeDirection.InOut)) pipe.Connect(5000);
                }
                catch (Exception e) when (e is System.IO.IOException || e is TimeoutException) { }
            }

            Assert.IsFalse(process.HasExited);
        }

        [UnityTest]
        public IEnumerator ThePipeNameSaysNothingOfTheKey()
        {
            yield return WaitUntilReady();
            var state = State();

            StringAssert.DoesNotEndWith(BitConverter.ToString(Convert.FromBase64String(state[3]), 0, 2).Replace("-", ""), state[2]);
        }

        [Test]
        public void AnAnswerTooLongToBeOneIsRefused()
        {
            var name = "kw-test-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var type = typeof(RoslynServerScriptCompiler).GetNestedType("Server", BindingFlags.NonPublic);
            var server = Activator.CreateInstance(type, true);
            type.GetField("Pipe").SetValue(server, name);
            type.GetField("Key").SetValue(server, new byte[32]);
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut);
            var answering = Task.Run(() =>
            {
                pipe.WaitForConnection();
                pipe.Read(new byte[17], 0, 17);
                pipe.Write(BitConverter.GetBytes(65 << 20), 0, 4);
                pipe.Disconnect();
            });

            var error = Assert.Throws<TargetInvocationException>(() => typeof(RoslynServerScriptCompiler).GetMethod("Send", Private)
                .Invoke(null, new[] { server, (byte)0, null, null, (object)5000, 5000 }));

            StringAssert.Contains("too long", error.InnerException.Message);
            Assert.IsTrue(answering.Wait(5000));
        }

        [UnityTest]
        public IEnumerator AMalformedRequestDoesNotStopTheProcess()
        {
            yield return WaitUntilReady();
            var process = Process.GetProcessById(RoslynServerScriptCompiler.ProcessId.Value);
            using (var pipe = new NamedPipeClientStream(".", State()[2], PipeDirection.InOut))
            {
                pipe.Connect(5000);
                var request = new BinaryWriter(pipe);
                request.Write(new byte[16]);
                request.Write((byte)1);
                request.Write("code");
                request.Write(-1);
                request.Flush();
                Assert.AreEqual(-1, pipe.ReadByte());
            }

            Assert.IsFalse(process.WaitForExit(3000), "the process went down");
        }

        [UnityTest]
        public IEnumerator AProcessOfAnotherBuildIsStoppedAndNotTalkedTo()
        {
            yield return WaitUntilReady();
            var process = Process.GetProcessById(RoslynServerScriptCompiler.ProcessId.Value);
            var other = string.Join("|", State().Take(4)) + "|1-1";

            Assert.IsNull(typeof(RoslynServerScriptCompiler).GetMethod("Attach", Private).Invoke(null, new object[] { other }));
            Assert.IsTrue(process.WaitForExit(10000), "the old process was left running");
        }

        [Test]
        public void TheInProcessCompilerMayBeTouchedFirstFromTheBackground()
        {
            var type = typeof(RoslynServerScriptCompiler).Assembly.GetType("KitWright.Editor.Tools.Scripting.InProcessRoslynScriptCompiler");
            var inUse = type.GetFields(Private).Where(field => !field.IsLiteral).Select(field => (field, value: field.GetValue(null))).ToArray();

            Assert.DoesNotThrow(() => Task.Run(() => type.TypeInitializer.Invoke(null, null)).Wait());

            foreach (var (field, value) in inUse) field.SetValue(null, value);
            Assert.AreNotEqual(0, inUse.Length);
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
