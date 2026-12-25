// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Runtime.InteropServices;
using KitWright.Editor.Services;

namespace KitWright.Editor.Tools.Helpers
{
    // Distinct type so the invoker can answer a policy refusal as an error instead of logging
    // it as an unexpected tool failure.
    internal sealed class PathOutsideProjectException : ArgumentException
    {
        public PathOutsideProjectException(string message, string paramName) : base(message, paramName) { }
    }

    internal static class PathSafety
    {
        // Linux file systems tell "Project" from "project"; Windows and a default macOS volume do not.
        private static readonly StringComparison RootComparison = RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        public static bool IsInsideDirectory(string path, string directory)
        {
            var normalizedPath = Path.GetFullPath(path);
            var normalizedDirectory = EnsureTrailingSeparator(Path.GetFullPath(directory));
            return normalizedPath.StartsWith(normalizedDirectory, RootComparison);
        }

        public static string ResolveProjectPath(string path)
        {
            var root = Path.GetFullPath(ApplicationPaths.ProjectRoot);
            var resolved = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));

            if (!string.Equals(resolved, root, RootComparison)
                && !IsInsideDirectory(resolved, root))
                throw new PathOutsideProjectException(
                    $"Path '{path}' resolves to '{resolved}', which escaped the project. " +
                    $"Only paths inside the project root '{root}' can be accessed.", nameof(path));

            RefuseLinkedSegment(resolved, root, path);
            return resolved;
        }

        /// For reads only. A registry package is listed as "Packages/<name>/..." while its files sit
        /// under Library/PackageCache; a package resolved outside the project is still refused.
        public static string ResolveReadPath(string path)
        {
            var resolved = ResolveProjectPath(path);
            if (File.Exists(resolved) || Directory.Exists(resolved)) return resolved;

            var assetPath = path.Replace('\\', '/');
            if (!assetPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) return resolved;

            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(assetPath);
            if (package == null || assetPath.Length < package.assetPath.Length) return resolved;

            var inside = assetPath.Substring(package.assetPath.Length).TrimStart('/');
            return ResolveProjectPath(Path.Combine(package.resolvedPath, inside));
        }

        /// Absolute path for an asset path written as "Assets/...". Checking the text alone is not
        /// enough: "Assets/../../x.png" starts with Assets/ and lands two directories outside the
        /// project, and a tool that writes before Unity imports writes it there.
        public static string ResolveAssetPath(string path)
        {
            var normalized = path?.Replace('\\', '/');
            if (string.IsNullOrEmpty(normalized)
                || !normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                throw new PathOutsideProjectException(
                    $"Path '{path}' must be under Assets/.", nameof(path));

            var resolved = ResolveProjectPath(normalized);
            if (!IsInsideDirectory(resolved, ApplicationPaths.AssetsPath))
                throw new PathOutsideProjectException(
                    $"Path '{path}' resolves to '{resolved}', which is outside the project's Assets folder.",
                    nameof(path));

            return resolved;
        }

        /// <summary>
        /// Refuses a path that reaches its target through a junction or symlink. Path.GetFullPath
        /// resolves the text, not the filesystem: a link inside the project pointing anywhere on disk
        /// leaves the resolved path looking local, and the tool then reads or writes at the far end
        /// of it. Every existing directory between the root and the target is checked, since the link
        /// can be any segment of the path, and the check runs on paths that do not exist yet so a
        /// write is refused before it creates anything.
        ///
        /// Links that stay inside the project are refused too. Following one to decide would mean
        /// resolving the real target, which needs per-platform interop; over-refusing here costs a
        /// project that deliberately links a shared folder into Assets the use of these tools on it,
        /// and the message says which segment did it so that is diagnosable rather than mysterious.
        /// </summary>
        internal static void RefuseLinkedSegment(string resolved, string root, string requested)
        {
            var rootLength = EnsureTrailingSeparator(root).Length;

            for (var current = resolved;
                 !string.IsNullOrEmpty(current) && current.Length >= rootLength;
                 current = ParentOf(current))
            {
                if (!IsLink(current))
                    continue;

                throw new PathOutsideProjectException(
                    $"Path '{requested}' reaches its target through '{current}', which is a junction or " +
                    "symlink. Where that link points is not checked, so the path is refused: pass a path " +
                    "that stays on the project's own filesystem.", nameof(requested));
            }
        }

        // Mono's GetDirectoryName answers its own argument for a segment like "a:\", which it reads as
        // a drive root, so a path with ':' after the drive letter never reached the project root. On Unix
        // it answers "" for a name with no separator, and asking it for the parent of "" throws.
        internal static string ParentOf(string path)
        {
            var parent = Path.GetDirectoryName(path);
            return !string.IsNullOrEmpty(parent) && parent.Length < path.Length ? parent : null;
        }

        private static bool IsLink(string path)
        {
            try
            {
                // Attributes of the entry itself; a path that does not exist yet cannot be a link.
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
            }
            catch (Exception)
            {
                // Missing, or unreadable metadata: not something to refuse a path over.
                return false;
            }
        }

        private static string EnsureTrailingSeparator(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            var last = path[path.Length - 1];
            if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
                return path;

            return path + Path.DirectorySeparatorChar;
        }
    }
}
