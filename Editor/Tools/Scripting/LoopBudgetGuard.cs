// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace KitWright.Editor.Tools.Scripting
{
    /// <summary>
    /// Wall-clock budget for a snippet's loops. <see cref="LoopGuardInjector"/> wraps every loop
    /// condition in <see cref="Check"/> before the snippet is compiled, so a loop that never exits
    /// raises here instead of wedging the editor's main thread.
    /// </summary>
    /// <remarks>
    /// A snippet runs on the main thread through reflection, and .NET Core has no Thread.Abort:
    /// once a loop stops yielding, nothing outside it can regain control and the editor has to be
    /// killed, losing every unsaved scene. Throwing from inside the loop is the only exit that
    /// unwinds normally. Blocking waits have no condition to wrap and are still unreachable from here.
    /// </remarks>
    public static class LoopBudgetGuard
    {
        /// <summary>
        /// Budget one snippet's loops get before <see cref="Check"/> throws. Kept well under the MCP
        /// client's request timeout so a runaway loop comes back as a readable error rather than a
        /// timed-out call that says nothing about what went wrong.
        /// </summary>
        public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(20);

        // Reading the clock on every iteration would dominate a tight loop, so most iterations cost
        // one increment and one compare instead.
        private const int CheckStride = 256;

        private static long _deadlineTimestamp;
        private static int _sinceLastCheck;
        private static TimeSpan _budget;
        private static CancellationToken _cancellation;
        private static int _bodies;

        internal static long Deadline => _deadlineTimestamp;

        internal static void Begin(TimeSpan budget, CancellationToken cancellation = default)
        {
            _budget = budget;
            _cancellation = cancellation;
            _deadlineTimestamp = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
            _sinceLastCheck = 0;
        }

        // Clears the token too, so a call cancelled by its client does not stop the next snippet.
        internal static void End()
        {
            _deadlineTimestamp = 0;
            _cancellation = default;
        }

        /// <summary>
        /// Throws while there is still stack to unwind on. A stack overflow inside an allocation or a Unity call
        /// ends the Editor, and Mono keeps about half the stack in reserve here, so every 16th body is enough.
        /// Called by injected code, not by hand.
        /// </summary>
        public static void EnterBody()
        {
            if ((++_bodies & 15) != 0) return;

            try
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
            }
            catch (InsufficientExecutionStackException)
            {
                throw new InsufficientExecutionStackException(
                    $"The snippet was stopped in '{Caller()}': recursion too deep, about to overflow the stack and end the Editor. " +
                    "Check the recursion's exit condition, or walk with a Stack<T> or Queue<T>. Changes made before the stop are still in place.");
            }
        }

        /// <summary><see cref="EnterBody"/> in front of an expression: C# evaluates this before the argument of Of.</summary>
        public static Gate Deeper()
        {
            EnterBody();
            return default;
        }

        public struct Gate
        {
            public T Of<T>(T value) => value;
        }

        private static string Caller()
        {
            // Frame by frame: Mono's new StackTrace() walks the stack again for each frame, minutes at this depth.
            for (var i = 0; new StackFrame(i).GetMethod() is { } method; i++)
            {
                if (method.DeclaringType == typeof(LoopBudgetGuard)) continue;

                // <Execute>g__Walk|0_0, <Execute>b__0 and an iterator's <Walk>d__1.MoveNext are compiler names.
                var full = method.DeclaringType?.Name + "." + method.Name;
                var named = Regex.Match(full, @"g__(\w+)\||<(\w+)>d__");
                if (named.Success) return named.Groups[1].Value + named.Groups[2].Value;
                var lambda = Regex.Match(method.Name, @"<(\w+)>b__");
                return lambda.Success ? "a lambda in " + lambda.Groups[1].Value : Regex.Replace(method.Name, "^[gs]et_", "");
            }

            return "?";
        }

        /// <summary>
        /// Returns <paramref name="condition"/> unchanged, or throws once the snippet's loops have
        /// run past the budget. Called by injected code, not by hand.
        /// </summary>
        public static bool Check(bool condition)
        {
            if (_deadlineTimestamp == 0) return condition;
            if (++_sinceLastCheck < CheckStride) return condition;

            _sinceLastCheck = 0;
            // Stays armed: a snippet that catches the exception inside its loop must hit it again, not run on.
            if (_cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException("The client cancelled this call; the snippet stopped at a loop check.");
            }

            if (Stopwatch.GetTimestamp() <= _deadlineTimestamp) return condition;

            _deadlineTimestamp = 0;
            throw new TimeoutException(
                $"The snippet was stopped inside a loop {_budget.TotalSeconds:0}s after it started; that budget covers the " +
                "whole snippet, not one loop. For work that is only long, pass timeout_seconds (up to " +
                $"{ToolRegistry.MaxExecuteCodeTimeoutSeconds}) or split it. Otherwise check the loop's exit condition (a counter " +
                "reassigned inside the body, a collection mutated while iterating it). Changes made before the stop are still in place.");
        }
    }
}
