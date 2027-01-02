// Copyright (C) KitWright. Licensed under MIT.

#if KITWRIGHT_AI
using System;
using System.Collections.Generic;
using System.Linq;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine.AI;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("NavMesh")]
    internal static class UnityCliNavMeshFunctions
    {
        private static readonly (string name, string path)[] Fields =
        {
            ("agentRadius", "m_Settings.Array.data[0].agentRadius"),
            ("agentHeight", "m_Settings.Array.data[0].agentHeight"),
            ("agentSlope", "m_Settings.Array.data[0].agentSlope"),
            ("agentClimb", "m_Settings.Array.data[0].agentClimb"),
            ("minRegionArea", "m_Settings.Array.data[0].minRegionArea"),
            ("voxelSize", "m_Settings.Array.data[0].cellSize")
        };

        [Description("Apply a subset of the legacy NavMesh bake settings to the default agent: settings is a JSON object with agentRadius, " +
                     "agentHeight, agentSlope, agentClimb, minRegionArea and/or voxelSize. Reports {applied, unknown}. dry_run validates only.")]
        public static object SetNavmeshSettings(
            [ToolParam("JSON object of the fields to set")] string settings,
            [ToolParam("Validate without writing", Required = false)] bool dry_run = false)
        {
            if (!UnityCliSettingsFunctions.TryParse(settings, out var json, out var error))
                return error;

            var target = Unsupported.GetSerializedAssetInterfaceSingleton("NavMeshProjectSettings");
            if (target == null)
                return Response.Error("SETTINGS_SINGLETON_NOT_FOUND", new { singleton = "NavMeshProjectSettings" });

            var so = new SerializedObject(target);
            var applied = new List<string>();
            var unknown = new List<string>();
            var writes = new List<Action>();

            foreach (var property in json.Properties())
            {
                var field = Fields.FirstOrDefault(f => f.name == property.Name);
                var serialized = field.path == null ? null : so.FindProperty(field.path);
                if (serialized == null) { unknown.Add(property.Name); continue; }

                if (property.Value.Type != JTokenType.Float && property.Value.Type != JTokenType.Integer)
                {
                    unknown.Add(property.Name + " (expected a number)");
                    continue;
                }

                var value = property.Value.Value<float>();
                var isVoxel = property.Name == "voxelSize";
                writes.Add(() =>
                {
                    serialized.floatValue = value;
                    if (isVoxel)
                        so.FindProperty("m_Settings.Array.data[0].manualCellSize").intValue = 1;
                });
                applied.Add(property.Name);
            }

            if (!dry_run && writes.Count > 0)
            {
                foreach (var write in writes) write();
                so.ApplyModifiedProperties();
                AssetDatabase.SaveAssets();
            }

            return Response.Success(dry_run ? "Validated; nothing was written." : $"Applied {applied.Count} NavMesh setting(s).", new { applied, unknown, dry_run });
        }
    }
}
#endif
