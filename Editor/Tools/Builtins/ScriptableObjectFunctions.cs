// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Linq;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    /// <summary>
    /// Read and write ScriptableObject assets through the same SerializedObject
    /// machinery used for components — picks up [SerializeField] private fields,
    /// supports Object references, returns per-field success.
    /// </summary>
    [ToolProvider("Asset")]
    internal static class ScriptableObjectFunctions
    {
        [Description("Get a ScriptableObject or other native asset's serialized properties, private ones included.")]
        [ReadOnlyTool]
        public static object GetScriptableObject(
            [ToolParam("e.g. 'Assets/Configs/GameConfig.asset'")] string asset_path,
            [ToolParam("Comma-separated name substrings, any case. Default: all.", Required = false)] string name_filter = null,
            [ToolParam("Also nested and array elements, by full path. Default false.", Required = false)] bool descend = false,
            [ToolParam("1-5000, default 400.", Required = false)] int max_properties = 400,
            [ToolParam(Paging.CursorParam, Required = false)] int cursor = 0)
        {
            var resolved = LoadScriptableObject(ref asset_path);
            if (resolved.Error != null) return resolved.Error;

            var (props, message) = ComponentPropertyFunctions.ReadPage(resolved.Asset, name_filter, descend, max_properties, cursor);
            return Response.Success(message, new
            {
                assetPath = asset_path,
                type = resolved.Asset.GetType().FullName,
                instanceId = ObjectIdCodec.GetSerializableId(resolved.Asset),
                properties = props
            });
        }

        [Description("Set properties on a ScriptableObject or native asset (.anim, .physicMaterial) and save it (Undo-able).")]
        public static object SetScriptableObjectProperties(
            [ToolParam("e.g. 'Assets/Configs/GameConfig.asset'")] string asset_path,
            [ToolParam("JSON object, e.g. {\"maxHealth\": 100, \"icon\": {\"assetPath\": \"Assets/...\"}}. A struct takes an object " +
                       "of its fields (omitted ones keep their value; a new array element copies the last); " +
                       "'waves.Array.data[0].count' writes one element.")] string properties)
        {
            if (string.IsNullOrWhiteSpace(properties))
                return Response.Error("PROPERTIES_REQUIRED");

            var resolved = LoadScriptableObject(ref asset_path);
            if (resolved.Error != null) return resolved.Error;

            // A .uss, an .inputactions: a ScriptableObject its importer builds anew from the file.
            if (!AssetDatabase.IsNativeAsset(resolved.Asset))
                return Response.Error("IMPORTED_ASSET",
                    new { asset_path, importer = AssetImporter.GetAtPath(asset_path)?.GetType().Name },
                    "Unity builds this asset from its file, so the next import would undo the change. Edit the file itself, " +
                    "or its import settings with set_asset_import_settings.");

            JObject jobj;
            try { jobj = JsonParse.Object(properties); }
            catch (Exception ex) { return Response.Error("INVALID_PROPERTIES_JSON", new { message = ex.Message }); }

            var results = ComponentSerializer.WriteProperties(resolved.Asset, jobj,
                $"Set properties on {resolved.Asset.GetType().Name}");

            int success = results.Count(r => r.Success);
            int fail = results.Count - success;

            if (success == 0)
                return Response.Error("PROPERTY_SET_FAILED", new { assetPath = asset_path, fields = results });

            AssetDatabase.SaveAssetIfDirty(resolved.Asset);

            return Response.Success(
                $"Applied {success} of {results.Count} field(s) on {resolved.Asset.GetType().Name}, asset saved.",
                new
                {
                    assetPath = asset_path,
                    successCount = success,
                    failCount = fail,
                    fields = results
                });
        }

        // -------- Helpers --------

        private struct ResolvedScriptableObject
        {
            public UnityEngine.Object Asset;
            public object Error;
        }

        private static ResolvedScriptableObject LoadScriptableObject(ref string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return new ResolvedScriptableObject { Error = Response.Error("ASSET_PATH_REQUIRED") };

            var refusal = AuthoringRoot.Refuse(ref assetPath, "asset_path");
            if (refusal != null)
                return new ResolvedScriptableObject { Error = refusal };

            var obj = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (obj == null)
                return new ResolvedScriptableObject { Error = Response.Error("ASSET_NOT_FOUND", new { asset_path = assetPath }) };

            // An imported asset is rebuilt from its file, so a write here would not last.
            if (!(obj is ScriptableObject) && !AssetDatabase.IsNativeAsset(obj))
                return new ResolvedScriptableObject
                {
                    Error = Response.Error("NOT_A_SCRIPTABLE_OBJECT",
                        new { asset_path = assetPath, actualType = obj.GetType().FullName })
                };

            return new ResolvedScriptableObject { Asset = obj };
        }
    }
}
