// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading.Tasks;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace KitWright.Editor.Tools
{
    internal class FunctionInvoker
    {
        public string Invoke(FunctionCall functionCall)
        {
            var pending = InvokeAsync(functionCall);
            if (!pending.IsCompleted)
                throw new InvalidOperationException(
                    $"'{functionCall?.FunctionName}' did not answer synchronously. Await InvokeAsync instead: " +
                    "blocking here stops the editor update loop the tool resumes on.");

            return pending.GetAwaiter().GetResult();
        }

        public async Task<string> InvokeAsync(FunctionCall functionCall)
        {
            if (functionCall == null)
                return ToolResultFormatter.Error("NULL_FUNCTION_CALL");
            if (string.IsNullOrWhiteSpace(functionCall.FunctionName))
                return ToolResultFormatter.Error("FUNCTION_NAME_REQUIRED");

            if (ToolRegistry.ManualTools.TryGetValue(functionCall.FunctionName, out var manualTool))
            {
                try
                {
                    RejectUnknownManualParameters(manualTool, functionCall.Parameters);

                    var missingParameter = FindMissingManualParameter(manualTool, functionCall.Parameters);
                    if (missingParameter != null)
                    {
                        return ToolResultFormatter.Error("MISSING_PARAM",
                            new { param = missingParameter, expected = "a required value" });
                    }

                    return WrapLegacyStringResult(manualTool.Handler(functionCall.Parameters));
                }
                catch (ToolArgumentException pex)
                {
                    return ToolResultFormatter.Error(pex.Code,
                        new { param = pex.ParamName, provided = pex.Provided, expected = pex.Expected });
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[KitWright] Manual tool '{functionCall.FunctionName}' failed: {ex.Message}");
                    return ToolResultFormatter.Error("MANUAL_TOOL_FAILED",
                        new { tool = functionCall.FunctionName, message = ex.Message });
                }
            }

            var method = ToolRegistry.GetMethod(functionCall.FunctionName);
            if (method == null)
                return ToolResultFormatter.Error("UNKNOWN_FUNCTION",
                    new { function = functionCall.FunctionName });

            try
            {
                var args = BuildArguments(method, functionCall.Parameters);
                var result = method.Invoke(null, args);
                return await NormalizeResultAsync(result, method.ReturnType);
            }
            catch (ToolArgumentException pex)
            {
                return ToolResultFormatter.Error(pex.Code,
                    new { param = pex.ParamName, provided = pex.Provided, expected = pex.Expected });
            }
            catch (Exception ex) when (ex is TargetInvocationException || ex is PathOutsideProjectException
                                       || ex is AmbiguousTargetException || ex is AmbiguousTypeException)
            {
                var inner = (ex as TargetInvocationException)?.InnerException ?? ex;
                if (inner is ToolArgumentException argument)
                    return ToolResultFormatter.Error(argument.Code,
                        new { param = argument.ParamName, provided = argument.Provided, expected = argument.Expected });
                if (inner is PathOutsideProjectException)
                    return ToolResultFormatter.Error("PATH_OUTSIDE_PROJECT",
                        new { function = functionCall.FunctionName, message = inner.Message });
                if (inner is AmbiguousTypeException ambiguousType)
                    return ToolResultFormatter.Error("AMBIGUOUS_TYPE",
                        new
                        {
                            function = functionCall.FunctionName,
                            value = ambiguousType.TypeName,
                            candidates = ambiguousType.Candidates
                        },
                        "Pass one of the candidates as the fully qualified name.");
                if (inner is AmbiguousTargetException ambiguous)
                    return ToolResultFormatter.Error("AMBIGUOUS_TARGET",
                        new
                        {
                            function = functionCall.FunctionName,
                            target = ambiguous.Target,
                            match_count = ambiguous.MatchCount,
                            candidates = ambiguous.Candidates,
                            message = inner.Message
                        },
                        "Pass one of the candidate ids as the target (find_method=by_id where the tool has that parameter).");

                Debug.LogWarning($"[KitWright] Function '{functionCall.FunctionName}' failed: {inner.Message}\n{inner.StackTrace}");
                return ToolResultFormatter.Error("FUNCTION_FAILED",
                    new { function = functionCall.FunctionName, message = inner.Message });
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright] Function invoke error for '{functionCall.FunctionName}': {ex.Message}");
                return ToolResultFormatter.Error("FUNCTION_INVOKE_ERROR",
                    new { function = functionCall.FunctionName, message = ex.Message });
            }
        }

        internal static async Task<string> NormalizeResultAsync(object result, Type declaredReturnType)
        {
            if (result is Task task)
            {
                await task;

                if (declaredReturnType == typeof(Task))
                    return SerializeResult(null);

                var taskResult = task.GetType().GetProperty("Result")?.GetValue(task);
                return SerializeResult(taskResult);
            }

            return SerializeResult(result);
        }

        internal static string SerializeResult(object value)
        {
            if (value == null)
                return ServerJson.Serialize(Response.Success("OK"));
            if (value is string s)
                return WrapLegacyStringResult(s);
            try
            {
                return ServerJson.Serialize(IsEnvelopeObject(value) ? value : Response.Success("OK", value));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright] Failed to serialize tool result: {ex.Message}");
                if (EnvelopeMember(value, "success") is false)
                    return ToolResultFormatter.Error(EnvelopeMember(value, "code") as string ?? "FUNCTION_FAILED",
                        new { result = value.ToString(), serialization_error = ex.Message });
                return ServerJson.Serialize(Response.Success(value.ToString() ?? "OK"));
            }
        }

        private static object EnvelopeMember(object envelope, string name) =>
            envelope is IDictionary<string, object> dict
                ? dict.TryGetValue(name, out var member) ? member : null
                : envelope.GetType().GetProperty(name)?.GetValue(envelope);

        private static bool IsEnvelopeObject(object value)
        {
            switch (value)
            {
                case JObject obj:
                    return obj["success"]?.Type == JTokenType.Boolean;
                case IDictionary<string, object> dict:
                    return dict.TryGetValue("success", out var flag) && flag is bool;
                default:
                    return value.GetType().GetProperty("success")?.PropertyType == typeof(bool);
            }
        }

        internal static string WrapLegacyStringResult(string s)
        {
            if (s == null)
                return ServerJson.Serialize(Response.Success("OK"));
            if (s.StartsWith("data:", StringComparison.Ordinal))
                return s;
            if (IsEnvelopeJson(s))
                return s;
            if (TryParseJsonPayload(s, out var payload))
                return ServerJson.Serialize(Response.Success("OK", payload));
            return ServerJson.Serialize(Response.Success(s.Replace("\r\n", "\n")));
        }

        private static bool TryParseJsonPayload(string s, out JToken payload)
        {
            payload = null;

            var trimmed = s.TrimStart();
            if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
                return false;

            try
            {
                payload = JsonParse.Token(s);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsEnvelopeJson(string s)
        {
            var trimmed = s.TrimStart();
            return trimmed.Length > 0 && trimmed[0] == '{' &&
                   JsonParse.Member(s, "success", wholeDocument: true)?.Type == JTokenType.Boolean;
        }

        private static string FindMissingManualParameter(
            ToolRegistry.ManualToolEntry manualTool,
            Dictionary<string, string> parameters)
        {
            var required = manualTool.Definition?.parameters?.required;
            if (required == null)
                return null;

            foreach (var name in required)
            {
                if (parameters == null || !parameters.TryGetValue(name, out var value) || value == null)
                    return name;
            }

            return null;
        }

        private sealed class ParamPlan
        {
            public string OriginalName;
            public string SnakeName;
            public Type ParameterType;
            public bool HasDefaultValue;
            public object DefaultValue;
            public bool IsRequired;
            public string ExpectedFormat;
            public object ValueTypeDefault;
        }

        private static readonly ConcurrentDictionary<MethodInfo, ParamPlan[]> _paramPlanCache = new();

        private static ParamPlan[] GetParamPlans(MethodInfo method)
        {
            return _paramPlanCache.GetOrAdd(method, m =>
            {
                var methodParams = m.GetParameters();
                var plans = new ParamPlan[methodParams.Length];
                for (int i = 0; i < methodParams.Length; i++)
                {
                    var param = methodParams[i];
                    plans[i] = new ParamPlan
                    {
                        OriginalName = param.Name,
                        SnakeName = ToolRegistry.ToSnakeCase(param.Name),
                        ParameterType = param.ParameterType,
                        HasDefaultValue = param.HasDefaultValue,
                        DefaultValue = param.HasDefaultValue ? param.DefaultValue : null,
                        IsRequired = param.GetCustomAttribute<ToolParamAttribute>()?.Required ?? true,
                        ExpectedFormat = DescribeExpectedFormat(param.ParameterType),
                        ValueTypeDefault = param.ParameterType.IsValueType
                            ? Activator.CreateInstance(param.ParameterType)
                            : null,
                    };
                }
                return plans;
            });
        }

        private static void RejectUnknownParameters(ParamPlan[] plans, Dictionary<string, string> parameters)
        {
            if (parameters == null || parameters.Count == 0)
                return;

            List<string> unknown = null;
            foreach (var key in parameters.Keys)
            {
                var known = false;
                foreach (var plan in plans)
                {
                    if (key == plan.SnakeName || key == plan.OriginalName)
                    {
                        known = true;
                        break;
                    }
                }

                if (!known)
                    (unknown ??= new List<string>()).Add(key);
            }

            if (unknown == null)
                return;

            var accepted = new string[plans.Length];
            for (int i = 0; i < plans.Length; i++)
                accepted[i] = plans[i].SnakeName;

            ResolveUnknownParameters(parameters, accepted, unknown);
        }

        private static void RejectUnknownManualParameters(
            ToolRegistry.ManualToolEntry manualTool, Dictionary<string, string> parameters)
        {
            var schema = manualTool.Definition?.parameters;
            if (schema == null || parameters == null || parameters.Count == 0)
                return;

            var accepted = new List<string>();
            if (schema.properties != null)
                accepted.AddRange(schema.properties.Keys);
            if (schema.required != null)
            {
                foreach (var name in schema.required)
                {
                    if (!accepted.Contains(name))
                        accepted.Add(name);
                }
            }

            if (accepted.Count == 0)
                return;

            List<string> unknown = null;
            foreach (var key in parameters.Keys)
            {
                if (!accepted.Contains(key))
                    (unknown ??= new List<string>()).Add(key);
            }

            if (unknown != null)
                ResolveUnknownParameters(parameters, accepted.ToArray(), unknown);
        }

        private static void ResolveUnknownParameters(Dictionary<string, string> parameters, string[] accepted, List<string> unknown)
        {
            ParameterAliases.Apply(parameters, accepted, unknown);
            if (unknown.Count == 0)
                return;

            var suggestions = new List<string>();
            foreach (var key in unknown)
            {
                var suggestion = SuggestParameter(key, accepted);
                if (suggestion != null)
                    suggestions.Add($"'{key}' -> '{suggestion}'");
            }

            throw new ToolArgumentException(
                "UNKNOWN_PARAM",
                string.Join(", ", unknown),
                null,
                (accepted.Length == 0
                    ? "no parameters"
                    : $"one of [{string.Join(", ", accepted)}]") +
                (suggestions.Count == 0 ? string.Empty : $". Did you mean {string.Join(", ", suggestions)}?"));
        }

        private static readonly string[] CountSynonyms = { "limit", "count", "max", "top", "take", "n", "size", "page_size", "max_results", "max_entries", "max_count" };
        private static readonly string[] CountNames = { "count", "max_entries", "max_results", "limit" };

        internal static string SuggestParameter(string key, string[] accepted)
        {
            if (Array.IndexOf(CountSynonyms, key) >= 0)
            {
                foreach (var name in CountNames)
                {
                    if (Array.IndexOf(accepted, name) >= 0)
                        return name;
                }
            }

            string best = null;
            var bestDistance = 3;
            foreach (var name in accepted)
            {
                var distance = ObjectsHelper.EditDistance(key, name);
                if (distance < bestDistance && distance < key.Length)
                {
                    best = name;
                    bestDistance = distance;
                }
            }

            return best;
        }

        private object[] BuildArguments(MethodInfo method, Dictionary<string, string> parameters)
        {
            var plans = GetParamPlans(method);
            RejectUnknownParameters(plans, parameters);
            var args = new object[plans.Length];

            for (int i = 0; i < plans.Length; i++)
            {
                var plan = plans[i];

                string value = null;
                if (parameters != null)
                {
                    if (!parameters.TryGetValue(plan.SnakeName, out value))
                        parameters.TryGetValue(plan.OriginalName, out value);
                }

                if (value != null)
                {
                    try
                    {
                        args[i] = ConvertValue(value, plan.ParameterType);
                    }
                    catch (Exception ex)
                    {
                        throw new ToolArgumentException(plan.SnakeName, value, plan.ExpectedFormat, ex);
                    }
                }
                else if (plan.HasDefaultValue)
                {
                    args[i] = plan.DefaultValue;
                }
                else if (plan.IsRequired)
                {
                    throw new ToolArgumentException(
                        "MISSING_PARAM",
                        plan.SnakeName,
                        null,
                        plan.ExpectedFormat);
                }
                else
                {
                    args[i] = plan.ValueTypeDefault;
                }
            }

            return args;
        }

        internal static object ConvertValue(string value, Type targetType)
        {
            if (targetType == typeof(string))
                return value;

            var underlying = Nullable.GetUnderlyingType(targetType);
            if (underlying != null)
            {
                if (string.IsNullOrEmpty(value) || value == "null")
                    return null;
                targetType = underlying;
            }

            if (targetType == typeof(int))
                return int.Parse(value, CultureInfo.InvariantCulture);
            if (targetType == typeof(long))
                return long.Parse(value, CultureInfo.InvariantCulture);
            if (targetType == typeof(float))
            {
                var f = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (float.IsNaN(f) || float.IsInfinity(f))
                    throw new FormatException($"'{value}' is not a finite number");
                return f;
            }
            if (targetType == typeof(double))
            {
                var d = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d))
                    throw new FormatException($"'{value}' is not a finite number");
                return d;
            }
            if (targetType == typeof(decimal))
                return decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (targetType == typeof(bool))
            {
                if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("yes", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("no", StringComparison.OrdinalIgnoreCase))
                    return false;
                throw new FormatException($"'{value}' is not a boolean (expected true/false/1/0/yes/no)");
            }
            if (targetType.IsEnum)
                return ParseEnum(value, targetType);

            if (targetType == typeof(Vector3))
                return ParseVector3(value);
            if (targetType == typeof(Vector2))
                return ParseVector2(value);
            if (targetType == typeof(Vector4))
            {
                var c = ParseComponents(value, 4);
                return new Vector4(c[0], c[1], c[2], c[3]);
            }
            if (targetType == typeof(Quaternion))
            {
                var c = ParseComponents(value, 4);
                if (c[0] == 0f && c[1] == 0f && c[2] == 0f && c[3] == 0f)
                    throw new FormatException($"'{value}' is the zero quaternion, which is not a rotation (0,0,0,1 is no rotation)");
                return new Quaternion(c[0], c[1], c[2], c[3]);
            }
            if (targetType == typeof(Color))
                return ParseColor(value);
            if (IsListType(targetType))
            {
                var array = JsonParse.Array(value);
                var element = targetType.IsArray ? targetType.GetElementType() : targetType.GetGenericArguments()[0];
                if (IsIntegralType(element))
                    RequireIntegerElements(array);
                return array.To(targetType);
            }

            return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
        }

        private static bool IsListType(Type type) =>
            type.IsArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>));

        private static bool IsIntegralType(Type type) =>
            type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
            type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);

        private static void RequireIntegerElements(JArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                var item = array[i];
                if (item.Type == JTokenType.Integer)
                    continue;

                if (item.Type == JTokenType.Float)
                {
                    var number = (double)item;
                    if (!double.IsInfinity(number) && number == Math.Floor(number))
                        continue;
                }

                throw new FormatException($"element {i} ({item.ToString(Formatting.None)}) is not an integer");
            }
        }

        private static bool IsFlagsEnum(Type type) => type.IsDefined(typeof(FlagsAttribute), false);

        private static object ParseEnum(string value, Type enumType)
        {
            var names = Enum.GetNames(enumType);
            if (value.IndexOf(',') >= 0)
            {
                if (!IsFlagsEnum(enumType))
                    throw new FormatException($"'{value}' is not one {enumType.Name} value (one of [{string.Join(", ", names)}])");

                var picked = new List<string>();
                foreach (var part in value.Split(','))
                {
                    var name = Array.Find(names, n => string.Equals(n, part.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (name == null)
                        throw new FormatException($"'{part.Trim()}' is not a defined {enumType.Name} value (one of [{string.Join(", ", names)}])");
                    picked.Add(name);
                }

                return Enum.Parse(enumType, string.Join(",", picked));
            }

            var parsed = Enum.Parse(enumType, value, ignoreCase: true);
            if (!Enum.IsDefined(enumType, parsed))
                throw new FormatException($"'{value}' is not a defined {enumType.Name} value (one of [{string.Join(", ", names)}])");
            return parsed;
        }

        private static Vector3 ParseVector3(string value) =>
            ValueConverter.TryParseVector3(value, out var v, out var error) ? v : throw new FormatException(error);

        private static Vector2 ParseVector2(string value) =>
            ValueConverter.TryParseVector2(value, out var v, out var error) ? v : throw new FormatException(error);

        private static float[] ParseComponents(string value, int count)
        {
            var parts = value.Trim('(', ')', ' ').Split(',');
            if (parts.Length != count)
                throw new FormatException($"expected {count} comma-separated numbers, got {parts.Length}");

            var result = new float[count];
            for (var i = 0; i < count; i++)
            {
                if (!ValueConverter.TryFiniteFloat(parts[i], out result[i]))
                    throw new FormatException($"'{value}' has a non-numeric or non-finite component");
            }

            return result;
        }

        private static Color ParseColor(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new FormatException("a color is required");

            return ValueConverter.TryParseColor(value, default, out var color, out var error)
                ? color
                : throw new FormatException(error);
        }

        private static string DescribeExpectedFormat(Type type)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            if (t == typeof(int) || t == typeof(long)) return "an integer";
            if (t == typeof(float) || t == typeof(double) || t == typeof(decimal)) return "a number";
            if (t == typeof(bool)) return "a boolean ('true'/'false'/'1'/'0'/'yes')";
            if (t == typeof(Vector3)) return "a Vector3 'x,y,z'";
            if (t == typeof(Vector2)) return "a Vector2 'x,y'";
            if (t == typeof(Vector4)) return "a Vector4 'x,y,z,w'";
            if (t == typeof(Quaternion)) return "a Quaternion 'x,y,z,w'";
            if (t == typeof(Color)) return "a Color 'r,g,b[,a]' or '#hex'";
            if (IsListType(t)) return "a JSON array such as [\"a\",\"b\"]";
            if (t.IsEnum)
                return IsFlagsEnum(t)
                    ? $"one or a comma-separated list of [{string.Join(", ", Enum.GetNames(t))}]"
                    : $"one of [{string.Join(", ", Enum.GetNames(t))}]";
            return t.Name;
        }
    }

    internal sealed class ToolArgumentException : Exception
    {
        public string Code { get; }
        public string ParamName { get; }
        public string Provided { get; }
        public string Expected { get; }

        public ToolArgumentException(string paramName, string provided, string expected, Exception inner)
            : this("INVALID_PARAM", paramName, provided, expected, inner)
        {
        }

        public ToolArgumentException(string code, string paramName, string provided, string expected, Exception inner = null)
            : base($"Parameter '{paramName}' could not be parsed as {expected}.", inner)
        {
            Code = code;
            ParamName = paramName;
            Provided = provided;
            Expected = expected;
        }
    }
}
