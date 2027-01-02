// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using KitWright.Editor.Api.Models;
using KitWright.Editor.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace KitWright.Editor.Tools
{
    internal static class ToolRegistry
    {
        private static readonly object _lock = new object();
        private static volatile Dictionary<string, MethodInfo> _methodCache;
        private static volatile HashSet<string> _customToolNames;

        private static readonly Dictionary<string, ManualToolEntry> _manualTools =
            new Dictionary<string, ManualToolEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> BlockedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "evaluate_expression",
        };

        internal static readonly HashSet<string> SceneEditingTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "create_game_object",
            "instantiate_prefab",
            "delete_game_object",
            "duplicate_game_object",
            "set_transform",
            "set_parent",
            "set_active",
            "rename_game_object",
            "add_component",
            "remove_component",
            "set_component_properties",
            "set_tag_and_layer",
            "set_rect_transform",
            "create_canvas",
            "create_button",
            "create_text",
            "create_image",
            "create_ui_element",
            "add_audio_source",
            "add_audio_listener",
            "add_nav_mesh_agent",
            "add_nav_mesh_obstacle",
            "create_volume",
            "paste_component_values",
            "assign_material",
            "assign_animator",
            "add_constraint",
            "create_lod_group",
            "unpack_prefab",
            "revert_prefab_overrides",
            "set_camera_settings",
            "set_camera_projection",
            "set_camera_culling_mask",
        };

        internal class ManualToolEntry
        {
            public ToolDefinition Definition;
            public Func<Dictionary<string, string>, string> Handler;
        }

        public static IReadOnlyDictionary<string, MethodInfo> MethodCache
        {
            get
            {
                if (_methodCache == null)
                    lock (_lock) { if (_methodCache == null) ScanAssemblies(); }
                return _methodCache;
            }
        }

        public static void ScanAssemblies()
        {
            ScanAssemblies(AppDomain.CurrentDomain.GetAssemblies().Where(a => CanDeclareTools(a) && !IsTestAssembly(a)));
        }

        internal static bool IsTestAssembly(Assembly assembly)
        {
            if (assembly == null) return false;

            try
            {
                return assembly.GetReferencedAssemblies()
                    .Any(reference => string.Equals(reference.Name, "nunit.framework", StringComparison.Ordinal));
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void ScanAssemblies(IEnumerable<Assembly> assemblies)
        {
            var methodCache = new Dictionary<string, MethodInfo>(StringComparer.OrdinalIgnoreCase);
            var customToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var assembly in assemblies)
                {
                    if (assembly.IsDynamic) continue;

                    try
                    {
                        foreach (var type in LoadableTypes(assembly))
                        {
                            try
                            {
                                if (type.GetCustomAttribute<ToolProviderAttribute>() == null)
                                    continue;

                                var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
                                foreach (var method in methods)
                                {
                                    if (method.IsSpecialName)
                                        continue;

                                    var snakeName = ToSnakeCase(method.Name);

                                    if (BlockedTools.Contains(snakeName))
                                        continue;

                                    if (!methodCache.ContainsKey(snakeName))
                                    {
                                        methodCache[snakeName] = method;
                                        if (!IsPackageAssembly(assembly))
                                            customToolNames.Add(snakeName);
                                    }
                                    else
                                    {
                                        Debug.LogWarning(DuplicateToolMessage(snakeName, methodCache[snakeName], method));
                                    }
                                }
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[KitWright] Error scanning assemblies for tool functions: {ex.Message}");
            }

            _methodCache = methodCache;
            _customToolNames = customToolNames;
        }

        private static IEnumerable<Type> LoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                var loaded = (ex.Types ?? Type.EmptyTypes).Where(type => type != null).ToList();
                if (CanDeclareTools(assembly))
                {
                    var cause = ex.LoaderExceptions?.FirstOrDefault(inner => inner != null)?.Message;
                    Debug.LogWarning($"[KitWright] Scanning '{assembly.GetName().Name}' for tools: some types failed to load " +
                                     $"and were skipped, {loaded.Count} loaded. {cause}");
                }

                return loaded;
            }
        }

        private static bool CanDeclareTools(Assembly assembly)
        {
            try
            {
                return IsPackageAssembly(assembly) ||
                       assembly.GetReferencedAssemblies().Any(reference => IsPackageAssembly(reference.Name));
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static string DuplicateToolMessage(string snakeName, MethodInfo kept, MethodInfo ignored) =>
            $"[KitWright] Duplicate tool function name '{snakeName}': keeping {DescribeTool(kept)}, ignoring {DescribeTool(ignored)}.";

        private static string DescribeTool(MethodInfo method) =>
            $"{method.DeclaringType?.FullName}.{method.Name} ({method.DeclaringType?.Assembly.GetName().Name})";

        public static bool IsCustomTool(string snakeCaseName)
        {
            if (string.IsNullOrEmpty(snakeCaseName)) return false;
            if (IsManualTool(snakeCaseName)) return true;
            if (_customToolNames == null)
                lock (_lock) { if (_customToolNames == null) ScanAssemblies(); }
            return _customToolNames.Contains(snakeCaseName);
        }

        private static readonly HashSet<string> PackageAssemblyNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "KitWright.Editor",
            "KitWright.Editor.Bootstrap",
            "KitWright.Editor.InputSystem",
            "KitWright.Editor.Timeline",
            "KitWright.Editor.Navigation",
            "KitWright.Editor.ProjectAuditor"
        };

        internal static bool IsPackageAssembly(Assembly assembly)
        {
            return IsPackageAssembly(assembly?.GetName().Name);
        }

        internal static bool IsPackageAssembly(string assemblyName)
        {
            return assemblyName != null && PackageAssemblyNames.Contains(assemblyName);
        }

        public static MethodInfo GetMethod(string snakeCaseName)
        {
            MethodCache.TryGetValue(snakeCaseName, out var method);
            return method;
        }

        public static bool IsReadOnly(MethodInfo method)
        {
            return method.GetCustomAttribute<ReadOnlyToolAttribute>() != null;
        }

        public static bool IsReplaySafe(string snakeCaseName)
        {
            var method = string.IsNullOrEmpty(snakeCaseName) ? null : GetMethod(snakeCaseName);
            return method != null && (method.GetCustomAttribute<ReplaySafeToolAttribute>() != null ||
                                      IsReadOnly(method) && IsPackageAssembly(method.DeclaringType?.Assembly));
        }

        public const int DefaultToolTimeoutSeconds = 180;

        public static int TimeoutSecondsForRequest(
            string rpcMethod, IDictionary<string, object> parameters, int fallback = DefaultToolTimeoutSeconds)
        {
            if (!string.Equals(rpcMethod, "tools/call", StringComparison.Ordinal))
                return fallback;

            object name = null;
            parameters?.TryGetValue("name", out name);
            if (string.IsNullOrEmpty(name as string))
                return fallback;

            if (string.Equals((string)name, BatchToolName, StringComparison.OrdinalIgnoreCase))
                return BatchBudgetSeconds(BatchCommandNames(parameters), fallback);

            var requested = TimeoutArgumentSeconds((string)name, parameters);
            if (requested >= 0)
                return requested > 0 ? Math.Max(requested + ExecuteCodeBudgetMarginSeconds, fallback) : fallback;

            var budget = LongRunningSeconds((string)name);
            return budget > fallback ? budget : fallback;
        }

        internal const string BatchToolName = "batch_execute";

        internal static int BatchBudgetSeconds(IEnumerable<string> commandNames, int fallback)
        {
            var budget = fallback;
            foreach (var name in commandNames ?? Enumerable.Empty<string>())
                budget += LongRunningSeconds(name);
            return Math.Min(budget, MaxBatchBudgetSeconds);
        }

        private const int MaxBatchBudgetSeconds = 1800;

        internal const string ExecuteCodeToolName = "execute_code";

        internal const string ReplayExecuteCodeToolName = "replay_execute_code";

        private const int ExecuteCodeBudgetMarginSeconds = 120;

        internal const int MaxExecuteCodeTimeoutSeconds = MaxBatchBudgetSeconds - ExecuteCodeBudgetMarginSeconds;

        internal static int ClampExecuteCodeTimeout(long seconds) =>
            (int)Math.Min(Math.Max(seconds, 0), MaxExecuteCodeTimeoutSeconds);

        private static int TimeoutArgumentSeconds(string toolName, IDictionary<string, object> parameters)
        {
            switch (toolName.ToLowerInvariant())
            {
                case ExecuteCodeToolName:
                case ReplayExecuteCodeToolName:
                case "execute_code_file":
                    return ExecuteCodeTimeoutSeconds(parameters);
                default:
                    return -1;
            }
        }

        internal static int ExecuteCodeTimeoutSeconds(IDictionary<string, object> parameters)
        {
            var value = Argument(parameters, "timeout_seconds");
            if (value == null)
                return 0;

            try
            {
                return ClampExecuteCodeTimeout(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
            {
                return 0;
            }
        }

        private static int LongRunningSeconds(string toolName) =>
            string.IsNullOrEmpty(toolName)
                ? 0
                : GetMethod(toolName)?.GetCustomAttribute<LongRunningToolAttribute>()?.Seconds ?? 0;

        private static object Argument(IDictionary<string, object> parameters, string name) =>
            parameters.TryGetValue("arguments", out var arguments) && arguments is IDictionary<string, object> args
                ? args.FirstOrDefault(a => ToSnakeCase(a.Key) is var key && (key == name || key + "s" == name)).Value
                : null;

        private static IEnumerable<string> BatchCommandNames(IDictionary<string, object> parameters)
        {
            var commands = Argument(parameters, "commands");
            if (commands is string text)
            {
                try
                {
                    return JArray.Parse(text).OfType<JObject>().Select(command => (command["name"] ?? command["tool"])?.ToString()).ToList();
                }
                catch (JsonException)
                {
                    return Enumerable.Empty<string>();
                }
            }

            return commands is IEnumerable<object> list
                ? list.Select(command => command is IDictionary<string, object> c && (c.TryGetValue("name", out var n) || c.TryGetValue("tool", out n)) ? n as string : null).ToList()
                : Enumerable.Empty<string>();
        }

        public static bool RunsOffEditorThread(string snakeCaseName)
        {
            if (string.IsNullOrEmpty(snakeCaseName))
                return false;

            var method = GetMethod(snakeCaseName);
            return method != null && method.IsDefined(typeof(OffEditorThreadAttribute), false);
        }

        public static void Register(string name, ToolDefinition definition,
            Func<Dictionary<string, string>, string> handler)
        {
            if (string.IsNullOrEmpty(name))
                throw new ArgumentNullException(nameof(name));
            if (definition == null)
                throw new ArgumentNullException(nameof(definition));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            if (BlockedTools.Contains(name))
            {
                Debug.LogWarning($"[KitWright] Cannot register blocked tool: {name}");
                return;
            }

            definition.parameters ??= new ToolParametersDef();
            definition.parameters.properties ??= new Dictionary<string, ToolPropertyDef>();
            if (string.IsNullOrEmpty(definition.name))
                definition.name = name;

            lock (_lock)
            {
                _manualTools[name] = new ManualToolEntry
                {
                    Definition = definition,
                    Handler = handler
                };
            }

            PluginDebugLogger.Log($"[KitWright] Registered manual tool: {name}");
        }

        public static void Unregister(string name)
        {
            lock (_lock)
            {
                _manualTools.Remove(name);
            }
        }

        public static bool IsEnabled(string name)
        {
            return !BlockedTools.Contains(name);
        }

        public static IReadOnlyDictionary<string, ManualToolEntry> ManualTools => _manualTools;

        public static bool IsManualTool(string name)
        {
            lock (_lock)
            {
                return _manualTools.ContainsKey(name);
            }
        }

        public static string ToSnakeCase(string pascalCase)
        {
            if (string.IsNullOrEmpty(pascalCase)) return pascalCase;

            var chars = new List<char>();
            for (int i = 0; i < pascalCase.Length; i++)
            {
                var c = pascalCase[i];
                if (char.IsUpper(c) && i > 0)
                {
                    bool prevIsLower = char.IsLower(pascalCase[i - 1]);
                    bool nextIsLower = i + 1 < pascalCase.Length && char.IsLower(pascalCase[i + 1]);
                    if (prevIsLower || nextIsLower)
                        chars.Add('_');
                }
                chars.Add(char.ToLowerInvariant(c));
            }
            return new string(chars.ToArray());
        }

    }
}
