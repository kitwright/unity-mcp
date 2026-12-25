// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using KitWright.Editor.Tools.Helpers;
using UnityEngine;
using UnityEngine.Networking;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Docs")]
    internal static class DocsFunctions
    {
        private const int MaxPagesPerCall = 10;
        private const int MinChars = 500;
        private const int MaxChars = 20000;

        // Pages are immutable per Unity version, so one fetch per domain reload is enough.
        private static readonly Dictionary<string, DocPage> PageCache =
            new Dictionary<string, DocPage>(StringComparer.OrdinalIgnoreCase);

        private sealed class DocPage
        {
            public string Text;
            public string[] Examples;
        }

        private static readonly Regex CodeExampleRegex =
            new Regex(@"<pre[^>]*\b(?:class=""[^""]*codeExample[^""]*""|(?<mui>data-code-block=""true""))[^>]*>(?<code>.*?)</pre>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex InlineCodeRegex =
            new Regex(@"<div[^>]*\bdata-inline-code=""true""[^>]*><pre><code>(.*?)</code></pre></div>", RegexOptions.Singleline);
        private static readonly Regex ScriptOrStyleRegex =
            new Regex(@"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex BlockBreakRegex =
            new Regex(@"</(p|div|li|tr|h[1-6]|pre|table|ul|ol)\s*>|<br\s*/?>", RegexOptions.IgnoreCase);
        private static readonly Regex LineBreakRegex = new Regex(@"<br\s*/?>", RegexOptions.IgnoreCase);
        private static readonly Regex TagRegex = new Regex("<[^>]+>", RegexOptions.Singleline);
        private static readonly Regex HorizontalSpaceRegex = new Regex(@"[ \t]+");
        private static readonly Regex BlankLinesRegex = new Regex(@"\n{3,}");

        [Description("Fetch Unity documentation pages and return them as plain text, so usage notes and code examples arrive without a separate web fetch. " +
                     "Accepts a comma-separated list (up to 10) for batch lookup: a bare name hits the ScriptReference " +
                     "('Physics.Raycast', 'AI.NavMeshAgent'), a 'manual:' prefix hits the Unity Manual by slug ('manual:execution-order'). " +
                     "Docs are for the editor's own Unity version. Each page comes back as a markdown section: its URL, the page prose, " +
                     "then every code example repeated in its own fenced block, so the runnable code is still there when max_chars truncates the prose. " +
                     "Pair with reflect_api: reflect_api confirms a member exists on this version, fetch_docs explains how to use it. " +
                     "A page that does not exist is reported as NOT FOUND with a search URL to try instead.")]
        // Returns plain text, not the usual JSON envelope: the payload is mostly prose and code, so
        // JSON would escape every newline and quote in it, and a client that linkifies the raw result
        // swallows the closing quote and the next field into the URL. On its own line, a URL ends
        // where the line ends.
        [ReadOnlyTool]
        public static async Task<string> FetchDocs(
            [ToolParam("Comma-separated pages, e.g. 'Physics.Raycast,Transform.Rotate' or 'manual:execution-order'")] string pages,
            [ToolParam("Maximum characters of text kept per page (default 4000, clamped to 500-20000)", Required = false)] int max_chars = 4000)
        {
            if (string.IsNullOrWhiteSpace(pages)) return ToolResultFormatter.Error("EMPTY_PAGES");

            var requested = pages.Split(',')
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (requested.Count == 0) return ToolResultFormatter.Error("EMPTY_PAGES");

            var dropped = Math.Max(0, requested.Count - MaxPagesPerCall);
            if (dropped > 0) requested = requested.Take(MaxPagesPerCall).ToList();

            var limit = Mathf.Clamp(max_chars, MinChars, MaxChars);
            var report = new StringBuilder();
            var found = 0;
            var failed = 0;

            // All requested at once: the pages are independent, and one at a time a five-page call
            // waited out five round trips in a row.
            var fetches = requested.Select(entry =>
            {
                var pageName = PageName(entry, out var manual);
                return pageName.Length == 0 ? null
                    : FindPageAsync(manual ? new[] { ManualUrl(pageName) }
                        : ScriptReferenceCandidates(pageName).Select(ScriptReferenceUrl).ToArray());
            }).ToList();

            for (var e = 0; e < requested.Count; e++)
            {
                var entry = requested[e];
                var name = PageName(entry, out var isManual);

                if (name.Length == 0)
                {
                    report.Append($"\n## {entry} — NOT FOUND\nEmpty page name.\n");
                    continue;
                }

                var (page, url, failure) = await fetches[e];

                if (failure != null)
                {
                    failed++;
                    report.Append($"\n## {entry} — FETCH FAILED\n<{url}>\n\n{failure}\n{NotChecked}\n");
                    continue;
                }

                if (page == null)
                {
                    report.Append($"\n## {entry} — NOT FOUND\n<{url}>\n\nSearch instead:\n")
                        .Append($"<{(isManual ? ManualSearchUrl(name) : ScriptReferenceSearchUrl(name))}>")
                        .Append(isManual
                            ? "\n\nNo Manual page at that slug. Try the search URL, or a different slug.\n"
                            : "\n\nNo ScriptReference page at that symbol. Check the name with reflect_api, or try the search URL.\n");
                    continue;
                }

                found++;
                var truncated = page.Text.Length > limit;
                // Angle-bracketed: the result reaches the client inside a JSON envelope, and a client
                // that linkifies the raw text runs a bare URL straight into the escaped characters
                // that follow it. '>' is not a URL character, so the link ends where it should.
                report.Append($"\n## {entry}\n<{url}>\n\n")
                    .Append(truncated ? page.Text.Substring(0, limit) : page.Text)
                    .Append(truncated ? $"\n[truncated to {limit} chars; raise max_chars for the rest]\n" : "\n");

                // Repeated after the prose so a caller after a working snippet does not have to find
                // the code inside it -- and so the examples survive truncation, which cuts prose first.
                for (var i = 0; i < page.Examples.Length; i++)
                    report.Append($"\n### Example {i + 1}\n```csharp\n{page.Examples[i]}\n```\n");
            }

            if (failed == requested.Count)
                return ToolResultFormatter.Error("FETCH_FAILED", new { pages = report.ToString().Trim() }, NotChecked);

            var header = $"Fetched {found}/{requested.Count} page(s) for Unity {Application.unityVersion}.";
            if (dropped > 0)
                header += $" {dropped} page(s) past the {MaxPagesPerCall}-per-call limit were dropped.";

            return header + "\n" + report;
        }

        private static string PageName(string entry, out bool isManual)
        {
            isManual = entry.StartsWith("manual:", StringComparison.OrdinalIgnoreCase);
            return isManual ? entry.Substring("manual:".Length).Trim() : entry;
        }

        private const string NotChecked =
            "The page was not checked, which says nothing about whether the API exists. Check the network or proxy, or use reflect_api.";

        private static async Task<(DocPage page, string url, string failure)> FindPageAsync(string[] urls)
        {
            foreach (var url in urls)
            {
                var (page, failure) = await GetPageAsync(url);
                if (page != null || failure != null) return (page, url, failure);
            }

            return (null, urls[0], null);
        }

        // Only a 404 says the page does not exist: offline, a proxy, a timeout or a 5xx say nothing about the API.
        internal static string FetchFailure(long responseCode, string error) =>
            responseCode == 404 ? null : $"{error} (HTTP {responseCode})";

        private static async Task<(DocPage page, string failure)> GetPageAsync(string url)
        {
            lock (PageCache)
            {
                if (PageCache.TryGetValue(url, out var cached))
                    return (cached, null);
            }

            string html;
            using (var request = UnityWebRequest.Get(url))
            {
                request.timeout = 20;
                request.SetRequestHeader("User-Agent", "KitWright-Unity-MCP");

                var operation = request.SendWebRequest();
                while (!operation.isDone)
                    await Task.Delay(50);

                if (request.result != UnityWebRequest.Result.Success)
                    return (null, FetchFailure(request.responseCode, request.error));

                html = request.downloadHandler.text;
            }

            var page = new DocPage { Text = HtmlToText(html), Examples = ExtractExamples(html) };
            lock (PageCache)
            {
                PageCache[url] = page;
            }
            return (page, null);
        }

        // docs.unity.com (Unity 6) renders one <span> per line of code with no newline between them.
        private static string BreakCodeLines(string html) =>
            html.Replace("<span class=\"MuiSkeleton-root", "\n<span class=\"MuiSkeleton-root");

        // 2022.3 wraps every runnable snippet in <pre class="codeExampleCS">; Unity 6 marks every code
        // block alike, signature declarations included, so only the ones longer than a line are examples.
        internal static string[] ExtractExamples(string html)
        {
            if (string.IsNullOrEmpty(html)) return new string[0];

            return CodeExampleRegex.Matches(BreakCodeLines(html))
                .Cast<Match>()
                .Select(m => (mui: m.Groups["mui"].Success,
                    code: WebUtility.HtmlDecode(TagRegex.Replace(LineBreakRegex.Replace(m.Groups["code"].Value, "\n"), string.Empty))
                        .Replace("\r\n", "\n").Trim()))
                .Where(s => s.code.Length > 0 && (!s.mui || s.code.IndexOf('\n') >= 0))
                .Select(s => s.code)
                .ToArray();
        }

        // Properties, fields and constructors are filed as Type-member; enum values and nested types keep the dot.
        internal static string[] ScriptReferenceCandidates(string symbol)
        {
            var page = symbol.Trim().Replace("UnityEngine.", "").Replace("UnityEditor.", "");
            var dot = page.LastIndexOf('.');
            return dot < 0 ? new[] { page } : new[] { page, page.Substring(0, dot) + "-" + page.Substring(dot + 1) };
        }

        private static string ScriptReferenceUrl(string page) =>
            $"https://docs.unity3d.com/{DocVersion()}/Documentation/ScriptReference/{page}.html";

        private static string ManualUrl(string slug)
        {
            var page = slug.Trim();
            if (page.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                page = page.Substring(0, page.Length - 5);
            return $"https://docs.unity3d.com/{DocVersion()}/Documentation/Manual/{page}.html";
        }

        private static string ManualSearchUrl(string query)
        {
            var encoded = UnityWebRequest.EscapeURL(query.Trim());
            return $"https://docs.unity3d.com/{DocVersion()}/Documentation/Manual/30_search.html?q={encoded}";
        }

        private static string ScriptReferenceSearchUrl(string query)
        {
            var encoded = UnityWebRequest.EscapeURL(query.Trim());
            return $"https://docs.unity3d.com/{DocVersion()}/Documentation/ScriptReference/30_search.html?q={encoded}";
        }

        // Docs pages put the nav ahead of the article and the legal boilerplate after it, so the
        // first <h1> and the copyright line bound the part worth sending to a model.
        internal static string HtmlToText(string html)
        {
            if (string.IsNullOrEmpty(html)) return string.Empty;

            var body = BreakCodeLines(InlineCodeRegex.Replace(ScriptOrStyleRegex.Replace(html, " "), "$1"));

            var headingIndex = body.IndexOf("<h1", StringComparison.OrdinalIgnoreCase);
            if (headingIndex > 0)
                body = body.Substring(headingIndex);

            // ScriptReference pages wedge the "Leave feedback" suggestion form between the heading and
            // the first subsection. Both anchors sit at the same offset inside a <div ...> tag, so
            // splicing them together leaves valid markup. Manual pages carry no such form.
            var feedbackIndex = body.IndexOf("class=\"scrollToFeedback", StringComparison.OrdinalIgnoreCase);
            if (feedbackIndex > 0)
            {
                var resumeIndex = body.IndexOf("class=\"subsection", feedbackIndex, StringComparison.OrdinalIgnoreCase);
                if (resumeIndex > feedbackIndex)
                    body = body.Remove(feedbackIndex, resumeIndex - feedbackIndex);
            }

            // Cut at the '<' that opens the footer element, not at the class attribute inside it:
            // stopping mid-tag leaves a "<div " fragment that the tag stripper cannot match.
            var footerIndex = body.IndexOf("class=\"footer", StringComparison.OrdinalIgnoreCase);
            if (footerIndex > 0)
            {
                var tagStart = body.LastIndexOf('<', footerIndex);
                body = body.Substring(0, tagStart > 0 ? tagStart : footerIndex);
            }

            // Unity 6 pages: the copyright, terms and "On this page" list all start at a <footer> element.
            var muiFooterIndex = body.IndexOf("<footer", StringComparison.OrdinalIgnoreCase);
            if (muiFooterIndex > 0)
                body = body.Substring(0, muiFooterIndex);

            body = BlockBreakRegex.Replace(body, "\n");
            body = TagRegex.Replace(body, string.Empty);
            body = WebUtility.HtmlDecode(body);

            var builder = new StringBuilder(body.Length);
            foreach (var line in body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                builder.Append(HorizontalSpaceRegex.Replace(line, " ").Trim()).Append('\n');

            return BlankLinesRegex.Replace(builder.ToString(), "\n\n").Trim();
        }

        internal static string DocVersion(string unityVersion)
        {
            var v = unityVersion;
            int first = v.IndexOf('.');
            if (first < 0) return v;
            int second = v.IndexOf('.', first + 1);
            return second < 0 ? v : v.Substring(0, second);
        }

        private static string DocVersion() => DocVersion(Application.unityVersion);
    }
}
