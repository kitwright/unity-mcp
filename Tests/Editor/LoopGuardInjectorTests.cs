// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class LoopGuardInjectorTests
    {
        private static string Inject(string source)
        {
            var type = typeof(LoopBudgetGuard).Assembly.GetType("KitWright.Editor.Tools.Scripting.LoopGuardInjector");
            var method = type.GetMethod("Inject", BindingFlags.Public | BindingFlags.Static);
            return (string)method.Invoke(null, new object[] { source });
        }

        private const string Check = "global::KitWright.Editor.Tools.Scripting.LoopBudgetGuard.Check(";

        [Test]
        public void WrapsWhileCondition()
        {
            Assert.AreEqual("while (" + Check + "i < 10)) { }", Inject("while (i < 10) { }"));
        }

        [Test]
        public void WrapsForCondition()
        {
            Assert.AreEqual("for (var i = 0;" + Check + " i < n); i++) { }",
                Inject("for (var i = 0; i < n; i++) { }"));
        }

        [Test]
        public void EmptyForConditionBecomesConstantCheck()
        {
            Assert.AreEqual("for (;" + Check + "true);) { }", Inject("for (;;) { }"));
        }

        [Test]
        public void GuardsDoWhileThroughItsCondition()
        {
            Assert.AreEqual("do { } while (" + Check + "keep));", Inject("do { } while (keep);"));
        }

        [Test]
        public void GuardsSingleStatementBodyWithoutTouchingIt()
        {
            Assert.AreEqual("while (" + Check + "x)) i++;", Inject("while (x) i++;"));
        }

        [Test]
        public void KeepsAVariableTheConditionDeclaresAssignedInTheBody()
        {
            Assert.AreEqual("while (" + Check + "true) && (queue.TryDequeue(out var x))) Use(x);",
                Inject("while (queue.TryDequeue(out var x)) Use(x);"));
            Assert.AreEqual("for (;" + Check + "true) && ( node is Leaf leaf); node = leaf.Next) { }",
                Inject("for (; node is Leaf leaf; node = leaf.Next) { }"));
        }

        [Test]
        public void LeavesForeachAlone()
        {
            const string source = "foreach (var x in items) { }";
            Assert.AreEqual(source, Inject(source));
        }

        [Test]
        public void IgnoresKeywordsInsideLiteralsAndComments()
        {
            const string source = "var s = \"while (true)\"; // for (;;)\n/* while (x) */ var v = @\"for (;;)\";";
            Assert.AreEqual(source, Inject(source));
        }

        // @$"" is as legal as $@"" and the scanner used to read only the latter, so the @$"" case
        // fell through as "not a string" and the keyword inside it was rewritten as code.
        [Test]
        public void IgnoresKeywordsInsideEveryInterpolatedVerbatimSpelling()
        {
            const string source = "var a = $@\"while (x)\"; var b = @$\"for (;;)\"; var c = $\"while (y)\";";
            Assert.AreEqual(source, Inject(source));
        }

        [TestCase("var s = \"\"\" a \"while (x)\" b \"\"\";")]
        [TestCase("var s = $$\"\"\" {\"a\": \"void F() { while (x) }\"} \"\"\";")]
        public void LeavesARawStringAlone(string source)
        {
            Assert.AreEqual(source, Inject(source));
            Assert.AreEqual(source, GuardRecursion(source));
        }

        [Test]
        public void AnApostropheInADirectiveHidesNoCode()
        {
            Assert.AreEqual("#region Don't stop\nwhile (" + Check + "x)) { }\nvoid R() {" + Body + " }\n#endregion",
                GuardRecursion(Inject("#region Don't stop\nwhile (x) { }\nvoid R() { }\n#endregion")));
        }

        [Test]
        public void IgnoresIdentifiersThatMerelyStartWithAKeyword()
        {
            const string source = "var formatter = whileHelper(2);";
            Assert.AreEqual(source, Inject(source));
        }

        [Test]
        public void GuardsNestedLoops()
        {
            var result = Inject("while (a) { for (i = 0; i < n; i++) { } }");
            Assert.AreEqual(2, CountOccurrences(result, Check));
        }

        [Test]
        public void SkipsSemicolonsNestedInsideTheForHeader()
        {
            var result = Inject("for (var i = f(() => { g(); }); i < n; i++) { }");
            Assert.IsTrue(result.Contains(Check + " i < n)"), result);
        }

        [Test]
        public void CheckThrowsOnceTheBudgetIsSpent()
        {
            Begin(TimeSpan.Zero);
            try
            {
                var stopped = Assert.Throws<TimeoutException>(() =>
                {
                    for (var i = 0; LoopBudgetGuard.Check(true); i++)
                        if (i > 10000) Assert.Fail("guard never fired");
                });
                StringAssert.Contains("timeout_seconds", stopped.Message);
            }
            finally { End(); }
        }

        [Test]
        public void CheckIsInertOutsideASnippet()
        {
            End();
            Assert.IsTrue(LoopBudgetGuard.Check(true));
            Assert.IsFalse(LoopBudgetGuard.Check(false));
        }

        private const string Body = "global::KitWright.Editor.Tools.Scripting.LoopBudgetGuard.EnterBody();";
        private const string Deeper = "global::KitWright.Editor.Tools.Scripting.LoopBudgetGuard.Deeper().Of(";

        private static string GuardRecursion(string source) => LoopGuardInjector.GuardRecursion(source);

        [TestCase("void R() { R(); }", "void R() {" + Body + " R(); }")]
        [TestCase("Walk<T>(T x) { }", "Walk<T>(T x) {" + Body + " }")]
        [TestCase("f = x => { f(x); };", "f = x => {" + Body + " f(x); };")]
        [TestCase("int P { get { return P; } }", "int P { get {" + Body + " return P; } }")]
        [TestCase("int P { [X] get => P; }", "int P { [X] get { " + Body + " return  P; } }")]
        [TestCase("int P { [A(new[] { 1 })][B] get { return P; } }", "int P { [A(new[] { 1 })][B] get {" + Body + " return P; } }")]
        [TestCase("int P { [X] readonly get => P; }", "int P { [X] readonly get { " + Body + " return  P; } }")]
        [TestCase("static int R(int x) => R(x);", "static int R(int x) { " + Body + " return  R(x); }")]
        [TestCase("void R() => R();", "void R() { " + Body + "  R(); }")]
        [TestCase("public N(int v) => V = v;", "public N(int v) { " + Body + "  V = v; }")]
        [TestCase("Task R() => R();", "Task R() { " + Body + " return  R(); }")]
        [TestCase("async System.Threading.Tasks.Task R() => await R();", "async System.Threading.Tasks.Task R() { " + Body + "  await R(); }")]
        [TestCase("int P => P;", "int P { get { " + Body + " return  P; } }")]
        [TestCase("f = n => f(n - 1);", "f = n => " + Deeper + "f(n - 1));")]
        [TestCase("Action<int> f = null; f = n => f(n - 1);", "Action<int> f = null; f = n => { " + Body + " f(n - 1); };")]
        [TestCase("System.Action f = null; f = () => f();", "System.Action f = null; f = () => { " + Body + " f(); };")]
        [TestCase("void W<T>(T x) where T : class { W(x); }", "void W<T>(T x) where T : class {" + Body + " W(x); }")]
        [TestCase("T W<T, U>(T x) where T : new() where U : List<T> { }", "T W<T, U>(T x) where T : new() where U : List<T> {" + Body + " }")]
        [TestCase("T W<T>(T x) where T : struct => W(x);", "T W<T>(T x) where T : struct { " + Body + " return  W(x); }")]
        [TestCase("async UniTask R() => await R();", "async UniTask R() { " + Body + "  await R(); }")]
        [TestCase("async UniTask<int> R() => await R();", "async UniTask<int> R() { " + Body + " return  await R(); }")]
        public void GuardsEveryBodyThatCanRecurse(string source, string expected) =>
            Assert.AreEqual(expected, GuardRecursion(source));

        [TestCase("if (a) { } foreach (var x in y) { } switch (z) { } lock (o) { }")]
        [TestCase("var a = new Foo(1) { B = 2 }; var l = new List<int>() { 1 }; var n = new A.B() { };")]
        [TestCase("var w = new Outer<int>.Inner() { X = 1 }; var v = new A.B<C<D>>.E<F>() { };")]
        [TestCase("var s = x switch { int n => n, Circle c when c.Ok() => 1, _ => 0 };")]
        [TestCase("list.Select(x => x.name); Func<int> one = () => 1;")]
        [TestCase("class C<T> : B where T : class { } record P(int X) { } class D(int y) : B<int> { }")]
        [TestCase("var q = from t in xs where t.on select new { t.name };")]
        [TestCase("var s = \"void R() {\"; // void R() => R();")]
        public void LeavesOtherBracesAndArrowsAlone(string source) => Assert.AreEqual(source, GuardRecursion(source));

        [Test]
        public void CompileOrder_GivesUpTheLambdasBeforeTheWholeCheck()
        {
            const string both = "int R() { } f = n => f(n - 1);";

            CollectionAssert.AreEqual(
                new[] { "int R() {" + Body + " } f = n => " + Deeper + "f(n - 1));", "int R() {" + Body + " } f = n => f(n - 1);", both },
                LoopGuardInjector.CompileOrder(both).ToArray());
            CollectionAssert.AreEqual(new[] { "int R() {" + Body + " }", "int R() { }" }, LoopGuardInjector.CompileOrder("int R() { }").ToArray());
            CollectionAssert.AreEqual(new[] { "var x = 1;" }, LoopGuardInjector.CompileOrder("var x = 1;").ToArray());
        }

        [UnityTest]
        public IEnumerator RunawayRecursion_IsAnErrorThatNamesTheMethod()
        {
            const string shell = "public class Snippet {{ {0} public static object Run() {{ {1} }} }}";
            var cases = new[]
            {
                ("R", "static int R(int x) { return R(x + 1) + 1; }", "return R(0);"),
                ("R", "static int R(int x) => R(x + 1) + 1;", "return R(0);"),
                // An expression-bodied constructor or Task method beside it must not cost the check.
                ("R", "public int V; public Snippet() { } public Snippet(int v) => V = v; " +
                      "static System.Threading.Tasks.Task Done() => System.Threading.Tasks.Task.CompletedTask; " +
                      "static int R(int x) => R(new Snippet(x).V + 1) + 1;", "return R(0);"),
                ("R", "", "int R(int x) { return R(x + 1) + 1; } return R(0);"),
                ("a lambda in Run", "", "System.Func<int, int> f = null; f = x => f(x + 1) + 1; return f(0);"),
                ("a lambda in Run", "", "System.Action<int> f = null; f = x => f(x + 1); f(0); return 0;"),
                ("R", "static int R<T>(int x) where T : struct { return R<T>(x + 1) + 1; }", "return R<int>(0);"),
                // A lambda whose check does not compile must not cost the others theirs.
                ("R", "static int R(int x) => R(x + 1) + 1;",
                    "System.Func<int, System.Threading.Tasks.Task> f = null; f = async n => await f(n - 1); return R(0);"),
                ("P", "static int P { get { return P + 1; } }", "return P;"),
                ("A|B", "static int A(int x) => B(x) + 1; static int B(int x) => A(x) + 1;", "return A(0);"),
                ("R", "static System.Collections.Generic.IEnumerable<int> R() { foreach (var y in R()) yield return y; }",
                    "foreach (var v in R()) { } return 0;"),
            };
            LogAssert.ignoreFailingMessages = true;
            foreach (var (name, members, body) in cases)
            {
                var task = ScriptExecutionFunctions.ExecuteCode(string.Format(shell, members, body), skip_refresh: true);
                while (!task.IsCompleted) yield return null;

                var answer = JObject.FromObject(task.Result);
                var data = answer["data"];
                Assert.AreEqual("InsufficientExecutionStackException", (string)data["exception"], answer.ToString());
                StringAssert.IsMatch("stopped in '(" + name + ")'", (string)data["message"]);
                Assert.Less(answer.ToString().Length, 8000, "a recursion's stack is cut");
            }
        }

        // It took 7 s on Windows and minutes on Linux, whose stack is deeper.
        [Test]
        public void ARunawayMethodIsNamedAtOnce()
        {
            static int Deep(int x)
            {
                LoopBudgetGuard.EnterBody();
                return Deep(x + 1) + 1;
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var stopped = Assert.Throws<InsufficientExecutionStackException>(() => Deep(0));
            StringAssert.Contains("stopped in 'Deep'", stopped.Message);
            Assert.Less(watch.Elapsed.TotalSeconds, 2);
        }

        // The second snippet does not compile with the recursion check in it: it runs without, its errors its own.
        [UnityTest]
        public IEnumerator HonestRecursion_AndSnippetsTheCheckCannotRead_StillRun()
        {
            foreach (var (code, expected) in new[]
            {
                ("int Sum(int n) => n == 0 ? 0 : 1 + Sum(n - 1);\nreturn Sum(5000);", "5000"),
                ("System.Action<int> f = null; int hits = 0; f = n => Hit(n > 0 ? f : null, ref hits);\nf(1); return hits;\n" +
                 "void Hit(System.Action<int> next, ref int h) { h++; next?.Invoke(0); }", "2"),
            })
            {
                var task = ScriptExecutionFunctions.ExecuteCode(code, skip_refresh: true);
                while (!task.IsCompleted) yield return null;

                var answer = JObject.FromObject(task.Result);
                Assert.AreEqual(expected, (string)answer["data"]["result"], answer.ToString());
            }
        }

        private static void Begin(TimeSpan budget) => Invoke("Begin", budget, System.Threading.CancellationToken.None);

        private static void End() => Invoke("End");

        private static void Invoke(string name, params object[] args)
        {
            var method = typeof(LoopBudgetGuard).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            method.Invoke(null, args);
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            var count = 0;
            for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
                 i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
                count++;
            return count;
        }
    }
}
