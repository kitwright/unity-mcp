// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Scripting;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class ScriptCompilerPipelineTests
    {
        [Test]
        public void RoslynCompiler_ToolchainResolves()
        {
            var compiler = new RoslynCscScriptCompiler();

            Assert.IsTrue(compiler.TryResolveToolchain(out var compilerHostPath, out var cscPath, out var monoLibRoot, out var error), error);
            Assert.IsTrue(compilerHostPath.EndsWith("mono") || compilerHostPath.EndsWith("mono.exe") ||
                          compilerHostPath.EndsWith("dotnet") || compilerHostPath.EndsWith("dotnet.exe"), compilerHostPath);
            Assert.IsTrue(cscPath.EndsWith("csc.exe") || cscPath.EndsWith("csc.dll"), cscPath);
            StringAssert.Contains("MonoBleedingEdge", monoLibRoot);
        }

        [Test]
        public void ExecuteCode_RefreshThatStartsNoCompile_AnswersWithItsOwnCodeAndTheWayOut()
        {
            var result = ScriptExecutionFunctions.RefreshDidNotStartCompilationError(
                new Tools.Helpers.EditorRefreshDidNotStartCompilationException(new Tools.Helpers.EditorRefreshResult()));

            AssertError(result, "REFRESH_DID_NOT_START_COMPILATION");
            StringAssert.Contains("skip_refresh=true", GetProperty<string>(GetProperty<object>(result, "data"), "hint"));
        }

        [Test]
        public void CompilerPipeline_FallsBackToCodeDomWhenRoslynUnavailable()
        {
            var result = ScriptCompilerPipeline.Compile(
                "public class FallbackSmoke { public static string Run() { return \"ok\"; } }",
                new IScriptCompiler[]
                {
                    new FakeUnavailableCompiler("Roslyn"),
                    new FakeSuccessCompiler("CodeDom")
                });

            Assert.AreEqual(ScriptCompilationStatus.Success, result.Status);
            Assert.AreEqual("CodeDom", result.CompilerName);
            Assert.NotNull(result.Assembly);
            Assert.AreEqual(2, result.Attempts.Count);
            Assert.AreEqual("Unavailable", result.Attempts[0].status);
            Assert.AreEqual("Success", result.Attempts[1].status);
        }

        [Test]
        public void CompilerPipeline_ReportsTheFailureInsideATargetInvocationException()
        {
            var result = ScriptCompilerPipeline.Compile(
                "public class WrappedFailure { }",
                new IScriptCompiler[] { new FakeThrowingCompiler("CodeDom") });

            Assert.AreEqual(ScriptCompilationStatus.Unavailable, result.Status);
            Assert.AreEqual("the real reason", result.Attempts[0].message);
        }

        [Test]
        public void Csc_CompilesInsideTheProject_NotInTheSharedTemp()
        {
            var project = System.IO.Path.GetDirectoryName(Application.dataPath);

            StringAssert.StartsWith(System.IO.Path.Combine(project, "Temp"), RoslynCscScriptCompiler.CompileRoot);
        }

        [Test]
        public void ACompileError_AfterCscTimedOut_SaysToRetry()
        {
            var timedOut = new List<ScriptCompilerAttempt>
            {
                new ScriptCompilerAttempt { compiler = "Roslyn", message = RoslynCscScriptCompiler.TimedOut + " after 15000 ms." }
            };

            StringAssert.Contains("retry", ScriptExecutionFunctions.WithCscTimeout(null, timedOut));
            Assert.AreEqual("hint", ScriptExecutionFunctions.WithCscTimeout("hint", new List<ScriptCompilerAttempt>()));
        }

        [Test]
        public void Csc_ARuntimeError_NamesItsLine()
        {
            var result = new RoslynCscScriptCompiler().Compile(
                "public static class CscThrows {\n public static void Run() {\n  throw new System.Exception(); } }");
            if (result.Status == ScriptCompilationStatus.Unavailable)
                Assert.Ignore(result.Message);

            var thrown = Assert.Throws<System.Reflection.TargetInvocationException>(
                () => result.Assembly.GetType("CscThrows").GetMethod("Run").Invoke(null, null));
            var placement = ScriptExecutionFunctions.SnippetPlacement.Of("a\nb\nc", "a\nb\nc");

            StringAssert.Contains(" in snippet:3", placement.ToSnippetStack(thrown.InnerException.StackTrace));
        }

        private static InProcessRoslynScriptCompiler WarmInProcessCompiler()
        {
            var compiler = new InProcessRoslynScriptCompiler();
            var first = compiler.Compile("public class WarmSmoke0 { public static object Run() { return 1 + 1; } }");
            if (first.Status == ScriptCompilationStatus.Unavailable && !first.IsHandOff)
                Assert.Ignore(first.Message);

            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!InProcessRoslynScriptCompiler.IsWarm && wait.Elapsed.TotalSeconds < 60)
                System.Threading.Thread.Sleep(50);
            Assert.IsTrue(InProcessRoslynScriptCompiler.IsWarm, "the background warm-up never finished");
            return compiler;
        }

        [Test]
        public void InProcessRoslyn_WarmCompile_TakesUnder60Ms()
        {
            var compiler = WarmInProcessCompiler();

            var timings = new long[10];
            for (var i = 0; i < timings.Length; i++)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var result = compiler.Compile($"public class WarmSmoke{i + 1} {{ public static object Run() {{ return {i} + 1; }} }}");
                timings[i] = watch.ElapsedMilliseconds;
                Assert.AreEqual(ScriptCompilationStatus.Success, result.Status, result.Message);
                Assert.AreEqual(InProcessRoslynScriptCompiler.CompilerName, result.CompilerName);
            }

            Array.Sort(timings);
            Assert.Less(timings[0], 60, "ms: " + string.Join(",", timings));
        }

        // The warm-up falls back to an empty class when this stops compiling, and the first real snippet pays for it.
        [Test]
        public void InProcessRoslyn_WarmsUpOnASnippetThatCompiles()
        {
            var compiler = WarmInProcessCompiler();
            var code = ScriptExecutionFunctions.BuildCodeForCompilation(
                InProcessRoslynScriptCompiler.TypicalSnippet, "WarmUpSnippet", false, out _);

            var result = compiler.Compile(LoopGuardInjector.Inject(code));

            Assert.AreEqual(ScriptCompilationStatus.Success, result.Status,
                result.Message + string.Join("; ", (result.Errors ?? new List<ScriptCompilationError>()).Select(e => e.text)));
        }

        [Test]
        public void InProcessRoslyn_SyntaxItDoesNotKnow_CompilesWithCsc()
        {
            // A file-scoped namespace is C# 10 syntax and needs no BCL type, so only the compiler version decides.
            // Without the compile process, which would take it before in-process saw it.
            var result = ScriptCompilerPipeline.Compile(
                "namespace NewerSyntax; public class NewerSyntaxRun { public static object Run() => 4; }",
                new IScriptCompiler[] { new InProcessRoslynScriptCompiler(), new RoslynCscScriptCompiler() });

            var errors = result.Errors?.Select(e => e.code + " " + e.text).ToArray() ?? new string[0];
            // Unity 6000.6's csc parses a file-scoped namespace as the block form ("{ expected").
            if (errors.Any(e => e.StartsWith("CS1514")))
                Assert.Ignore("This Unity's csc predates C# 10: " + string.Join("; ", errors));
            Assert.AreEqual(ScriptCompilationStatus.Success, result.Status, result.Message + " " + string.Join("; ", errors));
            Assert.AreEqual("Roslyn", result.CompilerName);
            Assert.AreEqual(1, result.Attempts.Count, "the in-process hand-off is not reported as an attempt");
            Assert.AreEqual(4, result.Assembly.GetType("NewerSyntax.NewerSyntaxRun").GetMethod("Run").Invoke(null, null));
        }

        [Test]
        public void InProcessRoslyn_RealError_IsAnsweredWithoutStartingCsc()
        {
            var result = ScriptCompilerPipeline.Compile(
                "public class RealError { public static int Run() { return \"x\"; } }",
                new IScriptCompiler[] { WarmInProcessCompiler(), new FakeUnavailableCompiler("Roslyn") });

            Assert.AreEqual(ScriptCompilationStatus.CompilationFailed, result.Status);
            Assert.AreEqual(InProcessRoslynScriptCompiler.CompilerName, result.CompilerName);
            Assert.AreEqual(1, result.Attempts.Count, "csc was started for an error it can only repeat");
            Assert.IsTrue(result.Errors.Any(e => e.code == "CS0029" && e.line == 1), string.Join("; ", result.Errors.Select(e => e.code + " " + e.text)));
        }

        [TestCase("CS0029", "Cannot implicitly convert type 'string' to 'int'", "int x = \"a\";", true)]
        [TestCase("CS1503", "Argument 1: cannot convert from 'method group' to 'Delegate'", "Take(Foo);", false)]
        [TestCase("CS0103", "The name 'q' does not exist in the current context", "[Tag(nameof(q))] void G(int q) { }", false)]
        [TestCase("CS1002", "; expected", "return 1", false)]
        public void InProcessRoslyn_AnswersOnlyForErrorsNoNewerSyntaxCanCause(string code, string text, string source, bool conclusive)
        {
            Assert.AreEqual(conclusive, InProcessRoslynScriptCompiler.IsConclusive(
                new ScriptCompilationError { code = code, text = text }, source));
        }

        [Test]
        public void CompilerPipeline_ReportsTheInProcessErrorsWhenCscCannotRun()
        {
            var result = ScriptCompilerPipeline.Compile("return 1", new IScriptCompiler[]
            {
                new FakeHandOffCompiler("RoslynInProcess"),
                new FakeUnavailableCompiler("Roslyn"),
                new FakeSuccessCompiler("CodeDom")
            });

            Assert.AreEqual(ScriptCompilationStatus.CompilationFailed, result.Status);
            Assert.AreEqual("CS1002", result.Errors.Single().code);
            CollectionAssert.AreEqual(new[] { "Roslyn", "RoslynInProcess" }, result.Attempts.Select(a => a.compiler));
        }

        [Test]
        public void InProcessRoslyn_IsFoundUnderEitherEditorLayout()
        {
            var editor = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KwRoslynLayout" + Guid.NewGuid().ToString("N"));
            var scripting = System.IO.Path.Combine(editor, "Resources", "Scripting");
            var expected = System.IO.Path.Combine(scripting, "MonoBleedingEdge", "lib", "mono", "4.5");
            System.IO.Directory.CreateDirectory(expected);
            try
            {
                Assert.AreEqual(expected, InProcessRoslynScriptCompiler.RoslynDirectoryIn(new[] { editor, scripting }));
                Assert.IsTrue(System.IO.Directory.Exists(InProcessRoslynScriptCompiler.DefaultRoslynDirectory()),
                    InProcessRoslynScriptCompiler.DefaultRoslynDirectory());
            }
            finally
            {
                System.IO.Directory.Delete(editor, true);
            }
        }

        [TestCase("public record P(int X);", true)]
        [TestCase("static string Name([CallerArgumentExpression(\"x\")] string e = null) => e;", true)]
        [TestCase("foreach (var record in records) Use(record);", false)]
        [TestCase("// record Undo first\nDebug.Log(\"record Position\");", false)]
        public void InProcessRoslyn_LeavesWhatItBuildsDifferentlyToCsc(string code, bool handedOff)
        {
            var result = WarmInProcessCompiler().Compile(code);

            Assert.AreEqual(handedOff, result.IsHandOff && result.Message.Contains("does not fully support"), result.Message);
        }

        [Test]
        public void RoslynArguments_DoNotUseTheSharedCompilerServer()
        {
            var arguments = RoslynCscScriptCompiler.BuildCompilerArguments("/unity/DotNetSdkRoslyn/csc.dll", "/tmp/csc.rsp");

            StringAssert.DoesNotContain("shared", arguments);
            StringAssert.Contains("-preferreduilang:en-US", arguments);
        }

        // Each reference is lengthened with "./" segments, which resolve to the same file, so the list
        // passes the 32,767-character CreateProcess limit even in a project with few assemblies loaded.
        [Test]
        public void CodeDomCompiler_CompilesWhenTheReferencesOutgrowTheCommandLine()
        {
            const int CreateProcessLimit = 32767;
            const int MaxPathLength = 250;
            var separator = System.IO.Path.DirectorySeparatorChar;
            var references = ScriptCompilerReferences.GetCodeDomPaths()
                .Select(path =>
                {
                    var directory = System.IO.Path.GetDirectoryName(path);
                    var padding = Math.Max(0, (MaxPathLength - path.Length) / 2);
                    return directory + string.Concat(Enumerable.Repeat(separator + ".", padding)) + separator + System.IO.Path.GetFileName(path);
                })
                .ToArray();
            Assume.That(references.Sum(path => path.Length + 6), Is.GreaterThan(CreateProcessLimit),
                "Too few assemblies loaded for the references to pass the CreateProcess limit.");

            var result = new CodeDomScriptCompiler(references)
                .Compile("public class CodeDomLongReferences { public static string Run() { return \"ok\"; } }");

            Assert.AreEqual(ScriptCompilationStatus.Success, result.Status, result.Message);
            Assert.NotNull(result.Assembly);
        }

        [UnityTest]
        public IEnumerator ExecuteCode_TraditionalSyntax_RunsWithRoslyn()
        {
            return ExecuteCodeAndAssert(
                "public class TraditionalSyntax { public static string Run() { var value = 1 + 2; return \"legacy:\" + value; } }",
                result =>
                {
                    AssertSuccess(result);
                    var data = GetProperty<object>(result, "data");
                    Assert.AreEqual("legacy:3", GetProperty<string>(data, "result"));
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));
                });
        }

        // The generated Run() used to be declared `string`, so a bare body returning anything else
        // failed to compile -- the shortest snippet form only worked for one return type.
        [UnityTest]
        public IEnumerator ExecuteCode_BareBody_ReturnsANonStringValue()
        {
            return ExecuteCodeAndAssert(
                "return 1 + 2;",
                result =>
                {
                    AssertSuccess(result);
                    Assert.AreEqual("3", GetProperty<string>(GetProperty<object>(result, "data"), "result"));
                },
                skipRefresh: true);
        }

        [UnityTest]
        public IEnumerator ExecuteCode_BareBodyWithNoReturn_StillSucceeds()
        {
            return ExecuteCodeAndAssert(
                "var unused = UnityEngine.Application.unityVersion;",
                result =>
                {
                    AssertSuccess(result);
                    Assert.AreEqual("OK", GetProperty<string>(GetProperty<object>(result, "data"), "result"));
                },
                skipRefresh: true);
        }

        [UnityTest]
        public IEnumerator ExecuteCode_SkipRefresh_RunsWithRoslyn()
        {
            return ExecuteCodeAndAssert(
                "public class SkipRefreshSyntax { public static string Run() { return \"skip-refresh-ok\"; } }",
                result =>
                {
                    AssertSuccess(result);
                    var data = GetProperty<object>(result, "data");
                    Assert.AreEqual("skip-refresh-ok", GetProperty<string>(data, "result"));
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));
                },
                skipRefresh: true);
        }

        [UnityTest]
        public IEnumerator ExecuteCode_TargetTypedNew_RunsWithRoslyn()
        {
            return ExecuteCodeAndAssert(
                "public class TargetTypedNewSyntax { public static string Run() { System.Text.StringBuilder sb = new(); sb.Append(\"modern\"); return sb.ToString(); } }",
                result =>
                {
                    AssertSuccess(result);
                    var data = GetProperty<object>(result, "data");
                    Assert.AreEqual("modern", GetProperty<string>(data, "result"));
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));
                });
        }

        [UnityTest]
        public IEnumerator ExecuteCode_SwitchExpression_RunsWithRoslyn()
        {
            return ExecuteCodeAndAssert(
                "public class SwitchExpressionSyntax { public static string Run() { var value = 2; return value switch { 2 => \"two\", _ => \"other\" }; } }",
                result =>
                {
                    AssertSuccess(result);
                    var data = GetProperty<object>(result, "data");
                    Assert.AreEqual("two", GetProperty<string>(data, "result"));
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));
                });
        }

        [UnityTest]
        public IEnumerator ExecuteCode_IKitWrightCommand_RunsWithRoslyn()
        {
            return ExecuteCodeAndAssert(
                @"using KitWright.Editor.Tools.Scripting;

public class CommandSyntax : IKitWrightCommand
{
    public void Execute(KitWright.Editor.Tools.Scripting.ExecutionContext ctx)
    {
        System.Collections.Generic.List<string> values = new() { ""a"", ""b"" };
        ctx.Log(""count="" + values.Count);
        ctx.ReturnValue = values.Count switch { 2 => ""two"", _ => ""other"" };
    }
}",
                result =>
                {
                    AssertSuccess(result);
                    var data = GetProperty<object>(result, "data");
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));
                    Assert.AreEqual("two", GetProperty<object>(data, "returnValue"));

                    var logs = (IEnumerable)GetProperty<object>(data, "logs");
                    var found = false;
                    foreach (var log in logs)
                    {
                        if (GetField<string>(log, "Message") == "count=2")
                            found = true;
                    }
                    Assert.IsTrue(found, "Expected IKitWrightCommand ctx.Log output in response data.");
                });
        }

        [UnityTest]
        public IEnumerator ExecuteCode_IKitWrightCommandMissingUsing_RunsWithRoslyn()
        {
            return ExecuteCodeAndAssert(
                @"public class CommandSyntaxWithoutUsing : IKitWrightCommand
{
    public void Execute(ExecutionContext ctx)
    {
        ctx.Log(""auto using ok"");
        ctx.ReturnValue = ""ok"";
    }
}",
                result =>
                {
                    AssertSuccess(result);
                    var data = GetProperty<object>(result, "data");
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));
                    Assert.AreEqual("ok", GetProperty<object>(data, "returnValue"));
                });
        }

        // Every other test here passes safety_checks=false, so the settings-to-guard wiring had no
        // coverage. Omitted on purpose, and a source-rule pattern so the refusal lands before compiling.
        [UnityTest]
        public IEnumerator ExecuteCode_DangerousPattern_IsRefusedWithoutCompiling()
        {
            return ExecuteCodeAndAssert(
                "public class Nuke { public static string Run() { System.IO.File.Delete(\"x\"); return \"no\"; } }",
                result =>
                {
                    AssertError(result, "SAFETY_CHECK_BLOCKED");
                    var data = GetProperty<object>(result, "data");
                    StringAssert.Contains("delete_asset", GetProperty<string>(data, "alternative"));
                },
                safetyChecks: null);
        }

        [UnityTest]
        public IEnumerator ExecuteCode_CompilationError_ReturnsStructuredErrorFormat()
        {
            return ExecuteCodeAndAssert(
                "public class BadSyntax { public static string Run() { return \"oops\" } }",
                result =>
                {
                    AssertError(result, "COMPILATION_FAILED");
                    var data = GetProperty<object>(result, "data");
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));

                    var errors = (IEnumerable)GetProperty<object>(data, "errors");
                    var sawDiagnostic = false;
                    foreach (var error in errors)
                    {
                        Assert.GreaterOrEqual(GetField<int>(error, "line"), 0);
                        Assert.GreaterOrEqual(GetField<int>(error, "column"), 0);
                        Assert.IsNotEmpty(GetField<string>(error, "text"));
                        StringAssert.StartsWith("CS", GetField<string>(error, "code"));
                        sawDiagnostic = true;
                    }

                    Assert.IsTrue(sawDiagnostic, "Expected at least one Roslyn diagnostic.");
                });
        }

        [UnityTest]
        public IEnumerator ExecuteCode_RuntimeError_ReturnsStructuredErrorFormat()
        {
            return ExecuteCodeAndAssert(
                "public class RuntimeBoom { public static string Run() { throw new System.InvalidOperationException(\"boom from test\"); } }",
                result =>
                {
                    AssertError(result, "RUNTIME_ERROR");
                    var data = GetProperty<object>(result, "data");
                    Assert.AreEqual("boom from test", GetProperty<string>(data, "message"));
                    StringAssert.StartsWith("Roslyn", GetProperty<string>(data, "compiler"));
                });
        }

        // Drives the tool's undo helper directly: compiling a real snippet here would pay a compile
        // per assert and needs a quiet editor, while the grouping is what this test is about.
        [Test]
        public void UndoGroup_CollapsesSnippetMutationsIntoOneNamedStep()
        {
            GameObject first = null;
            GameObject second = null;
            var wasDirty = SceneManager.GetActiveScene().isDirty;
            try
            {
                var result = ScriptExecutionFunctions.RunInSingleUndoGroup("execute_code: Probe", () =>
                {
                    first = new GameObject("KitWrightUndoProbeA");
                    Undo.RegisterCreatedObjectUndo(first, "execute_code: create");
                    second = new GameObject("KitWrightUndoProbeB");
                    Undo.RegisterCreatedObjectUndo(second, "execute_code: create");
                    return "ok";
                });

                Assert.AreEqual("ok", result);
                // The group name is the regression guard. Undo.PerformUndo is deliberately not
                // asserted: undo execution is unproven headless, and a no-op there would fail this
                // test for a reason that has nothing to do with the grouping.
                Assert.AreEqual("execute_code: Probe", Undo.GetCurrentGroupName());
            }
            finally
            {
                if (first != null) UnityEngine.Object.DestroyImmediate(first);
                if (second != null) UnityEngine.Object.DestroyImmediate(second);
                if (!wasDirty)
                    HierarchyFunctionsTests.ClearSceneDirtiness(SceneManager.GetActiveScene());
            }
        }

        [Test]
        public void UndoGroup_ASceneTheSnippetSavesStaysClean()
        {
            var setup = UnityEditor.SceneManagement.EditorSceneManager.GetSceneManagerSetup();
            var canRestore = setup.Length > 0 && setup.All(s => System.IO.File.Exists(s.path));
            if (!Application.isBatchMode && !canRestore)
                Assert.Ignore("Skipping: the interactive editor has unsaved untitled scenes, and replacing them is not ours to do.");
            HierarchyFunctionsTests.SkipIfAnySceneDirty();

            var folder = "Assets/__KitWrightSaveInSnippet_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folder.Substring("Assets/".Length));
            try
            {
                var scene = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                    UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);
                var target = new GameObject("KitWrightSaveProbe").transform;
                Assert.IsTrue(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene, folder + "/S.unity"));

                ScriptExecutionFunctions.RunInSingleUndoGroup("execute_code: Save", () =>
                {
                    Undo.RecordObject(target, "move");
                    target.position = Vector3.one;
                    return UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene);
                });
                Undo.FlushUndoRecordObjects();

                Assert.IsFalse(scene.isDirty);

                // SaveOpenScenes skips a clean scene, so what ctx records has to dirty it at once.
                ScriptExecutionFunctions.RunInSingleUndoGroup("execute_code: Save", () =>
                {
                    new KitWright.Editor.Tools.Scripting.ExecutionContext().RegisterObjectModification(target);
                    target.position = Vector3.one * 7;
                    return UnityEditor.SceneManagement.EditorSceneManager.SaveOpenScenes();
                });
                Undo.FlushUndoRecordObjects();

                Assert.IsFalse(scene.isDirty);
                StringAssert.Contains("x: 7, y: 7, z: 7", System.IO.File.ReadAllText(folder + "/S.unity"));
            }
            finally
            {
                HierarchyFunctionsTests.SettleDirtyScenes(folder);
                if (canRestore)
                    UnityEditor.SceneManagement.EditorSceneManager.RestoreSceneManagerSetup(setup);
                else
                    UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                        UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects,
                        UnityEditor.SceneManagement.NewSceneMode.Single);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void UndoGroup_ThrowingSnippetStillCollapses()
        {
            GameObject made = null;
            try
            {
                Assert.Throws<InvalidOperationException>(() =>
                    ScriptExecutionFunctions.RunInSingleUndoGroup("execute_code: Boom", () =>
                    {
                        made = new GameObject("KitWrightUndoProbeBoom");
                        Undo.RegisterCreatedObjectUndo(made, "execute_code: create");
                        throw new InvalidOperationException("boom");
                    }));

                Assert.AreEqual("execute_code: Boom", Undo.GetCurrentGroupName());
            }
            finally
            {
                if (made != null) UnityEngine.Object.DestroyImmediate(made);
            }
        }

        [Test]
        public void UndoGroup_ThatRecordsNothingKeepsTheRedoStack()
        {
            var probe = new GameObject("KitWrightRedoProbe");
            try
            {
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(probe, "rename");
                probe.name = "KitWrightRedone";
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Assert.AreEqual("KitWrightRedoProbe", probe.name);

                ScriptExecutionFunctions.RunInSingleUndoGroup("execute_code: return 1;", () => 1);
                Undo.PerformRedo();

                Assert.AreEqual("KitWrightRedone", probe.name);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(probe);
            }
        }

        [TestCase("public class Snippet : IKitWrightCommand { }", "execute_code: Snippet")]
        [TestCase("\n  return 1 + 2;\n", "execute_code: return 1 + 2;")]
        [TestCase("return \"class Foo\";", "execute_code: return \"class Foo\";")]
        public void UndoGroupName_NamesTheStepAfterTheSnippet(string code, string expected)
        {
            Assert.AreEqual(expected, ScriptExecutionFunctions.UndoGroupName(code));
        }

        [TestCase("return 1; // the class name does not matter", null)]
        [TestCase("/* a class here */ return 1;", null)]
        [TestCase("return @\"a \"\"class Quoted\"\" name\";", null)]
        [TestCase("return $\"class {1} x\";", null)]
        [TestCase("var s = \"\"\" say \"class Quoted\" \"\"\";", null)]
        [TestCase("return $\"{d[\"class Key\"]}\";", null)]
        [TestCase("var quote = '\"'; class Real { }", "Real")]
        [TestCase("// class Commented\npublic static class Real { }", "Real")]
        public void DeclaredClassName_IgnoresCommentsAndLiterals(string code, string expected)
        {
            Assert.AreEqual(expected, ScriptExecutionFunctions.DeclaredClassName(code));
        }

        private sealed class ReturnedData
        {
            public int Count = 2;
        }

        [Test]
        public void DescribeReturnValue_ShowsCollectionsAndDataInsteadOfTheirTypeName()
        {
            string Json(object value) => Newtonsoft.Json.JsonConvert.SerializeObject(ScriptExecutionFunctions.DescribeReturnValue(value));

            Assert.AreEqual("null", Json(null));
            Assert.AreEqual("OK", ScriptExecutionFunctions.DescribeReturnValue(System.Reflection.Missing.Value));
            Assert.AreEqual("3", ScriptExecutionFunctions.DescribeReturnValue(3));
            Assert.AreEqual(Vector3.one.ToString(), ScriptExecutionFunctions.DescribeReturnValue(Vector3.one));
            Assert.AreEqual("[1,2]", Json(new System.Collections.Generic.List<int> { 1, 2 }));
            Assert.AreEqual("[1,null,[\"a\"]]", Json(new object[] { 1, null, new[] { "a" } }));
            Assert.AreEqual("{\"a\":1}", Json(new System.Collections.Generic.Dictionary<string, int> { ["a"] = 1 }));
            Assert.AreEqual("{\"Count\":2}", Json(new ReturnedData()));
            Assert.AreEqual(1001, ((Newtonsoft.Json.Linq.JArray)ScriptExecutionFunctions.DescribeReturnValue(new int[5000])).Count);

            var go = new GameObject("ReturnedObject");
            try
            {
                Assert.AreEqual(go.transform + " instanceId=" + KitWright.Editor.Tools.Helpers.ObjectIdCodec.GetSerializableId(go.transform),
                    ScriptExecutionFunctions.DescribeReturnValue(go.transform));
                StringAssert.Contains("ReturnedObject", Json(new[] { go }));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private sealed class NamedData
        {
            public int Count = 2;
            public Transform Where;
            public NamedData Next;
            public int Broken => throw new InvalidOperationException("no value yet");
            public override string ToString() => "named";
        }

        [Test]
        public void DescribeReturnValue_ReadsTheValuesInsideAnonymousTypesTuplesAndPairs()
        {
            string Json(object value) => Newtonsoft.Json.JsonConvert.SerializeObject(ScriptExecutionFunctions.DescribeReturnValue(value));

            Assert.AreEqual("{\"names\":[\"a\"],\"n\":1}", Json(new { names = new System.Collections.Generic.List<string> { "a" }, n = 1 }));
            Assert.AreEqual("[1,[\"a\"]]", Json((1, new[] { "a" })));
            Assert.AreEqual("[[\"a\",1]]", Json(new System.Collections.Generic.Dictionary<string, int> { ["a"] = 1 }.ToList()));
            Assert.AreEqual("{\"x\":{\"y\":1}}", Json(Newtonsoft.Json.Linq.JObject.Parse("{\"x\":{\"y\":1}}")));
            Assert.AreEqual("\"named\"", Json(new NamedData()));
        }

        [Test]
        public void DescribeReturnValue_DoesNotDumpATextAsset()
        {
            var asset = new TextAsset("KwWholeFile") { name = "Notes" };
            try
            {
                var text = (string)ScriptExecutionFunctions.DescribeReturnValue(asset);
                StringAssert.StartsWith("Notes (UnityEngine.TextAsset) instanceId=", text);
                StringAssert.DoesNotContain("KwWholeFile", text);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void DescribeReturnValue_NeverWaitsForATask()
        {
            var unfinished = new TaskCompletionSource<int>().Task;

            var reading = Task.Run(() => ScriptExecutionFunctions.DescribeReturnValue(new { unfinished }));

            Assert.IsTrue(reading.Wait(5000), "reading the Result of an unfinished task holds the editor for good");
        }

        [Test]
        public void DescribeCommandValue_ReadsPastUnityObjectsBrokenGettersAndCycles()
        {
            var go = new GameObject("CommandValue");
            try
            {
                var data = new NamedData { Where = go.transform };
                data.Next = data;

                Assert.AreEqual(
                    "{\"Count\":2,\"Where\":\"" + go.transform + " instanceId=" +
                    KitWright.Editor.Tools.Helpers.ObjectIdCodec.GetSerializableId(go.transform) + "\",\"Next\":\"named\",\"Broken\":\"<InvalidOperationException: no value yet>\"}",
                    Newtonsoft.Json.JsonConvert.SerializeObject(ScriptExecutionFunctions.DescribeCommandValue(data)));
                Assert.AreEqual(Vector3.one.ToString(), ScriptExecutionFunctions.DescribeCommandValue(Vector3.one).ToString());
                Assert.AreEqual(3, ScriptExecutionFunctions.DescribeCommandValue(3));
                Assert.IsNull(ScriptExecutionFunctions.DescribeCommandValue(null));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void WithStaleCode_KeepsTheAnswerAndSaysWhatTheSnippetDidNotSee()
        {
            var response = (Newtonsoft.Json.Linq.JObject)ScriptExecutionFunctions.WithStaleCode(
                KitWright.Editor.Tools.Helpers.Response.Success("Executed.", new { result = "3" }), "ran on the older version");

            Assert.IsTrue((bool)response["success"]);
            Assert.AreEqual("3", (string)response["data"]["result"]);
            Assert.AreEqual("ran on the older version", (string)response["stale_code"]);
        }

        // Paths are built with Path.Combine rather than written literally: a backslash is an
        // ordinary filename character on Linux, so a hardcoded Windows path makes the filter see
        // one long name and the test pass only on Windows.
        private static string Lib(string file) => System.IO.Path.Combine("lib", file);

        [Test]
        public void CodeDomFilter_DropsForwardedAssembliesOnlyWithNetstandard()
        {
            var withNetstandard = new[]
            {
                Lib("netstandard.dll"),
                Lib("mscorlib.dll"),
                Lib("System.Collections.dll"),
                Lib("UnityEngine.dll")
            };

            Assert.AreEqual(
                new[] { Lib("netstandard.dll"), Lib("UnityEngine.dll") },
                ScriptCompilerReferences.FilterForCodeDom(withNetstandard));

            var withoutNetstandard = new[] { Lib("mscorlib.dll"), Lib("UnityEngine.dll") };
            Assert.AreEqual(withoutNetstandard, ScriptCompilerReferences.FilterForCodeDom(withoutNetstandard));
        }

        [Test]
        public void CodeDomErrors_SkipMcsPhantomBomEntryButKeepRealDiagnostics()
        {
            var errors = new[]
            {
                new FakeCompilerError { ErrorNumber = "", ErrorText = "\uFEFF" },
                new FakeCompilerError { ErrorNumber = null, ErrorText = "  \t\r\n" },
                new FakeCompilerError { ErrorNumber = "CS0103", ErrorText = "The name 'x' does not exist", Line = 7 }
            };

            var result = CodeDomScriptCompiler.GetCodeDomErrors(errors);

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("CS0103", result[0].code);
            Assert.AreEqual(7, result[0].line);
        }

        // Mono loads BCL assemblies lazily, and building the list can itself load one, so the second
        // call may legitimately rebuild; the cache is broken only if it never settles.
        [Test]
        public void LoadedPaths_AreCachedAndDeduplicatedBySimpleName()
        {
            string[] first;
            string[] second;
            var attempt = 0;
            do
            {
                first = ScriptCompilerReferences.GetLoadedPaths();
                second = ScriptCompilerReferences.GetLoadedPaths();
            }
            while (!ReferenceEquals(first, second) && ++attempt < 5);

            Assert.AreSame(first, second);
            CollectionAssert.IsNotEmpty(first);
            CollectionAssert.AllItemsAreUnique(
                first.Select(path => System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant()).ToArray());
        }

        [Test]
        public void ReferencePaths_TakeTheFacade_OverASecondDefinitionOfSpan()
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KwFacadeRefs" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "Facades"));
            try
            {
                var facade = System.IO.Path.Combine(root, "Facades", "System.Memory.dll");
                System.IO.File.WriteAllText(facade, string.Empty);
                var loaded = new[] { System.IO.Path.Combine(root, "Roslyn", "System.Memory.dll") };

                var references = RoslynCscScriptCompiler.GetReferencePaths(loaded, root);

                CollectionAssert.AreEqual(new[] { facade }, references);
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void ReferencePaths_AddTheProfileAssembliesNothingHasLoadedYet()
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KwProfileRefs" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            try
            {
                var zip = System.IO.Path.Combine(root, "System.IO.Compression.FileSystem.dll");
                var shadowed = System.IO.Path.Combine(root, "System.Xml.dll");
                System.IO.File.WriteAllText(zip, string.Empty);
                System.IO.File.WriteAllText(shadowed, string.Empty);
                var loaded = new[] { Lib("System.Xml.dll") };

                var references = RoslynCscScriptCompiler.GetReferencePaths(loaded, root);

                CollectionAssert.Contains(references, zip);
                CollectionAssert.Contains(references, Lib("System.Xml.dll"));
                CollectionAssert.DoesNotContain(references, shadowed, "an assembly that is already loaded must win");
                CollectionAssert.AreEqual(loaded, RoslynCscScriptCompiler.GetReferencePaths(loaded, null));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void CodeDom_CompilesASnippetNamingZipFile()
        {
            const string snippet =
                "public static class CodeDomZipNameProbe { public static string Run() { return typeof(System.IO.Compression.ZipFile).Name; } }";

            var result = new CodeDomScriptCompiler().Compile(snippet);

            Assume.That(result.Status, Is.Not.EqualTo(ScriptCompilationStatus.Unavailable), result.Message);
            Assert.AreEqual(ScriptCompilationStatus.Success, result.Status,
                string.Join("; ", (result.Errors ?? new System.Collections.Generic.List<ScriptCompilationError>())
                    .Select(error => error.code + " " + error.text)));
        }

        // A bare body sits under the usings and the wrapper class, so the compiler's line numbers
        // were the wrapper's: an error on the snippet's third line came back as line 19.
        [UnityTest]
        public IEnumerator CompileErrors_PointAtTheSnippetsOwnLines()
        {
            yield return ExecuteCodeAndAssert("var a = 1;\nvar b = 2;\nnotDeclaredAnywhere();\nreturn a + b;", result =>
            {
                AssertError(result, "COMPILATION_FAILED");
                var data = GetProperty<Dictionary<string, object>>(result, "data");
                var errors = (List<ScriptCompilationError>)data["errors"];
                Assert.AreEqual(3, errors[0].line, Describe(result));
                Assert.AreEqual(1, errors[0].column, Describe(result));
                Assert.IsFalse(data.ContainsKey("compiler_attempts"),
                    "one Roslyn attempt repeats what \"compiler\" already says");
            }, skipRefresh: true);
        }

        private static IEnumerator ExecuteCodeAndAssert(
            string code, Action<object> assert, bool skipRefresh = false, bool? safetyChecks = false)
        {
            var task = ScriptExecutionFunctions.ExecuteCode(code, safetyChecks, skipRefresh);
            while (!task.IsCompleted)
                yield return null;

            if (task.Exception != null)
                throw task.Exception;

            assert(task.Result);
        }

        private static void AssertSuccess(object result)
        {
            Assert.IsTrue(GetProperty<bool>(result, "success"), Describe(result));
        }

        private static void AssertError(object result, string expectedCode)
        {
            Assert.IsFalse(GetProperty<bool>(result, "success"));
            Assert.AreEqual(expectedCode, GetProperty<string>(result, "code"));
            Assert.AreEqual(expectedCode, GetProperty<string>(result, "error"));
        }

        private static T GetProperty<T>(object obj, string name)
        {
            if (obj is IDictionary data)
            {
                Assert.IsTrue(data.Contains(name), $"Missing {name} in {string.Join(", ", data.Keys.Cast<object>())}");
                return (T)data[name];
            }

            var prop = obj.GetType().GetProperty(name);
            Assert.NotNull(prop, $"Missing property {name} on {obj.GetType().FullName}");
            return (T)prop.GetValue(obj);
        }

        private static T GetField<T>(object obj, string name)
        {
            var field = obj.GetType().GetField(name);
            Assert.NotNull(field, $"Missing field {name} on {obj.GetType().FullName}");
            return (T)field.GetValue(obj);
        }

        private static string Describe(object obj, int depth = 0)
        {
            if (obj == null)
                return "null";
            if (depth > 5)
                return "...";
            if (obj is string s)
                return s;
            if (obj is IEnumerable enumerable && !(obj is string))
            {
                var list = new StringBuilder("[");
                var index = 0;
                foreach (var item in enumerable)
                {
                    if (index++ > 0)
                        list.Append(", ");
                    if (index > 8)
                    {
                        list.Append("...");
                        break;
                    }
                    list.Append(Describe(item, depth + 1));
                }
                list.Append("]");
                return list.ToString();
            }

            var type = obj.GetType();
            if (type.IsPrimitive || type.IsEnum)
                return obj.ToString();

            var sb = new StringBuilder(type.Name).Append("{");
            var first = true;
            foreach (var prop in type.GetProperties())
            {
                if (!first)
                    sb.Append(", ");
                first = false;
                sb.Append(prop.Name).Append("=").Append(Describe(prop.GetValue(obj), depth + 1));
            }
            foreach (var field in type.GetFields())
            {
                if (!first)
                    sb.Append(", ");
                first = false;
                sb.Append(field.Name).Append("=").Append(Describe(field.GetValue(obj), depth + 1));
            }
            sb.Append("}");
            return sb.ToString();
        }

        // GetCodeDomErrors reads its members reflectively by name, so a duck-typed fake exercises the
        // real filter without needing System.CodeDom or a compiler run.
        private sealed class FakeCompilerError
        {
            public bool IsWarning { get; set; }
            public int Line { get; set; }
            public int Column { get; set; }
            public string ErrorNumber { get; set; }
            public string ErrorText { get; set; }
        }

        private sealed class FakeUnavailableCompiler : IScriptCompiler
        {
            public FakeUnavailableCompiler(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public ScriptCompilationResult Compile(string code)
            {
                return ScriptCompilationResult.Unavailable(Name, "forced unavailable");
            }
        }

        private sealed class FakeHandOffCompiler : IScriptCompiler
        {
            public FakeHandOffCompiler(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public ScriptCompilationResult Compile(string code)
            {
                return ScriptCompilationResult.HandOff(Name, "retrying with csc",
                    new System.Collections.Generic.List<ScriptCompilationError> { new ScriptCompilationError { code = "CS1002", text = "; expected", line = 1 } });
            }
        }

        private sealed class FakeThrowingCompiler : IScriptCompiler
        {
            public FakeThrowingCompiler(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public ScriptCompilationResult Compile(string code)
            {
                throw new System.Reflection.TargetInvocationException(new InvalidOperationException("the real reason"));
            }
        }

        private sealed class FakeSuccessCompiler : IScriptCompiler
        {
            public FakeSuccessCompiler(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public ScriptCompilationResult Compile(string code)
            {
                return ScriptCompilationResult.Success(Name, typeof(string).Assembly);
            }
        }
    }
}
