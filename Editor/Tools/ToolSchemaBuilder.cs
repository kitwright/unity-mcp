// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using System.Reflection;
using KitWright.Editor.Api.Models;

namespace KitWright.Editor.Tools
{
    internal static class ToolSchemaBuilder
    {
        private static readonly Regex PropertyKey = new Regex(@"^[a-zA-Z0-9_.-]{1,64}\z");

        private static readonly HashSet<string> Warned = new HashSet<string>();

        private static readonly ConcurrentDictionary<MethodInfo, ToolDefinition> Reflected =
            new ConcurrentDictionary<MethodInfo, ToolDefinition>();

        public static List<ToolDefinition> BuildAll()
        {
            var definitions = BuildReflected();

            foreach (var kvp in ToolRegistry.ManualTools)
            {
                if (!ToolRegistry.IsEnabled(kvp.Key))
                    continue;

                definitions.Add(kvp.Value.Definition);
            }

            return definitions;
        }

        internal static List<ToolDefinition> BuildReflected()
        {
            var definitions = new List<ToolDefinition>();

            foreach (var kvp in ToolRegistry.MethodCache)
            {
                if (!ToolRegistry.IsEnabled(kvp.Key))
                    continue;

                var def = Reflected.GetOrAdd(kvp.Value, method => BuildFromMethod(kvp.Key, method));
                if (def != null)
                    definitions.Add(def);
            }

            return definitions;
        }

        public static ToolDefinition BuildFromMethod(string functionName, MethodInfo method)
        {
            var description = GetMethodDescription(method);
            var parameters = BuildParametersSchema(method);

            var illegal = parameters.properties.Keys.FirstOrDefault(key => !PropertyKey.IsMatch(key));
            if (illegal != null)
            {
                bool first;
                lock (Warned)
                    first = Warned.Add(functionName);
                if (first)
                    UnityEngine.Debug.LogWarning($"[KitWright] Tool '{functionName}' is not listed: its parameter '{illegal}' " +
                                                 "must be at most 64 characters of a-z, A-Z, 0-9, '_', '.' or '-'. Rename it.");
                return null;
            }

            return new ToolDefinition
            {
                name = functionName,
                description = description,
                parameters = parameters,
                readOnly = ToolRegistry.IsReadOnly(method)
            };
        }

        private static string GetMethodDescription(MethodInfo method)
        {
            var descAttr = method.GetCustomAttribute<DescriptionAttribute>();
            if (descAttr != null)
                return descAttr.Description;

            var name = method.Name;
            var category = ToolProviderAttribute.CategoryOf(method) ?? "";

            return $"{(string.IsNullOrEmpty(category) ? "" : category + ": ")}{InsertSpaces(name)}";
        }

        private static ToolParametersDef BuildParametersSchema(MethodInfo method)
        {
            var schema = new ToolParametersDef();

            var parameters = method.GetParameters();
            foreach (var param in parameters)
            {
                var toolParamAttr = param.GetCustomAttribute<ToolParamAttribute>();

                var propDef = new ToolPropertyDef
                {
                    type = GetJsonSchemaType(param.ParameterType),
                    description = toolParamAttr?.Description ?? InsertSpaces(param.Name)
                };

                var valueType = Nullable.GetUnderlyingType(param.ParameterType) ?? param.ParameterType;
                if (valueType.IsEnum)
                {
                    if (valueType.IsDefined(typeof(FlagsAttribute), false))
                        propDef.description += $" (one or a comma-separated list of: {string.Join(", ", Enum.GetNames(valueType))})";
                    else
                        propDef.@enum = new List<string>(Enum.GetNames(valueType));
                }

                if (propDef.type == "array")
                    propDef.items = BuildItems(valueType);

                var snakeName = ToolRegistry.ToSnakeCase(param.Name);
                schema.properties[snakeName] = propDef;

                bool isRequired = !param.HasDefaultValue && (toolParamAttr?.Required ?? true);
                if (isRequired)
                {
                    schema.required.Add(snakeName);
                }
            }

            return schema;
        }

        private static ToolPropertyDef BuildItems(Type listType)
        {
            var element = listType.IsArray ? listType.GetElementType() : listType.GetGenericArguments()[0];
            element = Nullable.GetUnderlyingType(element) ?? element;
            var items = new ToolPropertyDef { type = GetJsonSchemaType(element) };

            if (items.type == "string" && element != typeof(string) && !element.IsEnum)
                items.type = element.IsPrimitive ? "integer" : "object";
            if (element.IsEnum && !element.IsDefined(typeof(FlagsAttribute), false))
                items.@enum = new List<string>(Enum.GetNames(element));
            if (items.type == "array")
                items.items = BuildItems(element);

            return items;
        }

        private static string GetJsonSchemaType(Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type);
            if (underlying != null)
                type = underlying;

            if (type == typeof(string)) return "string";
            if (type == typeof(int) || type == typeof(long) || type == typeof(short)) return "integer";
            if (type == typeof(float) || type == typeof(double) || type == typeof(decimal)) return "number";
            if (type == typeof(bool)) return "boolean";
            if (type.IsEnum) return "string";
            if (type.IsArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)))
                return "array";

            return "string";
        }

        private static string InsertSpaces(string pascalCase)
        {
            if (string.IsNullOrEmpty(pascalCase)) return pascalCase;

            var result = new System.Text.StringBuilder();
            for (int i = 0; i < pascalCase.Length; i++)
            {
                if (i > 0 && char.IsUpper(pascalCase[i]) && char.IsLower(pascalCase[i - 1]))
                    result.Append(' ');
                result.Append(pascalCase[i]);
            }
            return result.ToString();
        }
    }
}
