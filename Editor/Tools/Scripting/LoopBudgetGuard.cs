// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace KitWright.Editor.Tools.Scripting
{
    public static class LoopBudgetGuard
    {
        public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(20);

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

        internal static void End()
        {
            _deadlineTimestamp = 0;
            _cancellation = default;
        }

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
            for (var i = 0; new StackFrame(i).GetMethod() is { } method; i++)
            {
                if (method.DeclaringType == typeof(LoopBudgetGuard)) continue;

                var full = method.DeclaringType?.Name + "." + method.Name;
                var named = Regex.Match(full, @"g__(\w+)\||<(\w+)>d__");
                if (named.Success) return named.Groups[1].Value + named.Groups[2].Value;
                var lambda = Regex.Match(method.Name, @"<(\w+)>b__");
                return lambda.Success ? "a lambda in " + lambda.Groups[1].Value : Regex.Replace(method.Name, "^[gs]et_", "");
            }

            return "?";
        }

        public static bool Check(bool condition)
        {
            if (_deadlineTimestamp == 0) return condition;
            if (++_sinceLastCheck < CheckStride) return condition;

            _sinceLastCheck = 0;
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
