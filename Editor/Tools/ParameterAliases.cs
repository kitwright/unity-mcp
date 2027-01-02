// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Linq;

namespace KitWright.Editor.Tools
{
    internal static class ParameterAliases
    {
        private static readonly string[] Suffixes = { "_path", "_name", "_type" };

        private static readonly (string[] Given, string[] Accepted)[] Families =
        {
            (new[] { "target", "game_object", "game_object_name", "object", "object_name", "instance_id", "name" },
             new[] { "target", "targets", "game_object_name", "child", "root_name" }),
            (new[] { "component", "component_type", "component_name", "type", "type_name" },
             new[] { "component", "component_type" }),
            (new[] { "parent", "parent_name" }, new[] { "in_parent" }),
            (new[] { "query", "filter", "search", "name_filter", "filter_text" },
             new[] { "query", "filter", "search", "name_filter", "filter_text" }),
            (new[] { "name" }, new[] { "query" }),
            (new[] { "type", "level" }, new[] { "log_type" }),
            (new[] { "settings", "properties", "values" }, new[] { "settings", "settings_json", "properties" }),
            (new[] { "limit", "count", "max", "top", "max_results", "max_entries", "max_count" },
             new[] { "count", "limit", "max", "top", "top_n", "max_entries", "max_nodes", "max_properties", "max_results" }),
            (new[] { "max_depth" }, new[] { "depth" }),
            (new[] { "folder", "directory", "path" }, new[] { "folder", "directory" }),
            (new[] { "folder", "directory", "file" }, new[] { "path" }),
            (new[] { "path", "asset_path" }, new[] { "clip", "material", "scene" }),
            (new[] { "old_string" }, new[] { "old_text" }),
            (new[] { "new_string" }, new[] { "new_text" }),
        };

        internal static void Apply(Dictionary<string, string> parameters, string[] accepted, List<string> unknown)
        {
            var filled = new HashSet<string>();
            foreach (var means in new Func<string, string, bool>[] { string.Equals, SameStem, SameFamily, SamePath })
            {
                foreach (var key in unknown.ToArray())
                {
                    var given = ToolRegistry.ToSnakeCase(key);
                    var meant = accepted.Where(name => !filled.Contains(name) && means(given, name)).Take(2).ToArray();
                    if (meant.Length != 1 || parameters.ContainsKey(meant[0]))
                        continue;

                    filled.Add(meant[0]);
                    parameters.Add(meant[0], parameters[key]);
                    parameters.Remove(key);
                    unknown.Remove(key);
                }
            }
        }

        private static bool SameStem(string given, string name) =>
            given + "s" == name || Suffixes.Any(suffix => given + suffix == name || name + suffix == given);

        private static bool SameFamily(string given, string name) =>
            Families.Any(family => family.Given.Contains(given) && family.Accepted.Contains(name));

        private static bool SamePath(string given, string name) =>
            given == "path" && name.EndsWith("_path", StringComparison.Ordinal) && !IsWritten(name) ||
            name == "path" && given.EndsWith("_path", StringComparison.Ordinal) && !IsWritten(given) && !given.StartsWith("save", StringComparison.Ordinal);

        private static bool IsWritten(string name) =>
            new[] { "output", "destination", "new", "backup" }.Any(name.Contains);
    }
}
