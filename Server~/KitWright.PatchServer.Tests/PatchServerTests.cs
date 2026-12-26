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
        private static int Main()
        {
            var failed = 0;
            foreach (var test in new Action[]
                     {
                         PruneKeepsWhatIsStillNeeded, PruneDropsAPatchTakenBack, QuietWaitLastsAsLongAsEventsKeepComing,
                         QuietWaitGivesUpOnEndlessEvents, ReferrersIsSafeAcrossThreads, OnlyMembersOtherAssembliesUseCountAsUsed, InlinedCallersAreReachedUnlessAnotherAssemblyUsesThem, AFieldInitializerReachesTheCodeThatMakesADerivedObject, AnEarlierPatchKeepsItsInlinedCopy,
                         TheReadersOfAReadonlyStaticAreCompiledAgain, AWholeStaticConstructorIsNamedByItsCode, WhatBurstCodeCallsCountsAsBurstCode, NewTypeMayNameAnEditedTypeInItsDebugInfo,
                         ALambdaAddedInFrontLeavesTheOthersTheirCode, VersionsOnlyTheEditUsesAreDetoured, StaticInitializersKeepTheState, WhatAPatchCannotCarryIsReported,
                         RunningStateMachinesKeepTheirCode, AConstantCopiedIntoAnotherAssemblyIsReported, MembersNewInAnotherAssemblyAreReachedOrReported, SlimPatchesTheCallersOfANewOverload, SlimPatchesTheCallersOfANewConstructor, SlimLeavesANewOperatorToTheWholeAssembly,
                         DebugInfoOfLambdasSurvivesToo, SlimCallsAnEditedExtensionMethod, SlimReachesANewMemberThroughAnUneditedType,
                         SlimMeetsAConstraintThroughAnUneditedBase, SlimOverridesAPropertyOfAnEditedType, SlimKeepsTheOtherHalfOfADeletedPartial,
                         SlimPatchesTheFilesThatCopiedAValue, SlimPatchesAnOverrideOfAnUneditedBase,
                         SlimPatchesAValueAgainInAFileThatCameBack, ADeletedTypeStillNamedIsUsed, SlimLeavesAnUnnamedCallToTheWholeAssembly,
                         ARecompiledReferenceIsReadAgain, UnitysOwnDllIsTheBaseline,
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

        private static PatchResult Edit(string before, string after, Func<string, bool> usedByOthers = null, params string[] ran) =>
            PatchBuilder.Build(Compile(before), Compile(after), "Sample", 1, null, usedByOthers, carried: new Carried(ran));

        private static void ALambdaAddedInFrontLeavesTheOthersTheirCode()
        {
            string Lambdas(string code) => "public class Host { public System.Func<int> Kept; public int Run() { " + code + " } }";
            var before = Lambdas("\nSystem.Func<int> b = () => 2; Kept = b; return b();");

            var added = Edit(before, Lambdas("System.Func<int> a = () => 1;\nSystem.Func<int> b = () => 2; Kept = b; return a() + b();"));
            True(added.Verdict == "applied" && added.Detours.All(d => !d.Original.Contains(">b__")), "the loaded lambda gets the code of the new one");
            True(Edit(before, Lambdas("System.Func<int> b = () => 3; Kept = b; return b();")) is { Verdict: "applied" } edited && edited.Detours.Any(d => d.Original.Contains(">b__")), "the edited lambda is not patched");
            True(Edit(before, Lambdas("System.Func<int> a = () => 1; System.Func<int> b = () => 3; Kept = b; return a() + b();")).Partial.Single().StartsWith("EditLambda: "), "a guess is not reported");
        }

        private static void VersionsOnlyTheEditUsesAreDetoured()
        {
            string Source(string text, string calls) => "public class Host { public static string Name<T>() => \"" + text + "\" + typeof(T).Name; public static string Run() => " + calls + "; }"
                + "public class Box<T> { public virtual string Of() => \"" + text + "\" + typeof(T).Name; }";
            IEnumerable<string> Versions(PatchResult result, string method) => result.Detours.Single(d => d.Original.Contains(method)).Instantiations.OrderBy(x => x, StringComparer.Ordinal);

            var result = Edit(Source("a", "Name<int>()"), Source("b", "Name<int>() + Name<long>() + Name<(int, byte[])>() + new Box<byte>().Of()"));

            Same(new[] { "System.Int32", "System.Int64", "System.Object", "System.ValueTuple`2[System.Int32,System.Byte[]]" }, Versions(result, "::Name"));
            Same(new[] { "System.Byte", "System.Object" }, Versions(result, "::Of"));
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
            const string shared = "public interface IHas { int M(); } public class Base { public virtual int V() => 1; } ";
            Reports("RemoveOverride: Host::IHas.M", shared + "public class Host : IHas { int IHas.M() => 2; public int M() => 1; }", shared + "public class Host : IHas { public int M() => 1; }");

            string Derived(string v) => shared + "public class Host : Base { " + v + " }";
            True(Edit(Derived("public sealed override int V() => 2;"), Derived("")).Detours.Count == 1, "a removed sealed override still runs");
            True(Edit(Derived("public override int V() => 2;"), Derived("public new int V() => 2;")).Verdict == "not_applied", "an override turned into a new method");
            True(Edit(Derived("public new int V() => 2;"), Derived("public override int V() => 2;")).Verdict == "not_applied", "a new method turned into an override");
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
        });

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
            var compilation = CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(SourceText.From(source, System.Text.Encoding.UTF8), path: "Sample.cs") },
                references.Select(r => MetadataReference.CreateFromImage(r.Pe)).Append(MetadataReference.CreateFromFile(typeof(object).Assembly.Location)), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var emitted = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            True(emitted.Success, string.Join("; ", emitted.Diagnostics));
            return new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() };
        }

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
