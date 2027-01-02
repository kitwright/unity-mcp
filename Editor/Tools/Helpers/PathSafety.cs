// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Runtime.InteropServices;
using KitWright.Editor.Services;

namespace KitWright.Editor.Tools.Helpers
{
    internal sealed class PathOutsideProjectException : ArgumentException
    {
        public PathOutsideProjectException(string message, string paramName) : base(message, paramName) { }
    }

    internal static class PathSafety
    {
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
            var normalized = path?.Replace('\\', '/');
            var resolved = Path.GetFullPath(Path.IsPathRooted(normalized) ? normalized : Path.Combine(root, normalized));

            if (!string.Equals(resolved, root, RootComparison)
                && !IsInsideDirectory(resolved, root))
                throw new PathOutsideProjectException(
                    $"Path '{path}' resolves to '{resolved}', which escaped the project. " +
                    $"Only paths inside the project root '{root}' can be accessed.", nameof(path));

            RefuseLinkedSegment(resolved, root, path);
            return resolved;
        }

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

        internal static string ParentOf(string path)
        {
            var parent = Path.GetDirectoryName(path);
            return !string.IsNullOrEmpty(parent) && parent.Length < path.Length ? parent : null;
        }

        private static bool IsLink(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
            }
            catch (Exception)
            {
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
