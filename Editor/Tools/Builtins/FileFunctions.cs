// Copyright (C) KitWright. Licensed under MIT.
using System.Collections.Generic;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using System.IO;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("File")]
    internal static class FileFunctions
    {
        private const int MaxReadChars = 10000;

        [Description("Read a text file, with its sha256 to pass to write_file (extended profile) so a file changed since is not " +
                     "overwritten. Over 10000 characters it comes in parts with no sha256: change it with patch_script or " +
                     "edit_script_members (extended profile).")]
        [ReadOnlyTool]
        public static object ReadFile(
            [ToolParam("Path inside the project, relative or absolute")] string path,
            [ToolParam("UTF-16 character to start at: a previous next_offset (null = end). Default 0.", Required = false)] int offset = 0)
        {
            var fullPath = PathSafety.ResolveProjectPath(path);
            if (Directory.Exists(fullPath))
                return Response.Error("PATH_IS_DIRECTORY", new { path }, "That is a folder; list_directory (extended profile) shows what is in it.");

            if (!File.Exists(fullPath))
                return Response.Error("FILE_NOT_FOUND", new { path });

            var content = File.ReadAllText(fullPath);

            // A NUL does not occur in text; reading a texture or a prefab binary as text answered
            // with a screenful of replacement characters and a sha256 that looked like a usable one.
            if (content.IndexOf('\0') >= 0)
                return Response.Error("BINARY_FILE", new { path, bytes = new FileInfo(fullPath).Length },
                    "This is not a text file, so read_file cannot show it.");

            if (offset < 0 || offset > content.Length)
                return Response.Error("INVALID_PARAM", new { param = "offset", provided = offset, length = content.Length },
                    $"offset must be between 0 and {content.Length}.");

            if (offset > 0 && offset < content.Length && char.IsLowSurrogate(content[offset]) && char.IsHighSurrogate(content[offset - 1]))
                return Response.Error("INVALID_PARAM", new { param = "offset", provided = offset, length = content.Length },
                    $"offset {offset} falls inside a surrogate pair (one emoji or other character above U+FFFF); use {offset - 1}.");

            var truncated = offset > 0 || content.Length > MaxReadChars;

            if (!truncated)
            {
                return Response.Success($"Read {path}.", new
                {
                    path,
                    length = content.Length,
                    sha256 = CodeFunctions.ComputeSha256(content),
                    content
                });
            }

            var end = offset + System.Math.Min(MaxReadChars, content.Length - offset);
            if (end < content.Length && end > offset + 1 && char.IsHighSurrogate(content[end - 1]))
                end--;
            var chunk = content.Substring(offset, end - offset);
            int? nextOffset = end < content.Length ? end : (int?)null;

            return Response.Success($"Read {path} (truncated: chars {offset}-{end} of {content.Length}).", new
            {
                path,
                length = content.Length,
                truncated = true,
                offset,
                next_offset = nextOffset,
                content = chunk
            },
            (nextOffset.HasValue ? $"Pass offset={nextOffset} for the next part. " : "That is the end of the file. ") +
            "No sha256 is issued for a partial read, so write_file will refuse a whole-file rewrite. " +
            "Use patch_script or edit_script_members (extended profile) to change part of it.");
        }

        [Description("Write content to a file (a script, a shader, any text file), creating it or overwriting it whole. " +
                     "Overwriting an existing file requires expected_sha256 so a concurrent edit is not silently discarded; " +
                     "creating a new file does not, since there is nothing to lose. Rewriting an existing .cs file keeps its " +
                     "line endings and is refused with SYNTAX_REGRESSION if it would leave a structurally sound file broken. " +
                     "For a smaller change to a script prefer patch_script or edit_script_members.")]
        public static string WriteFile(
            [ToolParam("Path to the file, inside the project; a path outside it is refused")] string path,
            [ToolParam("Content to write")] string content,
            [ToolParam("SHA256 of the content you based the rewrite on: from read_file, or from get_script_sha for a file " +
                       "you read in parts with offset (read_file issues none for a partial read). Required when the file " +
                       "already exists; the write is rejected with STALE_FILE if it changed since.", Required = false)]
            string expected_sha256 = null)
        {
            var fullPath = PathSafety.ResolveProjectPath(path);
            var refusal = AssetFunctions.LongNameError(path) ?? ReadOnlyPackageRefusal(path, fullPath);
            if (refusal != null) return refusal;

            if (File.Exists(fullPath))
            {
                if (string.IsNullOrEmpty(expected_sha256))
                    return ToolResultFormatter.Error("SHA_REQUIRED", new { path },
                        "This file already exists and write_file replaces it whole. Call read_file and pass its " +
                        "sha256 as expected_sha256, so an edit made since you read it is not discarded. If read_file " +
                        "reported the file as truncated, use patch_script or edit_script_members (extended profile) instead.");

                if (!AtomicFile.TryReadUtf8(fullPath, out var original)) return CodeFunctions.NotUtf8(path);

                var staleError = CodeFunctions.CheckPrecondition(path, original, expected_sha256);
                if (staleError != null) return staleError;

                if (fullPath.EndsWith(".cs", System.StringComparison.OrdinalIgnoreCase))
                {
                    content = CodeFunctions.MatchLineEndings(content, original);
                    var syntaxError = CodeFunctions.CheckSyntaxRegression(path, original, content);
                    if (syntaxError != null) return syntaxError;
                }
            }

            var dirtyStage = PrefabFunctions.DirtyStageRefusal(fullPath);
            if (dirtyStage != null) return dirtyStage;

            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            AtomicFile.WriteAllText(fullPath, content);
            EditorRefreshPipeline.ImportWrittenFile(fullPath);
            return $"Written {content.Length} chars to {path} (sha256: {CodeFunctions.ComputeSha256(content)})";
        }

        // An edit there compiles, and is gone when the Package Manager next restores the package.
        internal static string ReadOnlyPackageRefusal(string path, string fullPath) =>
            PathSafety.IsInsideDirectory(fullPath, Path.Combine(ApplicationPaths.ProjectRoot, "Library", "PackageCache"))
                ? ToolResultFormatter.Error("READ_ONLY_PACKAGE", new { path, resolved = fullPath },
                    "This is the Package Manager's cached copy, which it restores, so nothing was written. " +
                    "Embed the package under Packages/ to edit it.")
                : null;

        [Description("Search for files by name pattern in the project. A page cut short by max reports a " +
                     "next_cursor to pass back as cursor for the rest.")]
        [ReadOnlyTool]
        public static string SearchFiles(
            [ToolParam("Search pattern (e.g. '*.cs', 'Player*', '*.prefab')")] string pattern,
            [ToolParam("Directory to search in, inside the project; a directory outside it is refused", Required = false)] string directory = "Assets",
            [ToolParam("Maximum paths to return (1-1000). Default 100.", Required = false)] int max = 100,
            [ToolParam(Paging.CursorParam, Required = false)] int cursor = 0)
        {
            // GetFiles follows "../" in a pattern out of the project and throws on "**/", so a folder
            // written in the pattern goes through the same check as the directory.
            var name = pattern ?? string.Empty;
            while (name.StartsWith("**/", System.StringComparison.Ordinal)) name = name.Substring(3);

            var searched = directory;
            var slash = name.LastIndexOfAny(new[] { '/', '\\' });
            if (slash >= 0)
            {
                var folder = name.Substring(0, slash);
                if (folder.IndexOfAny(new[] { '*', '?' }) >= 0)
                    return ToolResultFormatter.Error("INVALID_PARAM", new { param = "pattern", provided = pattern },
                        "The search is already recursive: pass a file name pattern such as '*.cs', and narrow it with directory.");
                searched = Path.Combine(directory, folder);
                name = name.Substring(slash + 1);
            }

            var fullPath = PathSafety.ResolveProjectPath(searched);
            if (!Directory.Exists(fullPath))
                return ToolResultFormatter.Error("DIRECTORY_NOT_FOUND", new { directory = searched },
                    slash >= 0 ? "pattern is a file name pattern such as '*.cs'; text inside files is not searched." : null);

            var files = Directory.GetFiles(fullPath, name, SearchOption.AllDirectories);
            if (!name.EndsWith(".meta", System.StringComparison.OrdinalIgnoreCase))
                files = System.Array.FindAll(files, f => !f.EndsWith(".meta", System.StringComparison.OrdinalIgnoreCase));
            if (files.Length == 0)
                return $"No files matching '{pattern}' in {directory}" +
                       (name.IndexOfAny(new[] { '*', '?' }) < 0
                           ? $". Only file names are matched, whole: try '*{name}*'. Text inside files is not searched."
                           : string.Empty);

            System.Array.Sort(files, System.StringComparer.Ordinal);
            var page = Paging.Page(files, cursor, UnityEngine.Mathf.Clamp(max, 1, 1000));

            var rootLength = Path.GetFullPath(ApplicationPaths.ProjectRoot).TrimEnd('/', '\\').Length + 1;
            var results = new List<string>();
            foreach (var file in page)
                results.Add($"  - {file.Substring(rootLength).Replace('\\', '/')}");

            return $"Found {files.Length} files.{Paging.Suffix(cursor, page.Count, files.Length)}\n" +
                   string.Join("\n", results);
        }

        [Description("List files and directories directly inside a directory (top level only; use search_files to recurse into subdirectories). " +
                     "The file list pages: a page cut short by max reports a next_cursor to pass back as cursor.")]
        [ReadOnlyTool]
        public static string ListDirectory(
            [ToolParam("Path to directory, inside the project; a path outside it is refused")] string path,
            [ToolParam("Maximum files to return (1-1000). Default 200. Subdirectories are always listed in full.", Required = false)] int max = 200,
            [ToolParam(Paging.CursorParam, Required = false)] int cursor = 0)
        {
            var fullPath = PathSafety.ResolveProjectPath(path);
            if (!Directory.Exists(fullPath))
                return ToolResultFormatter.Error("DIRECTORY_NOT_FOUND", new { path });

            var dirs = Directory.GetDirectories(fullPath);
            var names = new List<string>();
            foreach (var file in Directory.GetFiles(fullPath))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith(".")) continue;
                if (name.EndsWith(".meta")) continue;
                names.Add(name);
            }
            names.Sort(System.StringComparer.Ordinal);
            var page = Paging.Page(names, cursor, UnityEngine.Mathf.Clamp(max, 1, 1000));

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Contents of {path}:{Paging.Suffix(cursor, page.Count, names.Count)}");
            foreach (var dir in dirs)
                sb.AppendLine($"  [DIR] {Path.GetFileName(dir)}/");
            foreach (var name in page)
                sb.AppendLine($"  {name}");

            return sb.ToString();
        }

        [Description("Check if a file or directory exists")]
        [ReadOnlyTool]
        public static string Exists(
            [ToolParam("Path to check, inside the project; a path outside it is reported as not existing")] string path)
        {
            string fullPath;
            try { fullPath = PathSafety.ResolveProjectPath(path); }
            catch (System.ArgumentException) { return "Does not exist (outside the project)"; }

            bool fileExists = File.Exists(fullPath);
            bool dirExists = Directory.Exists(fullPath);
            return fileExists ? "File exists" :
                   dirExists ? "Directory exists" :
                   "Does not exist";
        }

    }
}
