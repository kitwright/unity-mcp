// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace KitWright.PatchServer.Tests
{
    internal static class PatchServerTests
    {
        private static int Main(string[] args)
        {
            // Stands in for the Editor the served test watches: the server leaves when it is gone.
            if (args.Length > 0) { Thread.Sleep(Timeout.Infinite); return 0; }
            var failed = 0;
            foreach (var test in new Action[]
                     {
                         PruneKeepsWhatIsStillNeeded, PruneDropsAPatchTakenBack, QuietWaitLastsAsLongAsEventsKeepComing,
                         QuietWaitGivesUpOnEndlessEvents, WhatWasBuiltFromHalfASaveIsNotSent, ASaveThatGoesOnAfterTheReadHoldsTheOutcome, ASaveSeenWhileTheLoopIsElsewhereReadsBusy, EveryOutcomeSaysWhatItReadOfItsFiles, ReferrersIsSafeAcrossThreads, OnlyMembersOtherAssembliesUseCountAsUsed, InlinedCallersAreReachedUnlessAnotherAssemblyUsesThem, AFieldInitializerReachesTheCodeThatMakesADerivedObject, AnEarlierPatchKeepsItsInlinedCopy, ADirectCallOfAVirtualMethodIsReached,
                         TheReadersOfAReadonlyStaticAreCompiledAgain, AWholeStaticConstructorIsNamedByItsCode, WhatBurstCodeCallsCountsAsBurstCode, NewTypeMayNameAnEditedTypeInItsDebugInfo,
                         ALambdaAddedInFrontLeavesTheOthersTheirCode, VersionsOnlyAnotherAssemblyRunsAreDetoured, VersionsOnlyTheEditUsesAreDetoured, StaticInitializersKeepTheState, WhatAPatchCannotCarryIsReported, AMethodThatHasOrGetsNoBodyIsRefused, ANewNativeImportKeepsItsFunctionAndItsMarshalling, AMessageIsMatchedWithTheBaseClasses,
                         RunningStateMachinesKeepTheirCode, ACapturedVariableMayBeAdded, ANewVirtualMethodIsDispatched, ANewVirtualMethodWithAHiddenBodyIsRefused, SlimDispatchesToClassesInOtherFiles, AConstantCopiedIntoAnotherAssemblyIsReported, MembersNewInAnotherAssemblyAreReachedOrReported, ASnippetReachesWhatAPatchAdded, SlimPatchesTheCallersOfANewOverload, SlimPatchesTheCallersOfANewConstructor, SlimLeavesANewOperatorToTheWholeAssembly,
                         DebugInfoOfLambdasSurvivesToo, SlimCallsAnEditedExtensionMethod, SlimReachesANewMemberThroughAnUneditedType,
                         SlimMeetsAConstraintThroughAnUneditedBase, SlimOverridesAPropertyOfAnEditedType, SlimKeepsTheOtherHalfOfADeletedPartial,
                         SlimPatchesTheFilesThatCopiedAValue, SlimPatchesAnOverrideOfAnUneditedBase,
                         SlimPatchesAValueAgainInAFileThatCameBack, ADeletedTypeStillNamedIsUsed, SlimLeavesAnUnnamedCallToTheWholeAssembly,
                         ARecompiledReferenceIsReadAgain, UnitysOwnDllIsTheBaseline, APostProcessedDllIsTheLoadedOne, OptingOutOfPowerThrottlingTakes,
                     })
            {
                try { test(); Console.WriteLine("ok   " + test.Method.Name); }
                catch (Exception e) { failed++; Console.WriteLine($"FAIL {test.Method.Name}: {e.Message}"); }
            }
            return failed == 0 ? 0 : 1;
        }

        private static void PruneKeepsWhatIsStillNeeded() => InTempDir(dir =>
        {
            Outcome(dir, 1, "A", patch: true);
            Outcome(dir, 2, "B", patch: true);
            Outcome(dir, 3, "B", patch: true, requires: 2);
            Outcome(dir, 4, "C", patch: true);
            Outcome(dir, 5, "C", patch: true, requires: 3);
            // A failure does not replace what A is patched to.
            Outcome(dir, 6, "A", "compile_error");
            for (var n = 7; n <= 10; n++) Outcome(dir, n, "D", patch: true);

            PatchServer.PruneOutcomes(dir, 3);

            // 1: A's patch. 5: C's patch, which requires 3, which requires 2. 8-10: the last three.
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "outcome-*.json"));
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "patch-*.dll"));
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "patch-*.pdb"));

            PatchServer.PruneOutcomes(dir, 3);
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "patch-*.dll"));
        });

        private static void PruneDropsAPatchTakenBack() => InTempDir(dir =>
        {
            Outcome(dir, 1, "A", patch: true);
            Outcome(dir, 2, "A", "compile_error", mode: "corrected");
            Outcome(dir, 3, "B");
            Outcome(dir, 4, "B");

            PatchServer.PruneOutcomes(dir, 1);

            Same(new[] { 2, 4 }, Numbers(dir, "outcome-*.json"));
            Same(Array.Empty<int>(), Numbers(dir, "patch-*"));
        });

        private static void QuietWaitLastsAsLongAsEventsKeepComing()
        {
            using var wake = new AutoResetEvent(false);
            var sw = Stopwatch.StartNew();
            var writer = new Thread(() => { for (var i = 0; i < 5; i++) { wake.Set(); Thread.Sleep(50); } });
            writer.Start();
            PatchServer.WaitForQuiet(wake, 500, 10000);
            writer.Join();
            // Five events 50 ms apart and then 500 ms of quiet.
            True(sw.ElapsedMilliseconds >= 650, $"returned after {sw.ElapsedMilliseconds} ms");
        }

        private static void QuietWaitGivesUpOnEndlessEvents()
        {
            using var wake = new AutoResetEvent(false);
            using var stop = new ManualResetEventSlim();
            var writer = new Thread(() => { while (!stop.Wait(10)) wake.Set(); });
            writer.Start();
            var sw = Stopwatch.StartNew();
            PatchServer.WaitForQuiet(wake, 1000, 300);
            stop.Set();
            writer.Join();
            True(sw.ElapsedMilliseconds < 5000, $"returned after {sw.ElapsedMilliseconds} ms");
        }

        private static void WhatWasBuiltFromHalfASaveIsNotSent() => InTempDir(dir =>
        {
            var server = new PatchServer(dir);
            var file = Path.Combine(dir, "A.cs");
            var other = Path.Combine(dir, "B.cs");
            File.WriteAllText(file, "class A { }");
            var read = new Dictionary<string, string> { [file] = "class A { }" };

            server.Changed(file);
            True(server.Unchanged(read), "a second event for the same text is the same save");

            File.WriteAllText(file, "class A { int x; }");
            server.Changed(file);
            True(!server.Unchanged(read), "the file holds more than what was built");

            File.WriteAllText(file, "class A { }");
            server.Changed(other);
            True(!server.Unchanged(read), "another file of the save came in");

            File.Delete(file);
            True(!server.Unchanged(read), "the file is gone");
        });

        private static void ASaveThatGoesOnAfterTheReadHoldsTheOutcome() => InTempDir(dir =>
        {
            var server = new PatchServer(dir);
            var file = Path.Combine(dir, "A.cs");
            File.WriteAllText(file, "class A { }");
            var read = new Dictionary<string, string> { [file] = "class A { }" };

            server.burstStart = Stopwatch.GetTimestamp();
            server.Changed(file);
            var seen = server.BeginRead();
            True(server.Settled(read, seen), "nothing came after the event that was read");

            server.Changed(file);
            seen = server.BeginRead();
            File.WriteAllText(file, "class A { int x; }");
            server.Changed(file);
            True(!server.Settled(read, seen), "the save went on after the read");

            seen = server.BeginRead();
            Thread.Sleep(80);
            server.Changed(file);
            True(server.Settled(read, seen), "a later save, after the quiet time, is the next edit");
        });

        private static void ASaveSeenWhileTheLoopIsElsewhereReadsBusy() => InTempDir(dir =>
        {
            var server = new PatchServer(dir);
            var json = Path.Combine(dir, "Library", "KitWright", "HotReload", "server.json");
            Directory.CreateDirectory(Path.GetDirectoryName(json));
            string State()
            {
                try { using var doc = JsonDocument.Parse(File.ReadAllText(json)); return doc.RootElement.GetProperty("state").GetString(); }
                catch (IOException) { return null; }
            }

            server.WriteStatus("ready");
            server.Changed(Path.Combine(dir, "A.cs"));
            var sw = Stopwatch.StartNew();
            while (State() != "busy" && sw.ElapsedMilliseconds < 2000) Thread.Sleep(5);
            True(State() == "busy", "the save was seen and nothing has taken it up");

            server.WriteStatus("ready");
            True(State() == "busy", "the file is still unanswered");
        });

        // The served thing, on a project of two assemblies: what the Editor settles a wait by.
        private static void EveryOutcomeSaysWhatItReadOfItsFiles() => InTempDir(dir =>
        {
            string At(string relative) => Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
            void Save(string relative, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(At(relative)));
                File.WriteAllText(At(relative), text);
            }
            string Stamp(string relative)
            {
                var info = new FileInfo(At(relative));
                return $"{info.LastWriteTimeUtc.Ticks}\t{info.Length}\t{relative}";
            }

            const string a = "Assets/A.cs", b = "Assets/Second/B.cs", c = "Assets/C.cs";
            static string A(int n) => $"public class A {{ public static int V() => {n}; }}";
            static string B(int n) => $"public class B {{ public static int V() => {n}; }}";
            Save(a, A(1));
            Save(b, B(1));
            Save("Assets/Second/Second.asmdef", "{\"name\":\"Second\"}");
            var references = string.Concat(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator).Select(r => $"-r:\"{r}\"\n"));
            foreach (var (name, source) in new[] { ("Assembly-CSharp", a), ("Second", b) })
                Save($"Library/Bee/artifacts/1E.dag/{name}.rsp", $"-target:library\n-out:\"Library/Bee/artifacts/1E.dag/{name}.dll\"\n{references}\"{source}\"\n");
            Directory.CreateDirectory(At("Library/ScriptAssemblies"));
            Save("Library/KitWright/HotReload/no-verify", "");

            string State()
            {
                try
                {
                    using var stream = new FileStream(At("Library/KitWright/HotReload/server.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    return doc.RootElement.GetProperty("state").GetString();
                }
                catch (Exception) { return null; }
            }
            // A file just moved into place may still be held by a virus scanner.
            static string Shared(string path)
            {
                for (var i = 0; ; i++)
                {
                    try { return File.ReadAllText(path); }
                    catch (IOException) when (i < 200) { Thread.Sleep(5); }
                }
            }
            var seen = 0;
            List<(string Assembly, string Verdict, List<string> Read)> Outcomes()
            {
                var found = Directory.GetFiles(At("Library/KitWright/HotReload"), "outcome-*.json").OrderBy(f => f, StringComparer.Ordinal).Skip(seen).Select(f =>
                {
                    using var doc = JsonDocument.Parse(Shared(f));
                    var o = doc.RootElement;
                    return (o.GetProperty("assembly").GetString(), o.GetProperty("verdict").GetString(), o.GetProperty("read").EnumerateArray().Select(x => x.GetString()).ToList());
                }).ToList();
                return found;
            }
            // What one step of the test wrote, once the server has had nothing to do for a while.
            List<(string Assembly, string Verdict, List<string> Read)> Answers()
            {
                var quiet = Stopwatch.StartNew();
                var limit = Stopwatch.StartNew();
                while (quiet.ElapsedMilliseconds < 500)
                {
                    if (State() != "ready") quiet.Restart();
                    True(limit.ElapsedMilliseconds < 60000, "the server never got ready");
                    Thread.Sleep(5);
                }
                var found = Outcomes();
                seen += found.Count;
                return found;
            }

            using var editor = System.Diagnostics.Process.Start(new ProcessStartInfo(Environment.ProcessPath, $"\"{typeof(PatchServerTests).Assembly.Location}\" stand-in") { UseShellExecute = false });
            var server = new Thread(() => new PatchServer(dir).Run(editor.Id)) { IsBackground = true };
            server.Start();
            try
            {
                Answers();

                // Two assemblies saved together: never "ready" in between, and each answers for its own file alone.
                Save(a, A(2));
                Thread.Sleep(30);
                Save(b, B(2));
                var busy = false;
                var readyEarly = false;
                var wait = Stopwatch.StartNew();
                while (Outcomes().Count < 2 && wait.ElapsedMilliseconds < 60000)
                {
                    var state = State();
                    if (state == "busy") busy = true;
                    else if (busy && state == "ready" && Outcomes().Count < 2) readyEarly = true;
                    Thread.Sleep(2);
                }
                var both = Answers().OrderBy(o => o.Assembly).ToList();
                True(!readyEarly, "ready while a saved file had no outcome");
                Same(new[] { "Assembly-CSharp", "Second" }, both.Select(o => o.Assembly));
                Same(new[] { Stamp(a) }, both[0].Read);
                Same(new[] { Stamp(b) }, both[1].Read);

                // Saved again while the first was being built: one outcome, of the text that stayed.
                Save(a, A(3));
                Thread.Sleep(25);
                Save(a, A(4));
                var again = Answers();
                Same(new[] { Stamp(a) }, again.Single().Read);

                // Taken back before anything was sent: nothing to patch.
                Save(a, A(5));
                Thread.Sleep(25);
                Save(a, A(4));
                Same(new[] { "same" }, Answers().Select(o => o.Verdict));

                // The same text again: nothing to patch, but the Editor still needs the stamp of what is on disk.
                Thread.Sleep(20);
                Save(a, A(4));
                var same = Answers().Single();
                Same(new[] { "Assembly-CSharp", "same" }, new[] { same.Assembly, same.Verdict });
                Same(new[] { Stamp(a) }, same.Read);

                // Windows reports one write more than once, some of them late: nothing of the file changed, so nothing is said.
                File.SetLastWriteTimeUtc(At(a), File.GetLastWriteTimeUtc(At(a)));
                Same(new string[0], Answers().Select(o => o.Verdict));

                // A file that never changed since the compile, written again.
                Thread.Sleep(20);
                Save(b, B(2));
                Same(new[] { "same" }, Answers().Select(o => o.Verdict));

                Save(c, "public class C { }");
                True(Answers().Single().Read.Contains(Stamp(c)), "an added file is not answered for");

                Save(a, A(6));
                Save(b, "public class B { nonsense }");
                var broken = Answers().OrderBy(o => o.Assembly).ToList();
                Same(new[] { "applied", "compile_error" }, broken.Select(o => o.Verdict));
                True(broken[0].Read.Contains(Stamp(a)), "the good file is not answered for");
                Same(new[] { Stamp(b) }, broken[1].Read);

                // Saved while Unity compiled: answered for against the old code, older than the dll, and not in it. What the dll
                // holds is known when the file had that text before, whichever one it was.
                void UnityCompiles(string assembly, string file, string text)
                {
                    var source = CSharpSyntaxTree.ParseText(SourceText.From(text, new System.Text.UTF8Encoding(false)), path: At(file));
                    using var pe = new MemoryStream();
                    using var pdb = new MemoryStream();
                    True(Compilation("", assembly).RemoveAllSyntaxTrees().AddSyntaxTrees(source).Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb)).Success, text);
                    File.WriteAllBytes(At($"Library/ScriptAssemblies/{assembly}.pdb"), pdb.ToArray());
                    File.WriteAllBytes(At($"Library/ScriptAssemblies/{assembly}.dll"), pe.ToArray());
                }
                Save(b, B(3));
                Answers();
                UnityCompiles("Second", b, B(2));
                var late = Answers().Single();
                Same(new[] { "Second", "applied" }, new[] { late.Assembly, late.Verdict });
                Same(new[] { Stamp(b) }, late.Read);
                UnityCompiles("Second", b, B(7));
                late = Answers().Single();
                Same(new[] { "Second", "not_applied" }, new[] { late.Assembly, late.Verdict });
                Same(new[] { Stamp(b) }, late.Read);

                // The same with a file that Unity had not seen when it began: C.cs is in no response file.
                UnityCompiles("Assembly-CSharp", a, A(6));
                True(Answers().Single().Read.Contains(Stamp(c)), "the new file went with the old baseline");

                UnityCompiles("Second", b, B(3));
                Same(new string[0], Answers().Select(o => o.Verdict));
            }
            finally
            {
                editor.Kill();
                server.Join(10000);
            }
        });

        private static void OptingOutOfPowerThrottlingTakes()
        {
            if (!OperatingSystem.IsWindows()) return;
            PowerThrottling.OptOut();
            True(PowerThrottling.IsOptedOut(), "still under the Windows default");
        }

        private static void ReferrersIsSafeAcrossThreads() => InTempDir(dir =>
        {
            var server = new PatchServer(dir);
            Parallel.For(0, 200000, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i => server.Referrers("Assembly" + i));
        });

        private static void OnlyMembersOtherAssembliesUseCountAsUsed() => InTempDir(dir =>
        {
            var dag = Directory.CreateDirectory(Path.Combine(dir, "Library", "Bee", "artifacts", "1E.dag")).FullName;
            var scripts = Directory.CreateDirectory(Path.Combine(dir, "Library", "ScriptAssemblies")).FullName;
            var patches = Directory.CreateDirectory(Path.Combine(dir, "Library", "KitWright", "HotReload")).FullName;
            var sample = Compile("public class Ext { public static int One() => 1; public static int Two() => 2; public static int Three() => 3; }");
            foreach (var other in new[] { "Other", "Gone" }) File.WriteAllText(Path.Combine(dag, other + ".rsp"), "-out:\"" + other + ".dll\"\n-r:\"Library/Bee/artifacts/1E.dag/Sample.ref.dll\"");
            File.WriteAllBytes(Path.Combine(scripts, "Other.dll"), Compile("public class Use { public int Get() => Ext.One(); }", "Other", sample).Pe);
            File.WriteAllBytes(Path.Combine(patches, "patch-Other-1.dll"), Compile("public class Use { public int Get() => Ext.Two(); }", "Other.kw1", sample).Pe);

            var server = new PatchServer(dir);
            var used = server.UsedByOthers("Sample");
            True(used("Ext::One"), "the compiled caller is missed");
            True(used("Ext::Two"), "the patched caller is missed");
            True(!used("Ext::Three"), "nothing calls Three");

            File.Delete(Path.Combine(scripts, "Other.dll"));
            True(server.UsedByOthers("Sample")("Ext::One"), "the loaded copy still calls it");
        });

        private static void VersionsOnlyAnotherAssemblyRunsAreDetoured() => InTempDir(dir =>
        {
            var dag = Directory.CreateDirectory(Path.Combine(dir, "Library", "Bee", "artifacts", "1E.dag")).FullName;
            var scripts = Directory.CreateDirectory(Path.Combine(dir, "Library", "ScriptAssemblies")).FullName;
            Directory.CreateDirectory(Path.Combine(dir, "Library", "KitWright", "HotReload"));
            Image Lib(string text) => Compile("public class Pool<T> { public class In { public string Of() => \"" + text + "\"; } public T V; public string Go() { System.Func<string> f = () => V + \"" + text + "\"; return f(); } }"
                + "public static class Ext { public static string Name<T>(T t) => t + \"" + text + "\"; } public class One<T> { public string Of() => \"" + text + "\" + typeof(T).Name; } public class Two<T> { public string Of() => \"" + text + "\" + typeof(T).Name; }");
            File.WriteAllText(Path.Combine(dag, "Other.rsp"), "-out:\"Other.dll\"\n-r:\"Library/Bee/artifacts/1E.dag/Sample.ref.dll\"");
            File.WriteAllBytes(Path.Combine(scripts, "Other.dll"), Compile("public struct Pt { } public class Sub : Pool<long> { } public class Use { public string Run() => new Pool<Pt>().Go() + Ext.Name<byte>(1) + new Pool<int[]>.In().Of() + new One<Use>().Of() + new Two<Use>().Of() + new Two<Sub>().Of(); void Open<T>() { new Pool<T>().Go(); } }", "Other", Lib("a")).Pe);

            var server = new PatchServer(dir);
            var result = PatchBuilder.Build(Lib("a"), Lib("b"), "Sample", 1, null, server.UsedByOthers("Sample"), carried: new Carried { ClosedElsewhere = server.ClosedByOthers("Sample") });
            IEnumerable<string> Versions(string method) => result.Detours.Single(d => d.Original.Contains(method)).Instantiations.OrderBy(x => x, StringComparer.Ordinal);
            Same(new[] { "Pt", "System.Int64", "System.Object" }, Versions(">b__"));
            Same(new[] { "System.Byte", "System.Object" }, Versions("::Name"));
            Same(new[] { "System.Int32[]" }, Versions("/In::Of"));
            Same(new[] { "Use" }, Versions("One`1::Of"));
            True(result.Unsupported.Any(u => u.Contains("Two`1::Of") && u.Contains(" for Use and Sub,")), "typeof(T) is taken for the same in two versions that share code: " + string.Join("; ", result.Unsupported));
        });

        private static void InlinedCallersAreReachedUnlessAnotherAssemblyUsesThem()
        {
            Image Source(int n, string more) => Compile("public class Ext { public static int Twice(int n) => n * " + n + "; }"
                + "public class Mid { public static int Small() => Ext.Twice(1); } public class Use { public int Get() => Mid.Small(); }" + more);
            Detour Edited(string usedOutside, string more = "") => PatchBuilder.Build(Source(2, more), Source(20, more), "Sample", 1, null, key => key == usedOutside).Detours.Single(d => d.Original.Contains("Twice"));

            True(Edited(null).Callers, "every caller is in the assembly");
            True(!Edited("Ext::Twice").Callers, "another assembly calls it");
            True(!Edited("Mid::Small").Callers, "another assembly calls the method it is inlined into");
            True(!Edited(null, "public class Made { public int N; public int Get<T>() => Ext.Twice(1); }").Callers, "a generic method is inlined in turn");
        }

        // `new Sub()` holds Sub's constructor and, inside it, Plain's.
        private static void AFieldInitializerReachesTheCodeThatMakesADerivedObject()
        {
            Image Source(int hp) => Compile("public class Plain { public int Hp = " + hp + "; } public class Sub : Plain { } public class Use { public int Get() => new Sub().Hp; }");
            List<Detour> Edited(string usedOutside) => PatchBuilder.Build(Source(1), Source(2), "Sample", 1, null, key => key == usedOutside).Detours;

            True(Edited(null).Any(d => d.Original.Contains("Use::Get")), "the code that makes a Sub keeps the old value");
            True(Edited(null).All(d => d.Callers), "every caller is in the assembly");
            True(!Edited("Sub::.ctor").Single(d => d.Original.Contains("Plain::.ctor")).Callers, "another assembly makes a Sub");
        }

        private static void AnEarlierPatchKeepsItsInlinedCopy()
        {
            string Ext(int n) => "public class Ext { public static int Twice(int n) => n * " + n + "; }";
            const string added = "public class Added { public static int Get() => Ext.Twice(1); }";
            var baseline = Compile(Ext(2));
            var first = PatchBuilder.Build(baseline, Compile(Ext(2) + added), "Sample", 1, null);
            var carried = new Carried(types: first.NewTypes.ToDictionary(t => t.Key,
                t => new EarlierType { Digest = t.Value, Assembly = first.PatchAssembly, Version = first.PatchVersion, Path = "patch-Sample-1.dll" }));

            var second = PatchBuilder.Build(baseline, Compile(Ext(20) + added), "Sample", 2, null, carried: carried);

            True(second.Requires.Count == 1 && !second.Detours.Single().Callers, "the loaded copy of Added is missed");
        }

        // `base.V()` and a method that only implements an interface are called without a virtual table, so Mono inlines them. A struct's
        // is inlined through the interface too, where the caller is not known: the Editor has to look whether it was.
        private static void ADirectCallOfAVirtualMethodIsReached()
        {
            const string shared = "public interface IVal { int V(); } public class Use { public int Class(Impl i) => i.V(); public int Struct(Val v) => v.V(); public int Interface(IVal i) => i.V(); public int Virtual(Base b) => b.V(); }";
            Image Source(int n) => Compile(shared + "public class Impl : IVal { public int V() => " + n + "; } public struct Val : IVal { public int V() => " + n + "; }"
                + "public class Base { public virtual int V() => " + n + "; } public class Sub : Base { public override int V() => base.V() + 100; }");

            var result = PatchBuilder.Build(Source(1), Source(2), "Sample", 1, null);

            Same(new[] { "Base::V", "Impl::V", "Sub::V", "Use::Class", "Val::V" }, result.Detours.Select(d => d.Original.Split(' ')[1].Split('(')[0]).OrderBy(x => x, StringComparer.Ordinal));
            True(result.Detours.All(d => d.Callers != d.Original.Contains("Val::V")), "every direct caller of a class's method is in the assembly");
        }

        // `Get` holds the field's value and is inlined into `Use`; the static constructor has run and never reads it again.
        private static void TheReadersOfAReadonlyStaticAreCompiledAgain()
        {
            Image Source(int n) => Compile("public class Ro { public static readonly int[] Table = { " + n + ", 2 }; public static int Live = 1; }"
                + "public class Mid { public static int[] Get() => Ro.Table; } public class Use { public int First() => Mid.Get()[0]; public int Other() => Ro.Live; }"
                + "public class Once { public static int Seen = Ro.Table.Length; }");
            PatchResult Edited(string usedOutside) => PatchBuilder.Build(Source(1), Source(9), "Sample", 1, null, key => key == usedOutside);

            var result = Edited(null);
            Same(new[] { "Mid::Get", "Use::First" }, result.Detours.Select(d => d.Original.Split(' ')[1].Split('(')[0]).OrderBy(x => x));
            True(result.Verdict == "applied" && result.Detours.All(d => d.Reads && d.Callers && d.HolderMethod == ""), "verdict " + result.Verdict);
            Same(new[] { "EditReadonlyStatic: Ro::Table" }, Edited("Ro::Table").Partial);
            Same(new[] { "EditReadonlyStatic: Ro::Table" }, Edited("Mid::Get").Partial);
        }

        private static void AWholeStaticConstructorIsNamedByItsCode()
        {
            Image Source(int n, int other) => Compile("public class Ro { public static readonly int Max; static Ro() { if (System.Environment.TickCount != 0) Max = " + n + "; } public int Get() => Max + " + other + "; }");
            string Init(Image to, params string[] ran) => PatchBuilder.Build(Source(5, 1), to, "Sample", 1, null, carried: new Carried(ran)).StaticInits.Select(i => i.Substring(0, i.LastIndexOf('\t'))).SingleOrDefault();

            var first = Init(Source(50, 1));
            True(first.StartsWith("Ro::.cctor\t"), first);
            True(first == Init(Source(50, 2), "Ro::.cctor"), "a later edit of another method runs it again");
            True(Init(Source(5, 2), "Ro::.cctor") is string back && back != first, "the original constructor does not run again");
            True(Init(Source(5, 2)) == null, "a constructor nothing changed runs");
            True(PatchBuilder.Build(Source(5, 1), Compile("  public class Ro { public static readonly int Max; static Ro() { if (System.Environment.TickCount != 0) Max = 5; } public int Get() => Max + 1; }"), "Sample", 1, null).StaticInits.Count == 0, "moving the code runs it again");
        }

        private static void WhatBurstCodeCallsCountsAsBurstCode()
        {
            Image Source(int n) => Compile("namespace Unity.Burst { public class BurstCompileAttribute : System.Attribute { } }"
                + "public static class Help { public static int A(int x) { return B(x) + 1; } public static int B(int x) { return x * " + n + "; } public static int C(int x) { return x + " + n + "; } }"
                + "[Unity.Burst.BurstCompile] public struct Job { public int X; public void Execute() { X = Help.A(X); } }");

            Same(new[] { "EditBurstCompiled: System.Int32 Help::B(System.Int32)" }, PatchBuilder.Build(Source(2), Source(3), "Sample", 1, null).Partial);
        }

        private static PatchResult Edit(string before, string after, Func<string, bool> usedByOthers = null, params string[] ran)
        {
            var result = PatchBuilder.Build(Compile(before), Compile(after), "Sample", 1, null, usedByOthers, carried: new Carried(ran));
            if (result.Dll == null) return result;
            // What the patch names in the loaded dll has to be there: Mono finds out only when the code runs.
            using var loaded = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(Compile(before).Pe));
            using (var p = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(result.Dll)))
                foreach (var m in p.GetMemberReferences().Where(x => x.DeclaringType.GetElementType().Scope is Mono.Cecil.AssemblyNameReference { Name: "Sample" }))
                {
                    var type = loaded.GetType(m.DeclaringType.GetElementType().FullName);
                    True(m is Mono.Cecil.FieldReference ? type?.Fields.Any(x => x.Name == m.Name) == true : type?.Methods.Any(x => x.Name == m.Name && x.Parameters.Count == ((Mono.Cecil.MethodReference)m).Parameters.Count) == true, "the loaded dll has no " + m.FullName + " for " + after);
                }
            using var patch = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(result.Dll));
            // Mono dies in GetParameters() on a parameter that says it has a default and names none.
            foreach (var m in patch.GetTypes().SelectMany(t => t.Methods))
                True(m.Parameters.All(x => !x.HasDefault || x.HasConstant), m.Name + " has a default without a value");
            return result;
        }

        private static void ALambdaAddedInFrontLeavesTheOthersTheirCode()
        {
            string Lambdas(string code) => "public class Host { public System.Func<int> Kept; public int Run() { " + code + " } }";
            var before = Lambdas("\nSystem.Func<int> b = () => 2; Kept = b; return b();");

            var added = Edit(before, Lambdas("System.Func<int> a = () => 1;\nSystem.Func<int> b = () => 2; Kept = b; return a() + b();"));
            True(added.Verdict == "applied" && added.Detours.All(d => !d.Original.Contains(">b__")), "the loaded lambda gets the code of the new one");
            True(Edit(before, Lambdas("System.Func<int> b = () => 3; Kept = b; return b();")) is { Verdict: "applied" } edited && edited.Detours.Any(d => d.Original.Contains(">b__")), "the edited lambda is not patched");
            True(Edit(before, Lambdas("System.Func<int> a = () => 1; System.Func<int> b = () => 3; Kept = b; return a() + b();")) is var guess && guess.Partial.Single().StartsWith("EditLambdaCapture: ")
                && guess.Detours.Single().Original.Contains("::Run"), "a delegate made before may run another lambda");

            // An anonymous type with other names is another type.
            string Anonymous(string code) => $"public class Host {{ public string Run() => ({code}).ToString(); }}";
            foreach (var (x, y) in new[] { ("new { a = 1 }", "new { b = 1 }"), ("new { a = 1, b = 2 }", "new { b = 1, a = 2 }") })
                True(Edit(Anonymous(x), Anonymous(y)) is { Verdict: "applied" } named && named.Detours.Single().Original.Contains("::Run"), $"{x} becomes {y}");

            // Two that change places leave the code around them alike.
            string Two(string a, string b) => Lambdas($"int k = 1; k++; return Sum(() => {a}, () => {b}); }} static int Sum(System.Func<int> a, System.Func<int> b) {{ return a() * 10 + b();");
            foreach (var (a, b) in new[] { ("1", "2"), ("k", "9"), ("k", "-k") })
                True(Edit(Two(a, b), Two(b, a)).Detours.Any(d => d.Original.Contains("::Run")), $"swapped lambdas {a} and {b} are not seen");
            // The loaded lambda is a method of another class than the new one: a delegate made from it stays as it was.
            string Field(string code) => $"public class Host {{ int k; public System.Func<int> Kept; public void Run() {{ int n = 5; n++; Kept = () => {code}; }} }}";
            foreach (var (a, b) in new[] { ("1", "k"), ("k", "1"), ("1", "n"), ("n", "1"), ("k", "n"), ("n", "k"), ("k", "k + n"), ("k + n", "k") })
                Same(new[] { "EditLambdaCapture: System.Void Host::Run()" }, Edit(Field(a), Field(b)).Partial);
            True(Edit(Field("1"), Field("2")).Verdict == "applied", "a delegate made before runs the new code");
            string Overloads(int a, int b) => $"public class Host {{ int q; System.Func<int> F(int i) => () => q + {a}; System.Func<int> F(string s) => () => q + {b}; public int Run() => F(0)() * 10 + F(null)(); }}";
            True(Edit(Overloads(1, 2), Overloads(2, 1)).Detours.Any(d => d.Original.Contains("::Run")), "the caller keeps the inlined F");
            string Generic(string code) => "public class Host<T> { static int Sum(System.Func<int> a, System.Func<int> b) => a() * 10 + b(); public int Run(T v) { " + code + " } }";
            Edit(Generic("return Sum(() => 1, () => 2);"), Generic("return Sum(() => 2, () => 1);"));
            Edit(Generic("System.Func<int> a = () => 1; return a();"), Generic("System.Func<int> b = () => 5; System.Func<int> a = () => 1; return a() + b();"));
            Edit(Generic("System.Func<T> a = () => v; return a().GetHashCode();"), Generic("System.Func<int> b = () => 5; System.Func<T> a = () => v; return a().GetHashCode() + b();"));
            Edit("public class Host<T> { int count; public int Run() => ++count; }", "public class Host<T> { int size; public int Run() => ++size + 1; }");
            string Statics(string a, string b) => $"public class Host {{ public static System.Func<int> A = () => {a}, B = () => {b}; }}";
            foreach (var a in new[] { "2", "3" })
                Same(new[] { "Host::A", "Host::B" }, Edit(Statics("1", "2"), Statics(a, "1")).StaticInits.Select(i => i.Split('\t')[0]));
            string Locals(string a, string b) => Lambdas($"return F() * 10 + G(); static int F() {{ System.Func<int> f = () => {a}; return f(); }} static int G() {{ System.Func<int> f = () => {b}; return f(); }}");
            True(Edit(Locals("1", "2"), Locals("3", "1")).Detours.Count(d => d.Original.Contains(">g__")) == 2, "a local function makes a new lambda");
        }

        private static void VersionsOnlyTheEditUsesAreDetoured()
        {
            string Source(string text, string calls) => "public class Host { public static string Name<T>() => \"" + text + "\" + typeof(T).Name; public static string Run() => " + calls + "; }"
                + "public class Box<T> { public virtual string Of() => \"" + text + "\" + typeof(T).Name; }";
            IEnumerable<string> Versions(PatchResult result, string method) => result.Detours.Single(d => d.Original.Contains(method)).Instantiations.OrderBy(x => x, StringComparer.Ordinal);

            var result = Edit(Source("a", "Name<int>()"), Source("b", "Name<int>() + Name<long>() + Name<(int, byte[])>() + new Box<byte>().Of()"));

            Same(new[] { "System.Int32", "System.Int64", "System.Object", "System.ValueTuple`2[System.Int32,System.Byte[]]" }, Versions(result, "::Name"));
            Same(new[] { "System.Byte", "System.Object" }, Versions(result, "::Of"));

            // Nobody calls the state machine of an iterator, nor names the type it is closed over.
            string Iterator(string text) => "public class Base<T> { public T V; public System.Collections.IEnumerable Go() { System.Func<string> f = () => V + \"" + text + "\"; yield return f(); yield return \"" + text + "\"; } } public class Sub : Base<int> { public object Run() => Go(); }";
            result = Edit(Iterator("a"), Iterator("b"));
            Same(new[] { "System.Int32", "System.Object" }, Versions(result, "::MoveNext"));
            Same(new[] { "System.Int32", "System.Object" }, Versions(result, ">b__"));

            string Two(string text) => "public class A { } public class B { } public class Base<T> { public System.Collections.IEnumerable Go() { yield return \"" + text + "\" + typeof(T).Name; } } public class SubA : Base<A> { } public class SubB : Base<B> { } public class Use { public object Run(SubA a, SubB b) => a.Go() ?? b.Go(); }";
            result = Edit(Two("a"), Two("b"));
            True(result.Unsupported.Any(u => u.Contains(" for A and B,")), "two versions that share code are told apart: " + result.Verdict);

            string Via(string arg, string text) => "public struct W<T> { } public class Host { static string Name<T>() => \"" + text + "\" + typeof(T).Name; static string Via<T>() => Name<" + arg + ">(); public static string Run() => Via<int>() + Name<string>(); }";
            Same(new[] { "System.String", "W`1[System.Int32]", "W`1[System.Object]" }, Versions(Edit(Via("W<T>", "a"), Via("W<T>", "b")), "::Name"));
            True(Edit(Via("T[]", "a"), Via("T[]", "b")).Unsupported.Any(u => u.Contains("System.String and System.Int32[]") || u.Contains("System.Int32[] and System.String")), "int[] and string share code");
            string Endless(string text) => "public class Host { static string Name<T>(int n) => n == 0 ? \"" + text + "\" + typeof(T).Name : Name<T[]>(n - 1) + Name<System.Func<T>>(n - 1); public static string Run() => Name<int>(3); }";
            try { True(Edit(Endless("a"), Endless("b")).Verdict == "not_applied", "ever larger type arguments"); }
            catch (NotSupportedException) { }

            string Through(string text) => "public interface IShow { string Show(); } public class Top<T> : IShow { public virtual string Show() => \"" + text + "\"; } public class Mid<T> : Top<T> { } public class Low<T> : Mid<T> { } public class Use { public string Run() { IShow s = new Low<int>(); return s.Show(); } }";
            Same(new[] { "System.Int32", "System.Object" }, Versions(Edit(Through("a"), Through("b")), "::Show"));

            string Pool(string text) => "public class A { } public class B { } public class Pool<T> { T[] items; public string S; public virtual T Get(T old) { S = \"" + text + "\"; items[1] = old; return items[0]; } } public class Use { public object Run() => new Pool<A>().Get(null) ?? (object)new Pool<B>().Get(null); }";
            True(Edit(Pool("a"), Pool("b")).Verdict == "applied", "an element of an array of T needs no type argument");

            // Each of its methods is reached from all the others.
            string Node(int n) => "public class Node<T> { " + string.Concat(Enumerable.Range(0, 12).Select(i => $"public virtual int M{i}(Node<T> o) {{ var next = new Node<T>(); return next.M{(i + 1) % 12}(o) + {n}; }} ")) + "} public class Leaf : Node<int> { }";
            Same(new[] { "System.Int32", "System.Object" }, Versions(Edit(Node(1), Node(2)), "::M7"));
        }

        private static void StaticInitializersKeepTheState()
        {
            IEnumerable<string> Inits(PatchResult result) => result.StaticInits.Select(i => i.Split('\t')[0]);
            string Host(string fields) => "public class Host { " + fields + " public static bool Yes() => true; }";

            Same(Array.Empty<string>(), Inits(Edit(Host("public static int Count = 5;"), Host("public static int Total = 5;"))));
            Same(new[] { "Host::Count" }, Inits(Edit(Host("public static int Count = 5;"), Host("public static int Total = 6;"))));

            const string conditional = "public static object Items = new object(); public static int Flag = Yes() ? 1 : 2;";
            Same(new[] { "Host::Added" }, Inits(Edit(Host(conditional), Host(conditional + "public static int Added = 5;"))));
            Same(new[] { "Host::Flag" }, Inits(Edit(Host(conditional), Host(conditional.Replace("2", "3")))));

            string Chain(int a) => Host("public static int A = " + a + "; public static int B = A * 2; public static int C = 7;");
            Same(new[] { "Host::A", "Host::B" }, Inits(Edit(Chain(1), Chain(5))));
            True(Edit(Chain(1), Chain(5)).StaticInits[1] != Edit(Chain(1), Chain(6)).StaticInits[1], "B does not run again after another edit of A");
        }

        private static void WhatAPatchCannotCarryIsReported()
        {
            string Tree(string code, string more) => "public class Host { public int Old() => 1; " + more + " public object Run() { System.Linq.Expressions.Expression<System.Func<Host, int>> e = h => " + code + "; return e; } }";
            True(Edit(Tree("1", ""), Tree("h.Old()", "")).Verdict == "applied", "a loaded method in an expression tree");
            True(Edit(Tree("1", ""), Tree("h.Two()", "int Two() => 2;")).Verdict == "not_applied", "an expression tree has no use for the patch's static copy");
            void Reports(string partial, string before, string after) => Same(new[] { partial }, Edit(before, after).Partial);
            Reports("EditAttributes: Kind", "public enum Kind { A = 1, B = 2 }", "[System.Flags] public enum Kind { A = 1, B = 2 }");
            Reports("EditAttributes: Host::P", "public class Host { [System.Obsolete(\"a\")] public int P { get; set; } }", "public class Host { [System.Obsolete(\"b\")] public int P { get; set; } }");
            string Data(string fields) => "[System.Serializable] public class Data { public int Hp = 1; " + fields + " }";
            Reports("EditSerializedFields: Data", Data(""), Data("public System.Collections.Generic.List<int> Mp;"));
            Reports("EditSerializedFields: Data", Data("public int Mp;"), Data(""));
            Reports("EditSerializedFields: Data", Data("[System.NonSerialized] public int Mp;"), Data("public int Mp;"));
            Same(Array.Empty<string>(), Edit(Data(""), Data("int mp; public System.Action Done; public readonly int Max = 3;")).Partial);
            Same(Array.Empty<string>(), Edit("public class Host { }", "public class Host { public int Hp; }").Partial);
            Reports("AddEnumMember: Kind", "public enum Kind { A = 1 }", "public enum Kind : long { A = 1 }");
            Reports("AddThreadStatic: Host::T", "public class Host { }", "public class Host { [System.ThreadStatic] static int T; public static int Get() => T; }");
            Reports("RemoveMethodWithAttributes: Host::Old", "public class Host { [System.Obsolete] public void Old() { } }", "public class Host { }");
            const string editor = "namespace UnityEditor { public class MenuItem : System.Attribute { } public class AssetPostprocessor { } public interface IPreprocessBuild { } } ";
            foreach (var found in new[] { "class New { [UnityEditor.MenuItem] static void Go() { } }", "[UnityEditor.MenuItem] class New { }", "class New : UnityEditor.AssetPostprocessor { }", "class New : UnityEditor.IPreprocessBuild { }" })
                Reports("AddDiscoveredType: New", editor, editor + found);
            Same(Array.Empty<string>(), Edit(editor, editor + "[System.Serializable] class New : System.IDisposable { [System.Obsolete] public void Dispose() { } }").Partial);
            const string shared = "public interface IHas { int M(); } public class Base { public virtual int V() => 1; } ";
            Reports("RemoveOverride: Host::IHas.M", shared + "public class Host : IHas { int IHas.M() => 2; public int M() => 1; }", shared + "public class Host : IHas { public int M() => 1; }");

            Reports("AddOverride: System.String Host::ToString()", "public class Host { public int N() => 1; }", "public class Host { public int N() => 2; public override string ToString() => \"h\" + N() + base.ToString(); }");
            Reports("AddOverride: System.Int32 Val::GetHashCode()", "public struct Val { }", "public struct Val { public override int GetHashCode() => 1; }");
            const string single = "public class Single<T> { protected virtual int V() => 1; public int Run() => V(); } ";
            Reports("AddOverride: System.Int32 Host::V()", single + "public class Host : Single<Host> { }", single + "public class Host : Single<Host> { protected override int V() => base.V() + 1; }");
            True(Edit("public abstract class Host : System.IO.TextWriter { }", "public abstract class Host : System.IO.TextWriter { public override System.Text.Encoding Encoding => null; } public class New : Host { }").Verdict == "not_applied", "a new class would not load");

            string Derived(string v) => shared + "public class Host : Base { " + v + " }";
            True(Edit(Derived("public sealed override int V() => 2;"), Derived("")).Detours.Count == 1, "a removed sealed override still runs");
            const string two = "public class Two { public virtual int V(int a) => 1; public virtual int V(string a) => 1; } ";
            var overloads = Edit(two + "public class Host : Two { public override int V(int a) => 2; public override int V(string a) => 2; }", two + "public class Host : Two { }").Detours;
            True(overloads.Count == 2 && overloads[0].HolderMethod != overloads[1].HolderMethod, "two removed overloads share a stub name, which fails the patch");
            True(Edit(Derived("public override int V() => 2;"), Derived("public new int V() => 2;")).Verdict == "not_applied", "an override turned into a new method");
            True(Edit(Derived("public new int V() => 2;"), Derived("public override int V() => 2;")).Verdict == "not_applied", "a new method turned into an override");
        }

        private static void AMethodThatHasOrGetsNoBodyIsRefused()
        {
            void Refused(string before, string after) => True(Edit(before, after) is { Verdict: "not_applied" } result && result.Unsupported.Count == 1, "applied: " + after);
            Refused("public interface I { int M(); }", "public interface I { int M() => 5; }");
            Refused("public abstract class Host { public abstract int M(); }", "public abstract class Host { public virtual int M() => 3; }");
            Refused("public class Host { }", "public class Host { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)] static extern void F(); }");
        }

        private static void ANewNativeImportKeepsItsFunctionAndItsMarshalling()
        {
            string Host(string members) => "using System.Runtime.InteropServices; public class Host { " + members + " }";
            const string import = "[DllImport(\"native\", EntryPoint = \"Real\", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.I1)] static extern bool F([MarshalAs(UnmanagedType.LPStr)] string a, ref int b);";

            var added = Edit(Host("public bool Run() => false;"), Host(import + " public bool Run() { var b = 1; return F(\"x\", ref b); }"));
            Same(new[] { "applied" }, new[] { added.Verdict });
            using var patch = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(added.Dll));
            var copy = patch.GetType(added.HolderType).Methods.Single(m => m.IsPInvokeImpl);
            True(copy.PInvokeInfo.Module.Name == "native" && copy.PInvokeInfo.EntryPoint == "Real" && copy.PInvokeInfo.IsCharSetUnicode && copy.IsPreserveSig, "another native function");
            True(copy.MethodReturnType.MarshalInfo.NativeType == Mono.Cecil.NativeType.I1 && copy.Parameters[0].MarshalInfo.NativeType == Mono.Cecil.NativeType.LPStr, "the marshalling is lost");

            True(Edit(Host(import), Host(import.Replace("Real", "Other"))).Partial.Single().StartsWith("EditAttributes: "), "an import of another function reads as no change");
        }

        private static void AMessageIsMatchedWithTheBaseClasses()
        {
            const string unity = "namespace UnityEngine { public class MonoBehaviour { public void Invoke(string name) { } } } ";
            const string update = " void Update() { }";
            string Pair(string top, string sub) => unity + "public class Top : UnityEngine.MonoBehaviour { " + top + " } public class Sub : Top { " + sub + " }";
            string Generic(string top) => unity + "public class Top<T> : UnityEngine.MonoBehaviour { " + top + " } public class Sub : Top<int> { }";

            var added = Edit(Pair("", ""), Pair(update, update));
            True(added.Verdict == "applied" && added.UnityMessages.Count == 2, "two new messages");
            Same(new[] { "AddUnityMessage: System.Void Sub::Update()" }, Edit(Pair(update, ""), Pair(update, update)).Partial);
            True(Edit(Pair(update, ""), Pair("", update)) is { Verdict: "applied", UnityMessages: { Count: 1 } }, "moved to the derived class");
            Same(new[] { "AddUnityMessage: System.Void Top`1::Update()" }, Edit(Generic(""), Generic(update)).Partial);

            foreach (var removed in new[] { Edit(Pair(update, update), Pair(update, "")), Edit(Pair("", update), Pair(update, "")) })
            {
                using var patch = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(removed.Dll));
                var stub = patch.GetType(removed.HolderType).Methods.Single(m => m.Name.Contains("__removed", StringComparison.Ordinal));
                True(removed.Verdict == "applied" && stub.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference to && to.FullName.Contains("Top") && to.Name.Contains("Update")), "the base class's message does not run");
            }

            string Named(string more) => Pair("public void Run() { Invoke(\"Later\"); } public string Text() => \"Other\";", more);
            Same(new[] { "AddMethodCalledByName: System.Void Sub::Later()" }, Edit(Named(""), Named("void Later() { }")).Partial);
            Same(Array.Empty<string>(), Edit(Named(""), Named("void Other() { }")).Partial);
            string Delegate(string more) => Pair("public void Run(System.Action done) { done.Invoke(); Text(\"Later\"); } void Text(string text) { }", more);
            Same(Array.Empty<string>(), Edit(Delegate(""), Delegate("void Later() { }")).Partial);

            var library = Compile(unity + "public class FarBase : UnityEngine.MonoBehaviour { }", "Library");
            InTempDir(dir =>
            {
                File.WriteAllBytes(Path.Combine(dir, "Library.dll"), library.Pe);
                using var resolver = new Mono.Cecil.DefaultAssemblyResolver();
                resolver.AddSearchDirectory(dir);
                Image Far(string code) => Compile("public class Far : FarBase { " + code + " }", "Sample", library);
                Same(new[] { "AddUnityMessage: System.Void Far::OnDestroy()" }, PatchBuilder.Build(Far(""), Far("void OnDestroy() { }"), "Sample", 1, resolver).Partial);
            });
        }

        private static void RunningStateMachinesKeepTheirCode()
        {
            string Iterator(string code) => "public class Host { public static System.Collections.Generic.IEnumerable<int> Run() { int a = 100; " + code + " } }";
            string Async(string code) => "public class Host { public static async System.Threading.Tasks.Task Run(System.Threading.Tasks.Task g) { " + code + " } }";
            foreach (var (result, reason) in new[]
                     {
                         (Edit(Iterator("yield return a;"), Iterator("int z = 5; yield return a + z;")), "EditCoroutine: Host"),
                         (Edit(Async("await g;"), Async("await g; await g;")), "EditAsyncMethod: Host"),
                     })
            {
                Same(new[] { reason }, result.Partial);
                True(result.Detours.All(d => !d.Original.Contains("MoveNext")), "the one that runs is sent to the new code");
            }

            // Mono inlined Steps into Run, which would go on making the old coroutine.
            string Started(string code) => "public class Host { object Run() => Steps(); System.Collections.IEnumerator Steps() { yield return null; " + code + " } }";
            Same(new[] { "Host::Run", "Host::Steps" }, Edit(Started(""), Started("yield return null;")).Detours.Select(d => d.Original.Split(' ')[1].Split('(')[0]).OrderBy(x => x, StringComparer.Ordinal));
        }

        // The loaded types have no slot for it, so its calls go to a method that asks the object for its type.
        private static void ANewVirtualMethodIsDispatched()
        {
            string Host(string face, string top, string sub, string use) => "public interface IFace { int A(); " + face + " } public abstract class Top : IFace { public int A() => 1; " + top + " } "
                + "public class Sub : Top { " + sub + " } public struct Val { } public class Use { public int Run(IFace i, Top t) => i.A() + t.A()" + use + "; }";
            var before = Host("", "", "", "");
            void Applied(string after) => True(Edit(before, after) is { Verdict: "applied" }, "not applied: " + after);
            void Refused(string after) => True(Edit(before, after) is { Verdict: "not_applied" }, "applied: " + after);

            Applied(Host("", "protected virtual int V() => 1; public int All() => V();", "protected override int V() => base.V() + 2;", " + t.All()"));
            Applied(Host("", "public abstract int V();", "public override int V() => 2;", " + t.V()"));
            Applied(Host("", "public virtual int V(int n = 5) => n;", "public override int V(int n = 6) => n + 1;", " + t.V()"));
            Applied(Host("int B();", "public int B() => 2;", "", " + i.B() + t.B()"));
            Applied(Host("int B();", "public virtual int B() => 2;", "public override int B() => 3;", " + i.B()"));
            Applied(Host("int B { get; }", "int IFace.B => 2;", "", " + i.B"));
            Refused(Host("", "public abstract int V();", "public override int V() => 2;", " + new System.Func<int>(t.V)()"));
            Refused(Host("int B();", "public int B() => 2;", "", "; int Any<T>(T t) where T : IFace => t.B()"));
            Refused(Host("", "public abstract int V();", "public override int V() => 2; } public class Gen<T> : Top { public override int V() => 3;", " + t.V()"));
            Refused(Host("string ToString();", "", "", " + i.ToString().Length"));
            True(Edit(before, before.Replace("struct Val { }", "struct Val { public override int GetHashCode() => 1; }")) is { Verdict: "partial" }, "the loaded struct has no override");
        }

        // The body a new slot stands for is there, but not where a dispatcher would find it: the edit has to wait for a compile.
        private static void ANewVirtualMethodWithAHiddenBodyIsRefused()
        {
            string Hold(string members, string use) => "public interface IHold { " + members + " } public class Pool<T> { public T Get() => default; public T Same(T t) => t; } public class Mine : Pool<int>, IHold { } public class Use { public int Run(IHold i) => 0" + use + "; }";
            void Refused(string before, string after) => True(Edit(before, after) is { Verdict: "not_applied" }, "applied: " + after);
            Refused(Hold("", ""), Hold("int Get();", " + i.Get()"));
            Refused(Hold("", ""), Hold("int Get() => -1;", " + i.Get()"));
            Refused(Hold("", ""), Hold("int Same(int n);", " + i.Same(1)"));
            True(Edit(Hold("", ""), Hold("int Other() => 5;", " + i.Other()")) is { Verdict: "applied" }, "the generic base has nothing like it");

            string Single(string members, string use) => "public interface IMe { " + members + " } public class Single<T> { public T Me() => default; } public class Mgr : Single<Mgr>, IMe { } public class Use { public object Run(IMe i) => null" + use + "; }";
            Refused(Single("", ""), Single("Mgr Me();", " ?? i.Me()"));

            string Sub(string top, string sub, string use) => "public interface ITop { " + top + " } public interface ISub : ITop { " + sub + " } public class Has : ISub { } public class Use { public int Run(ITop i) => 0" + use + "; }";
            Refused(Sub("", "", ""), Sub("int V();", "int ITop.V() => 2;", " + i.V()"));
            Refused(Sub("", "", ""), Sub("int V() => 1;", "int ITop.V() => 2;", " + i.V()"));

            // `C` overrides the method of `A` in the loaded code and the one of `B` after a compile.
            string Middle(string b, string use) => "public class A { public virtual int V() => 1; } public class B : A { " + b + " } public class C : B { public override int V() => 3; } public class Use { public int Run(B b) => 0" + use + "; }";
            Refused(Middle("", ""), Middle("public new virtual int V() => 2;", " + b.V()"));
        }

        // `C` names only `J`, yet has the method that `I` gains; `E` overrides one through a class nobody edited.
        private static void SlimDispatchesToClassesInOtherFiles() => InTempDir(dir =>
        {
            void Dispatches(string[] files, string[] edits, string to)
            {
                var (build, baseline) = Baseline(dir, files);
                for (var i = 0; i < edits.Length; i++) build.SetSource(At(dir, i), edits[i]);
                var result = Slim(dir, build, baseline, out var note);
                True(result?.Verdict == "applied", note ?? string.Join("; ", result.Unsupported));
                using var patch = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(result.Dll));
                True(patch.GetType(result.HolderType).Methods.Single(m => m.Name.EndsWith("_dispatch", StringComparison.Ordinal)).Body.Instructions
                    .Any(i => i.OpCode.Name == "isinst" && ((Mono.Cecil.TypeReference)i.Operand).Name == to), to + " is not asked for");
            }
            Dispatches(new[] { "public interface I { } public class Use { public string Run(I i) => null; }", "public interface J : I { }", "public class C : J { public string M() => null; }" },
                new[] { "public interface I { string M(); } public class Use { public string Run(I i) => i.M(); }" }, "C");
            Dispatches(new[] { "public class Top { public int Run() => 1; }", "public class E : Mid { }", "public class Mid : Top { }" },
                new[] { "public class Top { public int Run() => V(); protected virtual int V() => 1; }", "public class E : Mid { protected override int V() => 2; }" }, "E");
        });

        // A closure with one more variable has no slot for it in the loaded one, nor has what keeps it in a field.
        private static void ACapturedVariableMayBeAdded()
        {
            string Host(string returns, string code) => "public class Host { public static " + returns + " Run() { int a = 1, b = 2; " + code + " } }";
            string[] Reports(string returns, string before, string after)
            {
                var result = Edit(Host(returns, before), Host(returns, after));
                True(result.Verdict != "not_applied" && result.Detours.All(d => !d.Original.Contains("DisplayClass") && !d.Original.Contains("g__F")), "the loaded closure is used: " + after);
                return result.Partial.Select(x => x.Split(':')[0]).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            }
            Same(Array.Empty<string>(), Reports("int", "int F() => a; return F() + b;", "int F() => a + b; return F();"));
            Same(Array.Empty<string>(), Reports("int", "int F() => a; return F() + b;", "int F() => a + b; System.Func<int> f = F; return f();"));
            string Generic(string code) => "public class Host { public static string Run<T>() { int a, b = 5; Init(); return F(); " + code + " } }";
            True(Edit(Generic("void Init() { a = 1; } string F() => \"\" + a;"), Generic("void Init() { a = 1; b = 2; } string F() => \"\" + a + b;")).Detours.Any(d => d.Original.Contains("Host::Run")), "a method that only hands the closure on makes the old one");
            const string loop = "int t = 0; for (int i = 0; i < 2; i++) { int j = i; System.Func<int> f = () => ";
            Same(new[] { "EditLambdaCapture", "EditLambdaCapture" }, Reports("int", loop + "j + a; t += f(); } return t + b;", loop + "j + a + b; t += f(); } return t;"));
            const string steps = "System.Collections.Generic.IEnumerable<int>";
            Same(new[] { "EditLambdaCapture" }, Reports("int", "System.Func<int> f = () => a; return f() + b;", "System.Func<int> f = () => b; return f() + a;"));
            Same(new[] { "EditCoroutine", "EditLambdaCapture" }, Reports(steps, "System.Func<int> f = () => a; yield return b; yield return f();", "System.Func<int> f = () => a + b; yield return b; yield return f();"));
        }

        private static void AConstantCopiedIntoAnotherAssemblyIsReported()
        {
            InTempDir(dir =>
            {
                var dag = Directory.CreateDirectory(Path.Combine(dir, "Library", "Bee", "artifacts", "1E.dag")).FullName;
                File.WriteAllText(Path.Combine(dag, "Other.rsp"), "-out:\"Other.dll\"\n-r:\"Library/Bee/artifacts/1E.dag/Sample.ref.dll\"\n\"Use.cs\"");
                File.WriteAllText(Path.Combine(dir, "Use.cs"), "class Use { int N = Limits.Max; int M = Limits.MinMax; }");
                var used = new PatchServer(dir).UsedByOthers("Sample");
                True(used("Max") && !used("Min"), "the sources of the other assembly are not read");
            });
            string Limits(int max) => "public class Limits { public const int Max = " + max + "; public static int Get() => Max; }";
            Same(new[] { "EditConstant: Limits::Max" }, Edit(Limits(1), Limits(2), name => name == "Max").Partial);
            Same(Array.Empty<string>(), Edit(Limits(1), Limits(2), _ => false).Partial);
        }

        private static void MembersNewInAnotherAssemblyAreReachedOrReported()
        {
            const string lib = "public class Lib { public static int Old = 1; }";
            const string grown = "public class Lib { public static int Old = 1; public static int Extra = 7; } public class Fresh { public static int N = 8; }";
            var edited = Compile(grown, "Lib");
            var dependencies = new Dictionary<string, PatchResult> { ["Lib"] = PatchBuilder.Build(Compile(lib, "Lib"), edited, "Lib", 1, null) };
            PatchResult Use(string read) => PatchBuilder.Build(Compile("public class Use { public int Get() => Lib.Old; }", "Sample", edited), Compile("public class Use { public int Get() => " + read + "; }", "Sample", edited), "Sample", 1, null, dependencies: dependencies);

            var field = Use("Lib.Extra");
            True(field.Verdict == "applied", field.Verdict);
            using (var patch = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(field.Dll)))
                True(patch.GetMemberReferences().All(m => m.Name != "Extra"), "the loaded assembly has no such field");
            Same(new[] { "Fresh is new in another assembly, which Unity has not compiled yet" }, Use("Fresh.N").Unsupported);

            // The dispatcher of a new virtual method is in the patch of its own assembly, which knows no class of this one.
            var top = Compile("public class Top { public int Run() => V(); protected virtual int V() => 1; } public interface IFace { int B() => 1; }", "Lib");
            dependencies["Lib"] = PatchBuilder.Build(Compile("public class Top { public int Run() => 1; } public interface IFace { }", "Lib"), top, "Lib", 1, null);
            PatchResult Sub(string code) => PatchBuilder.Build(Compile("public class Sub : Top, IFace { }", "Sample", top), Compile("public class Sub : Top, IFace { " + code + " }", "Sample", top), "Sample", 1, null, dependencies: dependencies);
            True(Sub("protected override int V() => 2;").Verdict == "not_applied", "an override nobody calls is said to run");
            True(Sub("public int B() => 2;").Verdict == "not_applied", "an implementation nobody calls is said to run");
        }

        // Runs each snippet for real, beside the baseline and the patch and not the edited assembly. No detour is in.
        private static void ASnippetReachesWhatAPatchAdded()
        {
            const string was = "namespace N { public class Host { public int A; public static int Old() => 1; public class In { } } public struct Pair { public int X; } public class Box<T> { public T V; } public enum Mode { On } }";
            const string now = "namespace N { public class Host { public int A; public static int Old() => 1; public class In { public int Six() => 6; public class Deep { public int N = 7; } }"
                + " public Host() { } public Host(int a) { A = a; } public int Two() => A + 2; public static int Twice(int n, int times = 2) => n * times; public static T Same<T>(T v) => v; public int Prop { get; set; }"
                + " public int Field; public static string Name = null; public volatile int Flag; public int Flags() { Flag = 4; return Flag; } public const int Max = 9; public event System.Action Done; public void Fire() => Done(); public virtual string Say() => \"host\"; public class New { public int N = 5; public static T Id<T>(T v) => v; } public int this[int i] => i + A; public static Fresh Make() => new Fresh(); public static ref int Slot(int[] of) => ref of[1]; }"
                + " public struct Pair { public int X; public Pair(int x) { X = x + 1; } public int More() => ++X; public static Pair operator +(Pair a, Pair b) => new Pair(a.X + b.X); } public class Box<T> { public T V; public string Kind() => typeof(T).Name + V; public static U To<U>(T v, U u) => u; }"
                + " public enum Mode { On, Off } public class Fresh { public int Eight() => 8; public int Flags(Host h) { h.Flag = 2; return h.Flag + 1; } public Fresh Next; } public class Gen<T> { public T V; public class Sub { public string S() => typeof(T).Name; } } public static class Ext { public static int Plus(this Host h, int n) => h.A + n; } public interface INew { int I(); } }";
            var store = Compile(File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile()), "../../Editor/HotReload/FieldStore.cs")) + " namespace UnityEngine { public static class Debug { public static void LogWarning(object o) { } } }", "KitWright.HotReload.Editor");
            var baseline = Compile(was, "Sample");
            var patch = PatchBuilder.Build(baseline, Compile(now, "Sample"), "Sample", 1, null);
            True(patch.Dll != null, patch.Verdict + ": " + string.Join("; ", patch.Unsupported));
            var source = Compilation(now, "Sample");

            object Run(string code)
            {
                var image = Snippet(code, source, patch, new Dictionary<string, EarlierType>());
                var context = new System.Runtime.Loader.AssemblyLoadContext("snippet", isCollectible: true);
                foreach (var dll in new[] { store.Pe, baseline.Pe, OnThisRuntime(patch.Dll) }) context.LoadFromStream(new MemoryStream(dll));
                return context.LoadFromStream(new MemoryStream(image)).GetType("S").GetMethod("Run").Invoke(null, null);
            }

            foreach (var (expected, code) in new (object, string)[]
                     {
                         (3, "return new Host { A = 1 }.Two();"), (12, "return new Host(10).Two();"), (10, "return Host.Twice(5);"), ("x", "return Host.Same(\"x\");"),
                         (4, "var h = new Host(); h.Prop = 3; h.Prop++; return h.Prop;"), (7, "var h = new Host(); h.Field = 6; h.Field += 1; return h.Field;"),
                         (3, "var h = new Host(); h.Flag = 3; return h.Flag;"), (4, "return new Host().Flags();"), (3, "return new Fresh().Flags(new Host());"), (5, "var h = new Host(); int.TryParse(\"5\", out h.Field); return h.Field;"),
                         ("n", "Host.Name = \"n\"; return Host.Name;"), (9, "return Host.Max;"), (1, "var n = 0; var h = new Host(); h.Done += () => n++; h.Fire(); return n;"),
                         ("host", "return new Host().Say();"), (5, "return new Host.New().N;"), (2, "return Host.New.Id(2);"), (6, "return new Host.In().Six();"), (7, "return new Host.In.Deep().N;"),
                         (5, "return new Host(2)[3];"), (8, "return Host.Make().Eight();"), (8, "return new Fresh { Next = new Fresh() }.Next.Eight();"), (4, "var a = new[] { 1, 2 }; Host.Slot(a) = 4; return a[1];"),
                         (5, "var p = new Pair(3); p.More(); return p.X;"), (5, "return new Pair(4).X;"), (6, "return (new Pair(1) + new Pair(2)).X;"),
                         ("Int323", "return new Box<int> { V = 3 }.Kind();"), ("Stringq", "return new Box<string> { V = \"q\" }.Kind();"), ('c', "return Box<int>.To(1, 'c');"),
                         ("Off", "return Mode.Off == (Mode)1 ? \"Off\" : \"\";"), ("String", "return new Gen<string>.Sub().S();"), (2, "return new Gen<Fresh[]> { V = new Fresh[2] }.V.Length;"),
                         (6, "return new Host(4).Plus(2);"), (12, "System.Func<int> f = new Host(10).Two; return f();"), (6, "System.Func<int, int, int> f = Host.Twice; return f(2, 3);"),
                         (3, "return new[] { 1, 2 }.Select(n => new Host(n).Two()).Count(n => n > 3) + 2;"), (11, "return new Mine().I();"), (12, "return new Mine().Say(12);"), (typeof(int), "return new List<Fresh>().Count.GetType();"),
                         ("N.Fresh", "return typeof(Fresh).FullName;"), (40, "var s = 0; for (var i = 0; i < 2; i++) { " + string.Concat(Enumerable.Repeat("new Host(1).Two(); ", 30)) + " s += 20; } return s;"),
                     })
            {
                object got;
                try { got = Run(code); }
                catch (Exception e) { got = (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message; }
                True(Equals(got, expected), $"{code} gave {got}");
            }

            foreach (var code in new[] { "System.Func<int> f = new Pair().More; return f();", "System.Linq.Expressions.Expression<System.Func<int>> e = () => new Host().Two(); return e;", "return new Sub().Say();" })
            {
                try { Run(code); }
                catch (NotSupportedException) { continue; }
                throw new Exception("not refused: " + code);
            }

            // Renamed: the loaded type has the field under its old name.
            baseline = Compile("namespace N { public class Host { public int A; } }", "Sample");
            source = Compilation("namespace N { public class Host { public int B; } }", "Sample");
            patch = PatchBuilder.Build(baseline, Compile("namespace N { public class Host { public int B; } }", "Sample"), "Sample", 1, null);
            True(patch.Dll == null || Equals(Run("var h = new Host(); h.B = 2; return h.B;"), 2), "a renamed field is not found");
        }

        // The class a patch makes bare objects with is in Mono's core library, and here in another.
        private static byte[] OnThisRuntime(byte[] dll)
        {
            using var module = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(dll));
            var formatters = new Mono.Cecil.AssemblyNameReference("System.Runtime.Serialization.Formatters", new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(formatters);
            foreach (var t in module.GetTypeReferences().Where(t => t.Name == "FormatterServices")) t.Scope = formatters;
            var output = new MemoryStream();
            module.Write(output);
            return output.ToArray();
        }

        private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = null) => path;

        private static byte[] Snippet(string code, CSharpCompilation source, PatchResult patch, Dictionary<string, EarlierType> earlier)
        {
            var extra = source.SyntaxTrees[0].ToString().Contains("INew") ? " public class Mine : INew { public int I() => 11; public virtual int Say(int n) => n; } public class Sub : Host { public override string Say() => \"sub\"; }" : "";
            if (!code.Contains("Sub().Say")) extra = extra.Replace(" public class Sub : Host { public override string Say() => \"sub\"; }", "");
            var edited = new EditedAssembly(source, patch.Dll == null ? null : patch, earlier);
            var compilation = Compilation("using System.Collections.Generic; using System.Linq; using N; public static class S { public static object Run() { " + code + " } }" + extra, "Snippet").AddReferences(edited.Source);
            using var pe = new MemoryStream();
            var emitted = compilation.Emit(pe, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded));
            True(emitted.Success, code + ": " + string.Join("; ", emitted.Diagnostics));
            return PatchBuilder.Reach(pe.ToArray(), new Dictionary<string, EditedAssembly> { ["Sample"] = edited });
        }

        private static void SlimPatchesTheCallersOfANewOverload() => SlimPatches(
            new[] { "public class Host { public static int M(long x) => 1; }", "public class Use { public int Get() => Host.M(5); }" },
            "public class Host { public static int M(long x) => 1; public static int M(int x) => 2; }", "Use::Get");

        private static void SlimPatchesTheCallersOfANewConstructor() => SlimPatches(
            new[] { "public class Host { public int V; public Host(long x) { V = 1; } }", "public class Use { public int Get() => new Host(5).V; }" },
            "public class Host { public int V; public Host(long x) { V = 1; } public Host(int x) { V = 2; } }", "Use::Get");

        // The debug info of a new type names types as well: here the edited class, which the patch does not carry.
        private static void NewTypeMayNameAnEditedTypeInItsDebugInfo()
        {
            var after = "using static Host; using Kind = Host.Mode;"
                + "public class Host { public enum Mode { On, Off } public static int One() => 1; }"
                + "public class Added { public int Get() { const Kind kind = Kind.Off; return One() + (int)kind; } }";

            var result = PatchBuilder.Build(Compile("public class Host { public enum Mode { On, Off } public static int One() => 2; }"), Compile(after), "Sample", 1, null);

            True(result.Dll != null, "no patch: " + result.Verdict);
        }

        private static void DebugInfoOfLambdasSurvivesToo()
        {
            var after = "using static Host; public class Host { public static int One() => 1; public System.Func<int> Get() { var k = 2; return () => One() + k; } }";

            var result = PatchBuilder.Build(Compile("public class Host { public static int One() => 1; }"), Compile(after), "Sample", 1, null);

            True(result.Dll != null, "no patch: " + result.Verdict);
        }

        private static void SlimCallsAnEditedExtensionMethod() => SlimCompiles(
            new[] { "public static class Ext { public static int Twice(this int n) => n * 2; }", "public class Use { public int Get() => 0; }" },
            "public static class Ext { public static int Twice(this int n) => n + n; }", "public class Use { public int Get() => 2.Twice(); }");

        private static void SlimReachesANewMemberThroughAnUneditedType()
        {
            SlimCompiles(
                new[] { "public class Shop { }", "public class Panel { }", "public class Root { public Shop Shop = new Shop(); }" },
                "public class Shop { public int Open; }", "public class Panel { public int Get(Root root) => root.Shop.Open; }");
            SlimCompiles(
                new[] { "public class Shop { }", "public class Mini : Mid { }", "public class Panel { }", "public class Mid : Shop { }" },
                "public class Shop { protected int Open; public static int All; }", "public class Mini : Mid { public int Get() => Open; }", "public class Panel { public int Get() => Mid.All; }");
        }

        private static void SlimMeetsAConstraintThroughAnUneditedBase() => SlimCompiles(
            new[] { "public class Config { }", "public class MyConfig : Base { }", "public class Base : Config { }" },
            "public class Config { public int Added; }", "public class MyConfig : Base { } public class Op<T> where T : Config { } public class MyOp : Op<MyConfig> { }");

        private static void SlimOverridesAPropertyOfAnEditedType() => SlimCompiles(
            new[] { "public enum Kind { None }", "public class Ice : Mechanic { public override Kind Kind => Kind.None; }", "public abstract class Mechanic { public abstract Kind Kind { get; } }" },
            "public enum Kind { None, Ice }", "public class Ice : Mechanic { public override Kind Kind => Kind.Ice; }");

        private static void SlimKeepsTheOtherHalfOfADeletedPartial() => SlimCompiles(
            new[] { "public partial class Half { public int One() => 1; }", "public class Other { }", "public partial class Half { public int Two() => 2; }" },
            null, "public class Other { public int Get() => new Half().Two(); }");

        private static void SlimPatchesTheFilesThatCopiedAValue()
        {
            foreach (var (before, after, use) in new[]
                     {
                         ("public class Sizes { public const int Logo = 1; }", "public class Sizes { public const int Logo = 2; }", "Sizes.Logo"),
                         ("public enum Step { Last }", "public enum Step { First, Last }", "(int)Step.Last"),
                         ("public class Host { public static int Twice(int n = 1) => n * 2; }", "public class Host { public static int Twice(int n = 2) => n * 2; }", "Host.Twice()"),
                     })
                SlimPatches(new[] { before, "public class Use { public int Get() => " + use + "; }", "public class Other { }" }, after, "Use::Get");
        }

        private static void SlimPatchesAnOverrideOfAnUneditedBase()
        {
            const string middle = "public class Middle : Panel { }", panel = "public class Panel { public virtual int Show() => 1; }", card = "public class Card : Middle { public override int Show() => 2; }";
            SlimPatches(new[] { "public class Card : Middle { }", middle, panel }, card, "Panel::Show");
            SlimPatches(new[] { middle + "public class Card : Middle { }", panel }, middle + card, "Panel::Show");
        }

        private static void SlimPatchesAValueAgainInAFileThatCameBack() => InTempDir(dir =>
        {
            var use = "public class Use { public int Get() => Sizes.Logo; }";
            var (build, baseline) = Baseline(dir, new[] { "public class Sizes { public const int Logo = 1; }", use });
            build.SetSource(At(dir, 0), "public class Sizes { public const int Logo = 2; }");
            Slim(dir, build, baseline, out _);
            build.SetSource(At(dir, 1), null);
            Slim(dir, build, baseline, out _);
            build.SetSource(At(dir, 1), use);

            var result = Slim(dir, build, baseline, out var note);

            True(result != null && result.Members.Any(m => m.Contains("Use::Get")), note ?? "Use::Get is not in the patch");
        });

        private static void ADeletedTypeStillNamedIsUsed() => InTempDir(dir =>
        {
            var (build, baseline) = Baseline(dir, new[]
            {
                "public class Used { }", "public class Unused { }", "public static class Ext { public static int Twice(this int n) => n * 2; }", "public class Use { public Used One; public int Get() => 2.Twice(); }",
            });
            build.SetSource(At(dir, 1), null);
            True(!build.UsesDeletedType(baseline.Pe), "Unused is named nowhere");
            build.SetSource(At(dir, 2), null);
            True(build.UsesDeletedType(baseline.Pe), "an extension method is called without the name of its class");
            build.SetSource(At(dir, 2), "public static class Ext { public static int Twice(this int n) => n * 2; }");
            build.SetSource(At(dir, 0), null);
            True(build.UsesDeletedType(baseline.Pe), "Use names Used");
        });

        private static void SlimLeavesAnUnnamedCallToTheWholeAssembly() => InTempDir(dir =>
        {
            var bag = "public class Bag : System.Collections.IEnumerable { public System.Collections.IEnumerator GetEnumerator() => null; public void Add(int x, int y = 1) { } }";
            var (build, baseline) = Baseline(dir, new[] { bag, "public class Use { public Bag Get() => new Bag { 5 }; }" });
            build.SetSource(At(dir, 0), bag.Replace("y = 1", "y = 2"));

            True(Slim(dir, build, baseline, out _) == null, "a collection initializer calls Add without its name");
        });

        private static void SlimLeavesANewOperatorToTheWholeAssembly() => InTempDir(dir =>
        {
            var (build, baseline) = Baseline(dir, new[] { "public class Eq { }", "public class Use { public bool Get(Eq a, Eq b) => a == b; }" });
            build.SetSource(At(dir, 0), "public class Eq { public static bool operator ==(Eq a, Eq b) => true; public static bool operator !=(Eq a, Eq b) => false; }");

            True(Slim(dir, build, baseline, out _) == null, "a == b names no method");
        });

        private static void ARecompiledReferenceIsReadAgain() => InTempDir(dir =>
        {
            var lib = Path.Combine(dir, "Lib.dll");
            File.WriteAllBytes(lib, Compile("public static class Lib { public static int Old() => 1; }", "Lib").Pe);
            var rsp = new Rsp { ProjectRoot = dir, Out = "Sample.dll", LangVersion = "9.0" };
            rsp.References.Add(typeof(object).Assembly.Location);
            rsp.References.Add(lib);
            File.WriteAllText(At(dir, 0), "public class Use { public int Get() => Lib.Old(); }");
            rsp.Sources.Add(At(dir, 0));
            var build = new AssemblyBuild(rsp);
            build.Load();
            True(!build.ReloadReferences(), "nothing changed");

            File.WriteAllBytes(lib, Compile("public static class Lib { public static int Old() => 1; public static int Extra = 7; }", "Lib").Pe);
            File.SetLastWriteTimeUtc(lib, File.GetLastWriteTimeUtc(lib).AddSeconds(5));
            build.SetSource(At(dir, 0), "public class Use { public int Get() => Lib.Extra; }");

            True(build.ReloadReferences(), "the new dll is not seen");
            build.RunGenerators();
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var emitted = build.Emit(pe, pdb);
            True(emitted.Success, string.Join("; ", emitted.Diagnostics));
        });

        private static void UnitysOwnDllIsTheBaseline() => InTempDir(dir =>
        {
            const string other = "internal static class Other { internal static int One() => 1; }";
            const string use = "public class Use { public int Get() => Other.One(); }";
            var (build, _) = Baseline(dir, new[] { use, other });
            var built = Path.Combine(dir, "Sample.dll");
            var loaded = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "Library", "ScriptAssemblies")).FullName, "Sample.dll");
            void Write(string file, Image image)
            {
                File.WriteAllBytes(file, image.Pe);
                File.WriteAllBytes(Path.ChangeExtension(file, ".pdb"), image.Pdb);
            }
            var unity = Compile(use + " " + other);
            // Its debug info names one file with both texts, so only the time says that these two are in it.
            for (var i = 0; i < 2; i++) File.SetLastWriteTimeUtc(At(dir, i), DateTime.UtcNow.AddHours(-1));

            Write(built, unity);
            Write(loaded, Compile(use + " " + other));
            True(build.UnityBaseline() == null, "the dll of another compile is taken");

            Write(loaded, unity);
            var baseline = build.UnityBaseline();
            True(baseline != null, "Unity's dll is not taken");
            // Unity's dll names no friend, and the edited file still has to reach the internals of the others.
            build.SetSource(At(dir, 0), "public class Use { public int Get() => Other.One() + 1; }");
            var result = Slim(dir, build, baseline, out var note);
            True(result != null && result.Members.Any(m => m.Contains("Use::Get")), note);

            File.SetLastWriteTimeUtc(At(dir, 1), File.GetLastWriteTimeUtc(built).AddSeconds(5));
            True(build.UnityBaseline() == null, "a source was saved after the compile");

            // Saved again with the text it was compiled from.
            Write(built, Baseline(dir, new[] { use, other }).baseline);
            File.WriteAllText(At(dir, 0), use, System.Text.Encoding.UTF8);
            File.WriteAllText(At(dir, 1), other, System.Text.Encoding.UTF8);
            File.SetLastWriteTimeUtc(At(dir, 1), File.GetLastWriteTimeUtc(built).AddSeconds(5));
            Same(Array.Empty<string>(), AssemblyBuild.NotIn(built, new[] { At(dir, 0), At(dir, 1) }));
            File.WriteAllText(At(dir, 1), other + " ");
            foreach (var seconds in new[] { 5, -5 }) // the second: saved after the compiler had read it
            {
                File.SetLastWriteTimeUtc(At(dir, 1), File.GetLastWriteTimeUtc(built).AddSeconds(seconds));
                Same(new[] { At(dir, 1) }, AssemblyBuild.NotIn(built, new[] { At(dir, 0), At(dir, 1) }));
            }
            Same(new[] { other, null }, new[] { AssemblyBuild.TextIn(built, At(dir, 1), new[] { null, other + " ", other }), AssemblyBuild.TextIn(built, At(dir, 1), new[] { other + " " }) });
            File.Copy(built, loaded, true);
            True(build.UnityBaseline() == null && build.UnityBaseline(new[] { At(dir, 1) }) != null, "the dll is Unity's own once the late file has its compiled text back");
        });

        private static void APostProcessedDllIsTheLoadedOne()
        {
            string Source(int n) => "public class A { class In { int X() => 1; } public int Get() => " + n + "; } public class B { public int F; public int Get() => " + n + "; }"
                + "public class C { public void Set(B b) { b.F = 1; } } public class D { public void Set(B b) { if (b.F == " + n + ") b.F = 2; } }";
            PatchResult Patched(Action<Mono.Cecil.ModuleDefinition> process, string edited, out Mono.Cecil.ModuleDefinition loaded)
            {
                var baseline = Compile(Source(1));
                using var module = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(baseline.Pe));
                module.Types.Add(new Mono.Cecil.TypeDefinition("", "Registration", Mono.Cecil.TypeAttributes.Class, module.TypeSystem.Object));
                process(module);
                var written = new MemoryStream();
                module.Write(written);
                baseline.Loaded = written.ToArray();
                loaded = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(baseline.Loaded));
                return PatchBuilder.Build(baseline, Compile(Source(1).Replace(edited, edited.Replace("1", "3"))), "Sample", 1, null);
            }

            var result = Patched(m => { }, "Get() => 1", out var now);
            True(result.Verdict == "applied", string.Join("; ", result.Unsupported));
            Same(result.Detours.Select(d => d.Original), result.Detours.Select(d => ((Mono.Cecil.MethodDefinition)now.LookupToken(d.Token)).FullName));

            // As Mirror does with a synced field: what writes it calls something else.
            void Sync(Mono.Cecil.ModuleDefinition module)
            {
                var set = module.GetType("C").Methods.Single(m => m.Name == "Set").Body;
                set.Instructions.Single(i => i.OpCode.Name == "stfld").OpCode = Mono.Cecil.Cil.OpCodes.Pop;
            }
            True(Patched(Sync, "public class A { class In { int X() => 1", out _).Verdict == "applied", "code the post-processor left alone");
            True(Patched(Sync, "b.F = 1", out _).Verdict == "not_applied", "the edited method was changed after the compile");
            True(Patched(Sync, "b.F == 1", out _).Verdict == "not_applied", "the edit uses a field whose uses are replaced");
        }

        private static PatchResult Slim(string dir, AssemblyBuild build, Image baseline, out string note) =>
            PatchServer.SlimPatch(build, new[] { At(dir, 0) }, baseline, () => new BaselineModule(baseline, build.CecilResolver(false)), "Sample", 1, null, new Carried(), out note);

        private static void SlimPatches(string[] files, string edit, string member) => InTempDir(dir =>
        {
            var (build, baseline) = Baseline(dir, files);
            build.SetSource(At(dir, 0), edit);

            var result = Slim(dir, build, baseline, out var note);

            True(result != null, note);
            True(result.Members.Any(m => m.Contains(member)), $"{member} is not in the patch: {string.Join("; ", result.Members)}");
        });

        // Builds the files as one assembly, edits the first ones (null deletes the file) and compiles the edits alone.
        private static void SlimCompiles(string[] files, params string[] edits) => InTempDir(dir =>
        {
            var (build, baseline) = Baseline(dir, files);
            for (var i = 0; i < edits.Length; i++) build.SetSource(At(dir, i), edits[i]);

            var image = build.EmitSlim(Enumerable.Range(0, edits.Length).Where(i => edits[i] != null).Select(i => At(dir, i)), baseline.Pe, out var errors);

            True(image != null, string.Join("; ", errors));
            using var patched = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(image.Pe));
            True(edits[0] != null || patched.GetType("Half") is { } half && half.Methods.All(m => m.Name != "One"), "the deleted half is still there");
        });

        private static string At(string dir, int file) => Path.Combine(dir, file + ".cs");

        private static (AssemblyBuild build, Image baseline) Baseline(string dir, string[] files)
        {
            var rsp = new Rsp { ProjectRoot = dir, Out = "Sample.dll", LangVersion = "9.0" };
            rsp.References.Add(typeof(object).Assembly.Location);
            for (var i = 0; i < files.Length; i++)
            {
                File.WriteAllText(At(dir, i), files[i]);
                rsp.Sources.Add(At(dir, i));
            }
            var build = new AssemblyBuild(rsp);
            build.Load();
            build.RunGenerators();
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            True(build.Emit(pe, pdb).Success, "the baseline does not compile");
            return (build, new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() });
        }

        private static Image Compile(string source, string name = "Sample", params Image[] references)
        {
            var compilation = Compilation(source, name, references);
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var emitted = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            True(emitted.Success, string.Join("; ", emitted.Diagnostics));
            return new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() };
        }

        private static CSharpCompilation Compilation(string source, string name, params Image[] references) =>
            CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(SourceText.From(source, System.Text.Encoding.UTF8), path: "Sample.cs") },
                references.Select(r => MetadataReference.CreateFromImage(r.Pe)).Concat(new[] { typeof(object).Assembly, typeof(System.Linq.Enumerable).Assembly, typeof(System.Linq.Expressions.Expression).Assembly, System.Reflection.Assembly.Load("System.Runtime") }.Select(x => MetadataReference.CreateFromFile(x.Location))), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        private static void Outcome(string dir, int n, string assembly, string verdict = "applied", bool patch = false, int requires = 0, string mode = "slim")
        {
            string Dll(int of) => Path.Combine(dir, $"patch-X-{of}.dll");
            var outcome = new Dictionary<string, object> { ["assembly"] = assembly, ["verdict"] = verdict, ["mode"] = mode };
            if (patch)
            {
                outcome["patch"] = Dll(n);
                outcome["requires"] = requires == 0 ? Array.Empty<string>() : new[] { $"X.kw{requires}\t{Dll(requires)}" };
                File.WriteAllText(Dll(n), "");
                File.WriteAllText(Path.ChangeExtension(Dll(n), ".pdb"), "");
            }
            File.WriteAllText(Path.Combine(dir, $"outcome-{n:D6}.json"), JsonSerializer.Serialize(outcome));
        }

        private static int[] Numbers(string dir, string pattern) => Directory.GetFiles(dir, pattern)
            .Select(f => int.Parse(Path.GetFileNameWithoutExtension(f).Split('-').Last())).OrderBy(n => n).ToArray();

        private static void Same<T>(IEnumerable<T> expected, IEnumerable<T> actual) =>
            True(expected.SequenceEqual(actual), $"expected [{string.Join(",", expected)}], got [{string.Join(",", actual)}]");

        private static void True(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void InTempDir(Action<string> test)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-patch-tests-" + Guid.NewGuid().ToString("N"))).FullName;
            try { test(dir); }
            finally { Directory.Delete(dir, true); }
        }
    }
}
