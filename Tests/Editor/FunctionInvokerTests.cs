// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using KitWright.Editor.Api.Models;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    public sealed class FunctionInvokerTests
    {
        [Test]
        public void TheProjectsJsonDefaults_ChangeNoAnswerAndNoArgument()
        {
            var value = new { Name = "a", Items = new[] { 1, 2 }, Missing = (string)null };
            string Answers() => FunctionInvoker.SerializeResult(value) + FunctionInvoker.SerializeResult("[1]") +
                                FunctionInvoker.SerializeResult(null) + ToolResultFormatter.Success("m", value) +
                                ToolResultFormatter.Error("CODE", value) + ServerJson.ObjectFrom(value).ToString() +
                                string.Join(",", JArray.Parse("['x']").To<string[]>());

            var before = Newtonsoft.Json.JsonConvert.DefaultSettings;
            try
            {
                Newtonsoft.Json.JsonConvert.DefaultSettings = null;
                var plain = Answers();

                Newtonsoft.Json.JsonConvert.DefaultSettings = () => new Newtonsoft.Json.JsonSerializerSettings
                {
                    TypeNameHandling = Newtonsoft.Json.TypeNameHandling.All,
                    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
                    Formatting = Newtonsoft.Json.Formatting.Indented,
                    NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore
                };

                Assert.AreEqual(plain, Answers());
            }
            finally
            {
                Newtonsoft.Json.JsonConvert.DefaultSettings = before;
            }
        }

        private static string ThisFile([CallerFilePath] string path = null) => path;

        [Test]
        public void EditorSources_ReadAndWriteJsonThroughServerJson()
        {
            var editor = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile()), "..", "..", "Editor"));
            if (!Directory.Exists(editor))
                Assert.Ignore($"The package source is not on disk at '{editor}', so it cannot be scanned.");

            var projectDefaults = new Regex(
                @"\bJsonConvert\.(Serialize|Deserialize|Populate)\w*[<(]|\bJ(Object|Array|Token)\.FromObject\(");
            CollectionAssert.IsEmpty(Directory.GetFiles(editor, "*.cs", SearchOption.AllDirectories)
                .Where(file => Path.GetFileName(file) != "ServerJson.cs")
                .SelectMany(file => File.ReadLines(file).Where(line => projectDefaults.IsMatch(line))
                    .Select(line => Path.GetFileName(file) + ": " + line.Trim())));
        }

        [Test]
        public void ServerJson_ReadsBackWhatItWrites_AndRefusesTrailingText()
        {
            var json = ServerJson.Serialize(new[] { 1.5, 2 });

            Assert.AreEqual("[1.5,2.0]", json);
            CollectionAssert.AreEqual(new[] { 1.5, 2 }, ServerJson.Deserialize<double[]>(json));
            Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => ServerJson.Deserialize<double[]>(json + "x"));
        }

        [Test]
        public void Invoke_RejectsMalformedTypedParameter()
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "get_hierarchy",
                Parameters = new Dictionary<string, string> { ["depth"] = "not-a-number" }
            });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"INVALID_PARAM\"", result);
            StringAssert.Contains("\"param\":\"depth\"", result);
        }

        [Test]
        public void Invoke_RejectsMissingRequiredParameter()
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "simulate_mouse_click",
                Parameters = new Dictionary<string, string> { ["y"] = "12" }
            });

            StringAssert.Contains("\"success\":false", result);
            StringAssert.Contains("\"code\":\"MISSING_PARAM\"", result);
            StringAssert.Contains("\"param\":\"x\"", result);
        }

        [Test]
        public void Invoke_RejectsUnknownParameterInsteadOfRunningOnDefaults()
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "get_hierarchy",
                Parameters = new Dictionary<string, string> { ["dpeth"] = "2" }
            });

            StringAssert.Contains("\"code\":\"UNKNOWN_PARAM\"", result);
            StringAssert.Contains("\"param\":\"dpeth\"", result);
            StringAssert.Contains("depth", result, "The error must list the names the tool does accept.");
        }

        [Test]
        public void Invoke_RejectsUnknownParameterBeforeReportingAMissingOne()
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "simulate_mouse_click",
                Parameters = new Dictionary<string, string> { ["ex"] = "1", ["y"] = "2" }
            });

            StringAssert.Contains("\"code\":\"UNKNOWN_PARAM\"", result);
        }

        [Test]
        public void Invoke_TakesAnotherNameForAParameter()
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "get_console_logs",
                Parameters = new Dictionary<string, string> { ["limit"] = "50" }
            });

            StringAssert.Contains("\"success\":true", result);
        }

        [TestCase("open_prefab_stage", "path=A", "prefab_path=A")]
        [TestCase("open_scene", "scene_path=A", "path=A")]
        [TestCase("create_material", "name=N,path=A", "name=N,save_path=A")]
        [TestCase("set_material_properties", "path=A", "material=A")]
        [TestCase("copy_asset", "source=A,destination=B", "source_path=A,destination_path=B")]
        [TestCase("move_asset", "path=A,destination=B", "source_path=A,destination_path=B")]
        [TestCase("set_parent", "target=A,parent=B", "child=A,parent=B")]
        [TestCase("set_selection", "target=A", "targets=A")]
        [TestCase("delete_game_object", "gameObjectName=A", "target=A")]
        [TestCase("add_component", "target=A,component=C", "target=A,component_type=C")]
        [TestCase("set_component_properties", "instance_id=1,component_type=C,properties={}", "target=1,component=C,properties={}")]
        [TestCase("find_game_objects", "name=A,includeInactive=true", "query=A,include_inactive=true")]
        [TestCase("patch_script", "file_path=A,old_string=a,new_string=b", "path=A,old_text=a,new_text=b")]
        [TestCase("create_prefab_variant", "path=A", null)]
        [TestCase("get_animation_clip", "path=A,name=N", null)]
        [TestCase("rename_game_object", "target=A,name=N", null)]
        [TestCase("delete_asset", "path=A,asset_path=B", null)]
        [TestCase("close_scene", "scene=A,force=true", null)]
        [TestCase("physics_raycast", "max=5", null)]
        [TestCase("delete_asset", "asset_path=A", "path=A")]
        [TestCase("delete_asset", "destination_path=A", null)]
        [TestCase("delete_asset", "save_path=A", null)]
        [TestCase("copy_asset", "source_path=A,asset_path=B", null)]
        [TestCase("copy_asset", "source_path=A,path=B", null)]
        [TestCase("compare_screenshots", "path_a=A,path_b=B,reference_path=C", null)]
        [TestCase("compare_screenshots", "path_a=A,path_b=B,path=C", null)]
        public void Apply_RenamesAParameterOnlyWhenOneNameFits(string tool, string given, string expected)
        {
            var accepted = ToolRegistry.GetMethod(tool).GetParameters().Select(p => ToolRegistry.ToSnakeCase(p.Name)).ToArray();
            var parameters = given.Split(',').Select(pair => pair.Split('=')).ToDictionary(pair => pair[0], pair => pair[1]);
            var unknown = parameters.Keys.Except(accepted).ToList();

            ParameterAliases.Apply(parameters, accepted, unknown);

            if (expected == null)
                Assert.IsNotEmpty(unknown);
            else
                CollectionAssert.AreEquivalent(expected.Split(','), parameters.Select(pair => pair.Key + "=" + pair.Value));
        }

        [Test]
        public void SuggestParameter_MatchesTyposAndIgnoresUnrelatedNames()
        {
            var accepted = new[] { "depth", "include_inactive" };

            Assert.AreEqual("depth", FunctionInvoker.SuggestParameter("dpeth", accepted));
            Assert.IsNull(FunctionInvoker.SuggestParameter("zzzzzz", accepted));
        }

        [Test]
        public void FindGameObjects_AmbiguousComponentNameIsReportedNotReturnedAsNoMatches()
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "find_game_objects",
                Parameters = new Dictionary<string, string>
                {
                    ["query"] = "TypeResolverProbeDuplicate",
                    ["find_method"] = "by_component"
                }
            });

            StringAssert.Contains("\"code\":\"AMBIGUOUS_TYPE\"", result);
            StringAssert.Contains("TypeResolverLeft.TypeResolverProbeDuplicate", result);
        }

        [TestCase("by_component", "NoSuchKwComponent", "COMPONENT_TYPE_NOT_FOUND")]
        [TestCase("by_layer", "NoSuchKwLayer", "LAYER_NOT_FOUND")]
        public void FindGameObjects_AnUnknownNameIsAnErrorNotZeroMatches(string method, string query, string code)
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "find_game_objects",
                Parameters = new Dictionary<string, string> { ["query"] = query, ["find_method"] = method }
            });

            StringAssert.Contains("\"code\":\"" + code + "\"", result);
        }

        [Test]
        public void SerializeResult_AnErrorThatCannotBeSerializedStaysAnError()
        {
            var error = KitWright.Editor.Tools.Helpers.Response.Error("NOPE", new { position = new Vector3(1f, 2f, 3f) });

            var result = Newtonsoft.Json.Linq.JObject.Parse(FunctionInvoker.SerializeResult(error));

            Assert.IsFalse((bool)result["success"], result.ToString());
            Assert.AreEqual("NOPE", (string)result["code"]);
        }

        [Test]
        public void Invoke_WrapsLegacyStringSuccess()
        {
            var result = new FunctionInvoker().Invoke(new FunctionCall
            {
                FunctionName = "get_hierarchy"
            });

            StringAssert.Contains("\"success\":true", result);
            StringAssert.Contains("\"message\":", result);
        }

        [Test]
        public void Invoke_RejectsMalformedVectorBeforeChangingSceneObjects()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var existing = new GameObject("InvokerVectorTarget_" + suffix);
            existing.transform.position = new Vector3(4f, 5f, 6f);

            try
            {
                var invoker = new FunctionInvoker();
                var setResult = invoker.Invoke(new FunctionCall
                {
                    FunctionName = "set_transform",
                    Parameters = new Dictionary<string, string>
                    {
                        ["target"] = existing.name,
                        ["position"] = "1,2"
                    }
                });

                StringAssert.Contains("\"code\":\"INVALID_PARAM\"", setResult);
                Assert.AreEqual(new Vector3(4f, 5f, 6f), existing.transform.position);

                var createName = "InvokerInvalidPrimitive_" + suffix;
                var createResult = invoker.Invoke(new FunctionCall
                {
                    FunctionName = "create_game_object",
                    Parameters = new Dictionary<string, string>
                    {
                        ["primitive"] = "Cube",
                        ["name"] = createName,
                        ["position"] = "1,2"
                    }
                });

                StringAssert.Contains("\"code\":\"INVALID_PARAM\"", createResult);
                Assert.IsNull(GameObject.Find(createName));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(existing);
            }
        }

        [Test]
        public void CreatePrimitive_AppliesRotationAndParentInOneCall()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var parent = new GameObject("PrimParent_" + suffix);
            var childName = "PrimChild_" + suffix;
            var orphanName = "PrimOrphan_" + suffix;

            try
            {
                var invoker = new FunctionInvoker();
                var created = invoker.Invoke(new FunctionCall
                {
                    FunctionName = "create_game_object",
                    Parameters = new Dictionary<string, string>
                    {
                        ["primitive"] = "Cube",
                        ["name"] = childName,
                        ["rotation"] = "0,90,0",
                        ["parent"] = parent.name
                    }
                });

                StringAssert.Contains("\"success\":true", created);
                var child = parent.transform.Find(childName);
                Assert.IsNotNull(child, "The primitive must be created under the requested parent.");
                Assert.AreEqual(90f, child.eulerAngles.y, 0.01f);

                var missingParent = invoker.Invoke(new FunctionCall
                {
                    FunctionName = "create_game_object",
                    Parameters = new Dictionary<string, string>
                    {
                        ["primitive"] = "Cube",
                        ["name"] = orphanName,
                        ["parent"] = "NoSuchParent_" + suffix
                    }
                });

                StringAssert.Contains("\"code\":\"PARENT_NOT_FOUND\"", missingParent);
                Assert.IsNull(GameObject.Find(orphanName), "A rejected parent must not leave a primitive behind.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void WrapLegacyStringResult_PreservesImagesAndExistingEnvelopes()
        {
            const string image = "data:image/png;base64,AA==";
            const string envelope = "{\"success\":false,\"code\":\"EXPECTED\"}";

            Assert.AreEqual(image, FunctionInvoker.WrapLegacyStringResult(image));
            Assert.AreEqual(envelope, FunctionInvoker.WrapLegacyStringResult(envelope));
        }

        [Test]
        public void WrapLegacyStringResult_SendsTheMessageWithLfAndDataAsItIs()
        {
            var listing = JObject.Parse(FunctionInvoker.WrapLegacyStringResult("a\r\nb"));
            var read = JObject.Parse(FunctionInvoker.SerializeResult(
                KitWright.Editor.Tools.Helpers.Response.Success("ok", new { content = "a\r\nb" })));

            Assert.AreEqual("a\nb", (string)listing["message"]);
            Assert.AreEqual("a\r\nb", (string)read["data"]["content"]);
        }

        [Test]
        public void WrapLegacyStringResult_SendsLfOnly()
        {
            var wrapped = Newtonsoft.Json.Linq.JObject.Parse(FunctionInvoker.WrapLegacyStringResult("a\r\nb\r\n"));

            Assert.AreEqual("a\nb\n", (string)wrapped["message"]);
        }

        [Test]
        public void Invoke_ValidatesAndWrapsManualToolResults()
        {
            var toolName = "test_manual_" + Guid.NewGuid().ToString("N");
            var definition = new ToolDefinition
            {
                name = toolName,
                description = "Test manual tool",
                parameters = new ToolParametersDef
                {
                    required = new List<string> { "value" }
                }
            };

            ToolRegistry.Register(toolName, definition, parameters => "manual:" + parameters["value"]);
            try
            {
                var invoker = new FunctionInvoker();
                var missing = invoker.Invoke(new FunctionCall { FunctionName = toolName });
                StringAssert.Contains("\"code\":\"MISSING_PARAM\"", missing);

                var success = invoker.Invoke(new FunctionCall
                {
                    FunctionName = toolName,
                    Parameters = new Dictionary<string, string> { ["value"] = "ok" }
                });
                StringAssert.Contains("\"success\":true", success);
                StringAssert.Contains("manual:ok", success);
            }
            finally
            {
                ToolRegistry.Unregister(toolName);
            }
        }

        [AttributeUsage(AttributeTargets.Class)]
        private sealed class ExplodingToolProviderAttribute : ToolProviderAttribute
        {
            public ExplodingToolProviderAttribute() { throw new InvalidOperationException("bad metadata"); }
        }

        [ExplodingToolProvider]
        private static class BoomProvider { }

        [Test]
        public void ToolRegistry_SkipsTypesWhoseToolProviderAttributeThrows()
        {
            Assert.Catch(
                () => typeof(BoomProvider).GetCustomAttribute<ToolProviderAttribute>(),
                "Raw attribute reads on this type throw; the registry must not do a raw read.");

            Assert.DoesNotThrow(() => ToolRegistry.ScanAssemblies());
        }

        private sealed class ThrowingAssembly : Assembly
        {
            public override bool IsDynamic => false;
            public override Type[] GetTypes() => throw new TypeLoadException("unresolvable dependency");
        }

        [Test]
        public void ScanAssemblies_BrokenAssemblyDoesNotDropBuiltins()
        {
            try
            {
                ToolRegistry.ScanAssemblies(new Assembly[]
                {
                    new ThrowingAssembly(),
                    typeof(FunctionInvoker).Assembly
                });

                Assert.IsTrue(ToolRegistry.MethodCache.ContainsKey("write_file"),
                    "One unloadable assembly must not remove the builtin tools scanned after it.");
            }
            finally
            {
                ToolRegistry.ScanAssemblies();
            }
        }
    }
}
