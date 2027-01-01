// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using System.Linq;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Tools;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    // Stands in for a tool declared by project code: the attributes are public, and this
    // assembly is not one of the package assemblies, so the registry must treat it as custom.
    [ToolProvider("Test")]
    public static class CustomToolExposureProbeProvider
    {
        [Description("Test-only probe verifying that project-declared tools are discovered and exposed.")]
        [ReadOnlyTool]
        public static object CustomToolExposureProbe(
            [ToolParam("Ignored", Required = false)] string value = null) => value;
    }

    public sealed class MCPToolExporterTests
    {
        private const string ProbeTool = "custom_tool_exposure_probe";

        // A null settings controller falls back to the default core profile.
        private static List<Dictionary<string, object>> ExportCoreTools() =>
            new MCPToolExporter(null).ExportTools();

        private static Dictionary<string, object> Tool(string name) =>
            ExportCoreTools().FirstOrDefault(t => (string)t["name"] == name);

        private static bool HasReadOnlyHint(Dictionary<string, object> tool)
        {
            if (tool == null || !tool.TryGetValue("annotations", out var raw))
                return false;

            return raw is Dictionary<string, object> annotations &&
                   annotations.TryGetValue("readOnlyHint", out var hint) &&
                   hint is bool value && value;
        }

        private enum Shade { Light, Dark }

        private static void ShapesProbe(string[] names, List<int> counts, Shade[] shades, Shade? shade = null) { }

        // Some clients refuse the whole list over one array without `items`, and an optional enum
        // without its values left the agent to guess them.
        [Test]
        public void ArraysNameTheirElementsAndNullableEnumsTheirValues()
        {
            var method = typeof(MCPToolExporterTests).GetMethod(nameof(ShapesProbe),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var properties = ToolSchemaBuilder.BuildFromMethod("shapes_probe", method).parameters.properties;

            Assert.AreEqual("string", properties["names"].items.type);
            Assert.AreEqual("integer", properties["counts"].items.type);
            CollectionAssert.AreEqual(new[] { "Light", "Dark" }, properties["shades"].items.@enum);
            CollectionAssert.AreEqual(new[] { "Light", "Dark" }, properties["shade"].@enum);

            var name = "kw_array_probe_" + System.Guid.NewGuid().ToString("N");
            var definition = new KitWright.Editor.Api.Models.ToolDefinition { name = name, description = "Probe." };
            definition.parameters = new KitWright.Editor.Api.Models.ToolParametersDef();
            definition.parameters.properties["names"] = new KitWright.Editor.Api.Models.ToolPropertyDef { type = "array" };
            ToolRegistry.Register(name, definition, _ => string.Empty);
            try
            {
                var schema = (Dictionary<string, object>)Tool(name)["inputSchema"];
                var exported = (Dictionary<string, object>)((Dictionary<string, object>)schema["properties"])["names"];
                Assert.AreEqual("string", ((Dictionary<string, object>)exported["items"])["type"]);
            }
            finally { ToolRegistry.Unregister(name); }
        }

        // tools/list reuses the JSON of a reflected tool, so everything that can change the list must show at once.
        [Test]
        public void TheListedJsonFollowsEveryChangeAtOnce()
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kw-exporter-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            var name = "kw_list_probe_" + System.Guid.NewGuid().ToString("N");
            try
            {
                var settings = new KitWright.Editor.Settings.SettingsController(root);
                var exporter = new MCPToolExporter(settings);

                string Listed()
                {
                    var json = JsonCodec.Serialize(exporter.ExportToolsJson());
                    Assert.AreEqual(JsonCodec.Serialize(exporter.ExportTools()), json);
                    return json;
                }

                foreach (var profile in MCPToolExportPolicy.AllProfiles)
                {
                    settings.MCPToolExportProfile = profile;
                    Listed();
                }

                settings.MCPToolExportProfile = "full";
                var full = Listed();
                settings.MCPCompactSchemaEnabled = true;
                Assert.Less(Listed().Length, full.Length);
                settings.MCPCompactSchemaEnabled = false;
                Assert.AreEqual(full, Listed());

                settings.SetProfileTools("full", new[] { "get_hierarchy" });
                StringAssert.DoesNotContain("\"get_selection\"", Listed());
                settings.SetProfileTools("full", null);
                Assert.AreEqual(full, Listed());

                var definition = new KitWright.Editor.Api.Models.ToolDefinition { name = name, description = "Before." };
                ToolRegistry.Register(name, definition, _ => string.Empty);
                StringAssert.Contains("Before.", Listed());
                definition.description = "After.";
                StringAssert.Contains("After.", Listed());
                ToolRegistry.Unregister(name);
                Assert.AreEqual(full, Listed());
            }
            finally
            {
                ToolRegistry.Unregister(name);
                System.IO.Directory.Delete(root, true);
            }
        }

        // The server start runs Warm on a pool thread, where anything main-thread-only on its way would throw.
        [Test]
        public void TheListCanBeBuiltAheadOnAPoolThread()
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kw-exporter-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            try
            {
                var settings = new KitWright.Editor.Settings.SettingsController(root) { MCPToolExportProfile = "full" };
                var exporter = new MCPToolExporter(settings);

                Assert.DoesNotThrow(() => System.Threading.Tasks.Task.Run(exporter.Warm).Wait());

                Assert.AreEqual(JsonCodec.Serialize(exporter.ExportTools()), JsonCodec.Serialize(exporter.ExportToolsJson()));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void CompactDescriptionsDoNotStopAtAnAbbreviation()
        {
            Assert.AreEqual("Moves an object (e.g. a prefab) into a folder.",
                MCPToolExporter.FirstSentence("Moves an object (e.g. a prefab) into a folder. Undo reverts it."));
            Assert.AreEqual("Reads a value, i.e. the stored one.",
                MCPToolExporter.FirstSentence("Reads a value, i.e. the stored one. Nothing is written."));
            Assert.AreEqual("One sentence", MCPToolExporter.FirstSentence("One sentence."));
        }

        // The profile tag was the same on every tool a client was handed, so it said nothing.
        [Test]
        public void OnlyThePrimaryToolCarriesADescriptionTag()
        {
            Assert.AreEqual("[primary] ", MCPToolExportPolicy.BuildDescriptionPrefix("execute_code"));
            Assert.AreEqual(string.Empty, MCPToolExportPolicy.BuildDescriptionPrefix("get_hierarchy"));
        }

        [Test]
        public void ReadOnlyToolsCarryReadOnlyHint()
        {
            Assert.IsTrue(HasReadOnlyHint(Tool("get_hierarchy")));
            Assert.IsTrue(HasReadOnlyHint(Tool("get_console_logs")));
            Assert.IsTrue(HasReadOnlyHint(Tool("reflect_api")));
        }

        [Test]
        public void MutatingToolsHaveNoReadOnlyHint()
        {
            Assert.IsFalse(HasReadOnlyHint(Tool("execute_code")));
            Assert.IsFalse(HasReadOnlyHint(Tool("set_component_properties")));
        }

        private static bool Flag(Dictionary<string, object> tool, string group, string key) =>
            tool != null && tool.TryGetValue(group, out var raw) &&
            raw is Dictionary<string, object> values && values.TryGetValue(key, out var flag) && true.Equals(flag);

        // A client repeats an idempotent call after a dropped connection, so a tool that acts twice
        // when run twice must never say it is one.
        [Test]
        public void OnlyRepeatSafeToolsCarryIdempotentHint()
        {
            Assert.IsTrue(Flag(Tool("set_transform"), "annotations", "idempotentHint"));
            Assert.IsTrue(Flag(Tool("request_recompile"), "annotations", "idempotentHint"));

            foreach (var name in new[] { "execute_code", "create_game_object", "delete_game_object", "add_component", "batch_execute" })
                Assert.IsFalse(Flag(Tool(name), "annotations", "idempotentHint"), name);
        }

        [Test]
        public void OnlyTheTwoMostCalledToolsAskToBeLoadedUpFront()
        {
            var loaded = ExportCoreTools().Where(t => Flag(t, "_meta", "anthropic/alwaysLoad")).ToList();

            CollectionAssert.AreEquivalent(new[] { "execute_code", "get_editor_state" },
                loaded.Select(t => (string)t["name"]).ToArray());

            // A client cuts a description it loads up front at 4096 characters.
            foreach (var tool in loaded)
                Assert.LessOrEqual(((string)tool["description"]).Length, 4096, (string)tool["name"]);
        }

        // Conformant clients run readOnlyHint tools unattended, so a wrong [ReadOnlyTool] makes a
        // mutating tool auto-approvable with nothing failing. Pin the built-in set instead of
        // spot-checking it. Idea from CoplayDev/unity-mcp Server/tests/test_tool_annotations.py.
        private static readonly string[] ExpectedReadOnlyTools =
        {
            "analyze_scene_complexity",
            "capture_editor_window",
            "capture_game_view",
            "capture_scene_view",
            "capture_simulator_view",
            "exists",
            "fetch_docs",
            "find_assets",
            "find_broken_references",
            "find_game_objects",
            "find_references",
            "frame_debugger_get_events",
            "get_active_tool",
            "get_addressable_info",
            "get_animator_state",
            "get_assembly_def_info",
            "get_asset_import_settings",
            "get_audio_source_info",
            "get_build_settings",
            "get_camera_properties",
            "get_code_patching_status",
            "get_compilation_errors",
            "get_component_properties",
            "get_console_logs",
            "get_constraint_info",
            "get_counters",
            "get_editor_dialog",
            "get_editor_pref",
            "get_editor_state",
            "get_execute_code_history",
            "get_game_object_info",
            "get_hierarchy",
            "get_input_actions_info",
            "get_lighting_settings",
            "get_lod_group_info",
            "get_material_properties",
            "get_mesh_info",
            "get_nav_mesh_info",
            "get_object_memory",
            "get_performance_snapshot",
            "get_player_pref",
            "get_prefab_stage",
            "get_prefab_variant_info",
            "get_project_settings",
            "get_reload_recovery_status",
            "get_scene_info",
            "get_scene_view_camera",
            "get_script_sha",
            "get_scriptable_object",
            "get_selection",
            "get_shader_info",
            "get_sorting_layers",
            "get_sprite_atlas_info",
            "get_sprite_sheet_info",
            "get_terrain_info",
            "get_test_job",
            "get_top_memory_objects",
            "get_undo_state",
            "get_volume_info",
            "get_windows",
            "list_addressable_groups",
            "list_assembly_defs",
            "list_directory",
            "list_packages",
            "log_message",
            "memory_compare_snapshots",
            "memory_list_full_snapshots",
            "memory_list_snapshots",
            "memory_query_references",
            "memory_query_top_objects",
            "physics2d_overlap_point",
            "physics_overlap",
            "physics_raycast",
            "ping_asset",
            "profiler_status",
            // Ported from the Unity CLI. Each only reads: it reports a state, lists, or searches, and none writes project data.
            "audit_status",
            "get_player_settings",
            "get_runtime_pipeline_settings",
            "get_tags_layers",
            "search",
            "build_status",
            "get_animation_clip",
            "get_animator_controller",
            "get_authoring_root",
            "get_nav_mesh_settings",
            "get_timeline",
            "list_build_profiles",
            "list_build_targets",
            "list_tests",
            "occlusion_bake_status",
            "package_search",
            "package_status",
            "report_evals",
            "switch_build_target_status",
            "wait_status",
            "raycast_at_point",
            "read_file",
            "reflect_api",
            "search_files",
            "show_dialog",
            "validate_script"
        };

        [Test]
        public void ReadOnlyToolSetIsExactlyThePinnedSet()
        {
            var actual = ToolRegistry.MethodCache
                .Where(kv => ToolRegistry.IsReadOnly(kv.Value) && !ToolRegistry.IsCustomTool(kv.Key))
                .Select(kv => kv.Key)
                .ToArray();

            // A pinned name that resolves to no method at all is a tool compiled out with its
            // module/package (physics, terrain, Input System), not a dropped annotation.
            var expected = ExpectedReadOnlyTools.Where(n => ToolRegistry.GetMethod(n) != null).ToArray();

            CollectionAssert.AreEquivalent(expected, actual,
                "Read-only set drifted; conformant clients run readOnlyHint tools without asking, " +
                "so update ExpectedReadOnlyTools deliberately.");
        }

        // Every client pays for this list in every session, so growing past the budget is a
        // deliberate edit of the number. Project and add-on tools are not counted.
        [Test]
        public void TheBuiltInCoreListStaysInsideItsTokenBudget()
        {
            var sizes = ExportCoreTools()
                .Where(t => !ToolRegistry.IsCustomTool((string)t["name"]))
                .Select(t => JsonCodec.Serialize(new[] { t["name"], t["description"], t["inputSchema"] }).Length)
                .ToList();

            Assert.LessOrEqual(sizes.Sum(), 60000,
                $"{sizes.Count} tools are {sizes.Sum()} characters, about {sizes.Sum() / 4} tokens.");
        }

        [Test]
        public void CoreProfileExposesReflectApi()
        {
            Assert.IsNotNull(Tool("reflect_api"));
        }

        // The ambient scan leaves test assemblies out, so the probe has to be scanned deliberately.
        private static void ScanWithTheProbe() =>
            ToolRegistry.ScanAssemblies(new[] { typeof(ToolRegistry).Assembly, typeof(MCPToolExporterTests).Assembly });

        [Test]
        public void ProjectDeclaredToolIsDiscovered()
        {
            try
            {
                ScanWithTheProbe();
                Assert.IsNotNull(ToolRegistry.GetMethod(ProbeTool));
            }
            finally { ToolRegistry.ScanAssemblies(); }
        }

        [Test]
        public void ProjectDeclaredToolIsMarkedCustom()
        {
            try
            {
                ScanWithTheProbe();
                Assert.IsTrue(ToolRegistry.IsCustomTool(ProbeTool));
                Assert.IsFalse(ToolRegistry.IsCustomTool("get_hierarchy"), "Built-in tools are not custom.");
            }
            finally { ToolRegistry.ScanAssemblies(); }
        }

        // A fixture declared in a test assembly must not reach a client's tools/list: the package's
        // own tests compile in any project that embeds the package.
        [Test]
        public void ATestAssemblysToolsStayOutOfTheAmbientScan()
        {
            ToolRegistry.ScanAssemblies();

            Assert.IsNull(ToolRegistry.GetMethod(ProbeTool),
                "A [ToolProvider] in a test assembly would otherwise ship to every client.");
            Assert.IsTrue(ToolRegistry.IsTestAssembly(typeof(MCPToolExporterTests).Assembly));
            Assert.IsFalse(ToolRegistry.IsTestAssembly(typeof(ToolRegistry).Assembly));
        }

        [Test]
        public void AddOnAssemblyIsNotTreatedAsAPackageAssembly()
        {
            Assert.IsFalse(ToolRegistry.IsPackageAssembly("KitWright.Editor.Pro"),
                "An add-on assembly must stay in the custom bucket - that is what keeps its tools visible "
                + "under the core profile, which is the one most clients connect with.");
            Assert.IsTrue(ToolRegistry.IsPackageAssembly("KitWright.Editor"));
        }

        [Test]
        public void PackageAssemblyDetectionSeparatesBuiltInFromProject()
        {
            Assert.IsTrue(ToolRegistry.IsPackageAssembly(typeof(ToolRegistry).Assembly));
            Assert.IsFalse(ToolRegistry.IsPackageAssembly(typeof(MCPToolExporterTests).Assembly));
        }

        [Test]
        public void ExtendedLeavesOutNicheCategories_ButNeverACoreTool()
        {
            bool Extended(string tool) => MCPToolExportPolicy.IsToolAllowed(tool, MCPToolExportProfile.Extended, false, null);

            Assert.IsTrue(Extended("execute_code"));
            Assert.IsTrue(Extended("execute_code_file"));
            Assert.IsFalse(Extended("create_terrain"), "Terrain is a niche category");
            Assert.IsTrue(MCPToolExportPolicy.IsToolAllowed("create_terrain", MCPToolExportProfile.Full, false, null));
            Assert.IsTrue(Extended("get_performance_snapshot"), "a core tool stays even inside an excluded category");
            Assert.IsTrue(MCPToolExportPolicy.DefaultCoreTools.Where(t => !ToolPackageGate.IsUnavailable(t)).All(Extended),
                "extended is a superset of core");
        }

        // Without this, a project tool would be invisible under the default core profile,
        // which is the profile most clients connect with.
        [Test]
        public void CustomToolIsExposedUnderNonFullProfiles()
        {
            try
            {
                ScanWithTheProbe();

                foreach (var profile in new[]
                {
                    MCPToolExportProfile.Minimal,
                    MCPToolExportProfile.Core,
                    MCPToolExportProfile.Extended
                })
                {
                    Assert.IsTrue(
                        MCPToolExportPolicy.IsToolAllowed(ProbeTool, profile, profileConfigured: false, profileTools: null),
                        $"Custom tool should be exposed under the {profile} profile.");
                }
            }
            finally { ToolRegistry.ScanAssemblies(); }
        }

        [Test]
        public void MinimalLeavesTheAddOnOut()
        {
            Assert.IsFalse(MCPToolExportPolicy.IsBypassingProfile("KitWright.Editor.Pro", MCPToolExportProfile.Minimal));
            Assert.IsTrue(MCPToolExportPolicy.IsBypassingProfile("KitWright.Editor.Pro", MCPToolExportProfile.Core));
            Assert.IsTrue(MCPToolExportPolicy.IsBypassingProfile("Assembly-CSharp-Editor", MCPToolExportProfile.Minimal));
        }

        [Test]
        public void MinimalListsNoneOfTheInstalledAddOnsTools()
        {
            var addOn = ToolRegistry.MethodCache
                .Where(kv => kv.Value.DeclaringType.Assembly.GetName().Name == "KitWright.Editor.Pro")
                .Select(kv => kv.Key)
                .ToList();
            if (addOn.Count == 0)
                Assert.Ignore("The add-on is not installed.");

            CollectionAssert.IsEmpty(MCPToolExportPolicy.DefaultToolsFor(MCPToolExportProfile.Minimal, addOn).ToList());
            foreach (var name in addOn)
                Assert.IsFalse(
                    MCPToolExportPolicy.IsToolAllowed(name, MCPToolExportProfile.Minimal, profileConfigured: false, profileTools: null),
                    name);
        }

        [Test]
        public void ExplicitProfileConfigurationStillWinsOverCustomTool()
        {
            try
            {
                ScanWithTheProbe();

                Assert.IsFalse(MCPToolExportPolicy.IsToolAllowed(
                    ProbeTool,
                    MCPToolExportProfile.Core,
                    profileConfigured: true,
                    profileTools: new[] { "execute_code" }));
            }
            finally { ToolRegistry.ScanAssemblies(); }
        }

        // The curated sets are hand-written strings; a tool method rename would otherwise
        // silently shrink the default profiles with nothing failing.
        [Test]
        public void CuratedProfileToolsAllResolveInRegistry()
        {
            foreach (var name in MCPToolExportPolicy.DefaultMinimalTools.Concat(MCPToolExportPolicy.DefaultCoreTools))
            {
#if !KITWRIGHT_INPUTSYSTEM
                // These live in KitWright.Editor.InputSystem, which is excluded from the build
                // without the Input System package.
                if (name == "simulate_key_press" || name == "simulate_key_combo" || name == "simulate_mouse_drag" ||
                    name == "simulate_touch" || name == "simulate_touch_drag" || name == "simulate_gamepad")
                    continue;
#endif
                Assert.IsNotNull(ToolRegistry.GetMethod(name), $"Curated profile tool '{name}' is not registered.");
            }
        }

#if KITWRIGHT_INPUTSYSTEM
        [Test]
        public void SimulateKeyPress_SendsTextEntryToAToolTheDefaultProfileHas()
        {
            var description = (string)Tool("simulate_key_press")["description"];

            StringAssert.Contains("execute_code", description);
            Assert.IsNotNull(Tool("execute_code"));
            StringAssert.DoesNotContain("simulate_editor_window_key", description);
        }
#endif

        // The default profile has to be able to build and persist, not only inspect: with only
        // find_game_objects out of the fourteen GameObject tools and no save_scene, an agent on the
        // default could read a scene and set properties on what already existed, but had to route
        // every creation and the save itself through execute_code.
        [Test]
        public void CoreProfileCanCreateParentAndPersist()
        {
            foreach (var name in new[]
                     {
                         "create_game_object",
                         "delete_game_object",
                         "add_component",
                         "set_transform",
                         "set_parent",
                         "get_game_object_info",
                         "save_scene"
                     })
            {
                Assert.IsTrue(MCPToolExportPolicy.IsToolAllowed(
                    name, MCPToolExportProfile.Core, profileConfigured: false, profileTools: null),
                    $"'{name}' left the core profile, so the default can no longer build a scene without execute_code.");
            }
        }

        // A tool the profile hides is absent from tools/list, so an agent with only one half of a pair
        // does the other half in execute_code, and cannot follow a hint that names the missing tool.
        [Test]
        public void CoreProfileHasBothHalvesOfTheBasicPairs()
        {
            foreach (var name in new[]
                     {
                         "open_scene",
                         "open_prefab_stage",
                         "save_prefab_stage",
                         "close_prefab_stage",
                         "instantiate_prefab",
                         "create_canvas",
                         "get_asset_import_settings",
                         "set_scriptable_object_properties",
                         "cancel_test_run"
                     })
            {
                Assert.IsTrue(MCPToolExportPolicy.IsToolAllowed(
                    name, MCPToolExportProfile.Core, profileConfigured: false, profileTools: null),
                    $"'{name}' is missing from the core profile while its counterpart is in it.");
            }
        }

        // The add-on's skills (/match, /playtest, /agentplay) are tool scripts an agent follows call by
        // call. A tool the default profile does not export is not in tools/list at all, so the agent
        // gets no error naming it - it improvises with execute_code, or stops mid-run. The add-on
        // repository has the doc-driven version of this test (it can read the skills); this one pins
        // the names here, where the curated set lives.
        [Test]
        public void CoreProfileCoversWhatTheShippedSkillsCall()
        {
            foreach (var name in new[]
                     {
                         "batch_execute",
                         "clear_console",
                         "create_image",
                         "create_prefab",
                         "find_assets",
                         "get_build_settings",
                         "get_scriptable_object",
                         "read_file",
                         "set_asset_import_settings",
                         "set_rect_transform"
                     })
            {
                Assert.IsTrue(MCPToolExportPolicy.IsToolAllowed(
                    name, MCPToolExportProfile.Core, profileConfigured: false, profileTools: null),
                    $"'{name}' left the core profile, and a skill that tells the agent to call it now " +
                    "points at a tool the client was never offered.");
            }
        }

        [Test]
        public void BuiltInToolOutsideCoreStaysHiddenUnderCore()
        {
            Assert.IsFalse(MCPToolExportPolicy.IsToolAllowed(
                "create_terrain",
                MCPToolExportProfile.Core,
                profileConfigured: false,
                profileTools: null));
        }
    }
}
