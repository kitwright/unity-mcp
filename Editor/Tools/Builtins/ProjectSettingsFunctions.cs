// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Linq;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("ProjectSettings")]
    internal static class ProjectSettingsFunctions
    {
        // PlayerSettings descends to ~1200 properties.
        private const int MaxDumpedProperties = 400;

        [Description("Read project settings. No argument: quality levels, app id, product and company names, scripting " +
                     "backends, Android SDK versions and build target (unreadable ones in 'failures'). With singleton: that " +
                     "page's serialized properties, 400 per call; each 'Name' is a path set_project_settings takes.")]
        [ReadOnlyTool]
        public static object GetProjectSettings(
            [ToolParam("'PhysicsManager', 'Physics2DSettings', 'QualitySettings', 'GraphicsSettings', 'TimeManager', " +
                       "'AudioManager', 'InputManager' (legacy), 'TagManager' (tags, layers), 'PlayerSettings', " +
                       "'MonoManager' (script order), 'NavMeshProjectSettings', 'EditorSettings', 'VFXManager', " +
                       "'MemorySettings'. Default: the summary.", Required = false)] string singleton = null,
            [ToolParam("With singleton: comma-separated name substrings", Required = false)] string name_filter = null,
            [ToolParam(Paging.CursorParam, Required = false)] int cursor = 0)
        {
            if (!string.IsNullOrWhiteSpace(singleton))
                return DumpSettingsSingleton(singleton, name_filter, cursor);

            var result = new Dictionary<string, object>();
            var failures = new List<string>();

            // --- QualitySettings ---
            try
            {
                var names = QualitySettings.names;
                var level = QualitySettings.GetQualityLevel();
                result["qualityLevelNames"] = names;
                result["currentQualityLevel"] = level;
                result["currentQualityName"] = (names != null && level >= 0 && level < names.Length) ? names[level] : null;
            }
            catch (Exception ex) { failures.Add("qualitySettings: " + ex.Message); }

            // --- PlayerSettings (each read guarded so one missing field doesn't sink the call) ---
            TryRead(result, failures, "applicationIdentifier", () => PlayerSettings.applicationIdentifier);
            TryRead(result, failures, "productName", () => PlayerSettings.productName);
            TryRead(result, failures, "companyName", () => PlayerSettings.companyName);
            TryRead(result, failures, "scriptingBackendAndroid", () => ReadScriptingBackend("Android"));
            TryRead(result, failures, "scriptingBackendStandalone", () => ReadScriptingBackend("Standalone"));
            TryRead(result, failures, "androidTargetSdkVersion", () => PlayerSettings.Android.targetSdkVersion.ToString());
            TryRead(result, failures, "androidMinSdkVersion", () => PlayerSettings.Android.minSdkVersion.ToString());

            // --- Active build target ---
            TryRead(result, failures, "activeBuildTarget", () => EditorUserBuildSettings.activeBuildTarget.ToString());

            result["failures"] = failures;

            return Response.Success(
                failures.Count == 0
                    ? "Project settings read."
                    : $"Project settings read ({failures.Count} field(s) unavailable, see 'failures').",
                result);
        }

        [Description("Write properties of one Project Settings page, each applied and reported on its own. Get the paths from " +
                     "get_project_settings. In 'm_LayerCollisionMatrix' (32 masks, bit b of entry a = layers a and b collide) " +
                     "change both a/b and b/a. Saving also writes every other unsaved asset. A text edit of " +
                     "ProjectSettings/*.asset is overwritten unless AssetDatabase.Refresh follows.")]
        public static object SetProjectSettings(
            [ToolParam("Page name, as in get_project_settings")] string singleton,
            [ToolParam("JSON object of path→value, e.g. {\"m_Gravity\": {\"x\": 0, \"y\": -20, \"z\": 0}}")] string properties,
            [ToolParam("Default false. true writes nothing: shows current and requested values and missing paths (not " +
                       "wrong value types).", Required = false)] bool dry_run = false)
        {
            if (string.IsNullOrWhiteSpace(properties))
                return Response.Error("PROPERTIES_REQUIRED");

            var target = ResolveSettingsSingleton(singleton, out var resolveError);
            if (target == null) return resolveError;

            JObject parsed;
            try { parsed = JsonParse.Object(properties); }
            catch (Exception ex) { return Response.Error("INVALID_PROPERTIES_JSON", new { message = ex.Message }); }

            if (dry_run)
                return PreviewWrite(target, singleton, parsed);

            var results = ComponentSerializer.WriteProperties(target, parsed, $"Set {singleton}");

            var success = results.Count(r => r.Success);
            if (success == 0)
                return Response.Error("PROPERTY_SET_FAILED", new { singleton, fields = results });

            // The singleton is outside the AssetDatabase, so SetDirty alone leaves the change in memory
            // until Unity next decides to write ProjectSettings/*.asset.
            AssetDatabase.SaveAssets();

            return Response.Success($"Applied {success} of {results.Count} field(s) on {singleton}.", new
            {
                singleton,
                successCount = success,
                failCount = results.Count - success,
                fields = results
            });
        }

        // --- Helpers ---

        private static object PreviewWrite(UnityEngine.Object target, string singleton, JObject parsed)
        {
            var fields = new List<object>();
            var notFound = new List<string>();
            foreach (var property in parsed.Properties())
            {
                var snapshot = ComponentSerializer.ReadProperty(target, property.Name);
                if (snapshot != null)
                    fields.Add(new { field = property.Name, type = snapshot.Type, current = snapshot.Value, requested = property.Value });
                else
                    notFound.Add(property.Name);
            }

            var data = new { singleton, dry_run = true, fields, notFound };
            if (fields.Count == 0)
                return Response.Error("PROPERTY_SET_FAILED", data,
                    "None of these paths is on the page. Call get_project_settings with the same singleton for the real names.");
            return Response.Success($"Would write {fields.Count} of {parsed.Count} field(s) on {singleton}; nothing was written.", data);
        }

        // Settings pages are native singletons outside the AssetDatabase, keyed by the class name in ProjectSettings/*.asset.
        private static UnityEngine.Object ResolveSettingsSingleton(string singleton, out object error)
        {
            error = null;
            var target = Unsupported.GetSerializedAssetInterfaceSingleton(singleton);
            if (target != null) return target;

            error = Response.Error("SETTINGS_SINGLETON_NOT_FOUND", new
            {
                singleton,
                hint = "Name is case-sensitive and is the YAML class key of a ProjectSettings/*.asset file " +
                       "(DynamicsManager.asset -> 'PhysicsManager'). Read line 4 of the file to confirm."
            });
            return null;
        }

        private static object DumpSettingsSingleton(string singleton, string nameFilter, int cursor)
        {
            var target = ResolveSettingsSingleton(singleton, out var error);
            if (target == null) return error;

            // Nested pages (QualitySettings, TimeManager) hide every real field inside a container,
            // and settings singletons keep writable fields off the inspector entirely — without
            // includeHidden this dump omits m_LayerCollisionMatrix, which set_project_settings can write.
            cursor = Mathf.Clamp(cursor, 0, 1000000);
            var terms = ComponentPropertyFunctions.SplitFilterTerms(nameFilter);
            Func<string, bool> keep = null;
            if (terms.Length > 0)
                keep = name => ComponentPropertyFunctions.MatchesAnyTerm(name, terms);
            var window = ComponentSerializer.ReadProperties(target, out var total, out var kept, keep,
                descend: true, maxProperties: cursor + MaxDumpedProperties, includeHidden: true);
            var page = window.Skip(cursor).ToList();

            return Response.Success($"{singleton} read ({page.Count} of {total} properties).{Paging.Suffix(cursor, page.Count, kept)}", new
            {
                singleton,
                type = target.GetType().FullName,
                propertyCount = total,
                properties = page
            });
        }

        // Guard a single PlayerSettings/BuildSettings read: on success store under `key`, on failure record the message.
        private static void TryRead(Dictionary<string, object> result, List<string> failures, string key, Func<object> read)
        {
            try { result[key] = read(); }
            catch (Exception ex) { failures.Add(key + ": " + ex.Message); }
        }

        // Read the scripting backend for a platform using the modern NamedBuildTarget overload,
        // falling back (via reflection, to avoid a compile-time obsolete warning) to the legacy
        // BuildTargetGroup overload if the modern one throws. Throws on total failure so the caller
        // records it as a failed field.
        private static string ReadScriptingBackend(string platform)
        {
            try
            {
                var named = platform == "Android" ? NamedBuildTarget.Android : NamedBuildTarget.Standalone;
                return PlayerSettings.GetScriptingBackend(named).ToString();
            }
            catch
            {
                var group = platform == "Android" ? BuildTargetGroup.Android : BuildTargetGroup.Standalone;
                var mi = typeof(PlayerSettings).GetMethod("GetScriptingBackend", new[] { typeof(BuildTargetGroup) });
                if (mi == null)
                    throw new InvalidOperationException("No GetScriptingBackend(BuildTargetGroup) overload available in this Unity version.");
                return mi.Invoke(null, new object[] { group }).ToString();
            }
        }
    }
}
