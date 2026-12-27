// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace KitWright.Editor.Tools.Scripting
{
    /// <summary>
    /// Method-level edits to a C# file. patch_script matches text, so it breaks on the things that
    /// vary between a model's memory of a file and the file itself -- indentation, an attribute that
    /// moved, a comment. These edits address a member by name instead, and every span they touch is
    /// found by matching braces, so a replacement cannot half-overwrite the next member.
    ///
    /// Not a parser. It masks literals and comments, then works on the masked text, which is enough
    /// to find a type body and the members directly inside it. What it does not model: nested types
    /// with a member of the same name as the outer type's, and preprocessor branches -- an <c>#if</c>
    /// that hides a brace is invisible to it, so a file that uses one around a member boundary
    /// should be edited with patch_script.
    /// </summary>
    internal static class CSharpMemberEditor
    {
        internal const string OpReplace = "replace_method";
        internal const string OpInsert = "insert_method";
        internal const string OpDelete = "delete_method";

        internal sealed class MemberEdit
        {
            public string Op;
            public string ClassName;
            public string MethodName;
            public string Replacement;
            public string Position;
            public string AnchorMethod;
        }

        internal sealed class EditOutcome
        {
            public bool Success;
            public string Source;
            public string ErrorCode;
            public string Message;
            public string[] Candidates;
        }

        public static EditOutcome Apply(string source, IReadOnlyList<MemberEdit> edits)
        {
            var current = source;
            for (var i = 0; i < edits.Count; i++)
            {
                // Re-masked per edit rather than carrying offsets across one: an edit shifts every
                // position after it, and a stale offset silently cuts the wrong span.
                var outcome = ApplyOne(current, edits[i]);
                if (!outcome.Success)
                {
                    outcome.Message = $"Edit {i + 1} of {edits.Count} ({edits[i].Op}): {outcome.Message}";
                    return outcome;
                }

                current = outcome.Source;
            }

            return new EditOutcome { Success = true, Source = MatchLineEndings(source, current) };
        }

        // Edits are assembled with '\n', which would leave them as the only LF lines in a CRLF file.
        // A file that already mixes the two is left alone: rewriting it would touch lines no edit
        // asked for.
        private static string MatchLineEndings(string original, string edited)
        {
            if (original.IndexOf("\r\n", StringComparison.Ordinal) < 0) return edited;
            if (Regex.IsMatch(original, @"(?<!\r)\n")) return edited;

            return Regex.Replace(edited, @"(?<!\r)\n", "\r\n");
        }

        private static EditOutcome ApplyOne(string source, MemberEdit edit)
        {
            if (edit == null)
                return Fail("INVALID_EDIT", "The edit is null.");
            if (string.IsNullOrWhiteSpace(edit.ClassName))
                return Fail("INVALID_EDIT", "class_name is required.");

            var mask = Mask(source);
            var bodies = FindTypeBodies(mask, edit.ClassName);
            if (bodies.Count == 0)
                return Fail("TYPE_NOT_FOUND",
                    $"No class, struct, interface or record named '{edit.ClassName}' in this file.",
                    DeclaredTypeNames(mask));

            switch (edit.Op)
            {
                case OpReplace: return Replace(source, mask, bodies, edit);
                case OpDelete: return Delete(source, mask, bodies, edit);
                case OpInsert: return Insert(source, mask, bodies, edit);
                default:
                    return Fail("UNKNOWN_OP",
                        $"Unknown op '{edit.Op}'. Expected {OpReplace}, {OpInsert} or {OpDelete}.");
            }
        }

        private static EditOutcome Replace(string source, string mask, List<(int Open, int Close)> bodies, MemberEdit edit)
        {
            if (edit.Replacement == null)
                return Fail("INVALID_EDIT", "replacement is required for " + OpReplace + ".");

            var found = ResolveSingleMethod(source, mask, bodies, edit.MethodName, out var failure);
            if (found == null) return failure;

            var text = Reindent(edit.Replacement, IndentFor(source, found.BodyOpen, found.BodyClose, found.Start));
            // What precedes the member on its line stays, the indent included.
            if (found.Start > LineStart(source, found.Start)) text = text.TrimStart(' ', '\t');

            return Replaced(source, found.Start, found.End, text);
        }

        private static EditOutcome Delete(string source, string mask, List<(int Open, int Close)> bodies, MemberEdit edit)
        {
            var found = ResolveSingleMethod(source, mask, bodies, edit.MethodName, out var failure);
            if (found == null) return failure;

            var start = found.Start;
            var end = found.End;
            var next = end;
            while (next < source.Length && (source[next] == ' ' || source[next] == '\t')) next++;

            if (!OwnLine(source, start))
                start = TrimBack(source, start);
            else if (next < source.Length && source[next] != '\r' && source[next] != '\n')
            {
                // Code follows on the line: it takes over the member's indent.
                start = SkipWhitespace(source, start);
                end = next;
            }
            else
            {
                // Takes the member's own line break and the blank line after it, so the gap left behind
                // looks like every other gap between members.
                start = LineStart(source, start);
                end += Regex.Match(source.Substring(end), @"^\r?\n([ \t]*\r?\n)?").Length;
            }

            return Replaced(source, start, end, string.Empty);
        }

        private static EditOutcome Insert(string source, string mask, List<(int Open, int Close)> bodies, MemberEdit edit)
        {
            if (string.IsNullOrWhiteSpace(edit.Replacement))
                return Fail("INVALID_EDIT", "replacement is required for " + OpInsert + ".");

            var position = string.IsNullOrWhiteSpace(edit.Position) ? "end" : edit.Position.Trim().ToLowerInvariant();

            MethodSpan anchor = null;
            if (position == "after" || position == "before")
            {
                if (string.IsNullOrWhiteSpace(edit.AnchorMethod))
                    return Fail("INVALID_EDIT", $"anchor_method is required when position is '{position}'.");

                anchor = ResolveSingleMethod(source, mask, bodies, edit.AnchorMethod, out var failure);
                if (anchor == null) return failure;
            }

            // Start and end go to the first type of the name.
            var (bodyOpen, bodyClose) = bodies[0];
            var body = Reindent(edit.Replacement, anchor != null
                ? IndentFor(source, anchor.BodyOpen, anchor.BodyClose, anchor.Start)
                : MemberIndent(source, bodyOpen, bodyClose));

            // Each position lands on a different side of an existing line break, so the padding that
            // leaves exactly one blank line between members differs per case.
            switch (position)
            {
                case "after": return Inserted(source, anchor.End, "\n\n" + body);
                case "before":
                    return OwnLine(source, anchor.Start)
                        ? Inserted(source, LineStart(source, anchor.Start), body + "\n\n")
                        : Replaced(source, TrimBack(source, anchor.Start), anchor.Start,
                            "\n\n" + body + "\n\n" + IndentOfLineAt(source, anchor.Start));
                case "start": return Inserted(source, bodyOpen + 1, "\n" + body + "\n");
                case "end":
                    // A '}' sharing its line: inserting at the line start would land outside the type.
                    return LineStart(source, bodyClose) > bodyOpen && OwnLine(source, bodyClose)
                        ? Inserted(source, LineStart(source, bodyClose), "\n" + body + "\n")
                        : Replaced(source, TrimBack(source, bodyClose), bodyClose,
                            "\n" + body + "\n" + IndentOfLineAt(source, bodyOpen));
                default:
                    return Fail("INVALID_EDIT",
                        $"Unknown position '{edit.Position}'. Expected start, end, after or before.");
            }
        }

        private sealed class MethodSpan
        {
            public int Start;
            public int End;
            public string Signature;
            public int BodyOpen;
            public int BodyClose;
        }

        private static MethodSpan ResolveSingleMethod(
            string source, string mask, List<(int Open, int Close)> bodies, string methodName, out EditOutcome failure)
        {
            failure = null;

            if (string.IsNullOrWhiteSpace(methodName))
            {
                failure = Fail("INVALID_EDIT", "method_name is required.");
                return null;
            }

            var matches = bodies.SelectMany(b => FindMethods(source, mask, b.Open, b.Close, methodName)).ToList();
            if (matches.Count == 0)
            {
                failure = Fail("METHOD_NOT_FOUND",
                    $"No method named '{methodName}' directly inside that type.",
                    bodies.SelectMany(b => MethodNames(mask, b.Open, b.Close)).Distinct().ToArray());
                return null;
            }

            if (matches.Count > 1)
            {
                failure = Fail("AMBIGUOUS_METHOD",
                    $"'{methodName}' names {matches.Count} members here; this tool addresses a member by name, " +
                    "so it cannot tell them apart. Use patch_script for one of them.",
                    matches.Select(m => m.Signature).ToArray());
                return null;
            }

            return matches[0];
        }

        /// <summary>
        /// A copy of the source with every string, char literal and comment blanked to spaces, and
        /// line breaks kept. Index math on it maps back to the original one-to-one, so a brace found
        /// here is a real brace and never one inside a string.
        /// </summary>
        internal static string Mask(string source) => Mask(source, out _);

        /// <param name="unterminated">
        /// The first broken literal or comment, as a sentence, or null. What it covers is blanked, so a caller
        /// that only counts braces would otherwise report the wrong problem.
        /// </param>
        internal static string Mask(string source, out string unterminated)
        {
            unterminated = null;
            if (string.IsNullOrEmpty(source)) return source ?? string.Empty;

            var masked = source.ToCharArray();
            for (var i = 0; i < source.Length;)
            {
                var start = i;
                if (!TrySkipTrivia(source, ref i, ref unterminated)) { i++; continue; }

                for (var j = start; j < i; j++)
                    if (masked[j] != '\n') masked[j] = ' ';
            }

            return new string(masked);
        }

        /// <summary>
        /// Moves <paramref name="i"/> past the comment, directive or literal that starts there; false when none does.
        /// <paramref name="problem"/> keeps the first thing found broken.
        /// </summary>
        internal static bool TrySkipTrivia(string source, ref int i, ref string problem)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';

            // A directive is not code: '#region Don't (x' must not open a literal or a bracket.
            if ((c == '/' && next == '/') || (c == '#' && OwnLine(source, i)))
            {
                var end = source.IndexOf('\n', i);
                i = end < 0 ? source.Length : end;
                return true;
            }

            if (c == '/' && next == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) problem ??= Unterminated("block comment");
                i = end < 0 ? source.Length : end + 2;
                return true;
            }

            if (c == '\'')
            {
                i = SkipLiteral(source, i, false, false, ref problem);
                return true;
            }

            var quote = i;
            bool verbatim = false, interpolated = false;
            while (quote < source.Length && (source[quote] == '@' || source[quote] == '$'))
            {
                verbatim |= source[quote] == '@';
                interpolated |= source[quote] == '$';
                quote++;
            }

            var opening = QuoteRun(source, quote);
            if (opening == 0) return false;

            // A raw string opens on three or more quotes, after any run of '$' (it takes no '@': there, four quotes
            // are a verbatim string holding one), and closes on a quote run at least as long.
            if (!verbatim && opening >= 3)
            {
                for (var j = quote + opening; j < source.Length; j++)
                {
                    var closing = QuoteRun(source, j);
                    if (closing >= opening) { i = j + closing; return true; }
                    if (closing > 0) j += closing - 1;
                }

                problem ??= Unterminated("raw string");
                i = source.Length;
                return true;
            }

            i = SkipLiteral(source, quote, verbatim, interpolated, ref problem);
            return true;
        }

        private static string Unterminated(string what) => $"Unterminated {what}: it is still open at end of file.";

        private static int SkipLiteral(string source, int open, bool verbatim, bool interpolated, ref string problem)
        {
            var quote = source[open];
            for (var i = open + 1; i < source.Length;)
            {
                var c = source[i];
                var next = i + 1 < source.Length ? source[i + 1] : '\0';

                // Only a verbatim string spans lines: one stray apostrophe must not blank the rest of the file.
                if (c == '\n' && !verbatim)
                {
                    problem ??= LineOf(source, i) + $"Unterminated {Kind(quote)}.";
                    return i;
                }

                if (c == '\\' && !verbatim) i += next == '\n' ? 1 : 2;
                else if (c == quote)
                {
                    if (!verbatim || next != quote) return i + 1;
                    i += 2;
                }
                else if (interpolated && (c == '{' || c == '}'))
                {
                    if (next == c) i += 2;
                    else if (c == '{') i = SkipHole(source, i + 1, ref problem);
                    else
                    {
                        problem ??= LineOf(source, i) + "'}' in an interpolated string has to be written '}}'.";
                        i++;
                    }
                }
                else i++;
            }

            if (verbatim) problem ??= Unterminated("verbatim string");
            else problem ??= Unterminated(Kind(quote));
            return source.Length;
        }

        private static string Kind(char quote) => quote == '\'' ? "char literal" : "string literal";

        // A hole is code, so a string inside it may hold quotes and brackets of its own.
        private static int SkipHole(string source, int i, ref string problem)
        {
            var start = i;
            int braces = 0, parens = 0;
            while (i < source.Length)
            {
                if (TrySkipTrivia(source, ref i, ref problem)) continue;

                var c = source[i++];
                if (c == '{') braces++;
                else if (c == '(' || c == '[') parens++;
                else if (c == ')' || c == ']') parens--;
                else if (c == '}' && braces > 0) braces--;
                else if (c == '}')
                {
                    if (parens != 0) break;
                    return i;
                }
                else if (c == ':' && braces == 0 && parens == 0)
                {
                    if (i < source.Length && source[i] == ':') { i++; continue; }

                    // The format clause is text: '{d:dd//MM}' holds no comment.
                    while (i < source.Length && source[i] != '}' && source[i] != '\n')
                    {
                        if (source[i] == '"' && QuoteRun(source, i) < 2) break;
                        i += source[i] == '"' || source[i] == '\\' ? 2 : 1;
                    }

                    if (i < source.Length && source[i] == '}') return i + 1;
                    break;
                }
            }

            problem ??= LineOf(source, start) + "a '{' hole in an interpolated string does not close properly.";
            return Math.Min(i, source.Length);
        }

        private static string LineOf(string source, int index) => $"Line {source.Take(index).Count(c => c == '\n') + 1}: ";

        private static int QuoteRun(string source, int index)
        {
            var run = 0;
            while (index + run < source.Length && source[index + run] == '"') run++;
            return run;
        }

        // Every type of the name: partial parts, 'C' beside 'C<T>', the same name in two namespaces.
        private static List<(int Open, int Close)> FindTypeBodies(string mask, string typeName)
        {
            var bodies = new List<(int, int)>();
            var declaration = new Regex($@"\b(class|struct|interface|record)\s+{Regex.Escape(typeName)}\b");
            foreach (Match match in declaration.Matches(mask))
            {
                var open = mask.IndexOf('{', match.Index + match.Length);
                if (open < 0) continue;

                // A ';' before the '{' means this was a forward reference, not the definition.
                if (mask.IndexOf(';', match.Index + match.Length, open - match.Index - match.Length) >= 0)
                    continue;

                // '#if' can declare the type twice over one body.
                if (TryMatchPair(mask, open, '{', '}', out var close) && !bodies.Contains((open, close)))
                    bodies.Add((open, close));
            }

            return bodies;
        }

        private static List<MethodSpan> FindMethods(string source, string mask, int bodyOpen, int bodyClose, string methodName)
        {
            var results = new List<MethodSpan>();
            var identifier = new Regex($@"\b{Regex.Escape(methodName)}\b");

            foreach (Match match in identifier.Matches(mask))
            {
                if (match.Index <= bodyOpen || match.Index >= bodyClose) continue;
                if (DepthBetween(mask, bodyOpen, match.Index) != 1) continue;

                var afterName = SkipWhitespace(mask, match.Index + match.Length);
                if (afterName < mask.Length && mask[afterName] == '<')
                {
                    if (!TryMatchPair(mask, afterName, '<', '>', out var closeAngle)) continue;
                    afterName = SkipWhitespace(mask, closeAngle + 1);
                }

                if (afterName >= mask.Length || mask[afterName] != '(') continue;
                if (!TryMatchPair(mask, afterName, '(', ')', out var closeParen)) continue;
                if (!LooksLikeDeclaration(mask, bodyOpen, match.Index)) continue;

                var end = FindMemberEnd(mask, closeParen + 1);
                if (end < 0) continue;

                results.Add(new MethodSpan
                {
                    BodyOpen = bodyOpen,
                    BodyClose = bodyClose,
                    Start = DeclarationStart(source, mask, bodyOpen, match.Index),
                    End = end,
                    Signature = Collapse(source.Substring(match.Index, closeParen + 1 - match.Index))
                });
            }

            return results;
        }

        /// <summary>
        /// Separates a declaration from a call by walking back to the previous member. A return type may
        /// carry commas and parentheses (generics, tuples), so those mean "call" only outside brackets;
        /// attributes and indexers are skipped whole, named arguments and all.
        /// </summary>
        private static bool LooksLikeDeclaration(string mask, int bodyOpen, int nameIndex)
        {
            int parens = 0, angles = 0, squares = 0;
            for (var i = nameIndex - 1; i > bodyOpen; i--)
            {
                var c = mask[i];
                if (c == ']') squares++;
                else if (c == '[')
                {
                    if (squares-- == 0) return false;
                }
                else if (squares > 0) continue;
                else if (c == ')') parens++;
                else if (c == '(')
                {
                    if (parens-- == 0) return false;
                }
                else if (c == '>') angles++;
                else if (c == '<') angles--;
                else if (c == '=') return false;
                else if (c == ',' && parens == 0 && angles <= 0) return false;
                else if (parens == 0 && (c == ';' || c == '{')) return true;
                else if (parens == 0 && c == '}')
                {
                    // "new X { }.Y()" closes an initializer, not the previous member.
                    var after = mask[SkipWhitespace(mask, i + 1)];
                    return after != '.' && after != '?';
                }
            }

            return true;
        }

        // A member ends at its closing brace or, for an expression body or no body, at its ';'. Both
        // count only outside brackets: a lambda body or a constructor initializer has its own.
        private static int FindMemberEnd(string mask, int afterArguments)
        {
            var depth = 0;
            var expression = false;
            for (var i = afterArguments; i < mask.Length; i++)
            {
                var c = mask[i];
                if (depth == 0)
                {
                    if (c == '{' && !expression)
                        return TryMatchPair(mask, i, '{', '}', out var close) ? close + 1 : -1;
                    if (c == ';') return i + 1;
                    if (c == '=' && i + 1 < mask.Length && mask[i + 1] == '>') expression = true;
                }

                if (c == '(' || c == '[' || c == '{') depth++;
                else if (c == ')' || c == ']' || c == '}') depth--;
            }

            return -1;
        }

        // The member starts after the previous one's ';' or brace, so its attributes, comments and a
        // header split over lines come with it, while code sharing its first line does not.
        private static int DeclarationStart(string source, string mask, int bodyOpen, int nameIndex)
        {
            var boundary = bodyOpen;
            var depth = 0;
            for (var i = nameIndex - 1; i > bodyOpen; i--)
            {
                var c = mask[i];
                if (c == ')' || c == ']') depth++;
                else if (c == '(' || c == '[') depth--;
                else if (depth == 0 && (c == ';' || c == '{' || c == '}'))
                {
                    boundary = i;
                    break;
                }
            }

            var first = SkipWhitespace(mask, boundary + 1);
            if (LineStart(source, first) <= boundary) return first;

            var start = LineStart(source, nameIndex);
            while (true)
            {
                // start - 2, not start - 1: at start - 1 sits the line break that ends the previous
                // line, and LineStart of a line break is the line after it -- which is this one.
                var previous = LineStart(source, Math.Max(0, start - 2));
                if (previous >= start || previous <= boundary) break;

                var line = source.Substring(previous, start - previous).Trim();
                if (line.StartsWith("#", StringComparison.Ordinal)) break;
                // A blank line ends the member's comment, but not the gap between an attribute and it.
                if (line.Length == 0 && previous <= first) break;

                start = previous;
            }

            // A block comment opened on the previous member's line belongs to that member.
            Mask(source.Substring(boundary + 1, start - boundary - 1), out var open);
            if (open != null && open.StartsWith("Unterminated block comment", StringComparison.Ordinal)) return first;

            return LineStart(source, SkipWhitespace(source, start));
        }

        private static int DepthBetween(string mask, int from, int to)
        {
            var depth = 0;
            for (var i = from; i < to; i++)
            {
                if (mask[i] == '{') depth++;
                else if (mask[i] == '}') depth--;
            }

            return depth;
        }

        private static bool TryMatchPair(string mask, int open, char openChar, char closeChar, out int close)
        {
            close = -1;
            var depth = 0;

            for (var i = open; i < mask.Length; i++)
            {
                // A type parameter list never spans a statement; bailing stops a stray '<' from
                // running away through the rest of the file.
                if (openChar == '<' && (mask[i] == '{' || mask[i] == ';')) return false;

                if (mask[i] == openChar) depth++;
                else if (mask[i] == closeChar)
                {
                    depth--;
                    if (depth == 0) { close = i; return true; }
                }
            }

            return false;
        }

        private static string[] MethodNames(string mask, int bodyOpen, int bodyClose)
        {
            var names = new List<string>();

            foreach (Match match in new Regex(@"\b([A-Za-z_]\w*)\s*(<[^;{}]*>)?\s*\(").Matches(mask))
            {
                if (match.Index <= bodyOpen || match.Index >= bodyClose) continue;
                if (DepthBetween(mask, bodyOpen, match.Index) != 1) continue;
                if (!LooksLikeDeclaration(mask, bodyOpen, match.Index)) continue;

                names.Add(match.Groups[1].Value);
            }

            return names.Distinct().ToArray();
        }

        private static string[] DeclaredTypeNames(string mask) =>
            new Regex(@"\b(?:class|struct|interface|record)\s+([A-Za-z_]\w*)")
                .Matches(mask).Cast<Match>().Select(m => m.Groups[1].Value).ToArray();

        private static int LineStart(string source, int index)
        {
            var start = source.LastIndexOf('\n', Math.Max(0, Math.Min(index, source.Length - 1)));
            return start < 0 ? 0 : start + 1;
        }

        private static string IndentOfLineAt(string source, int index)
        {
            var start = LineStart(source, index);
            var end = start;
            while (end < source.Length && (source[end] == ' ' || source[end] == '\t')) end++;
            return source.Substring(start, end - start);
        }

        private static string MemberIndent(string source, int bodyOpen, int bodyClose)
        {
            for (var i = bodyOpen + 1; i < bodyClose; i++)
            {
                if (!char.IsWhiteSpace(source[i]) && LineStart(source, i) > bodyOpen)
                    return IndentOfLineAt(source, i);
            }

            return IndentOfLineAt(source, bodyOpen) + "    ";
        }

        // A member on the same line as the type's '{' shows the type's indent, not a member's.
        private static string IndentFor(string source, int bodyOpen, int bodyClose, int member) =>
            LineStart(source, member) > bodyOpen
                ? IndentOfLineAt(source, member)
                : MemberIndent(source, bodyOpen, bodyClose);

        private static bool OwnLine(string source, int index)
        {
            var before = TrimBack(source, index);
            return before == 0 || source[before - 1] == '\n' || source[before - 1] == '\uFEFF';
        }

        private static int TrimBack(string source, int index)
        {
            while (index > 0 && (source[index - 1] == ' ' || source[index - 1] == '\t')) index--;
            return index;
        }

        /// <summary>
        /// Re-indents a block to sit at <paramref name="indent"/>, keeping its internal shape, so the
        /// caller writes a method the way it reads rather than the way it lines up at this nesting.
        /// </summary>
        internal static string Reindent(string text, string indent)
        {
            var source = text.Replace("\r\n", "\n").Trim('\n');
            var lines = source.Split('\n');
            var inLiteral = LinesStartingInLiteral(source);
            int Indent(string l) => l.Length - l.TrimStart(' ', '\t').Length;
            bool IsDirective(string l) => l.TrimStart().StartsWith("#", StringComparison.Ordinal);

            var common = lines.Where((l, n) => !inLiteral.Contains(n) && !IsDirective(l) && l.Trim().Length > 0)
                .Select(Indent)
                .DefaultIfEmpty(0)
                .Min();
            // A literal's line is part of its value; a directive at the margin, or left of the code, keeps its column.
            bool Moves(int n) => !inLiteral.Contains(n) &&
                                 !(IsDirective(lines[n]) && (Indent(lines[n]) == 0 || Indent(lines[n]) < common));
            // A replacement written with spaces would leave a tab-indented file with both.
            var toTabs = indent.StartsWith("\t") && !lines.Where((l, n) => Moves(n)).Any(l => l.StartsWith("\t"));

            var builder = new StringBuilder();
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) builder.Append('\n');
                if (!Moves(i)) { builder.Append(lines[i]); continue; }
                if (lines[i].Trim().Length == 0) continue;

                var line = lines[i].Substring(common);
                if (!inLiteral.Contains(i + 1)) line = line.TrimEnd();
                var levels = toTabs ? (line.Length - line.TrimStart(' ').Length) / 4 : 0;
                builder.Append(indent).Append('\t', levels).Append(line, levels * 4, line.Length - levels * 4);
            }

            return builder.ToString();
        }

        private static HashSet<int> LinesStartingInLiteral(string source)
        {
            var found = new HashSet<int>();
            string ignored = null;
            var line = 0;
            for (var i = 0; i < source.Length;)
            {
                var start = i;
                var literal = TrySkipTrivia(source, ref i, ref ignored) && source[start] != '/' && source[start] != '#';
                for (i = Math.Max(i, start + 1); start < i; start++)
                {
                    if (source[start] != '\n') continue;
                    line++;
                    if (literal) found.Add(line);
                }
            }

            return found;
        }

        private static int SkipWhitespace(string mask, int index)
        {
            while (index < mask.Length && char.IsWhiteSpace(mask[index])) index++;
            return index;
        }

        private static string Collapse(string text) =>
            Regex.Replace(text.Replace('\n', ' ').Replace('\r', ' '), @"\s+", " ").Trim();

        private static EditOutcome Inserted(string source, int at, string text) => Replaced(source, at, at, text);

        private static EditOutcome Replaced(string source, int start, int end, string text) =>
            new EditOutcome { Success = true, Source = source.Substring(0, start) + text + source.Substring(end) };

        private static EditOutcome Fail(string code, string message, string[] candidates = null) =>
            new EditOutcome { Success = false, ErrorCode = code, Message = message, Candidates = candidates };
    }

    /// <summary>
    /// Structural check on C# source, for use before it reaches disk. Deliberately not a compiler:
    /// the authoritative answer is Unity's own, via request_recompile + get_compilation_errors, which
    /// builds the whole assembly with its real define symbols and its sibling files. Compiling one
    /// file on its own — which is what a per-file validator has to do — misreports every partial
    /// class and every <c>#if</c> branch whose symbol it does not know.
    /// </summary>
    internal static class CSharpSyntaxCheck
    {
        /// <returns>Null when the source is structurally sound, otherwise the first problem found.</returns>
        internal static string FindProblem(string source)
        {
            if (string.IsNullOrEmpty(source)) return "The file is empty.";

            var mask = CSharpMemberEditor.Mask(source, out var unterminated);
            if (unterminated != null)
                return unterminated;

            var openers = new Stack<KeyValuePair<char, int>>();
            var line = 1;

            for (var i = 0; i < mask.Length; i++)
            {
                var c = mask[i];
                if (c == '\n') { line++; continue; }

                if (c == '{' || c == '(' || c == '[')
                {
                    openers.Push(new KeyValuePair<char, int>(c, line));
                    continue;
                }

                if (c != '}' && c != ')' && c != ']') continue;

                if (openers.Count == 0)
                    return $"Line {line}: '{c}' closes nothing.";

                var opener = openers.Pop().Key;
                var expected = opener == '{' ? '}' : opener == '(' ? ')' : ']';
                if (expected != c)
                    return $"Line {line}: '{c}' does not close the '{opener}' it was matched with; expected '{expected}'.";
            }

            if (openers.Count == 0) return null;

            var unclosed = openers.Pop();
            return $"Line {unclosed.Value}: '{unclosed.Key}' is never closed.";
        }
    }
}
