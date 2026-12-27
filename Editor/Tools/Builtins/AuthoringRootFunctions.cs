// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Linq;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Asset")]
    internal static class AuthoringRootFunctions
    {
        [Description("Report the authoring root: the folder under Assets/ that bare asset paths (no Assets/ prefix) resolve against; " +
                     "set_authoring_root says which tools it confines. 'Assets' (default) is the whole project, bare paths refused.")]
        [ReadOnlyTool]
        public static object GetAuthoringRoot()
        {
            var explicitRoot = AuthoringRoot.Explicit;
            return Response.Success(explicitRoot == null ? "The authoring root is Assets (the whole project)." : $"The authoring root is {explicitRoot}.",
                new { root = explicitRoot ?? AuthoringRoot.Default, confined = explicitRoot != null });
        }

        [Description("Set the authoring root: the folder under Assets/ (e.g. 'Assets/AgentWork') that bare asset paths resolve against. " +
                     "Prefab, ScriptableObject and create/copy/move/delete_asset tools then refuse a path outside it (INVALID_PATH), " +
                     "reads too; folder, script, file, scene and import-setting tools do not. The folder must exist. 'Assets' lifts it. " +
                     "Kept per project and user (Library/EditorUserSettings), not in git.")]
        public static object SetAuthoringRoot(
            [ToolParam("Project-relative folder under Assets/, or 'Assets' for the whole project")] string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return Response.Error("INVALID_PARAM", new { param = "root", provided = root });

            var segments = root.Replace('\\', '/').Split('/').Where(s => s.Length > 0).ToArray();
            if (segments.Length == 0 || !string.Equals(segments[0], AuthoringRoot.Default, StringComparison.OrdinalIgnoreCase) ||
                segments.Any(s => s == ".." || s == "."))
                return Response.Error("INVALID_ROOT", new { root }, "root must be 'Assets' or a folder under Assets/ with no '..' segments.");

            segments[0] = AuthoringRoot.Default;
            var normalized = string.Join("/", segments);

            if (segments.Length > 1 && !AssetDatabase.IsValidFolder(normalized))
                return Response.Error("ROOT_NOT_FOUND", new { root = normalized }, "The folder must exist. create_folder makes it.");

            AuthoringRoot.Explicit = segments.Length == 1 ? null : normalized;

            return Response.Success(segments.Length == 1 ? "The authoring root is Assets again; asset tools are not confined." : $"The authoring root is now {normalized}.",
                new { root = normalized, confined = segments.Length > 1 });
        }
    }

    /// <summary>
    /// Shared by every path helper so a tool does not reimplement it. Left unset it changes nothing: bare paths stay refused and
    /// nothing is confined.
    /// </summary>
    internal static class AuthoringRoot
    {
        internal const string Default = "Assets";
        private const string ConfigKey = "KitWright.AuthoringRoot";

        internal static string Explicit
        {
            get
            {
                var value = EditorUserSettings.GetConfigValue(ConfigKey);
                return string.IsNullOrEmpty(value) ? null : value;
            }
            set => EditorUserSettings.SetConfigValue(ConfigKey, value ?? string.Empty);
        }

        /// <summary>A bare path becomes a path under the explicit root; anything starting with Assets/ or Packages/ is left alone.</summary>
        internal static string Resolve(string path)
        {
            var root = Explicit;
            if (root == null || string.IsNullOrWhiteSpace(path))
                return path;

            var text = path.Replace('\\', '/').TrimStart('/');
            return text.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                ? path
                : root + "/" + text;
        }

        /// <summary>
        /// For tools that hand a path straight to Unity. Without an explicit root it changes nothing; with one it answers
        /// the refusal for a path outside it, or null after rewriting a bare path to the one under the root.
        /// </summary>
        internal static object Refuse(ref string path, string param)
        {
            if (Explicit == null || string.IsNullOrWhiteSpace(path))
                return null;

            if (!AssetFunctions.TryNormalizeAssetPath(path, out var normalized))
                return Response.Error("INVALID_PATH", new { param, path, authoringRoot = Explicit },
                    "The path is outside the authoring root. Use one under it, or change it with set_authoring_root.");

            path = normalized;
            return null;
        }

        internal static bool Contains(string normalizedPath)
        {
            var root = Explicit;
            return root == null || normalizedPath.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                   normalizedPath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
        }
    }
}
