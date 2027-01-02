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
    internal static class ToolPackageGate
    {
        private static volatile Task<Dictionary<string, string>> _missing = Task.FromResult(new Dictionary<string, string>());

        public static bool IsUnavailable(string toolName)
        {
            return toolName != null && _missing.Result.ContainsKey(toolName);
        }

        public static string MissingPackageFor(string toolName)
        {
            return toolName != null && _missing.Result.TryGetValue(toolName, out var package) ? package : null;
        }

        [InitializeOnLoadMethod]
        public static void Invalidate()
        {
            var installed = new HashSet<string>(
                PackageInfo.GetAllRegisteredPackages().Select(package => package.name),
                StringComparer.OrdinalIgnoreCase);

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

                var required = method.GetCustomAttribute<RequiresPackageAttribute>()?.PackageId
                    ?? method.DeclaringType?.GetCustomAttribute<RequiresPackageAttribute>()?.PackageId;

                if (!string.IsNullOrEmpty(required) && !installedPackages.Contains(required))
                    missing[toolName] = required;
            }

            return missing;
        }
    }
}
