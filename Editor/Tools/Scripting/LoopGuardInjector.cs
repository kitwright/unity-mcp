// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace KitWright.Editor.Tools.Scripting
{
    /// <summary>
    /// Wraps every loop condition in a snippet with <see cref="LoopBudgetGuard"/>.Check before the
    /// snippet reaches the compiler, so a loop that never exits throws instead of hanging the editor.
    /// </summary>
    /// <remarks>
    /// Only the condition expression is rewritten -- never a loop body -- so a braced body and a
    /// single-statement body need no different treatment and the snippet's structure is untouched.
    /// foreach has no condition to wrap and is left alone; an endless iterator still hangs.
    /// <see cref="GuardRecursion"/> does the same for bodies that can recurse.
    /// The scanner tracks strings, chars and comments so a `while` inside a literal is not rewritten.
    /// </remarks>
    internal static class LoopGuardInjector
    {
        private const string CheckOpen = "global::KitWright.Editor.Tools.Scripting.LoopBudgetGuard.Check(";

        // `x is T t` and `out var t` assign t only when the condition is true, and a call's argument has no
        // "when true": wrapped like any other condition, the loop body failed with CS0165 on t.
        private static readonly Regex DeclaresVariable = new Regex(@"\b(?:is|out)\b");

        public static string Inject(string source)
        {
            if (string.IsNullOrEmpty(source)) return source;

            var insertions = new List<(int Offset, string Text)>();

            for (var i = 0; i < source.Length;)
            {
                if (TrySkipTrivia(source, ref i)) continue;

                if (!IsIdentifierStart(source[i]) || (i > 0 && IsIdentifierPart(source[i - 1])))
                {
                    i++;
                    continue;
                }

                var wordStart = i;
                while (i < source.Length && IsIdentifierPart(source[i])) i++;
                var word = source.Substring(wordStart, i - wordStart);
                if (word != "while" && word != "for") continue;

                var cursor = i;
                if (!TrySkipToChar(source, ref cursor, '(')) continue;
                var open = cursor;
                if (!TryFindMatchingBracket(source, open, out var close)) continue;

                if (word == "while") WrapSpan(source, insertions, open + 1, close);
                else WrapForCondition(source, insertions, open, close);

                i = open + 1;
            }

            if (insertions.Count == 0) return source;

            insertions.Sort((a, b) => b.Offset.CompareTo(a.Offset));
            var builder = new StringBuilder(source);
            foreach (var (offset, text) in insertions) builder.Insert(offset, text);
            return builder.ToString();
        }

        private const string Guard = "global::KitWright.Editor.Tools.Scripting.LoopBudgetGuard.";

        private static readonly HashSet<string> NotAName = new HashSet<string>
        {
            "if", "for", "foreach", "while", "switch", "using", "lock", "catch", "fixed", "when", "new",
            "is", "and", "or", "not", "case", "return", "in", "await", "else", "throw", "async", "static"
        };

        /// <summary>
        /// The source with the recursion check, then without the check in lambdas (their delegate may return nothing, which
        /// the text does not always tell), then as it is. The first that compiles is the one to run; the errors of the last
        /// are the source's own.
        /// </summary>
        public static IEnumerable<string> CompileOrder(string source)
        {
            var guarded = GuardRecursion(source);
            yield return guarded;
            var bodiesOnly = GuardRecursion(source, lambdas: false);
            if (bodiesOnly != guarded) yield return bodiesOnly;
            if (bodiesOnly != source) yield return source;
        }

        /// <summary>
        /// Puts a stack check at the start of every body that can recurse. Found by text, so the result may not
        /// compile: see <see cref="CompileOrder"/>. Adds no line.
        /// </summary>
        public static string GuardRecursion(string source, bool lambdas = true)
        {
            if (string.IsNullOrEmpty(source)) return source;

            var tokens = Tokenize(source);
            var edits = new List<(int Offset, int Length, string Text)>();
            string At(int i) => i >= 0 && i < tokens.Count ? tokens[i].Text : "";
            bool IsName(string t) => t.Length > 0 && IsIdentifierStart(t[0]) && !NotAName.Contains(t);
            bool IsType(string t) => IsName(t) || t == ">" || t == "]" || t == "?" || t == "*" || t == ")";
            bool StartsMember(int i) => At(i) is var t && (t == "{" || t == "}" || t == ";" || t == "private" ||
                                                           t == "protected" || t == "internal");
            bool IsAccessor(int i) => (At(i) == "get" || At(i) == "set" || At(i) == "init") && StartsMember(i - 1);

            // The '(' that the ')' at i closes, or -1.
            int Open(int i)
            {
                for (var depth = 0; i >= 0; i--)
                {
                    if (At(i) == ")") depth++;
                    else if (At(i) == "(" && --depth == 0) return i;
                }
                return -1;
            }

            // The name in front of a parameter list, over its type arguments.
            int NameBefore(int open)
            {
                var i = open - 1;
                if (At(i) != ">") return i;
                for (var depth = 0; i >= 0; i--)
                {
                    if (At(i) == ">") depth++;
                    else if (At(i) == "<" && --depth == 0) return i - 1;
                }
                return -1;
            }

            // The token that ends the expression starting at i.
            int EndOf(int i)
            {
                for (var depth = 0; i < tokens.Count; i++)
                {
                    var t = At(i);
                    if (t == "(" || t == "[" || t == "{") depth++;
                    else if (depth == 0 && (t == ";" || t == "," || t == ")" || t == "]" || t == "}")) return i;
                    else if (t == ")" || t == "]" || t == "}") depth--;
                }
                return -1;
            }

            // The token that ends a signature in front of its where clauses, if it has any.
            int BeforeConstraints(int i)
            {
                for (var j = i; j > 0 && !(At(j) is "{" or "}" or ";" or "=" or "=>"); j--)
                    if (At(j) == "where" && At(j + 2) == ":") i = j - 1;
                return i;
            }

            void Enter(int brace) => edits.Add((tokens[brace].Offset + 1, 0, Guard + "EnterBody();"));

            for (var k = 1; k < tokens.Count; k++)
            {
                if (At(k) != "{" && At(k) != "=>") continue;
                var last = BeforeConstraints(k - 1);

                if (At(k) == "{")
                {
                    if (At(k - 1) == "=>" || IsAccessor(k - 1)) Enter(k);
                    else if (At(last) == ")")
                    {
                        var name = NameBefore(Open(last));
                        var qualified = name;
                        while (At(qualified - 1) == ".") qualified -= 2;
                        if (IsName(At(name)) && !(At(qualified - 1) is "new" or "record" or "class" or "struct")) Enter(k);
                    }
                    continue;
                }

                if (At(k + 1) == "{" || At(k + 1) == "throw") continue;
                var end = EndOf(k + 1);
                if (end < 0) continue;

                var open = At(last) == ")" ? Open(last) : -1;
                var member = open >= 0 ? NameBefore(open) : last;
                var property = open < 0 && !IsAccessor(k - 1);
                if (At(end) == ";" && (IsAccessor(k - 1) || (IsName(At(member)) && IsType(At(member - 1)))))
                {
                    // Nothing to return from a setter, a void, a constructor (a modifier where a type would be) or an async
                    // Task, UniTask or Awaitable: one with a result ends in '>'.
                    var type = member - 1;
                    while (At(type - 1) == ".") type -= 2;
                    var returns = !(At(k - 1) is "set" or "init") &&
                                  !(At(member - 1) is "void" or "public" or "private" or "protected" or "internal") &&
                                  At(type - 1) != "async";
                    var head = "{ " + (property ? "get { " : "") + Guard + "EnterBody(); " + (returns ? "return " : "");
                    edits.Add((tokens[k].Offset, 2, head));
                    edits.Add((tokens[end].Offset + 1, 0, property ? " } }" : " }"));
                    continue;
                }

                // A lambda's return type is unknown here, so only one that calls itself by the name it is assigned to.
                var before = (open >= 0 ? open : k - 1) - 1;
                if (At(before) == "async" || At(before) == "static") before--;
                var self = At(before - 1);
                if (!lambdas || At(before) != "=" || !IsName(self)) continue;
                for (var i = k + 1; i < end; i++)
                {
                    if (At(i) != self || At(i + 1) != "(") continue;
                    var isAction = false;
                    for (var j = 1; j < tokens.Count; j++)
                        isAction |= At(j) == self && At(NameBefore(j)) is "Action" or "UnityAction";
                    edits.Add((tokens[k + 1].Offset, 0, isAction ? "{ " + Guard + "EnterBody(); " : Guard + "Deeper().Of("));
                    edits.Add((tokens[end].Offset, 0, isAction ? "; }" : ")"));
                    break;
                }
            }

            if (edits.Count == 0) return source;

            edits.Sort((a, b) => b.Offset.CompareTo(a.Offset));
            var builder = new StringBuilder(source);
            foreach (var (offset, length, text) in edits) builder.Remove(offset, length).Insert(offset, text);
            return builder.ToString();
        }

        // Words and punctuation outside comments and literals; "=>" is one token.
        private static List<(string Text, int Offset)> Tokenize(string source)
        {
            var tokens = new List<(string, int)>();
            for (var i = 0; i < source.Length;)
            {
                var start = i;
                if (TrySkipTrivia(source, ref i))
                {
                    // A literal is a value, a comment is nothing.
                    if (source[start] != '/') tokens.Add(("\"\"", start));
                    continue;
                }

                if (char.IsWhiteSpace(source[i])) { i++; continue; }

                if (IsIdentifierPart(source[i]))
                    while (i < source.Length && IsIdentifierPart(source[i])) i++;
                else
                    i += source[i] == '=' && i + 1 < source.Length && source[i + 1] == '>' ? 2 : 1;
                tokens.Add((source.Substring(start, i - start), start));
            }

            return tokens;
        }

        private static void WrapForCondition(string source, List<(int, string)> insertions, int open, int close)
        {
            var semicolons = new List<int>();
            for (var i = open + 1; i < close && semicolons.Count < 2;)
            {
                if (TrySkipTrivia(source, ref i)) continue;
                var c = source[i];
                if (c == '(' || c == '[' || c == '{')
                {
                    if (!TryFindMatchingBracket(source, i, out var end)) return;
                    i = end + 1;
                    continue;
                }
                if (c == ';') semicolons.Add(i);
                i++;
            }

            if (semicolons.Count < 2) return;

            var start = semicolons[0] + 1;
            var end2 = semicolons[1];
            if (source.Substring(start, end2 - start).Trim().Length == 0)
                insertions.Add((start, CheckOpen + "true)"));
            else
                WrapSpan(source, insertions, start, end2);
        }

        private static void WrapSpan(string source, List<(int, string)> insertions, int start, int end)
        {
            var declares = DeclaresVariable.IsMatch(source.Substring(start, end - start));
            insertions.Add((start, declares ? CheckOpen + "true) && (" : CheckOpen));
            insertions.Add((end, ")"));
        }

        private static bool TrySkipToChar(string source, ref int i, char target)
        {
            while (i < source.Length)
            {
                if (TrySkipTrivia(source, ref i)) continue;
                if (char.IsWhiteSpace(source[i])) { i++; continue; }
                return source[i] == target;
            }
            return false;
        }

        private static bool TryFindMatchingBracket(string source, int open, out int close)
        {
            var closer = source[open] == '(' ? ')' : source[open] == '[' ? ']' : '}';
            var opener = source[open];
            var depth = 0;
            for (var i = open; i < source.Length;)
            {
                if (i > open && TrySkipTrivia(source, ref i)) continue;
                var c = source[i];
                if (c == opener) depth++;
                else if (c == closer)
                {
                    depth--;
                    if (depth == 0) { close = i; return true; }
                }
                i++;
            }
            close = -1;
            return false;
        }

        /// <summary>Consumes a comment or literal at <paramref name="i"/>; false when none starts there.</summary>
        private static bool TrySkipTrivia(string source, ref int i)
        {
            var c = source[i];

            if (c == '/' && i + 1 < source.Length)
            {
                if (source[i + 1] == '/')
                {
                    while (i < source.Length && source[i] != '\n') i++;
                    return true;
                }
                if (source[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/')) i++;
                    i = Math.Min(i + 2, source.Length);
                    return true;
                }
                return false;
            }

            if (c == '\'')
            {
                i++;
                while (i < source.Length && source[i] != '\'')
                    i += source[i] == '\\' ? 2 : 1;
                i = Math.Min(i + 1, source.Length);
                return true;
            }

            // Eat any run of the $ and @ prefixes so every spelling -- "", $"", @"", $@"" and @$"" --
            // arrives at the same place. A verbatim string escapes its quote by doubling it; every
            // other form uses a backslash.
            var start = i;
            var verbatim = false;
            while (start < source.Length && (source[start] == '@' || source[start] == '$'))
            {
                verbatim |= source[start] == '@';
                start++;
            }

            if (start >= source.Length || source[start] != '"') return false;

            i = start + 1;
            while (i < source.Length)
            {
                if (verbatim)
                {
                    if (source[i] != '"') { i++; continue; }
                    if (i + 1 < source.Length && source[i + 1] == '"') { i += 2; continue; }
                    break;
                }
                if (source[i] == '\\') { i += 2; continue; }
                if (source[i] == '"') break;
                i++;
            }
            i = Math.Min(i + 1, source.Length);
            return true;
        }

        private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';

        private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';
    }
}
