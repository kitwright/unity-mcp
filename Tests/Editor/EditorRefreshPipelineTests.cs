// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using KitWright.Editor.State;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class EditorRefreshPipelineTests
    {
        // These watch the full check work, which the gate would answer for.
        [SetUp]
        public void ForgetThatNothingChanged() => UnchangedGate.Close();

        [Test]
        public void AnalyzeScriptChangeState_SourceNewerThanAssembly_IsPending()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var source = Path.Combine(temp, "Example.cs");
                File.WriteAllText(output, "compiled");
                File.WriteAllText(source, "class Example {}");
                File.SetLastWriteTimeUtc(output, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(source, new DateTime(2026, 1, 1, 0, 0, 5, DateTimeKind.Utc));

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, new[] { source }) },
                    Array.Empty<string>(),
                    TimeSpan.FromSeconds(1));

                Assert.IsTrue(state.HasPendingScriptChanges);
                Assert.AreEqual(1, state.OutOfDateSourceCount);
                Assert.AreEqual(0, state.UnknownProjectScriptCount);
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        // Unity finds nothing to build for such a script and leaves the assembly's file alone, so by the time alone it was
        // pending for good: every call that compiles first compiled and reloaded, and one sent in again after the reload never ended.
        [Test]
        public void AnalyzeScriptChangeState_ScriptSavedAgainWithTheTextItWasCompiledFrom_IsNotPending()
        {
            var temp = CreateTempDirectory();
            try
            {
                const string compiled = "class Example {}";
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var source = Path.Combine(temp, "Example.cs");
                var built = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.WriteAllText(output, "compiled");
                File.SetLastWriteTimeUtc(output, built);
                File.WriteAllText(source, compiled);
                WritePdb(output, source);

                ScriptChangeState AfterSaving(string text, int seconds, Dictionary<string, DateTime> beeOutputTimes = null)
                {
                    File.WriteAllText(source, text);
                    File.SetLastWriteTimeUtc(source, built.AddSeconds(seconds));
                    return EditorRefreshPipeline.AnalyzeScriptChangeState(
                        new[] { new ScriptCompilationArtifact(output, new[] { source }) },
                        Array.Empty<string>(), TimeSpan.FromSeconds(1), beeOutputTimes);
                }

                Assert.IsFalse(AfterSaving(compiled, 5).HasPendingScriptChanges, "saved again as it was");
                Assert.AreEqual(1, AfterSaving("class Example { int edited; }", 10).OutOfDateSourceCount, "a real edit");
                Assert.IsFalse(AfterSaving(compiled, 15).HasPendingScriptChanges, "the edit undone");
                Assert.IsFalse(AfterSaving(compiled, 60 * 60 * 24 * 365 * 50).HasPendingScriptChanges, "a file dated in the future");

                var newerBuild = new Dictionary<string, DateTime> { ["Assembly-CSharp.dll"] = built.AddSeconds(16) };
                Assert.AreEqual(1, AfterSaving(compiled, 20, newerBuild).OutOfDateSourceCount,
                    "a newer build lies in Library/Bee, so this pdb does not say what was compiled last");

                File.Delete(Path.ChangeExtension(output, ".pdb"));
                Assert.AreEqual(1, AfterSaving(compiled, 25).OutOfDateSourceCount, "without a pdb the time decides");
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_ScriptSavedWhileUnityCompiled_IsPendingThoughOlderThanTheAssembly()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var source = Path.Combine(temp, "Example.cs");
                var started = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.WriteAllText(output, "compiled");
                File.SetLastWriteTimeUtc(output, started.AddSeconds(10));
                File.WriteAllText(source, "class Example {}");
                WritePdb(output, source);

                int PendingWith(string text, int seconds)
                {
                    File.WriteAllText(source, text);
                    File.SetLastWriteTimeUtc(source, started.AddSeconds(seconds));
                    return EditorRefreshPipeline.AnalyzeScriptChangeState(
                        new[] { new ScriptCompilationArtifact(output, new[] { source }) },
                        Array.Empty<string>(), TimeSpan.FromSeconds(1), compiledUtc: started).OutOfDateSourceCount;
                }

                Assert.AreEqual(0, PendingWith("class Example {}", 5), "the compiler read this text");
                Assert.AreEqual(1, PendingWith("class Example { int late; }", 6));
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_ScriptUnityNeverImported_IsPendingWhateverItsTime()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var added = Path.Combine(temp, "Added.cs");
                var built = new DateTime(2026, 1, 1, 0, 0, 10, DateTimeKind.Utc);
                File.WriteAllText(output, "compiled");
                File.WriteAllText(added, "class Added {}");
                File.SetLastWriteTimeUtc(output, built);
                File.SetLastWriteTimeUtc(added, built.AddSeconds(-5));

                ScriptChangeState Unknown(bool unseen) => EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, Array.Empty<string>()) },
                    new[] { added }, TimeSpan.FromSeconds(1), isUnseen: _ => unseen);

                Assert.AreEqual(1, Unknown(unseen: true).UnknownProjectScriptCount);
                Assert.AreEqual(0, Unknown(unseen: false).UnknownProjectScriptCount, "one Unity imported and left out belongs to no assembly");

                File.SetLastWriteTimeUtc(added, built.AddSeconds(5));
                Assert.IsTrue(Unknown(unseen: true).HasUnseenScript);
                Assert.IsFalse(Unknown(unseen: false).HasUnseenScript, "no compile takes it in, so none may be asked for because of it");
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_AnUndoneEditIsPendingWhileItsPatchStillRuns()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var source = Path.Combine(temp, "Example.cs");
                var built = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.WriteAllText(output, "compiled");
                File.SetLastWriteTimeUtc(output, built);
                File.WriteAllText(source, "class Example {}");
                File.SetLastWriteTimeUtc(source, built.AddSeconds(5));
                WritePdb(output, source);

                int Pending(bool patched) => EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, new[] { source }) }, Array.Empty<string>(), TimeSpan.FromSeconds(1),
                    isPatched: (path, since) =>
                    {
                        StringAssert.EndsWith("/Example.cs", path);
                        Assert.AreEqual(built, since);
                        return patched;
                    }).OutOfDateSourceCount;

                Assert.AreEqual(1, Pending(patched: true));
                Assert.AreEqual(0, Pending(patched: false));
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_ScriptWrittenBeforeTheLastGoodCompile_IsNotPending()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var read = Path.Combine(temp, "Read.cs");
                var savedSince = Path.Combine(temp, "SavedSince.cs");
                var built = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                foreach (var file in new[] { output, read, savedSince })
                    File.WriteAllText(file, "enum E { }");
                File.SetLastWriteTimeUtc(output, built);
                File.SetLastWriteTimeUtc(read, built.AddSeconds(10));
                File.SetLastWriteTimeUtc(savedSince, built.AddSeconds(30));

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, new[] { read, savedSince }) },
                    Array.Empty<string>(), TimeSpan.FromSeconds(1), compiledUtc: built.AddSeconds(20));

                Assert.AreEqual(1, state.OutOfDateSourceCount,
                    "The compile at 20 s read the first script and left the assembly as it was; the second came after it.");
                StringAssert.EndsWith("SavedSince.cs", state.OutOfDateSourceExamples[0]);
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void ReadSourceHashes_FindsTheSourcesUnityCompiled()
        {
            var assembly = CompilationPipeline.GetAssemblies(AssembliesType.Editor).First(a => a.name == "KitWright.Editor");
            var hashes = EditorRefreshPipeline.ReadSourceHashes(Path.ChangeExtension(assembly.outputPath, ".pdb"));
            int found;
            using (var sha = SHA256.Create())
                found = assembly.sourceFiles.Count(source =>
                    hashes.Contains(Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(source)))));

            TestContext.WriteLine($"{found} of {assembly.sourceFiles.Length} sources are in the pdb");
            // Not all: some edited since the compile, and older compilers leave out a file without a method.
            Assert.Greater(found, assembly.sourceFiles.Length / 2);
        }

        [Test]
        public void RefreshAndRequestCompilation_StopsForACallThatHasHadItsCompiles()
        {
            var key = "kw-compiles-session|" + Guid.NewGuid().ToString("N");
            for (var i = 0; i < DomainReloadHandler.MaxCompilesPerCall; i++)
                Assert.IsTrue(DomainReloadHandler.MayCompileAgain(key));

            WithAPendingScript(script =>
            {
                Task<EditorRefreshResult> refresh;
                using (RequestCancellation.Enter(default, key))
                    refresh = EditorRefreshPipeline.RefreshAndRequestCompilationAsync(forceUpdate: false, compileOverPatches: true);

                Assert.IsTrue(refresh.IsCompleted, "It asks for no compile, so there is nothing to wait for.");
                Assert.IsFalse(refresh.Result.PrimaryRefreshInvoked, "Importing the script would start the compile just the same.");
                Assert.IsFalse(refresh.Result.ScriptChangesStillPending);
                StringAssert.Contains(Path.GetFileName(script), refresh.Result.WrittenOnLoad);
            });
        }

        [Test]
        public void MayCompileAgain_CountsEachCallByItself()
        {
            var key = "kw-compiles-session|" + Guid.NewGuid().ToString("N");
            for (var i = 0; i < DomainReloadHandler.MaxCompilesPerCall; i++)
                Assert.IsTrue(DomainReloadHandler.MayCompileAgain(key));
            Assert.IsFalse(DomainReloadHandler.MayCompileAgain(key));

            Assert.IsTrue(DomainReloadHandler.MayCompileAgain(key + "0"), "another call");
            for (var i = 0; i <= DomainReloadHandler.MaxCompilesPerCall; i++)
                Assert.IsTrue(DomainReloadHandler.MayCompileAgain(null), "a call without a key is never sent in again as itself");
        }

        [Test]
        public async Task CallsThatHaveHadTheirCompiles_RunAndNameTheScript()
        {
            if (Interop.KitWrightEngine.IsEnabled)
                Assert.Ignore("The KitWright patch engine skips the import on purpose: it patches the saved edit itself.");

            var key = "kw-compiles-session|" + Guid.NewGuid().ToString("N");
            for (var i = 0; i < DomainReloadHandler.MaxCompilesPerCall; i++)
                DomainReloadHandler.MayCompileAgain(key);

            Task<object> snippet = null;
            Task<string> wait = null;
            var name = string.Empty;
            WithAPendingScript(script =>
            {
                name = Path.GetFileName(script);
                using (RequestCancellation.Enter(default, key))
                {
                    snippet = ScriptExecutionFunctions.ExecuteCode("return 40 + 2;");
                    wait = CompilationFunctions.WaitForCompilation();
                }
            });

            var answer = JsonConvert.SerializeObject(await snippet);
            StringAssert.Contains("42", answer);
            StringAssert.Contains(name, answer, "stale_code names the script this ran without");
            var waited = await wait;
            StringAssert.StartsWith("Compilation complete", waited);
            StringAssert.Contains(name, waited);
        }

        [Test]
        public void ScriptsOfAFailedCompile_ArePendingOnlyForACallThatAsksForACompile()
        {
            WithAPendingScript(script => AfterAFailedCompileOf(script, () =>
            {
                int Pending(bool failedArePending) => EditorRefreshPipeline.CaptureScriptChangeState(
                    scanForUnknownProjectScripts: false, failedArePending: failedArePending).OutOfDateSourceCount;

                Assert.AreEqual(1, Pending(failedArePending: true));
                Assert.AreEqual(0, Pending(failedArePending: false), "its errors are known");

                File.SetLastWriteTimeUtc(script, DateTime.UtcNow.AddMinutes(1));
                Assert.AreEqual(1, Pending(failedArePending: false), "edited since");
            }));
        }

        [Test]
        public async Task GetCompilationErrors_CallsThemOutOfDateOnlyAfterAnEdit()
        {
            string Resource() => new EditorContextBuilder(CompilationService.Instance, null).GetCompileErrorContext();
            Task<string> known = null;
            Task<string> edited = null;
            string knownResource = null, editedResource = null;
            WithAPendingScript(script => AfterAFailedCompileOf(script, () =>
            {
                known = CompilationFunctions.GetCompilationErrors(wait_seconds: 0);
                knownResource = Resource();
                File.SetLastWriteTimeUtc(script, DateTime.UtcNow.AddMinutes(1));
                edited = CompilationFunctions.GetCompilationErrors(wait_seconds: 0);
                editedResource = Resource();
            }));

            const string outOfDate = "Warning: 1 script file(s) on disk are newer than the last compilation";
            StringAssert.StartsWith("Compilation issues (1 total):", await known);
            StringAssert.StartsWith(outOfDate, await edited);
            StringAssert.Contains("CS0103", await edited);
            StringAssert.DoesNotContain(outOfDate, knownResource);
            StringAssert.Contains("CS0103", knownResource);
            StringAssert.Contains(outOfDate, editedResource);
            StringAssert.Contains("CS0103", editedResource);
        }

        [Test]
        public void CompileErrorResource_DoesNotCallAnUncompiledScriptClean()
        {
            WithAPendingScript(script =>
            {
                var report = new EditorContextBuilder(CompilationService.Instance, null).GetCompileErrorContext();
                StringAssert.StartsWith("Warning: 1 script file(s) on disk are newer than the last compilation", report);
            });
        }

        [Test]
        public void RefreshBeforeASnippet_DoesNotCompileAFailedScriptAgain()
        {
            if (Interop.KitWrightEngine.IsEnabled)
                Assert.Ignore("The KitWright patch engine skips the import on purpose: it patches the saved edit itself.");

            AssetDatabase.Refresh();
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                Assert.Ignore("The project itself had something to compile, so this cannot tell.");

            WithAPendingScript(script => AfterAFailedCompileOf(script, () =>
            {
                var ready = EditorRefreshPipeline.RefreshAndWaitForReadyAsync(TimeSpan.FromSeconds(1));
                Assert.IsTrue(ready.IsCompleted, "It asks for no compile, so there is nothing to wait for.");
                Assert.IsNull(ready.Result);
            }));
        }

        private static void AfterAFailedCompileOf(string script, Action body)
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var messages = (List<CompilerMessage>)typeof(CompilationService).GetField("LatestMessages", hidden).GetValue(null);
            var backup = messages.ToList();
            var goodCompile = SessionState.GetString(CompilationService.GoodCompileKey, string.Empty);

            void Compile(params CompilerMessage[] found)
            {
                typeof(CompilationService).GetMethod("HandleCompilationStarted", hidden).Invoke(null, new object[] { null });
                messages.AddRange(found);
                UnchangedGate.Moved(); // the events a real compile raises
                typeof(CompilationService).GetMethod("HandleCompilationFinished", hidden).Invoke(null, new object[] { null });
            }

            try
            {
                SessionState.EraseString(CompilationService.GoodCompileKey);
                File.SetLastWriteTimeUtc(script, DateTime.UtcNow.AddMinutes(-1));
                Compile(new CompilerMessage
                {
                    message = "error CS0103: The name 'Missing' does not exist", file = "Assets/Fake.cs", line = 1, type = CompilerMessageType.Error
                });
                body();
            }
            finally
            {
                Compile(backup.ToArray());
                SessionState.SetString(CompilationService.GoodCompileKey, goodCompile);
            }
        }

        // Stands in for the project's assemblies, so that nothing real is written or compiled.
        private static void WithAPendingScript(Action<string> body)
        {
            var cache = AssemblyProjectionCache();
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "KwWrittenOnLoad.dll");
                var script = Path.Combine(temp, "KwWrittenOnLoad.cs");
                File.WriteAllText(output, "compiled");
                File.SetLastWriteTimeUtc(output, DateTime.UtcNow.AddMinutes(-5));
                File.WriteAllText(script, "class KwWrittenOnLoad {}");

                EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
                cache.SetValue(null, new[] { new ScriptCompilationArtifact(output, new[] { script }) });
                UnchangedGate.Moved(); // and the event that comes with another projection
                body(script);
            }
            finally
            {
                cache.SetValue(null, null);
                DeleteTempDirectory(temp);
            }
        }

        // What matters of a real one: the SHA-256 of a source behind its length, somewhere among other bytes.
        private static void WritePdb(string output, string source)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(File.ReadAllBytes(source));
                File.WriteAllBytes(Path.ChangeExtension(output, ".pdb"),
                    new byte[] { 66, 83, 74, 66, 32, 1 }.Concat(new byte[] { 32 }).Concat(hash).Concat(new byte[] { 0, 32 }).ToArray());
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_UnknownProjectScriptNewerThanAssembly_IsPending()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var knownSource = Path.Combine(temp, "Known.cs");
                var newSource = Path.Combine(temp, "NewBehaviour.cs");
                File.WriteAllText(output, "compiled");
                File.WriteAllText(knownSource, "class Known {}");
                File.WriteAllText(newSource, "class NewBehaviour {}");
                File.SetLastWriteTimeUtc(output, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(knownSource, new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(newSource, new DateTime(2026, 1, 1, 0, 0, 5, DateTimeKind.Utc));

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, new[] { knownSource }) },
                    new[] { knownSource, newSource },
                    TimeSpan.FromSeconds(1));

                Assert.IsTrue(state.HasPendingScriptChanges);
                Assert.AreEqual(0, state.OutOfDateSourceCount);
                Assert.AreEqual(1, state.UnknownProjectScriptCount);
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        // The write times are read on several threads; each must stay with its own source.
        [Test]
        public void AnalyzeScriptChangeState_ManySources_ReportsTheNewerOnesInSourceOrder()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                File.WriteAllText(output, "compiled");
                File.SetLastWriteTimeUtc(output, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                var sources = Enumerable.Range(0, 300).Select(i => Path.Combine(temp, "S" + i + ".cs")).ToArray();
                for (var i = 0; i < sources.Length; i++)
                {
                    File.WriteAllText(sources[i], "");
                    File.SetLastWriteTimeUtc(sources[i], new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i % 100 == 7 ? i : -5));
                }

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, sources) }, null, TimeSpan.FromSeconds(1));

                Assert.AreEqual(3, state.OutOfDateSourceCount);
                CollectionAssert.AreEqual(
                    new[] { "S7.cs", "S107.cs", "S207.cs" }, state.OutOfDateSourceExamples.Select(Path.GetFileName).ToArray());
                Assert.AreEqual(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(207), state.NewestChangeUtc);
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [TestCase("C:/p/Assets/A.cs", false)]
        [TestCase("C:/p/Assets/Odd~name/A~.cs", false)]
        [TestCase("C:/p/Assets/A~", false)]
        [TestCase("C:/p/Assets/Samples~/A.cs", true)]
        [TestCase("C:/p/Assets/.hidden/A.cs", true)]
        [TestCase("C:/p/Assets/.A.cs", true)]
        [TestCase("C:/.p/Assets/A.cs", true)]
        public void IsUnityIgnoredScriptPath_HiddenNamesAndTildeFolders(string path, bool ignored) =>
            Assert.AreEqual(ignored, EditorRefreshPipeline.IsUnityIgnoredScriptPath(path));

        [Test]
        public void AnalyzeScriptChangeState_UpToDateSources_AreNotPending()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var source = Path.Combine(temp, "Example.cs");
                var oldUnknownSource = Path.Combine(temp, "IgnoredOldScript.cs");
                File.WriteAllText(output, "compiled");
                File.WriteAllText(source, "class Example {}");
                File.WriteAllText(oldUnknownSource, "class IgnoredOldScript {}");
                File.SetLastWriteTimeUtc(output, new DateTime(2026, 1, 1, 0, 0, 5, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(source, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(oldUnknownSource, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, new[] { source }) },
                    new[] { source, oldUnknownSource },
                    TimeSpan.FromSeconds(1));

                Assert.IsFalse(state.HasPendingScriptChanges);
                Assert.AreEqual(0, state.OutOfDateSourceCount);
                Assert.AreEqual(0, state.UnknownProjectScriptCount);
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_ResolvedOutputNewerThanSource_IsNotPending()
        {
            var temp = CreateTempDirectory();
            try
            {
                var staleOutput = Path.Combine(temp, "ScriptAssemblies", "KitWright.Editor.dll");
                var source = Path.Combine(temp, "MCPServerService.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(staleOutput));
                File.WriteAllText(staleOutput, "old compiled copy");
                File.WriteAllText(source, "class MCPServerService {}");
                File.SetLastWriteTimeUtc(staleOutput, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(source, new DateTime(2026, 1, 1, 0, 0, 5, DateTimeKind.Utc));

                var resolvedOutputTime = new DateTime(2026, 1, 1, 0, 0, 10, DateTimeKind.Utc);
                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(staleOutput, new[] { source }, resolvedOutputTime) },
                    Array.Empty<string>(),
                    TimeSpan.FromSeconds(1));

                Assert.IsFalse(state.HasPendingScriptChanges);
                Assert.AreEqual(0, state.OutOfDateSourceCount);
                Assert.AreEqual(0, state.UnknownProjectScriptCount);
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_PackageCacheSourceNewerThanAssembly_IsNotPending()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Zego.Advertisement.Max.dll");
                var source = Path.Combine(temp, "Library", "PackageCache", "com.vendor.sdk@abc123", "SdkVersion.generated.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(source));
                File.WriteAllText(output, "compiled");
                File.WriteAllText(source, "class SdkVersion {}");
                File.SetLastWriteTimeUtc(output, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(source, new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc));

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, new[] { source }) },
                    Array.Empty<string>(),
                    TimeSpan.FromSeconds(1));

                Assert.IsFalse(state.HasPendingScriptChanges,
                    "A regenerated PackageCache source must not force a recompile, or every refresh escalates and regenerates it again.");
                Assert.AreEqual(0, state.OutOfDateSourceCount);
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void AnalyzeScriptChangeState_MissingSource_IsNotPendingWhetherOrNotItsAssemblyExists()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var neverBuilt = Path.Combine(temp, "Never-Built.dll");
                var deleted = Path.Combine(temp, "Deleted.cs");
                var unbuilt = Path.Combine(temp, "Unbuilt.cs");
                File.WriteAllText(output, "compiled");
                File.WriteAllText(unbuilt, "class Unbuilt {}");

                var state = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[]
                    {
                        new ScriptCompilationArtifact(output, new[] { deleted }),
                        new ScriptCompilationArtifact(neverBuilt, new[] { deleted, unbuilt })
                    },
                    Array.Empty<string>(),
                    TimeSpan.FromSeconds(1));

                Assert.AreEqual(1, state.OutOfDateSourceCount,
                    "A deleted source waits on no compile, built assembly or not; an existing source with no assembly does.");
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [Test]
        public void RefreshAndRequestCompilation_NothingStale_SkipsCompileStartDetection()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                Assert.Ignore("Editor is busy, so compile-start detection short-circuits regardless.");

            if (EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false).HasPendingScriptChanges)
                Assert.Ignore("Project has genuinely stale scripts, so waiting for a compile start is correct here.");

            var task = EditorRefreshPipeline.RefreshAndRequestCompilationAsync(forceUpdate: false);

            Assert.IsTrue(task.IsCompleted,
                "With nothing stale and an idle editor there is no compilation to wait for, so the refresh must not burn the detection timeout.");
            Assert.IsFalse(task.Result.ScriptChangesStillPending);
        }

        [Test]
        public void RefreshAndRequestCompilation_NotPlaying_StillInvokesTheImport()
        {
            if (Interop.KitWrightEngine.IsEnabled)
                Assert.Ignore("The KitWright patch engine skips the import on purpose: it patches the saved edit itself.");

            var task = EditorRefreshPipeline.RefreshAndRequestCompilationAsync(forceUpdate: false);
            if (!task.IsCompleted)
                Assert.Ignore("A compile or import started, so the result is not readable without blocking the editor thread.");

            Assert.IsFalse(task.Result.PlayModeActive, "An EditMode test never runs in Play Mode.");
            Assert.IsTrue(task.Result.PrimaryRefreshInvoked,
                "The Play Mode guard around AssetDatabase.Refresh must not block the import outside Play Mode.");
        }

        [Test]
        public void AnnotatePendingScriptChanges_AnnouncesStaleSourcesAndPointsAtRequestRecompile()
        {
            var temp = CreateTempDirectory();
            try
            {
                var output = Path.Combine(temp, "Assembly-CSharp.dll");
                var source = Path.Combine(temp, "Example.cs");
                File.WriteAllText(output, "compiled");
                File.WriteAllText(source, "class Example {}");
                File.SetLastWriteTimeUtc(output, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(source, new DateTime(2026, 1, 1, 0, 0, 5, DateTimeKind.Utc));

                var pending = EditorRefreshPipeline.AnalyzeScriptChangeState(
                    new[] { new ScriptCompilationArtifact(output, new[] { source }) },
                    Array.Empty<string>(),
                    TimeSpan.FromSeconds(1));

                var annotated = EditorRefreshPipeline.AnnotatePendingScriptChanges(
                    pending, "No compilation errors detected.");
                StringAssert.Contains("1 script file(s)", annotated);
                StringAssert.Contains("request_recompile", annotated);
                StringAssert.Contains("No compilation errors detected.", annotated);

                Assert.AreEqual(
                    "No compilation errors detected.",
                    EditorRefreshPipeline.AnnotatePendingScriptChanges(
                        new ScriptChangeState(), "No compilation errors detected."));
            }
            finally
            {
                DeleteTempDirectory(temp);
            }
        }

        [UnityTest]
        public IEnumerator RefreshAndRequestCompilation_WhilePlaying_LeavesTheImportAlone()
        {
            yield return new EnterPlayMode();

            var task = EditorRefreshPipeline.RefreshAndRequestCompilationAsync(
                forceUpdate: false, verifyScriptChanges: false);

            // In Play Mode the pipeline answers without awaiting anything, so a task still running
            // after two seconds of frames means it took a path this test cannot read.
            for (var frame = 0; frame < 120 && !task.IsCompleted; frame++)
                yield return null;

            Assert.IsTrue(task.IsCompleted, "The Play Mode path returns without awaiting an import.");
            Assert.IsTrue(task.Result.PlayModeActive);
            Assert.IsFalse(task.Result.PrimaryRefreshInvoked,
                "An import mid-play can reload the domain and wipe the state the caller is playing to observe.");
            Assert.IsNull(task.Result.PrimaryRefreshError,
                "A skipped import is not a failed one, so nothing should be reported as an error.");

            yield return new ExitPlayMode();
        }

        [Test]
        public void CaptureScriptChangeState_ReusesTheBeeScanItAlreadyDid()
        {
            var cache = typeof(EditorRefreshPipeline).GetField(
                "s_beeOutputTimes", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(cache, "The Bee scan cache is what keeps one refresh from scanning five times.");

            cache.SetValue(null, null);
            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            var firstScan = cache.GetValue(null);
            Assert.NotNull(firstScan, "The first capture has to fill the cache, or there is nothing to reuse.");

            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            Assert.AreSame(firstScan, cache.GetValue(null),
                "A second capture must reuse the scan: only a compile can change those timestamps, and " +
                "Library/Bee/artifacts is walked recursively.");
        }

        [Test]
        public void CaptureScriptChangeState_ReusesTheAssemblyProjectionItAlreadyBuilt()
        {
            var cache = AssemblyProjectionCache();

            cache.SetValue(null, null);
            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            var first = cache.GetValue(null);
            Assert.NotNull(first, "The first capture has to fill the cache, or there is nothing to reuse.");

            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            Assert.AreSame(first, cache.GetValue(null),
                "A second capture must reuse the projection: GetAssemblies plus normalizing every source path " +
                "is paid on each get_compilation_errors and each execute_code refresh otherwise.");
        }

        // A script imported while its compile is deferred changes the source list with no compile
        // event, so a projection that outlived the import would drop the stale-scripts warning.
        [Test]
        public void AssemblyProjection_IsDroppedByACompileOrAnImportThatCanChangeTheSourceList()
        {
            var cache = AssemblyProjectionCache();
            var onCompilation = typeof(EditorRefreshPipeline).GetMethod(
                "InvalidateOnCompilation", BindingFlags.NonPublic | BindingFlags.Static);
            var onImport = typeof(EditorRefreshPipeline)
                .GetNestedType("ImportInvalidator", BindingFlags.NonPublic)?
                .GetMethod("OnPostprocessAllAssets", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(onCompilation, "InvalidateOnCompilation was renamed; update this test.");
            Assert.NotNull(onImport, "ImportInvalidator.OnPostprocessAllAssets was renamed; update this test.");

            AssertDropsTheProjection(cache, "a compile", () => onCompilation.Invoke(null, new object[] { null }));

            var none = Array.Empty<string>();
            Action Import(int slot, string path) => () =>
            {
                var paths = new object[] { none, none, none, none };
                paths[slot] = new[] { path };
                onImport.Invoke(null, paths);
            };

            for (var slot = 0; slot < 4; slot++)
                AssertDropsTheProjection(cache, "a script in array " + slot, Import(slot, "Assets/A/B.cs"));
            foreach (var path in new[]
                     {
                         "Assets/A/B.asmdef", "Assets/A/B.asmref", "Assets/csc.rsp", "Assets/A/B.dll",
                         "Packages/com.a.b/package.json", "Assets/A", "Assets/A/My.Folder"
                     })
                AssertDropsTheProjection(cache, path, Import(0, path));

            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            var kept = cache.GetValue(null);
            foreach (var path in new[] { "Assets/A/B.mat", "Assets/A/B.PREFAB", "Assets/A/B.unity", "Assets/A/B.asset", "Assets/A/B.png" })
                for (var slot = 0; slot < 4; slot++)
                    Import(slot, path)();
            Assert.AreSame(kept, cache.GetValue(null), "An asset that is no part of a script assembly must keep the projection.");
        }

        private static void AssertDropsTheProjection(FieldInfo cache, string trigger, Action fire)
        {
            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            var before = cache.GetValue(null);
            Assert.NotNull(before, "A capture has to fill the cache before there is anything to drop.");

            fire();
            Assert.IsNull(cache.GetValue(null), $"{trigger} must drop the cached projection.");
            UnchangedGate.Close();

            EditorRefreshPipeline.CaptureScriptChangeState(scanForUnknownProjectScripts: false);
            Assert.AreNotSame(before, cache.GetValue(null), $"The capture after {trigger} must rebuild it.");
        }

        private static FieldInfo AssemblyProjectionCache()
        {
            var cache = typeof(EditorRefreshPipeline).GetField(
                "s_assemblyProjection", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(cache, "s_assemblyProjection was renamed; update this test.");
            return cache;
        }

        private static string CreateTempDirectory()
        {
            var path = Path.Combine(Path.GetTempPath(), "KitWrightEditorRefreshTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteTempDirectory(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
    }
}
