// Copyright (C) KitWright. Licensed under MIT.

using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace KitWright.Editor.Tools.Helpers
{
    internal static class Response
    {
        public static object Success(string message, object data = null, string hint = null)
        {
            message = message?.Replace("\r\n", "\n");
            if (data != null && !string.IsNullOrEmpty(hint))
                return new { success = true, message, data, hint };
            if (data != null)
                return new { success = true, message, data };
            if (!string.IsNullOrEmpty(hint))
                return new { success = true, message, hint };
            return new { success = true, message };
        }

        public static object Error(string errorCodeOrMessage, object data = null, string hint = null)
        {
            if (data != null && !string.IsNullOrEmpty(hint))
                return new { success = false, code = errorCodeOrMessage, error = errorCodeOrMessage, data, hint };
            if (data != null)
                return new { success = false, code = errorCodeOrMessage, error = errorCodeOrMessage, data };
            if (!string.IsNullOrEmpty(hint))
                return new { success = false, code = errorCodeOrMessage, error = errorCodeOrMessage, hint };
            return new { success = false, code = errorCodeOrMessage, error = errorCodeOrMessage };
        }
    }

    internal static class ToolResultFormatter
    {
        public static string Success(string message, object data = null, string hint = null)
        {
            try
            {
                return ServerJson.Serialize(Response.Success(message, data, hint));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright] Failed to serialize tool success response: {ex.Message}");
                return ServerJson.Serialize(Response.Success(message, new { serialization_error = ex.Message }));
            }
        }

        public static string Error(string code, object data = null, string hint = null)
        {
            try
            {
                return ServerJson.Serialize(Response.Error(code, data, hint));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright] Failed to serialize tool error response: {ex.Message}");
                return ServerJson.Serialize(Response.Error(code, new { serialization_error = ex.Message }));
            }
        }

        public static string ErrorMessage(string code, string message)
        {
            return Error(code, new { message });
        }

        public static string Exception(Exception ex)
        {
            return Error("TOOL_EXCEPTION", new { message = ex?.Message ?? "Unknown exception" });
        }

        public static bool IsError(string result)
        {
            if (string.IsNullOrEmpty(result))
                return false;

            var success = JsonParse.Member(result, "success");
            return success?.Type == JTokenType.Boolean && !success.Value<bool>();
        }
    }
}
