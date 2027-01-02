// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    internal static class PackageSkillCatalog
    {
        internal static IReadOnlyList<ProjectSkillsManager.SkillDefinition> Discover()
        {
            return Scan();
        }

        private static List<ProjectSkillsManager.SkillDefinition> Scan()
        {
            var found = new List<ProjectSkillsManager.SkillDefinition>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in SkillRoots())
            {
                if (!Directory.Exists(root))
                    continue;

                foreach (var directory in Directory.GetDirectories(root))
                {
                    var file = Path.Combine(directory, "SKILL.md");
                    if (!File.Exists(file))
                        continue;

                    var id = Path.GetFileName(directory);
                    if (!seen.Add(id))
                        continue;

                    try
                    {
                        found.Add(Parse(id, File.ReadAllText(file), directory));
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[KitWright] Skipped skill '{id}': {ex.Message}");
                    }
                }
            }

            return found;
        }

        private static IEnumerable<string> SkillRoots()
        {
            UnityEditor.PackageManager.PackageInfo[] packages;
            try
            {
                packages = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages();
            }
            catch
            {
                packages = Array.Empty<UnityEditor.PackageManager.PackageInfo>();
            }

            foreach (var package in packages)
            {
                if (!string.IsNullOrEmpty(package?.resolvedPath))
                    yield return Path.Combine(package.resolvedPath, "Skills~");
            }

            if (!Directory.Exists(Application.dataPath))
                yield break;

            foreach (var directory in Directory.GetDirectories(Application.dataPath))
                yield return Path.Combine(directory, "Skills~");
        }

        internal static ProjectSkillsManager.SkillDefinition Parse(string id, string markdown, string sourceDirectory = null)
        {
            var body = StripFrontMatter(markdown).Trim();
            if (body.Length == 0)
                throw new InvalidOperationException("SKILL.md has no content below its front matter.");

            var description = FrontMatterValue(markdown, "description");
            return new ProjectSkillsManager.SkillDefinition(
                id,
                ContentVersion(markdown, sourceDirectory),
                Title(id),
                string.IsNullOrEmpty(description) ? id : description,
                false,
                null,
                body,
                FrontMatterExtras(markdown),
                sourceDirectory);
        }

        internal static List<string> RelativeFiles(string directory)
        {
            var files = new List<string>();
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return files;

            var prefix = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1;
            foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                files.Add(file.Substring(prefix));

            return files;
        }

        internal const int RendererVersion = 2;

        private static string ContentVersion(string markdown, string sourceDirectory)
        {
            var input = new List<byte>(Encoding.UTF8.GetBytes(RendererVersion + "\n" + (markdown ?? string.Empty).Replace("\r\n", "\n")));
            try
            {
                foreach (var relative in ProjectSkillsManager.PlanSiblingFiles(RelativeFiles(sourceDirectory), sourceDirectory, out _))
                {
                    input.AddRange(Encoding.UTF8.GetBytes("\n" + relative + "\n"));
                    var bytes = File.ReadAllBytes(Path.Combine(sourceDirectory, relative));
                    var binary = Array.IndexOf(bytes, (byte)0) >= 0;
                    input.AddRange(binary ? bytes : bytes.Where((b, i) => b != '\r' || i + 1 == bytes.Length || bytes[i + 1] != '\n'));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var bytes = sha.ComputeHash(input.ToArray());
                return string.Concat(bytes.Take(5).Select(b => b.ToString("x2")));
            }
        }

        private static string Title(string id)
        {
            var words = id.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => char.ToUpperInvariant(word[0]) + word.Substring(1));
            return string.Join(" ", words);
        }

        private static string[] SplitLines(string markdown)
        {
            return (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }

        private static bool IsFence(string line)
        {
            return line.Trim() == "---";
        }

        internal static string FrontMatterValue(string markdown, string key)
        {
            var lines = SplitLines(markdown);
            if (lines.Length == 0 || !IsFence(lines[0]))
                return null;

            for (int i = 1; i < lines.Length && !IsFence(lines[i]); i++)
            {
                var separator = lines[i].IndexOf(':');
                if (separator <= 0 || IsIndented(lines[i]))
                    continue;
                if (!string.Equals(lines[i].Substring(0, separator).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    continue;

                return ReadScalar(lines[i].Substring(separator + 1).Trim(), ContinuationLines(lines, i + 1));
            }

            return null;
        }

        private static bool IsIndented(string line)
        {
            return line.Length > 0 && char.IsWhiteSpace(line[0]);
        }

        private static List<string> ContinuationLines(string[] lines, int from)
        {
            var found = new List<string>();
            for (int i = from; i < lines.Length && !IsFence(lines[i]) && (lines[i].Length == 0 || IsIndented(lines[i])); i++)
                found.Add(lines[i].Trim());

            return found;
        }

        private static string ReadScalar(string first, List<string> continuation)
        {
            var more = continuation.Where(line => line.Length > 0);

            if (first.StartsWith("|", StringComparison.Ordinal) || first.StartsWith(">", StringComparison.Ordinal))
                return string.Join(first[0] == '|' ? "\n" : " ", more).Trim();

            if (first.Length >= 2 && first[0] == '"' && first[first.Length - 1] == '"')
                return Regex.Replace(first.Substring(1, first.Length - 2), @"\\([\\""])", "$1");

            if (first.Length >= 2 && first[0] == '\'' && first[first.Length - 1] == '\'')
                return first.Substring(1, first.Length - 2).Replace("''", "'");

            return string.Join(" ", new[] { first }.Concat(more)).Trim();
        }

        private static readonly HashSet<string> WrittenFrontMatterKeys =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "name", "description", "version", "platform" };

        internal static string FrontMatterExtras(string markdown)
        {
            var lines = SplitLines(markdown);
            if (lines.Length == 0 || !IsFence(lines[0]))
                return string.Empty;

            var kept = new List<string>();
            var keep = false;
            for (int i = 1; i < lines.Length && !IsFence(lines[i]); i++)
            {
                var line = lines[i];
                if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                    continue;

                if (!IsIndented(line))
                {
                    var separator = line.IndexOf(':');
                    keep = separator > 0 && !WrittenFrontMatterKeys.Contains(line.Substring(0, separator).Trim());
                }

                if (keep)
                    kept.Add(line);
            }

            return string.Join("\n", kept);
        }

        internal static string YamlScalar(string value)
        {
            value = value ?? string.Empty;
            var plain = value.Length > 0 &&
                        value.Trim() == value &&
                        value.IndexOfAny(new[] { '\r', '\n' }) < 0 &&
                        !value.Contains(": ") &&
                        !value.Contains(" #") &&
                        !value.EndsWith(":", StringComparison.Ordinal) &&
                        "-?:,[]{}#&*!|>'\"%@`".IndexOf(value[0]) < 0;
            if (plain)
                return value;

            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        }

        internal static string StripFrontMatter(string markdown)
        {
            var lines = SplitLines(markdown);
            if (lines.Length == 0 || !IsFence(lines[0]))
                return markdown ?? string.Empty;

            for (int i = 1; i < lines.Length; i++)
            {
                if (IsFence(lines[i]))
                    return string.Join("\n", lines.Skip(i + 1));
            }

            return markdown ?? string.Empty;
        }
    }
}
