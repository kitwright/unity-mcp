// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace KitWright.Editor.Tools
{
    /// Which registered tools cannot actually run here because an optional package is missing.
    ///
    /// A provider marked with <see cref="RequiresPackageAttribute"/> keeps compiling without its
    /// package -- its methods answer with a "not installed" error so a direct caller gets a hint
    /// rather than "unknown tool". Those tools must still stay out of the exported surface and out
    /// of the Tool Exposure switches, or a profile happily turns on tools that can only fail.
    /// A call through MCPExecutionBridge never reaches those methods: it is refused with
    /// PACKAGE_NOT_INSTALLED, naming <see cref="MissingPackageFor"/>.
    internal static class ToolPackageGate
    {
        // A reader waits for the build, so no thread ever sees a half-made or an older answer.
        private static volatile Task<Dictionary<string, string>> _missing = Task.FromResult(new Dictionary<string, string>());

        public static bool IsUnavailable(string toolName)
        {
            return toolName != null && _missing.Result.ContainsKey(toolName);
        }

        public static string MissingPackageFor(string toolName)
        {
            return toolName != null && _missing.Result.TryGetValue(toolName, out var package) ? package : null;
        }

        /// Runs on load and after every domain reload; call it directly once a package is installed
        /// so the gate reopens without waiting for one.
        [InitializeOnLoadMethod]
        public static void Invalidate()
        {
            var installed = new HashSet<string>(
                PackageInfo.GetAllRegisteredPackages().Select(package => package.name),
                StringComparer.OrdinalIgnoreCase);

            // Off the main thread: the first scan of the tool registry is most of this, and every reload paid it.
            _missing = Task.Run(() =>
            {
                try { return Compute(ToolRegistry.MethodCache.Keys, installed); }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogException(ex);
                    return new Dictionary<string, string>();
                }
            });
        }

        internal static Dictionary<string, string> Compute(
            IEnumerable<string> toolNames, ICollection<string> installedPackages)
        {
            var missing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var toolName in toolNames)
            {
                if (!ToolRegistry.MethodCache.TryGetValue(toolName, out var method))
                    continue;

                // A method's own requirement wins: a provider can be mostly package-free and still
                // have a handful of calls that go through the package.
                var required = method.GetCustomAttribute<RequiresPackageAttribute>()?.PackageId
                    ?? method.DeclaringType?.GetCustomAttribute<RequiresPackageAttribute>()?.PackageId;

                if (!string.IsNullOrEmpty(required) && !installedPackages.Contains(required))
                    missing[toolName] = required;
            }

            return missing;
        }
    }
}
