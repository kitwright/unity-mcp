// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Settings;
using KitWright.Editor.State;
using KitWright.Editor.Threading;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using UnityEditor.SceneManagement;

namespace KitWright.Editor.Tests
{
    public sealed class McpServerTests
    {
        private string _tempRoot;

        [SetUp]
        public void SetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "kitwright-mcpserver-" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }

        [Test]
        public void NegotiateProtocolVersion_EchoesSupportedRequestElseServerLatest()
        {
            Assert.AreEqual("2025-06-18", MCPRequestHandler.ProtocolVersion);
            Assert.AreEqual("2024-11-05", MCPRequestHandler.NegotiateProtocolVersion("2024-11-05"));
            Assert.AreEqual("2025-03-26", MCPRequestHandler.NegotiateProtocolVersion("2025-03-26"));
            Assert.AreEqual("2025-06-18", MCPRequestHandler.NegotiateProtocolVersion(null));
            Assert.AreEqual("2025-06-18", MCPRequestHandler.NegotiateProtocolVersion("1999-01-01"));
        }

        [Test]
        public void AssetResource_ReadsInsideTheProjectAndNothingOutsideIt()
        {
            var outside = Path.Combine(Path.GetTempPath(), "kw-resource-outside-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(outside, "outside-the-project");
            var big = Path.Combine(KitWright.Editor.Services.ApplicationPaths.ProjectRoot, "Temp",
                "kw-resource-big-" + Guid.NewGuid().ToString("N") + ".txt");
            Directory.CreateDirectory(Path.GetDirectoryName(big));
            File.WriteAllText(big, new string('x', 20000));

            try
            {
                using (var provider = new MCPResourceProvider(null, null))
                {
                    string Read(string path)
                    {
                        var contents = (List<object>)provider.ReadResource("unity://asset/path/" + path)["contents"];
                        return (string)((Dictionary<string, object>)contents[0])["text"];
                    }

                    Assert.That(Read("Packages/manifest.json"), Does.StartWith("[Packages/manifest.json]"));

                    foreach (var escape in new[]
                             {
                                 outside,
                                 "../" + Path.GetFileName(outside),
                                 "Assets/../../" + Path.GetFileName(outside),
                                 Uri.EscapeDataString("Assets/../../" + Path.GetFileName(outside))
                             })
                    {
                        var text = Read(escape);
                        Assert.That(text, Does.Contain("escaped the project"), escape);
                        Assert.That(text, Does.Not.Contain("outside-the-project"), escape);
                    }

                    // Only Windows reads a backslash as a separator; elsewhere this is one file name
                    // inside the project, which must not reach the file outside either.
                    var backslashed = Read("Assets\\..\\..\\" + Path.GetFileName(outside));
                    Assert.That(backslashed, Does.Not.Contain("outside-the-project"));
                    if (Path.DirectorySeparatorChar == '\\')
                        Assert.That(backslashed, Does.Contain("escaped the project"));

                    var truncated = Read("Temp/" + Path.GetFileName(big));
                    Assert.That(truncated, Does.EndWith("... (truncated)"));
                    Assert.Less(truncated.Length, 12200);
                }
            }
            finally
            {
                File.Delete(outside);
                File.Delete(big);
            }
        }

        internal static string ReadText(MCPResourceProvider provider, string uri)
        {
            var contents = (List<object>)provider.ReadResource(uri)["contents"];
            return (string)((Dictionary<string, object>)contents[0])["text"];
        }

        [Test]
        public void AssetResource_SaysAFileIsNotTextAndCutsNoCharacterInTwo()
        {
            var folder = Path.Combine(KitWright.Editor.Services.ApplicationPaths.ProjectRoot, "Temp");
            Directory.CreateDirectory(folder);
            var binary = "kw-resource-" + Guid.NewGuid().ToString("N") + ".png";
            var emoji = "kw-resource-" + Guid.NewGuid().ToString("N") + ".txt";
            try
            {
                File.WriteAllBytes(Path.Combine(folder, binary), new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 13 });
                File.WriteAllText(Path.Combine(folder, emoji), new string('x', 11999) + "\U0001F41F" + "tail");

                using (var provider = new MCPResourceProvider(null, null))
                {
                    var refused = ReadText(provider, "unity://asset/path/Temp/" + binary);
                    Assert.That(refused, Does.Contain("not a text file").And.Contain("8 bytes"));
                    Assert.That(refused, Does.Not.Contain("PNG"));

                    var cut = ReadText(provider, "unity://asset/path/Temp/" + emoji);
                    Assert.That(cut, Does.EndWith("x\n... (truncated)"));
                }
            }
            finally
            {
                File.Delete(Path.Combine(folder, binary));
                File.Delete(Path.Combine(folder, emoji));
            }
        }

        [Test]
        public void SceneObjectResource_TakesNameIdAndPathAndListsNamesakes()
        {
            var leaf = "kw-res-leaf-" + Guid.NewGuid().ToString("N");
            var first = new UnityEngine.GameObject("kw-res-first");
            var second = new UnityEngine.GameObject("kw-res-second");
            var one = new UnityEngine.GameObject(leaf);
            var two = new UnityEngine.GameObject(leaf);
            one.transform.SetParent(first.transform);
            two.transform.SetParent(second.transform);
            two.SetActive(false);
            try
            {
                using (var provider = new MCPResourceProvider(null, null))
                {
                    string Object(string target) => ReadText(provider, "unity://scene/object/" + target);

                    Assert.That(Object("kw-res-second"), Does.Contain("Path: kw-res-second"));
                    Assert.That(Object("kw-res-second/" + leaf), Does.Contain("Path: kw-res-second/" + leaf).And.Contain("Active: False"));
                    Assert.That(Object("kw-res-second%2F" + leaf), Does.Contain("Path: kw-res-second/" + leaf));
                    Assert.That(Object(Tools.Helpers.ObjectIdCodec.GetSerializableId(two)), Does.Contain("Path: kw-res-second/" + leaf));
                    first.name = "12";
                    Assert.That(Object("12"), Does.Contain("Path: 12"), "an object named with digits is no id");
                    first.name = "kw-res-first";

                    var shared = Object(leaf);
                    Assert.That(shared, Does.Contain("kw-res-first/" + leaf).And.Contain("kw-res-second/" + leaf));
                    Assert.That(shared, Does.Not.Contain("Position:"), "one of two namesakes must not be passed off as the one asked for");

                    Assert.That(Object(leaf.ToUpperInvariant()), Does.Contain("not found").And.Contain("kw-res-first/" + leaf));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(second);
            }
        }

        [Test]
        public void ComponentResource_TakesTheFullTypeNameAndSaysWhatTheObjectHas()
        {
            var name = "kw-res-comp-" + Guid.NewGuid().ToString("N");
            var parent = new UnityEngine.GameObject(name + "-parent");
            var bare = new UnityEngine.GameObject(name);
            var lit = new UnityEngine.GameObject(name, typeof(UnityEngine.Light));
            bare.transform.SetParent(parent.transform);
            lit.transform.SetParent(parent.transform);
            try
            {
                using (var provider = new MCPResourceProvider(null, null))
                {
                    string Component(string target, string type) =>
                        ReadText(provider, "unity://component/gameobject/" + target + "/component/" + type);

                    Assert.That(Component(parent.name, "UnityEngine.Transform"), Does.Contain("m_LocalPosition = "));
                    Assert.That(Component(parent.name, "transform"), Does.Contain("m_LocalPosition = "));
                    Assert.That(Component(parent.name, "Light"), Does.Contain("Component not found").And.Contain("Transform"));
                    Assert.That(Component(name, "Light"), Does.Contain("matched 2 GameObjects"));

                    lit.name = name + "-lit";
                    Assert.That(Component(parent.name + "/" + lit.name, "Light"), Does.Contain("m_Intensity = "));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void SceneObjectResource_SeesEveryLoadedScene()
        {
            if (!UnityEngine.Application.isBatchMode)
                Assert.Ignore("Replaces the open scenes, so it runs in batch mode only.");

            var folder = "Assets/__KitWrightResourceScenes_" + Guid.NewGuid().ToString("N");
            UnityEditor.AssetDatabase.CreateFolder("Assets", folder.Substring("Assets/".Length));
            try
            {
                var primary = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.IsTrue(EditorSceneManager.SaveScene(primary, folder + "/Primary.unity"));
                var extra = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                UnityEngine.SceneManagement.SceneManager.SetActiveScene(primary);
                var elsewhere = new UnityEngine.GameObject("kw-res-elsewhere");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(elsewhere, extra);

                using (var provider = new MCPResourceProvider(null, null))
                {
                    Assert.That(ReadText(provider, "unity://scene/object/kw-res-elsewhere"), Does.Contain("Path: kw-res-elsewhere"));
                    Assert.That(ReadText(provider, "unity://component/gameobject/kw-res-elsewhere/component/Transform"),
                        Does.Contain("m_LocalPosition = "));
                }
            }
            finally
            {
                HierarchyFunctionsTests.SettleDirtyScenes(folder);
                EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                UnityEditor.AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public async Task AnUnknownResourceOrPromptIsAnErrorNotAnAnswer()
        {
            var settings = new SettingsController(_tempRoot);
            using (var threadHelper = new EditorThreadHelper())
            using (var resourceProvider = new MCPResourceProvider(null, null))
            {
                var handler = new MCPRequestHandler(
                    new MCPToolExporter(settings),
                    new MCPExecutionBridge(threadHelper, settings, new StateController(), new FunctionInvoker(), null),
                    resourceProvider,
                    new MCPPromptProvider("Test", _tempRoot),
                    "KitWright MCP Server",
                    "0.0.0",
                    "pin");

                Task<MCPResponse> Send(string method, string key, string value) => handler.HandleRequestAsync(new MCPRequest
                {
                    JsonRpc = "2.0", Id = 1, Method = method, Params = new Dictionary<string, object> { [key] = value }
                }, CancellationToken.None);

                var resource = await Send("resources/read", "uri", "unity://no/such");
                Assert.IsNull(resource.Result);
                Assert.AreEqual(-32002, resource.Error.Code);
                StringAssert.Contains("unity://no/such", resource.Error.Message);

                var prompt = await Send("prompts/get", "name", "no_such_prompt");
                Assert.IsNull(prompt.Result);
                Assert.AreEqual(-32602, prompt.Error.Code);
                StringAssert.Contains("fix_compile_errors", prompt.Error.Message);

                Assert.IsNull((await Send("resources/read", "uri", "unity://project/summary")).Error);
                Assert.IsNull((await Send("prompts/get", "name", "fix_compile_errors")).Error);
            }
        }

        // A getter run by a read can change the scene (TMP_Text.fontMaterial instantiates a material),
        // so the resource may only show what is serialized.
        [Test]
        public void ComponentResource_ReadsSerializedDataAndRunsNoPropertyGetters()
        {
            var gameObject = new UnityEngine.GameObject("kw-resource-component-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var provider = new MCPResourceProvider(null, null))
                {
                    var contents = (List<object>)provider.ReadResource(
                        "unity://component/gameobject/" + gameObject.name + "/component/Transform")["contents"];
                    var text = (string)((Dictionary<string, object>)contents[0])["text"];

                    Assert.That(text, Does.Contain("m_LocalPosition = "));
                    Assert.That(text, Does.Not.Contain("lossyScale"));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(gameObject);
            }
        }

        [TestCase("create_playable_prototype", "idea")]
        [TestCase("auto_wire_references", "target")]
        public void Prompt_DeclaresItsInputAndPutsItInTheText(string prompt, string argument)
        {
            var provider = new MCPPromptProvider("Test", _tempRoot);

            var declared = (List<object>)provider.ListPrompts().Find(p => (string)p["name"] == prompt)["arguments"];
            Assert.AreEqual(argument, ((Dictionary<string, object>)declared[0])["name"]);

            var result = provider.GetPrompt(prompt, new Dictionary<string, object> { [argument] = "snake" });
            Assert.That((string)result["description"], Does.Contain(argument + ": snake"));
            Assert.That((string)result["description"], Does.Contain("first space"));

            var whole = provider.GetPrompt(prompt, new Dictionary<string, object> { [argument] = "snake game" });
            Assert.That((string)whole["description"], Does.Contain(argument + ": snake game").And.Not.Contain("first space"));
        }

        [Test]
        public async Task Ping_IsAnsweredWithAnEmptyResult()
        {
            var settings = new SettingsController(_tempRoot);
            using (var threadHelper = new EditorThreadHelper())
            using (var resourceProvider = new MCPResourceProvider(null, null))
            {
                var handler = new MCPRequestHandler(
                    new MCPToolExporter(settings),
                    new MCPExecutionBridge(threadHelper, settings, new StateController(), new FunctionInvoker(), null),
                    resourceProvider,
                    new MCPPromptProvider("Test", _tempRoot),
                    "KitWright MCP Server",
                    "0.0.0",
                    "pin");

                var response = await handler.HandleRequestAsync(
                    new MCPRequest { JsonRpc = "2.0", Id = 7, Method = "ping" }, CancellationToken.None);

                Assert.IsNotNull(response, "ping must be answered");
                Assert.IsNull(response.Error, "ping must not come back as an error");
                Assert.IsNotNull(response.Result);
                Assert.AreEqual(7, response.Id);
            }
        }

        [Test]
        public async Task ToolsCall_WithArgumentsThatAreNotAnObject_DoesNotRunTheTool()
        {
            var settings = new SettingsController(_tempRoot);
            settings.MCPToolExportProfile = "full";
            using (var threadHelper = new EditorThreadHelper())
            using (var resourceProvider = new MCPResourceProvider(null, null))
            {
                var handler = new MCPRequestHandler(
                    new MCPToolExporter(settings),
                    new MCPExecutionBridge(threadHelper, settings, new StateController(), new FunctionInvoker(), null),
                    resourceProvider,
                    new MCPPromptProvider("Test", _tempRoot),
                    "KitWright MCP Server",
                    "0.0.0",
                    "pin");

                foreach (var bad in new object[] { "{\"save\":false}", new List<object> { false } })
                {
                    var response = await handler.HandleRequestAsync(new MCPRequest
                    {
                        JsonRpc = "2.0",
                        Id = 1,
                        Method = "tools/call",
                        Params = new Dictionary<string, object> { ["name"] = "get_editor_dialog", ["arguments"] = bad }
                    }, CancellationToken.None);

                    Assert.IsNull(response.Result, "the tool must not have run");
                    Assert.IsNotNull(response.Error);
                }
            }
        }

        // The profile lookup used to sit below the off-editor-thread branch, so a [OffEditorThread]
        // tool went straight to the invoker whatever the profile said. dismiss_editor_dialog is one
        // of them, and it clicks buttons on a modal - 'Don't Save' among them.
        [Test]
        public async Task AToolThatAnswersOffTheEditorThreadStillObeysToolExposure()
        {
            Assert.IsTrue(ToolRegistry.RunsOffEditorThread("get_editor_dialog"),
                "Setup: this test only means anything while get_editor_dialog takes the off-thread path.");

            var settings = new SettingsController(_tempRoot);
            using (var threadHelper = new EditorThreadHelper())
            {
                var bridge = new MCPExecutionBridge(
                    threadHelper, settings, new StateController(), new FunctionInvoker(), null);

                settings.MCPToolExportProfile = "minimal";
                var refused = await bridge.ExecuteToolAsync(
                    "get_editor_dialog", new Dictionary<string, object>(), CancellationToken.None);
                StringAssert.Contains("TOOL_NOT_EXPOSED", refused);

                settings.MCPToolExportProfile = "full";
                var allowed = await bridge.ExecuteToolAsync(
                    "get_editor_dialog", new Dictionary<string, object>(), CancellationToken.None);
                StringAssert.DoesNotContain("TOOL_NOT_EXPOSED", allowed,
                    "A profile that exposes the tool must still reach it.");
            }
        }

        [Test]
        public void TryParseEnvelope_SuccessEnvelope()
        {
            var found = MCPRequestHandler.TryParseEnvelope(
                "{\"success\":true,\"message\":\"ok\",\"data\":{\"n\":1}}", out var envelope, out var isError);

            Assert.IsTrue(found);
            Assert.IsFalse(isError);
            Assert.IsNotNull(envelope);
        }

        [Test]
        public void TryParseEnvelope_ErrorEnvelope_SetsIsError()
        {
            var found = MCPRequestHandler.TryParseEnvelope(
                "{\"success\":false,\"code\":\"BOOM\",\"error\":\"BOOM\"}", out _, out var isError);

            Assert.IsTrue(found);
            Assert.IsTrue(isError);
        }

        [Test]
        public void TryParseEnvelope_RejectsNonEnvelopeInputs()
        {
            Assert.IsFalse(MCPRequestHandler.TryParseEnvelope("plain text result", out _, out _));
            Assert.IsFalse(MCPRequestHandler.TryParseEnvelope("{\"foo\":1}", out _, out _), "json without success field");
            Assert.IsFalse(MCPRequestHandler.TryParseEnvelope("{\"success\":\"yes\"}", out _, out _), "success must be boolean");
            Assert.IsFalse(MCPRequestHandler.TryParseEnvelope(null, out _, out _));
            Assert.IsFalse(MCPRequestHandler.TryParseEnvelope("{not json", out _, out _));
        }

        // Codex shows the model structuredContent alone when it is there, so an image beside it is never seen.
        [Test]
        public void BuildCallResult_WithAnImageBlock_LeavesStructuredContentOut()
        {
            var batch = "{\"success\":false,\"data\":{\"results\":[{\"result\":\"data:image/png;base64,iVBORw0KGgo=\"}]}}";

            var withImage = MCPRequestHandler.BuildCallResult(batch, true, "batch_execute", _tempRoot);
            var content = (List<Dictionary<string, object>>)withImage["content"];

            Assert.IsFalse(withImage.ContainsKey("structuredContent"));
            Assert.AreEqual("image", content[1]["type"]);
            Assert.AreEqual(true, withImage["isError"]);

            var textOnly = MCPRequestHandler.BuildCallResult("{\"success\":true}", true, "get_scene_info", _tempRoot);
            Assert.IsTrue(textOnly.ContainsKey("structuredContent"));
        }

        // A client that defers tool schemas shows the model little else at the start, so a tool named
        // here that the profile does not list would send it after a tool it was never offered.
        [TestCase("minimal")]
        [TestCase("core")]
        [TestCase("extended")]
        [TestCase("full")]
        public async Task Initialize_SendsShortInstructionsNamingOnlyListedTools(string profile)
        {
            var settings = new SettingsController(_tempRoot);
            settings.MCPToolExportProfile = profile;
            var exporter = new MCPToolExporter(settings);
            var listed = exporter.ExportTools().Select(t => (string)t["name"]).ToList();

            using (var threadHelper = new EditorThreadHelper())
            using (var resourceProvider = new MCPResourceProvider(null, null))
            {
                var handler = new MCPRequestHandler(
                    exporter,
                    new MCPExecutionBridge(threadHelper, settings, new StateController(), new FunctionInvoker(), null),
                    resourceProvider,
                    new MCPPromptProvider("Test", _tempRoot),
                    "KitWright MCP Server",
                    "0.0.0",
                    "pin");

                var response = await handler.HandleRequestAsync(
                    new MCPRequest { JsonRpc = "2.0", Id = 1, Method = "initialize" }, CancellationToken.None);
                var instructions = (string)((Dictionary<string, object>)response.Result)["instructions"];

                Assert.LessOrEqual(instructions.Length, 1500);
                StringAssert.Contains("execute_code", instructions);
                if (listed.Contains("request_recompile"))
                    StringAssert.Contains("wait=true", instructions);
                foreach (System.Text.RegularExpressions.Match named in
                         System.Text.RegularExpressions.Regex.Matches(instructions, "[a-z]+(_[a-z]+)+"))
                    CollectionAssert.Contains(listed, named.Value);

                if (profile == "full")
                    StringAssert.DoesNotContain("hides", instructions);
                else
                    StringAssert.Contains($"'{profile}' tool profile hides", instructions);
            }
        }

        [Test]
        public void Instructions_DoNotPromiseThatAHandPickedFullListShowsEveryTool()
        {
            var settings = new SettingsController(_tempRoot);
            settings.MCPToolExportProfile = "full";
            settings.SetProfileTools("full", new[] { "set_tool_profile" });

            var instructions = new MCPToolExporter(settings).BuildInstructions();

            StringAssert.Contains("Tool Exposure", instructions);
            StringAssert.DoesNotContain("lists them all", instructions);
            StringAssert.DoesNotContain("set_tool_profile 'full'", instructions);

            settings.MCPToolExportProfile = "core";
            StringAssert.Contains("set_tool_profile 'full'", new MCPToolExporter(settings).BuildInstructions());
        }

        private static List<Dictionary<string, object>> TextContent(string text) =>
            new List<Dictionary<string, object>> { new Dictionary<string, object> { ["type"] = "text", ["text"] = text } };

        [Test]
        public void AnOversizedTextResultSpillsToAFileThatHoldsAllOfIt()
        {
            var text = "{\"success\":true,\"data\":\"" + new string('x', MCPRequestHandler.MaxInlineTextChars) + "\"}";
            var content = TextContent(text);

            Assert.IsTrue(MCPRequestHandler.SpillOversizedText(content, "get_hierarchy", _tempRoot));

            var files = Directory.GetFiles(_tempRoot, "*.txt");
            Assert.AreEqual(1, files.Length);
            StringAssert.EndsWith("_get_hierarchy.txt", files[0]);
            Assert.AreEqual(text, File.ReadAllText(files[0]), "The file must hold the whole result, not the preview.");

            var inline = (string)content[0]["text"];
            StringAssert.Contains(files[0], inline, "The answer must say where the rest is.");
            StringAssert.EndsWith(text.Substring(0, MCPRequestHandler.SpillPreviewChars), inline);
            Assert.Less(inline.Length, MCPRequestHandler.SpillPreviewChars + 1024);
        }

        [Test]
        public void ASmallResultAndAnImageStayInline()
        {
            var small = TextContent("small");
            var image = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>
                {
                    ["type"] = "image",
                    ["data"] = new string('A', MCPRequestHandler.MaxInlineTextChars * 2),
                    ["mimeType"] = "image/png"
                }
            };

            Assert.IsFalse(MCPRequestHandler.SpillOversizedText(small, "get_selection", _tempRoot));
            Assert.IsFalse(MCPRequestHandler.SpillOversizedText(image, "capture_game_view", _tempRoot));
            Assert.AreEqual("small", small[0]["text"]);
            Assert.AreEqual(MCPRequestHandler.MaxInlineTextChars * 2, ((string)image[0]["data"]).Length);
            Assert.IsFalse(Directory.Exists(_tempRoot), "Nothing to spill must write nothing.");
        }

        [Test]
        public void ALongErrorSpillsBeforeAClientCutsItsMiddle()
        {
            var error = KitWright.Editor.Tools.Helpers.ToolResultFormatter.Error(
                "EXECUTION_FAILED", new { log = new string('x', 20000) }, "KitWrightNextStep");

            var result = MCPRequestHandler.BuildCallResult(error, true, "execute_code", _tempRoot);

            Assert.AreEqual(true, result["isError"]);
            Assert.AreEqual(error, File.ReadAllText(Directory.GetFiles(_tempRoot, "*.txt").Single()));
            var inline = (string)((List<Dictionary<string, object>>)result["content"])[0]["text"];
            Assert.Less(inline.Length, MCPRequestHandler.MaxInlineErrorChars);
            StringAssert.Contains("EXECUTION_FAILED", inline);
            StringAssert.EndsWith("\"hint\":\"KitWrightNextStep\"}", inline);
        }

        [Test]
        public void SpillingKeepsOnlyTheNewestOutputs()
        {
            Directory.CreateDirectory(_tempRoot);
            for (var i = 0; i < 25; i++)
                File.WriteAllText(Path.Combine(_tempRoot, $"20000101-000000-{i:000}_old.txt"), "old");

            MCPRequestHandler.SpillOversizedText(
                TextContent(new string('x', MCPRequestHandler.MaxInlineTextChars + 1)), "find_assets", _tempRoot);

            var names = Directory.GetFiles(_tempRoot, "*.txt").Select(Path.GetFileName).ToArray();
            Assert.AreEqual(MCPRequestHandler.SpilledOutputsKept, names.Length);
            Assert.IsTrue(names.Any(name => name.EndsWith("_find_assets.txt")), "The spill just written must survive.");
            Assert.IsFalse(names.Contains("20000101-000000-005_old.txt"), "The oldest go first.");
            Assert.IsTrue(names.Contains("20000101-000000-006_old.txt"));
        }

        [Test]
        public void SpillingNeverDeletesTheFileItJustWrote()
        {
            // Names that sort after today's: left by a clock set back, or by a calendar with later years.
            Directory.CreateDirectory(_tempRoot);
            for (var i = 0; i < 25; i++)
                File.WriteAllText(Path.Combine(_tempRoot, $"99990101-000000-{i:000}_old.txt"), "old");

            MCPRequestHandler.SpillOversizedText(
                TextContent(new string('x', MCPRequestHandler.MaxInlineTextChars + 1)), "find_assets", _tempRoot);

            var names = Directory.GetFiles(_tempRoot, "*.txt").Select(Path.GetFileName).ToArray();
            Assert.AreEqual(MCPRequestHandler.SpilledOutputsKept, names.Length);
            Assert.IsTrue(names.Any(name => name.EndsWith("_find_assets.txt")), "The spill just written must survive.");
        }

        [Test]
        public void SpillNames_UseTheSameCalendarUnderAnyCulture()
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
            try
            {
                MCPRequestHandler.SpillOversizedText(
                    TextContent(new string('x', MCPRequestHandler.MaxInlineTextChars + 1)), "find_assets", _tempRoot);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }

            StringAssert.StartsWith(DateTime.Now.Year.ToString(), Path.GetFileName(Directory.GetFiles(_tempRoot, "*.txt").Single()));
        }

        [Test]
        public async Task WaitForHotReloadOutcome_CompilationAlreadyStarted_ReturnsTrueImmediately()
        {
            var result = await CompilationFunctions.WaitForHotReloadOutcomeAsync(
                () => true, TimeSpan.FromSeconds(10));

            Assert.IsTrue(result);
        }

        [Test]
        public async Task WaitForHotReloadOutcome_NeverCompiles_ReturnsFalse()
        {
            var result = await CompilationFunctions.WaitForHotReloadOutcomeAsync(
                () => false, TimeSpan.Zero);

            Assert.IsFalse(result);
        }

        [Test]
        public async Task WaitForHotReloadOutcome_CompilationStartsMidWait_ReturnsTrue()
        {
            int calls = 0;
            var result = await CompilationFunctions.WaitForHotReloadOutcomeAsync(
                () => ++calls >= 2, TimeSpan.FromSeconds(5));

            Assert.IsTrue(result);
        }

        [Test]
        public void RequestRecompile_TakesWaitAndExitPlayModeAsOptInParameters()
        {
            var parameters = typeof(CompilationFunctions).GetMethod("RequestRecompile").GetParameters();

            foreach (var name in new[] { "wait", "exit_play_mode" })
            {
                var parameter = parameters.SingleOrDefault(p => p.Name == name);
                Assert.NotNull(parameter, name + " is missing from request_recompile.");
                Assert.AreEqual(false, parameter.DefaultValue,
                    name + " has to default to off, or a plain request_recompile changes behavior.");
            }
        }

        [Test]
        public void AttachPlayModeErrors_KeepsAnErrorsCodeAndAddsTheEvidenceToItsData()
        {
            var error = KitWright.Editor.Tools.Helpers.ToolResultFormatter.Error("COMPILATION_FAILED", new { issues = "CS0103" });

            var attached = Newtonsoft.Json.Linq.JObject.Parse(CompilationFunctions.AttachPlayModeErrors(error, "[ERROR] boom"));

            Assert.AreEqual("COMPILATION_FAILED", (string)attached["code"]);
            Assert.AreEqual("CS0103", (string)attached["data"]["issues"]);
            Assert.AreEqual("[ERROR] boom", (string)attached["data"]["play_mode_console_errors"]);
        }

        [Test]
        public void AttachPlayModeErrors_WrapsAPlainAnswerAndLeavesItAloneWithoutEvidence()
        {
            Assert.AreEqual("done", CompilationFunctions.AttachPlayModeErrors("done", null));
            Assert.AreEqual("done", CompilationFunctions.AttachPlayModeErrors("done", string.Empty));

            var attached = Newtonsoft.Json.Linq.JObject.Parse(CompilationFunctions.AttachPlayModeErrors("done", "[ERROR] boom"));

            Assert.AreEqual(true, (bool)attached["success"]);
            Assert.AreEqual("done", (string)attached["message"]);
            Assert.AreEqual("[ERROR] boom", (string)attached["data"]["play_mode_console_errors"]);
        }

        // enter_play_mode returns, and the domain reload it triggers then found the state reset still
        // waiting behind Play Mode: every entry left a "domain_reload / Interrupted ... re-run the tool" record.
        [Test]
        public void ConsumeInterruptedState_IgnoresAToolThatHadAlreadyReturned_AndKeepsOneThatHadNot()
        {
            DomainReloadHandler.SaveState(KitWrightState.ExecutingFunction);
            DomainReloadHandler.ClearPendingFunction();
            Assert.IsNull(DomainReloadHandler.ConsumeInterruptedState());

            DomainReloadHandler.SaveState(KitWrightState.ExecutingFunction);
            DomainReloadHandler.SavePendingFunction(new FunctionCall { FunctionName = "build_player" });
            var interrupted = DomainReloadHandler.ConsumeInterruptedState();

            Assert.NotNull(interrupted);
            Assert.AreEqual("build_player", interrupted.PendingFunction.FunctionName);
        }

        [Test]
        public void ToParameters_LeavesAJsonNullOut()
        {
            var parameters = MCPExecutionBridge.ToParameters(new Dictionary<string, object>
            {
                { "save_path", null }, { "name", "Probe" }, { "count", 3L }
            });

            CollectionAssert.AreEquivalent(new[] { "name", "count" }, parameters.Keys);
            Assert.AreEqual("3", parameters["count"]);
        }

        [Test]
        public void ScriptsNewerThanCompilationError_RefusesAnEmptyErrorListThatPredatesTheEdits()
        {
            Assert.IsNull(CompilationFunctions.ScriptsNewerThanCompilationError(
                KitWright.Editor.Tools.Helpers.ScriptChangeState.Empty));

            var stale = new KitWright.Editor.Tools.Helpers.ScriptChangeState();
            stale.AddOutOfDateSource("Assets/A.cs");
            var refused = Newtonsoft.Json.Linq.JObject.Parse(CompilationFunctions.ScriptsNewerThanCompilationError(stale));

            Assert.AreEqual("SCRIPT_CHANGES_NOT_COMPILED", (string)refused["code"]);
            Assert.AreEqual(1, (int)refused["data"]["pending_script_files"]);
            StringAssert.Contains("request_recompile", (string)refused["data"]["hint"]);
        }

        // A capture run inside batch_execute is a string value in the batch's JSON, not a bare
        // data URI, so it used to reach the client as ~300 KB of base64 text.
        [Test]
        public void ACaptureInsideABatchComesBackAsAnImageBlock()
        {
            var base64 = new string('A', 300 * 1024);
            var batch = Newtonsoft.Json.JsonConvert.SerializeObject(KitWright.Editor.Tools.Helpers.Response.Success(
                "Batch executed 2 command(s).",
                new
                {
                    count = 2,
                    total = 2,
                    aborted = false,
                    results = new object[]
                    {
                        new { index = 0, name = "capture_game_view", result = "data:image/jpeg;base64," + base64 },
                        new { index = 1, name = "get_selection", result = Newtonsoft.Json.Linq.JToken.Parse("{\"success\":true}") }
                    }
                }));

            var content = MCPRequestHandler.BuildContentFromResult(batch);

            Assert.AreEqual(2, content.Count);
            Assert.AreEqual("text", content[0]["type"]);
            Assert.AreEqual("image", content[1]["type"]);
            Assert.AreEqual("image/jpeg", content[1]["mimeType"]);
            Assert.AreEqual(base64, content[1]["data"]);

            var text = (string)content[0]["text"];
            Assert.Less(text.Length, 1024, "The base64 must leave the text.");
            var parsed = Newtonsoft.Json.Linq.JToken.Parse(text);
            Assert.AreEqual(0, (int)parsed["data"]["results"][0]["result"]["image_index"]);
            Assert.IsTrue((bool)parsed["data"]["results"][1]["result"]["success"]);

            Assert.IsTrue(MCPRequestHandler.TryParseEnvelope(batch, out var envelope, out var isError));
            Assert.IsFalse(isError);
            StringAssert.DoesNotContain("base64", Newtonsoft.Json.JsonConvert.SerializeObject(envelope),
                "structuredContent carries the same payload, so it is lifted too.");
        }

        [Test]
        public void BuildContentFromResult_ABareDataUri_BecomesAnImageBlock()
        {
            var content = MCPRequestHandler.BuildContentFromResult("data:image/png;base64,iVBORw0KGgo=");

            Assert.AreEqual("image", content[0]["type"]);
            Assert.AreEqual("image/png", content[0]["mimeType"]);
            Assert.AreEqual("iVBORw0KGgo=", content[0]["data"]);
        }

        [Test]
        public void BuildContentFromResult_ANotedCapture_SaysHowToReadPointsOffIt()
        {
            var uri = KitWright.Editor.Tools.Builtins.ScreenshotFunctions.ImageDataUri(
                new byte[] { 1, 2, 3 }, "Image 288x512; pass image_width=288, \"as read\".");

            var content = MCPRequestHandler.BuildContentFromResult(uri);

            Assert.AreEqual("image/png", content[0]["mimeType"]);
            Assert.AreEqual("AQID", content[0]["data"]);
            StringAssert.Contains("Image 288x512; pass image_width=288, \"as read\".", (string)content[1]["text"]);

            var batch = Newtonsoft.Json.JsonConvert.SerializeObject(new { success = true, data = new { result = uri } });
            var embedded = MCPRequestHandler.BuildContentFromResult(batch);

            Assert.AreEqual("image/png", embedded[1]["mimeType"]);
            var lifted = Newtonsoft.Json.Linq.JObject.Parse((string)embedded[0]["text"])["data"]["result"];
            Assert.AreEqual(0, (int)lifted["image_index"]);
            StringAssert.Contains("image_width=288", (string)lifted["note"]);
        }

        [Test]
        public void BuildContentFromResult_PlainJson_IsLeftAlone()
        {
            const string json = "{\"success\":true,\"data\":{\"path\":\"Assets/data.png\"}}";

            var content = MCPRequestHandler.BuildContentFromResult(json);

            Assert.AreEqual(1, content.Count);
            Assert.AreEqual(json, content[0]["text"]);
        }


        [Test]
        public void AResourceReadOverTheInlineLimitIsCutAndSaysSo()
        {
            var go = new UnityEngine.GameObject("kw-long-" + new string('x', 70000));
            try
            {
                using (var provider = new MCPResourceProvider(null, null))
                {
                    var contents = (List<object>)provider.ReadResource("unity://scene/object/" + go.name)["contents"];
                    var text = (string)((Dictionary<string, object>)contents[0])["text"];

                    Assert.Less(text.Length, 66000);
                    StringAssert.Contains("Cut at 65536 of", text);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }
}
