// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using KitWright.Editor.State;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class CompilationServiceTests
    {
        private string _goodCompile;

        // Some tests here play a compile, which must not pass for a real one afterwards.
        [SetUp]
        public void KeepTheLastGoodCompile() => _goodCompile = SessionState.GetString(CompilationService.GoodCompileKey, string.Empty);

        [TearDown]
        public void ClearCompilingOverride()
        {
            CompilationService.IsCompilingOverride = null;
            CompilationService.RawIsCompilingOverride = null;
            SessionState.SetString(CompilationService.GoodCompileKey, _goodCompile);
        }

        [Test]
        public void LastGoodCompile_IsTheStartOfTheLastOneWithoutAnError()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var started = typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            var backup = messages.ToList();

            void Compile(params CompilerMessageType[] types)
            {
                started.Invoke(null, new object[] { null });
                messages.AddRange(types.Select(type => new CompilerMessage { message = "m", file = "Assets/Fake.cs", type = type }));
                finished.Invoke(null, new object[] { null });
            }

            try
            {
                SessionState.EraseString(CompilationService.GoodCompileKey);
                Assert.AreEqual(default(DateTime), CompilationService.LastGoodCompileUtc, "none in this session yet");

                Compile(CompilerMessageType.Error);
                Assert.AreEqual(default(DateTime), CompilationService.LastGoodCompileUtc, "a failed one has to be done again");

                var before = DateTime.UtcNow;
                Compile(CompilerMessageType.Warning);
                var good = CompilationService.LastGoodCompileUtc;
                Assert.That(good, Is.InRange(before, DateTime.UtcNow));
                Assert.AreEqual(DateTimeKind.Utc, good.Kind);

                Compile(CompilerMessageType.Warning, CompilerMessageType.Error);
                Assert.AreEqual(good, CompilationService.LastGoodCompileUtc);
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
                finished.Invoke(null, new object[] { null });
            }
        }

        [Test]
        public void FailedCompile_IsTheStartOfTheLastOneIfItFailedOnAScript()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var started = typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            var backup = messages.ToList();

            void Compile(params (CompilerMessageType type, int line)[] found)
            {
                started.Invoke(null, new object[] { null });
                Assert.AreEqual(default(DateTime), CompilationService.FailedCompileUtc, "not known while one runs");
                messages.AddRange(found.Select(m => new CompilerMessage { message = "m", line = m.line, type = m.type }));
                finished.Invoke(null, new object[] { null });
            }

            try
            {
                Compile((CompilerMessageType.Error, 0));
                Assert.AreEqual(default(DateTime), CompilationService.FailedCompileUtc,
                    "An error on no script (CS2012, a dll another process holds) may be gone the next time.");

                var before = DateTime.UtcNow;
                Compile((CompilerMessageType.Error, 0), (CompilerMessageType.Error, 7));
                Assert.That(CompilationService.FailedCompileUtc, Is.InRange(before, DateTime.UtcNow));
                Assert.AreEqual(DateTimeKind.Utc, CompilationService.FailedCompileUtc.Kind);

                Compile((CompilerMessageType.Warning, 7));
                Assert.AreEqual(default(DateTime), CompilationService.FailedCompileUtc, "a warning is no failure");
            }
            finally
            {
                Compile();
                messages.AddRange(backup);
                finished.Invoke(null, new object[] { null });
            }
        }

        // A new .asmdef and its scripts compile twice in a row, the raw flag staying set in between.
        [UnityTest]
        public IEnumerator WaitForCompilation_WaitsOutTheCompileQueuedBehindTheFinishedOne()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var started = typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            var backup = messages.ToList();

            IEnumerator Pause()
            {
                var delay = Task.Delay(400);
                while (!delay.IsCompleted) yield return null;
            }

            try
            {
                CompilationService.RawIsCompilingOverride = true;
                started.Invoke(null, new object[] { null });
                var wait = new CompilationService().WaitForCompilationAsync(forceRefresh: false, timeoutSeconds: 30);
                finished.Invoke(null, new object[] { null });
                for (var pause = Pause(); pause.MoveNext();) yield return null;
                Assert.IsFalse(wait.IsCompleted, "the first compile ended with another queued");

                started.Invoke(null, new object[] { null });
                for (var pause = Pause(); pause.MoveNext();) yield return null;
                Assert.IsFalse(wait.IsCompleted, "the second one is running");

                CompilationService.RawIsCompilingOverride = false;
                finished.Invoke(null, new object[] { null });
                for (var pause = Pause(); pause.MoveNext();) yield return null;
                Assert.IsTrue(wait.IsCompleted && wait.Result);
            }
            finally
            {
                CompilationService.RawIsCompilingOverride = null;
                messages.Clear();
                messages.AddRange(backup);
                finished.Invoke(null, new object[] { null });
            }
        }

        // A reload that is held back leaves the raw flag set with no compile to come.
        [UnityTest]
        public IEnumerator WaitForCompilation_DoesNotWaitForEverOnAFlagLeftSet()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var backup = messages.ToList();
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            try
            {
                CompilationService.RawIsCompilingOverride = true;
                typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden).Invoke(null, new object[] { null });
                var wait = new CompilationService().WaitForCompilationAsync(forceRefresh: false, timeoutSeconds: 30);
                finished.Invoke(null, new object[] { null });
                var until = DateTime.UtcNow.AddSeconds(20);
                while (!wait.IsCompleted && DateTime.UtcNow < until) yield return null;
                Assert.IsTrue(wait.IsCompleted && wait.Result);
            }
            finally
            {
                CompilationService.RawIsCompilingOverride = null;
                messages.Clear();
                messages.AddRange(backup);
            }
        }

        [Test]
        public void ResolveIsCompiling_IgnoresRawFlagWhileNoPipelineCompileIsRunning()
        {
            Assert.IsFalse(CompilationService.ResolveIsCompiling(true, false),
                "A deferred reload (LockReloadAssemblies) leaves the raw flag true with nothing compiling.");
            Assert.IsTrue(CompilationService.ResolveIsCompiling(true, true));
            Assert.IsFalse(CompilationService.ResolveIsCompiling(false, true));
        }

        // get_editor_state is what agents poll to decide whether to wait, so it has to report the
        // resolved flag rather than EditorApplication.isCompiling.
        [Test]
        public void GetEditorState_ReportsTheResolvedCompilingFlag()
        {
            var expected = CompilationService.IsActuallyCompiling;
            var response = JObject.FromObject(EditorStateFunctions.GetEditorState());

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(expected, response["data"].Value<bool>("isCompiling"));
            Assert.IsFalse(expected, "Tests only run once compilation finished, so nothing should be compiling.");
        }

        [Test]
        public void GetCompilationErrors_ReportsTotalAndShownCountsWhenTruncated()
        {
            var field = typeof(CompilationService).GetField("LatestMessages",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(field, "LatestMessages was renamed; update this test.");

            var messages = (List<CompilerMessage>)field.GetValue(null);
            var backup = messages.ToList();

            try
            {
                messages.Clear();
                for (var i = 0; i < 3; i++)
                {
                    messages.Add(new CompilerMessage
                    {
                        message = "error " + i,
                        file = "Assets/Fake.cs",
                        line = i + 1,
                        type = CompilerMessageType.Error
                    });
                }

                var truncated = CompilationService.Instance.GetCompilationErrors(maxEntries: 1);
                StringAssert.Contains("3 total", truncated);
                StringAssert.Contains("Showing 1-1 of 3; pass cursor=1", truncated);
                Assert.That(truncated.Split('\n').Count(line => line.StartsWith("- [")), Is.EqualTo(1));

                var second = CompilationService.Instance.GetCompilationErrors(maxEntries: 1, cursor: 1);
                StringAssert.Contains("error 1", second);
                Assert.That(second, Does.Not.Contain("error 0"));
                StringAssert.Contains("pass cursor=2", second);

                var past = CompilationService.Instance.GetCompilationErrors(maxEntries: 1, cursor: 3);
                StringAssert.Contains("cursor=3 is past the end", past);

                var complete = CompilationService.Instance.GetCompilationErrors(maxEntries: 10);
                StringAssert.Contains("3 total", complete);
                Assert.That(complete, Does.Not.Contain("cursor"));
                Assert.That(complete.Split('\n').Count(line => line.StartsWith("- [")), Is.EqualTo(3));

                // A separate hop from the service tested above.
                var viaTool = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors(max_entries: 1, cursor: 1));
                StringAssert.Contains("error 1", viaTool);
                Assert.That(viaTool, Does.Not.Contain("error 0"));
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
            }
        }

        [Test]
        public void CompileFailure_FailsOnErrorsAndNotOnWarnings()
        {
            var messages = (List<CompilerMessage>)typeof(CompilationService)
                .GetField("LatestMessages", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var backup = messages.ToList();

            try
            {
                messages.Clear();
                messages.Add(new CompilerMessage { message = "unused variable", type = CompilerMessageType.Warning });
                Assert.IsNull(CompilationFunctions.CompileFailure(CompilationService.Instance));

                messages.Add(new CompilerMessage
                {
                    message = "Assets/Fake.cs(7,3): error CS1002: ; expected", file = "Assets/Fake.cs", line = 7, type = CompilerMessageType.Error
                });
                var failure = CompilationFunctions.CompileFailure(CompilationService.Instance);
                StringAssert.Contains("COMPILATION_FAILED", failure);
                StringAssert.Contains("Assets/Fake.cs(7,3): error CS1002: ; expected", failure);
                Assert.AreEqual(2, failure.Split(new[] { "Assets/Fake.cs" }, System.StringSplitOptions.None).Length, "the location is said once");
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
            }
        }

        private static readonly string Script = Path.Combine(Path.GetTempPath(), "KwCompileErrorHelp.cs");

        private static string[] WithSource(string source, DateTime savedUtc, DateTime compiledUtc, params string[] errors)
        {
            try
            {
                File.WriteAllText(Script, source);
                File.SetLastWriteTimeUtc(Script, savedUtc);
                return CompileErrorHelp.WithSource(errors, compiledUtc).Split('\n');
            }
            finally
            {
                File.Delete(Script);
            }
        }

        [TestCase("(2,17): error CS1525: Invalid expression term ';'", "int count = ;")]
        [TestCase("(4,1): error CS1002: ; expected", "", TestName = "ACompileError_OnABlankLineComesAlone")]
        [TestCase("(5,1): error CS1002: ; expected", "LONG", TestName = "ACompileError_OnALongLineQuotesTheStartOfIt")]
        [TestCase("(9,1): error CS1002: ; expected", "", TestName = "ACompileError_PastTheEndOfTheFileComesAlone")]
        [TestCase("(2,17): warning CS0168: unused", "", TestName = "ACompileWarning_ComesAlone")]
        public void ACompileError_ComesWithItsLine(string message, string quoted)
        {
            var source = "class A {\r\n    int count = ;\r\n}\r\n\r\n" + new string('x', 200);
            var expected = new[] { Script + message, "    " + (quoted == "LONG" ? new string('x', 160) + "..." : quoted) }
                .Where(line => line.Trim().Length > 0).ToArray();
            var compiled = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            CollectionAssert.AreEqual(expected, WithSource(source, compiled, compiled, Script + message));
            // As get_compilation_errors lists it.
            expected[0] = "- [Error] " + expected[0];
            if (message.Contains("error"))
                CollectionAssert.AreEqual(expected, WithSource(source, compiled, compiled, expected[0]));
        }

        [Test]
        public void ACompileError_InAFileSavedSinceOrGoneComesAlone()
        {
            var compiled = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var error = Script + "(1,1): error CS1002: ; expected";
            CollectionAssert.AreEqual(new[] { error }, WithSource("int a", compiled.AddSeconds(1), compiled, error));
            CollectionAssert.AreEqual(new[] { error }, CompileErrorHelp.WithSource(new[] { error }, compiled).Split('\n'), "no such file");
        }

        [Test]
        public void CompileErrors_AreQuotedForTheFirstTenAndHintedOnceAtTheEnd()
        {
            var compiled = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var errors = Enumerable.Repeat(Script + "(1,1): error CS0246: The type or namespace name 'StringBuilder' could not be found", 12).ToArray();

            var lines = WithSource("StringBuilder text;", compiled, compiled, errors);

            Assert.AreEqual(12, lines.Count(line => line.StartsWith(Script)));
            Assert.AreEqual(10, lines.Count(line => line == "    StringBuilder text;"));
            Assert.AreEqual("Hint: System.Text.StringBuilder needs `using System.Text;`.", lines.Last());
            Assert.AreEqual(23, lines.Length);
        }

        [Test]
        public void GetCompilationErrors_QuotesTheSourceOfTheLastCompile()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var backup = messages.ToList();

            try
            {
                typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden).Invoke(null, new object[] { null });
                File.WriteAllText(Script, "class A { int count = ; }");
                File.SetLastWriteTimeUtc(Script, DateTime.UtcNow.AddMinutes(-1));
                messages.Add(new CompilerMessage
                {
                    message = Script + "(1,23): error CS1525: Invalid expression term ';'", file = Script, line = 1, type = CompilerMessageType.Error
                });

                StringAssert.Contains("term ';'\n    class A { int count = ; }", CompilationService.Instance.GetCompilationErrors());

                File.SetLastWriteTimeUtc(Script, DateTime.UtcNow.AddMinutes(1));
                Assert.That(CompilationService.Instance.GetCompilationErrors(), Does.Not.Contain("class A"));
            }
            finally
            {
                File.Delete(Script);
                messages.Clear();
                typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden).Invoke(null, new object[] { null });
                messages.AddRange(backup);
            }
        }

        // The source is made up; the path says which assembly it stands in for. Bootstrap references none of the others.
        private const string InBootstrap = "Packages/com.kitwright.unity.mcp/Editor/Bootstrap/NewtonsoftDependencyBootstrap.cs";
        private const string InTests = "Packages/com.kitwright.unity.mcp/Tests/Editor/CompilationServiceTests.cs";
        private const string AddToBootstrap = "which KitWright.Editor.Bootstrap does not reference: add \"KitWright.Editor\" to the references in " +
                                              "Packages/com.kitwright.unity.mcp/Editor/Bootstrap/KitWright.Editor.Bootstrap.asmdef.";

        [TestCase(InBootstrap, "using KitWright.Editor.Tools.Scripting;", "CS0246", "The type or namespace name 'KitWright' could not be found",
            "KitWright.Editor.Tools.Scripting is in KitWright.Editor, " + AddToBootstrap)]
        [TestCase(InBootstrap, "using KitWright.Editor.Tools.Scripting;", "CS0234",
            "The type or namespace name 'Editor' does not exist in the namespace 'KitWright'",
            "KitWright.Editor.Tools.Scripting is in KitWright.Editor, " + AddToBootstrap)]
        [TestCase(InBootstrap, "Scripting.IKitWrightCommand command;", "CS0234",
            "The type or namespace name 'Scripting' does not exist in the namespace 'KitWright.Editor.Tools'",
            "KitWright.Editor.Tools.Scripting is in KitWright.Editor, " + AddToBootstrap)]
        [TestCase(InBootstrap, "IKitWrightCommand command;", "CS0246", "The type or namespace name 'IKitWrightCommand' could not be found",
            "KitWright.Editor.Tools.Scripting.IKitWrightCommand is in KitWright.Editor, " + AddToBootstrap)]
        [TestCase(InTests, "IKitWrightCommand command;", "CS0246", "The type or namespace name 'IKitWrightCommand' could not be found",
            "KitWright.Editor.Tools.Scripting.IKitWrightCommand needs `using KitWright.Editor.Tools.Scripting;`.")]
        [TestCase(InTests, "StringBuilder text;", "CS0246", "The type or namespace name 'StringBuilder' could not be found",
            "System.Text.StringBuilder needs `using System.Text;`.")]
        [TestCase(InTests, "Regex.Match(a, b);", "CS0103", "The name 'Regex' does not exist in the current context",
            "System.Text.RegularExpressions.Regex needs `using System.Text.RegularExpressions;`.")]
        [TestCase(InTests, "StringBuilder text; \nusing System.Text;", "CS0246", "The type or namespace name 'StringBuilder' could not be found", null)]
        [TestCase(InTests, "NoSuchTypeAnywhere a;", "CS0246", "The type or namespace name 'NoSuchTypeAnywhere' could not be found", null)]
        [TestCase(InTests, "using No.Such.Namespace;", "CS0246", "The type or namespace name 'No' could not be found", null)]
        [TestCase(InTests, "int count = ;", "CS1525", "Invalid expression term ';'", null)]
        [TestCase(InTests, "using UnityEngine; t.position;", "CS1061", // as if renamed since the last compile that worked
            "'Transform' does not contain a definition for 'position' and no accessible extension method 'position'", null)]
        [TestCase(InTests, "new KwHiddenMembers().secret;", "CS1061",
            "'KwHiddenMembers' does not contain a definition for 'secret' and no accessible extension method 'secret'",
            "KwHiddenMembers.secret is not public in the last build that compiled.")]
        [TestCase(InTests, "new KwHiddenMembers().Reset();", "CS1061",
            "'KwHiddenMembers' does not contain a definition for 'Reset' and no accessible extension method 'Reset'",
            "KwHiddenMembers.Reset is not public in the last build that compiled.")]
        [TestCase(InTests, "a.b;", "CS1061", "'NoSuchTypeAnywhere' does not contain a definition for 'b' and no accessible extension method", null)]
        public void ProjectHint_SaysWhatAMissingNameNeeds(string file, string source, string code, string text, string expected)
        {
            Assert.AreEqual(expected, ProjectHint(file, source, code, text));
        }

        [Test]
        public void ProjectHint_ListsWhatATypeHasAndTheTypesANameMayMean()
        {
            StringAssert.IsMatch("^Transform has no postion\\. It has: .*\\bposition, ", ProjectHint(InTests, "using UnityEngine; t.postion;", "CS1061",
                "'Transform' does not contain a definition for 'postion' and no accessible extension method 'postion' accepting a first argument"));

            var ambiguous = ProjectHint(InTests, "Random value;", "CS0246", "The type or namespace name 'Random' could not be found");
            StringAssert.StartsWith("Random is ", ambiguous);
            StringAssert.Contains("System.Random", ambiguous);
            StringAssert.Contains("UnityEngine.Random", ambiguous);
            StringAssert.EndsWith("; write the one you mean in full.", ambiguous);
        }

        private static string ProjectHint(string file, string source, string code, string text) => CompileErrorHelp.ProjectHint(
            file, source, new ScriptCompilationError { code = code, text = text, line = 1, column = 1 },
            new Lazy<UnityEditor.Compilation.Assembly[]>(() => CompilationPipeline.GetAssemblies(AssembliesType.Editor)));

        [TestCase("Assembly-CSharp", null, "Game", "Assets/Game.asmdef",
            "which no assembly definition can reference: move it under one, or this script out of Assets/Game.asmdef.")]
        [TestCase("Assembly-CSharp-Editor", null, "Assembly-CSharp", null,
            "which Unity compiles after Assembly-CSharp, so Assembly-CSharp cannot use it.")]
        [TestCase("Plugin", null, "Game", "Assets/Game.asmdef", "a dll that Game does not reference.")]
        [TestCase("Tools", "Assets/Tools.asmdef", "Assembly-CSharp", null,
            "which Assembly-CSharp does not reference: see Auto Referenced and the platforms in Assets/Tools.asmdef.")]
        [TestCase("Tools", "Assets/Tools.asmdef", "Game", "Assets/Game.asmdef",
            "which Game does not reference: add \"Tools\" to the references in Assets/Game.asmdef.")]
        public void HowToReference_FitsBothAssemblies(string owner, string ownerAsmdef, string from, string fromAsmdef, string expected)
        {
            Assert.AreEqual(expected, CompileErrorHelp.HowToReference(owner, ownerAsmdef, from, fromAsmdef));
        }

        [Test]
        public void Warnings_SurviveTheDomainReloadThatFollowsACompile()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            var backup = messages.ToList();

            try
            {
                messages.Clear();
                messages.Add(new CompilerMessage
                {
                    message = "unused variable", file = "Assets/Fake.cs", line = 7, type = CompilerMessageType.Warning
                });
                finished.Invoke(null, new object[] { null });

                messages.Clear(); // what the reload does to the static list
                CompilationService.RestoreWarnings();

                StringAssert.Contains("unused variable (Assets/Fake.cs:7)",
                    CompilationService.Instance.GetCompilationErrors(includeWarnings: true));
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
                finished.Invoke(null, new object[] { null });
            }
        }

        [Test]
        public void SavedWarnings_AreReadOnceAndDroppedByTheNextCompile()
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var started = typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden);
            var backup = messages.ToList();
            string Errors() => CompilationService.Instance.GetCompilationErrors(includeWarnings: true);
            void Reload()
            {
                messages.Clear();
                messages.Add(new CompilerMessage { message = "kw old warning", type = CompilerMessageType.Warning });
                finished.Invoke(null, new object[] { null });
                messages.Clear();
                CompilationService.RestoreWarnings();
            }

            try
            {
                Reload();
                Errors();
                Assert.AreEqual(2, Errors().Split(new[] { "kw old warning" }, System.StringSplitOptions.None).Length, Errors());

                // A compile that starts before anyone asked: what was saved belongs to the old code.
                Reload();
                started.Invoke(null, new object[] { null });
                finished.Invoke(null, new object[] { null });
                StringAssert.DoesNotContain("kw old warning", Errors());
            }
            finally
            {
                messages.Clear();
                messages.AddRange(backup);
                finished.Invoke(null, new object[] { null });
            }
        }

        [UnityTest]
        public IEnumerator Recovery_RunsAtOnceWhenNothingCompilesAndOtherwiseOnceTheCompileEnds()
        {
            var runs = 0;
            CompilationService.IsCompilingOverride = false;
            MCPServerService.WaitForCompilationThen(() => runs++);
            Assert.AreEqual(1, runs, "a redelivered call reads the record right after the start");

            CompilationService.IsCompilingOverride = true;
            MCPServerService.WaitForCompilationThen(() => runs++);
            for (var i = 0; i < 3; i++)
                yield return null;
            Assert.AreEqual(1, runs);

            CompilationService.IsCompilingOverride = false;
            for (var i = 0; i < 5; i++)
                yield return null;
            Assert.AreEqual(2, runs);
        }

        // Blocking on a task that is still waiting would deadlock the editor thread it resumes on.
        private static string AnsweredAtOnce(Task<string> pending)
        {
            Assert.IsTrue(pending.IsCompleted, "get_compilation_errors waited although nothing asked it to.");
            return pending.Result;
        }

        // get_compilation_errors used to answer "try again" while compiling, and agents polled it
        // back to back until the compile ended. It waits now, which wait_seconds=0 turns back off.
        [TestCase(0)]
        [TestCase(-5)]
        public void GetCompilationErrors_WithoutAWaitAnswersTryAgainWhileCompiling(int waitSeconds)
        {
            CompilationService.IsCompilingOverride = true;

            var answer = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors(wait_seconds: waitSeconds));

            StringAssert.StartsWith("Currently compiling... Please wait and try again.", answer);
        }

        // The resolved flag says compiling while the raw one Unity waits on is already clear, which
        // is how a compile that ends mid-wait looks from here: the wait returns and the errors follow.
        [Test]
        public void GetCompilationErrors_AnswersWithTheErrorsOnceTheCompileIsOver()
        {
            CompilationService.IsCompilingOverride = true;

            var answer = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors());

            Assert.That(answer, Does.Not.Contain("Currently compiling"));
        }

        [Test]
        public void GetCompilationErrors_AnswersAtOnceWhenNothingIsCompiling()
        {
            CompilationService.IsCompilingOverride = false;

            var answer = AnsweredAtOnce(CompilationFunctions.GetCompilationErrors(wait_seconds: 30));

            Assert.That(answer, Does.Not.Contain("Currently compiling"));
        }

        // The four gates below only change behaviour while compiling, which no test can reach for
        // real, so each one is driven through CompilationService.IsCompilingOverride.
        [Test]
        public void PostReloadRestart_WaitsWhileCompiling()
        {
            CompilationService.IsCompilingOverride = true;
            Assert.IsTrue(MCPServerDomainReloadHandler.ShouldWaitForCompilationBeforeRestart(),
                "Restarting mid-compile binds the port right before the next domain reload orphans it.");

            CompilationService.IsCompilingOverride = false;
            Assert.IsFalse(MCPServerDomainReloadHandler.ShouldWaitForCompilationBeforeRestart());
        }

        [Test]
        public void PostReloadRestart_GivesUpAfterFiveMinutesOfTryingNotOfSleeping()
        {
            DateTime windowStart = default, lastFailure = default;
            var first = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            bool Closed(double began, double ended) =>
                MCPServerDomainReloadHandler.RetryWindowClosed(first.AddSeconds(began), first.AddSeconds(ended), ref windowStart, ref lastFailure);

            for (var second = 0; second < 300; second += 10)
                Assert.IsFalse(Closed(second, second));
            Assert.IsTrue(Closed(300, 300));

            Assert.IsFalse(Closed(28800, 28800), "A machine that slept has not been trying all that time.");
            Assert.IsFalse(Closed(28800, 28920));
            Assert.IsFalse(Closed(28920, 29040));
            Assert.IsTrue(Closed(29040, 29160), "A start that takes two minutes to fail is trying all that time.");
        }

        [Test]
        public void PendingCompletion_IsDeferredWhileCompiling()
        {
            CompilationService.IsCompilingOverride = true;
            Assert.IsTrue(DomainReloadHandler.ShouldDeferPendingCompletion(),
                "Returning to the previous state mid-compile loses the pending function on the reload.");

            CompilationService.IsCompilingOverride = false;
            Assert.IsFalse(DomainReloadHandler.ShouldDeferPendingCompletion());
        }

        [Test]
        public void ExternalSyncRecovery_WaitsWhileCompiling()
        {
            CompilationService.IsCompilingOverride = true;
            Assert.IsTrue(ExternalSyncRecoveryTracker.ShouldWaitForCompilation(),
                "The compile outcome is not known yet, so recovery info must not be written early.");

            CompilationService.IsCompilingOverride = false;
            Assert.IsFalse(ExternalSyncRecoveryTracker.ShouldWaitForCompilation());
        }

        // A waiter enters while the raw flag is already true and holds whatever source is current,
        // which can be a tick or two before compilationStarted fires. Only the source live when
        // compilationFinished fires is completed, so replacing it there strands that waiter on a
        // compile that in fact finished.
        [Test]
        public void CompilationStarted_KeepsTheSourceAWaiterIsAlreadyHolding()
        {
            var field = typeof(CompilationService).GetField("_compilationFinishedTcs",
                BindingFlags.NonPublic | BindingFlags.Static);
            var started = typeof(CompilationService).GetMethod("HandleCompilationStarted",
                BindingFlags.NonPublic | BindingFlags.Static);
            var finished = typeof(CompilationService).GetMethod("HandleCompilationFinished",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(field, "_compilationFinishedTcs was renamed; update this test.");
            Assert.IsNotNull(started, "HandleCompilationStarted was renamed; update this test.");
            Assert.IsNotNull(finished, "HandleCompilationFinished was renamed; update this test.");

            var backup = field.GetValue(null);
            try
            {
                var held = new TaskCompletionSource<bool>();
                field.SetValue(null, held);

                started.Invoke(null, new object[] { null });
                Assert.AreSame(held, field.GetValue(null));

                finished.Invoke(null, new object[] { null });
                Assert.IsTrue(held.Task.IsCompletedSuccessfully, "The waiter would have timed out instead.");

                // A source nobody is waiting on any more is stale, so the next compile does get a fresh one.
                started.Invoke(null, new object[] { null });
                Assert.AreNotSame(held, field.GetValue(null));
                finished.Invoke(null, new object[] { null });
            }
            finally
            {
                field.SetValue(null, backup);
            }
        }
    }
}
