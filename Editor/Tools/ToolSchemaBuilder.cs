// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using System.Reflection;
using KitWright.Editor.Api.Models;

namespace KitWright.Editor.Tools
{
    /// <summary>
    /// Builds LLM tool definitions from reflected method metadata.
    /// Generates JSON Schema for parameters using [ToolParam] attributes.
    /// </summary>
    internal static class ToolSchemaBuilder
    {
        public static List<ToolDefinition> BuildAll()
        {
            var definitions = new List<ToolDefinition>();

            // Add reflection-discovered tools (skip disabled ones)
            foreach (var kvp in ToolRegistry.MethodCache)
            {
                if (!ToolRegistry.IsEnabled(kvp.Key))
                    continue;

                var def = BuildFromMethod(kvp.Key, kvp.Value);
                if (def != null)
                    definitions.Add(def);
            }

            // Add manually registered tools (skip disabled ones)
            foreach (var kvp in ToolRegistry.ManualTools)
            {
                if (!ToolRegistry.IsEnabled(kvp.Key))
                    continue;

                definitions.Add(kvp.Value.Definition);
            }

            return definitions;
        }

        public static ToolDefinition BuildFromMethod(string functionName, MethodInfo method)
        {
            var description = GetMethodDescription(method);
            var parameters = BuildParametersSchema(method);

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
            // Check for DescriptionAttribute first
            var descAttr = method.GetCustomAttribute<DescriptionAttribute>();
            if (descAttr != null)
                return descAttr.Description;

            // Generate from method name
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

                // Add enum values for enum types
                var valueType = Nullable.GetUnderlyingType(param.ParameterType) ?? param.ParameterType;
                if (valueType.IsEnum)
                {
                    // An enum constraint would forbid the comma-separated list a [Flags] value takes.
                    if (valueType.IsDefined(typeof(FlagsAttribute), false))
                        propDef.description += $" (one or a comma-separated list of: {string.Join(", ", Enum.GetNames(valueType))})";
                    else
                        propDef.@enum = new List<string>(Enum.GetNames(valueType));
                }

                if (propDef.type == "array")
                    propDef.items = BuildItems(valueType);

                var snakeName = ToolRegistry.ToSnakeCase(param.Name);
                schema.properties[snakeName] = propDef;

                // The invoker applies a C# default before it looks at Required, so a defaulted parameter is never mandatory.
                bool isRequired = !param.HasDefaultValue && (toolParamAttr?.Required ?? true);
                if (isRequired)
                {
                    schema.required.Add(snakeName);
                }
            }

            return schema;
        }

        // Some clients refuse a whole tool list over one array schema without `items`.
        private static ToolPropertyDef BuildItems(Type listType)
        {
            var element = listType.IsArray ? listType.GetElementType() : listType.GetGenericArguments()[0];
            element = Nullable.GetUnderlyingType(element) ?? element;
            var items = new ToolPropertyDef { type = GetJsonSchemaType(element) };

            // "string" is also the fallback for a type the schema cannot name; an element is read
            // from JSON, so such a type arrives as an object.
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
            // Handle nullable types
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

            return "string"; // Default: treat as string (will be parsed by the function)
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
