// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Helpers
{
    public static class TypeResolver
    {
        private static Dictionary<string, List<Type>> s_byName;
        private static Dictionary<string, Type> s_byFullName;
        private static readonly object s_lock = new object();

        private static void EnsureBuilt()
        {
            if (s_byName != null)
                return;

            lock (s_lock)
            {
                if (s_byName != null)
                    return;

                var byName = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
                var byFullName = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

                foreach (var type in TypeCache.GetTypesDerivedFrom<UnityEngine.Object>())
                {
                    if (type == null)
                        continue;

                    if (!string.IsNullOrEmpty(type.Name))
                    {
                        if (!byName.TryGetValue(type.Name, out var sameName))
                        {
                            sameName = new List<Type>();
                            byName.Add(type.Name, sameName);
                        }

                        sameName.Add(type);
                    }

                    if (!string.IsNullOrEmpty(type.FullName) && !byFullName.ContainsKey(type.FullName))
                        byFullName.Add(type.FullName, type);
                }

                s_byName = byName;
                s_byFullName = byFullName;
            }
        }

        public static Type Resolve(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return null;

            EnsureBuilt();

            if (s_byFullName.TryGetValue(typeName, out var t))
                return t;
            if (s_byName.TryGetValue(typeName, out var sameName))
            {
                if (sameName.Count == 1)
                    return sameName[0];

                var picked = ReflectionFunctions.Resolve(typeName, out _, out var ambiguous);
                return !ambiguous && picked != null && sameName.Contains(picked) ? picked : null;
            }

            if (!typeName.Contains("."))
            {
                if (s_byFullName.TryGetValue("UnityEngine." + typeName, out t))
                    return t;
                if (s_byFullName.TryGetValue("UnityEngine.UI." + typeName, out t))
                    return t;
                if (s_byFullName.TryGetValue("UnityEngine.EventSystems." + typeName, out t))
                    return t;
            }

            return null;
        }

        internal static Type FindType(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = assembly.GetType(fullName);
                if (type != null)
                    return type;
            }

            return null;
        }

        public static Type ResolveComponent(string typeName)
        {
            var type = Resolve(typeName);
            return type != null && typeof(Component).IsAssignableFrom(type) ? type : null;
        }

        internal static object UnresolvedError(string typeName, string notFoundCode, string paramName)
        {
            var candidates = AmbiguousCandidates(typeName);
            if (candidates != null)
            {
                return Response.Error(
                    "AMBIGUOUS_TYPE",
                    new { param = paramName, value = typeName, candidates },
                    "Pass one of the candidates as the fully qualified name.");
            }

            return Response.Error(notFoundCode, new { param = paramName, value = typeName });
        }

        internal static string[] AmbiguousCandidates(string typeName)
        {
            EnsureBuilt();

            if (!string.IsNullOrEmpty(typeName) &&
                s_byName.TryGetValue(typeName, out var sameName) &&
                sameName.Count > 1)
            {
                return sameName.Select(t => t.FullName).OrderBy(n => n).ToArray();
            }

            return null;
        }
    }
}
