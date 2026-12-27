// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    public sealed class ComponentSerializerTests
    {
        [Test]
        public void NameFilter_SplitsOnCommasAndMatchesCaseInsensitiveSubstrings()
        {
            Assert.IsEmpty(ComponentPropertyFunctions.SplitFilterTerms(null));
            Assert.IsEmpty(ComponentPropertyFunctions.SplitFilterTerms("  "));
            Assert.IsEmpty(ComponentPropertyFunctions.SplitFilterTerms(" , ,"));

            var terms = ComponentPropertyFunctions.SplitFilterTerms(" resolution , matchWidth ");
            Assert.AreEqual(new[] { "resolution", "matchWidth" }, terms);

            // Serialized names are m_-prefixed and PascalCase; a lowercase substring must still hit.
            Assert.IsTrue(ComponentPropertyFunctions.MatchesAnyTerm("m_ReferenceResolution", terms));
            Assert.IsTrue(ComponentPropertyFunctions.MatchesAnyTerm("m_MatchWidthOrHeight", terms));
            Assert.IsFalse(ComponentPropertyFunctions.MatchesAnyTerm("m_ScaleFactor", terms));
            Assert.IsFalse(ComponentPropertyFunctions.MatchesAnyTerm(null, terms));
        }

        [Test]
        public void ExtractPPtrTypeName_ParsesComponentType()
        {
            Assert.AreEqual("Rigidbody", ComponentSerializer.ExtractPPtrTypeName("PPtr<$Rigidbody>"));
            Assert.AreEqual("GameObject", ComponentSerializer.ExtractPPtrTypeName("PPtr<$GameObject>"));
        }

        // Unity's own SerializedProperty.type drops the $ for an asset-typed PPtr (confirmed
        // against SpriteRenderer.m_Sprite: "PPtr<Sprite>", not "PPtr<$Sprite>") — only a
        // component/GameObject field gets the $ this parser was first written to strip.
        [Test]
        public void ExtractPPtrTypeName_ParsesAssetTypeWithNoDollarSign()
        {
            Assert.AreEqual("Sprite", ComponentSerializer.ExtractPPtrTypeName("PPtr<Sprite>"));
            Assert.AreEqual("Texture2D", ComponentSerializer.ExtractPPtrTypeName("PPtr<Texture2D>"));
        }

        [Test]
        public void ExtractPPtrTypeName_NonPPtrReturnsNull()
        {
            Assert.IsNull(ComponentSerializer.ExtractPPtrTypeName("int"));
            Assert.IsNull(ComponentSerializer.ExtractPPtrTypeName(""));
            Assert.IsNull(ComponentSerializer.ExtractPPtrTypeName(null));
        }

        // intValue clamps a negative to 0 on an unsigned field, so an "all bits set" mask used to write
        // as "no bits set" and still report success. MeshRenderer.m_RenderingLayerMask is uint32 and
        // needs no optional module, so it stands in for PhysicsManager's layer collision matrix.
        [Test]
        public void WriteProperties_NegativeMaskOnAnUnsignedFieldSetsEveryBitNotZero()
        {
            var go = new GameObject("ComponentSerializerUnsignedProbe");
            try
            {
                var renderer = go.AddComponent<MeshRenderer>();
                Assert.AreEqual(SerializedPropertyNumericType.UInt32,
                    new SerializedObject(renderer).FindProperty("m_RenderingLayerMask").numericType,
                    "Test target is no longer an unsigned field; pick another one.");

                var results = ComponentSerializer.WriteProperties(renderer, new JObject { ["m_RenderingLayerMask"] = -1 });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(uint.MaxValue,
                    new SerializedObject(renderer).FindProperty("m_RenderingLayerMask").uintValue);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void WriteProperties_UnsignedFieldTakesValuesPastIntMaxValue()
        {
            var go = new GameObject("ComponentSerializerUnsignedRangeProbe");
            try
            {
                var renderer = go.AddComponent<MeshRenderer>();

                var results = ComponentSerializer.WriteProperties(renderer,
                    new JObject { ["m_RenderingLayerMask"] = 4294967295L });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(uint.MaxValue,
                    new SerializedObject(renderer).FindProperty("m_RenderingLayerMask").uintValue);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // A user script with a `long` field is ordinary, and the 64-bit properties Unity ships are
        // PPtr internals it will not let a test set — hence a fixture type rather than a stock one.
        private sealed class SixtyFourBitFixture : ScriptableObject
        {
            public long Signed;
            public ulong Unsigned;
        }

        [Test]
        public void ReadProperties_SixtyFourBitFieldsAreNotTruncatedToThirtyTwo()
        {
            var asset = ScriptableObject.CreateInstance<SixtyFourBitFixture>();
            try
            {
                asset.Signed = 5_000_000_000L;
                asset.Unsigned = ulong.MaxValue;

                var props = ComponentSerializer.ReadProperties(asset, out _);

                Assert.AreEqual(5_000_000_000L, props.First(p => p.Name == "Signed").Value);
                Assert.AreEqual(ulong.MaxValue, props.First(p => p.Name == "Unsigned").Value);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void WriteProperties_SixtyFourBitFieldsRoundTripThroughJson()
        {
            var asset = ScriptableObject.CreateInstance<SixtyFourBitFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset, new JObject { ["Signed"] = 5_000_000_000L });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(5_000_000_000L, asset.Signed);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        private enum Difficulty { Easy = 0, Normal = 1, Hard = 5 }

        private sealed class RoundTripFixture : ScriptableObject
        {
            public int[] Numbers = { 10, 20, 30 };
            public double Precise;
            public ulong Unsigned;
            public Difficulty Level;
        }

        // A failed field is reported as failed; the object must also look like it was never touched.
        [Test]
        public void WriteProperties_ArrayElementRejected_LeavesTheArrayAsItWas()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset, new JObject
                {
                    ["Numbers"] = new JArray(99, "bad")
                });

                Assert.IsFalse(results[0].Success, "a string is not an int, so the write has to fail");
                Assert.AreEqual(new[] { 10, 20, 30 }, asset.Numbers,
                    "the array was resized and half filled before the element that failed");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void WriteProperties_OneFieldFailing_KeepsTheFieldsThatSucceeded()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset, new JObject
                {
                    ["Precise"] = 1.5,
                    ["Numbers"] = new JArray(1, "bad")
                });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.IsFalse(results[1].Success);
                Assert.AreEqual(1.5, asset.Precise, "rolling back the bad field must not roll back the good one");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        // 16777217 is the first integer a float cannot hold: it rounds to 16777216.
        [Test]
        public void DoubleFields_KeepThePrecisionAFloatWouldLose()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset, new JObject { ["Precise"] = 16777217.0 });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(16777217.0, asset.Precise);
                Assert.AreEqual(16777217.0,
                    ComponentSerializer.ReadProperties(asset, out _).First(p => p.Name == "Precise").Value);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void WriteProperties_UnsignedAboveLongMaxValue_IsAccepted()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset,
                    new JObject { ["Unsigned"] = ulong.MaxValue });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(ulong.MaxValue, asset.Unsigned, "read reports it, so write has to accept it back");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        // -1 still has to mean every bit, which is how a mask is written.
        [Test]
        public void WriteProperties_MinusOneOnAnUnsignedField_SetsEveryBit()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                ComponentSerializer.WriteProperties(asset, new JObject { ["Unsigned"] = -1 });

                Assert.AreEqual(ulong.MaxValue, asset.Unsigned);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void EnumValue_CanBeWrittenBackInTheShapeItWasReadIn()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                asset.Level = Difficulty.Hard;
                var read = ComponentSerializer.ReadProperties(asset, out _).First(p => p.Name == "Level").Value;
                asset.Level = Difficulty.Easy;

                var results = ComponentSerializer.WriteProperties(asset,
                    new JObject { ["Level"] = JToken.FromObject(read) });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(Difficulty.Hard, asset.Level);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void LeanEnumValue_IsItsName_AndWritesBack()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                asset.Level = Difficulty.Hard;
                var snapshot = ComponentSerializer.ReadProperties(asset, out _).First(p => p.Name == "Level");
                var lean = JObject.FromObject(ComponentPropertyFunctions.Lean(snapshot));
                Assert.AreEqual("Hard", lean["Value"].ToString());
                Assert.IsNull(lean["Type"], "an enum's name says what it is");

                asset.Level = Difficulty.Easy;
                var results = ComponentSerializer.WriteProperties(asset, new JObject { ["Level"] = lean["Value"] });

                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(Difficulty.Hard, asset.Level);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        // Settings singletons keep writable fields off the inspector, and NextVisible skips exactly
        // those — so the dump used to omit properties set_project_settings can write.
        [Test]
        public void ReadProperties_IncludeHiddenSurfacesWhatNextVisibleSkips()
        {
            var go = new GameObject("ComponentSerializerHiddenProbe");
            try
            {
                bool HasHideFlags(bool includeHidden) => ComponentSerializer
                    .ReadProperties(go.transform, out _, includeHidden: includeHidden)
                    .Any(p => p.Name == "m_ObjectHideFlags");

                Assert.IsFalse(HasHideFlags(false));
                Assert.IsTrue(HasHideFlags(true));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

#if KITWRIGHT_PHYSICS2D
        [Test]
        public void FlagsEnum_MaskRoundTrips()
        {
            var go = new GameObject("ComponentSerializerFlagsProbe");
            try
            {
                var body = go.AddComponent<Rigidbody2D>();
                const int mask = (int)(RigidbodyConstraints2D.FreezePositionX | RigidbodyConstraints2D.FreezePositionY);

                var results = ComponentSerializer.WriteProperties(body, new JObject { ["m_Constraints"] = mask });
                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual((RigidbodyConstraints2D)mask, body.constraints);

                var snapshot = ComponentSerializer.ReadProperties(body, out _).First(p => p.Name == "m_Constraints");
                var token = JToken.FromObject(snapshot.Value);
                Assert.AreEqual(mask, token.Type == JTokenType.Object ? token.Value<int>("value") : token.Value<int>());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
#endif

        [Test]
        public void ReadProperties_DescendStopsAtMaxProperties()
        {
            var go = new GameObject("__cap_probe");
            try
            {
                var line = go.AddComponent<LineRenderer>();
                line.positionCount = 1000;

                ComponentSerializer.ReadProperties(line, out var total, descend: true);
                Assert.AreEqual(Math.Min(50, total),
                    ComponentSerializer.ReadProperties(line, out _, descend: true, maxProperties: 50).Count);
                Assert.Greater(total, 50, "A 1000-position LineRenderer must exceed the cap under descend.");

                var response = ComponentPropertyFunctions.GetComponentProperties(
                    component_instance_id: ObjectIdCodec.GetSerializableId(line),
                    descend: true,
                    max_properties: 50);
                var message = JObject.FromObject(response).Value<string>("message");

                StringAssert.Contains($"50 of {total} properties", message);
                StringAssert.Contains($"Showing 1-50 of {total}; pass cursor=50", message);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void GetComponentProperties_CursorMovesTheWindowOnAndStillCountsAgainstTheRealTotal()
        {
            var go = new GameObject("__cursor_probe");
            try
            {
                var line = go.AddComponent<LineRenderer>();
                line.positionCount = 1000;
                var id = ObjectIdCodec.GetSerializableId(line);

                ComponentSerializer.ReadProperties(line, out var total, descend: true);
                Assert.Greater(total, 100, "A 1000-position LineRenderer must exceed two pages of 50.");

                var page1 = JObject.FromObject(ComponentPropertyFunctions.GetComponentProperties(
                    component_instance_id: id, descend: true, max_properties: 50));
                var page2 = JObject.FromObject(ComponentPropertyFunctions.GetComponentProperties(
                    component_instance_id: id, descend: true, max_properties: 50, cursor: 50));

                StringAssert.Contains($"Showing 51-100 of {total}; pass cursor=100",
                    page2.Value<string>("message"));

                var names1 = page1["data"]["properties"].Select(p => p.Value<string>("Name")).ToList();
                var names2 = page2["data"]["properties"].Select(p => p.Value<string>("Name")).ToList();
                Assert.AreEqual(50, names2.Count);
                CollectionAssert.IsEmpty(names1.Intersect(names2),
                    "Page two repeated page one, so the window did not move.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void GetComponentProperties_FilterFindsAPropertyPastTheFirstWindow()
        {
            var go = new GameObject("__filter_probe");
            try
            {
                var line = go.AddComponent<LineRenderer>();
                line.positionCount = 1000;

                var response = JObject.FromObject(ComponentPropertyFunctions.GetComponentProperties(
                    component_instance_id: ObjectIdCodec.GetSerializableId(line),
                    descend: true, max_properties: 50, name_filter: "m_Loop"));

                var names = response["data"]["properties"].Select(p => p.Value<string>("Name")).ToList();
                CollectionAssert.Contains(names, "m_Loop",
                    "m_Loop sits after 1000 positions; filtering the first 50 properties never reached it.");
                StringAssert.DoesNotContain("pass cursor=", response.Value<string>("message"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

#if KITWRIGHT_PARTICLES
        [Test]
        public void UnsupportedPropertyType_ReadsAsUnreadableMarker()
        {
            var go = new GameObject("ComponentSerializerUnreadableProbe");
            try
            {
                var particles = go.AddComponent<ParticleSystem>();
                var props = ComponentSerializer.ReadProperties(particles, out _);

                Assert.IsTrue(props.Any(p => p.Value is string s && s.StartsWith("<unreadable ")),
                    "Expected at least one '<unreadable {type}>' marker among ParticleSystem's module properties.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
#endif

        // get_scriptable_object reads through the same ComponentSerializer.ReadProperties overload
        // as the component tools, so a signature change there has to keep surfacing every property.
        [Test]
        public void GetScriptableObject_ReportsEveryPropertyReadPropertiesSees()
        {
            const string folderName = "__KitWrightScriptableObjectReadTests";
            var folder = "Assets/" + folderName;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", folderName);

            try
            {
                var path = folder + "/Probe.asset";
                var asset = ScriptableObject.CreateInstance<ScriptableObjectReadProbe>();
                AssetDatabase.CreateAsset(asset, path);

                var expected = ComponentSerializer.ReadProperties(asset, out _).Count;
                var response = JObject.FromObject(ScriptableObjectFunctions.GetScriptableObject(path));

                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.Greater(expected, 0, "the probe declares serialized fields, so a read must see them.");
                Assert.AreEqual(expected, ((JArray)response["data"]["properties"]).Count);
            }
            finally
            {
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

#if KITWRIGHT_ANIMATION
        // create_asset makes these too, and no other tool reaches their fields.
        [Test]
        public void ScriptableObjectTools_ReadAndWriteAnyNativeAssetButNotAnImportedOne()
        {
            const string folder = "Assets/__kwNativeAsset";
            try
            {
                AssetDatabase.CreateFolder("Assets", "__kwNativeAsset");
                var path = folder + "/Clip.anim";
                AssetDatabase.CreateAsset(new AnimationClip(), path);

                var write = JObject.FromObject(ScriptableObjectFunctions.SetScriptableObjectProperties(
                    path, @"{""m_SampleRate"": 30, ""m_AnimationClipSettings"": {""m_LoopTime"": true}}"));
                Assert.IsTrue(write.Value<bool>("success"), write.ToString());
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                Assert.AreEqual(30f, clip.frameRate);
                Assert.IsTrue(AnimationUtility.GetAnimationClipSettings(clip).loopTime);

                var read = JObject.FromObject(ScriptableObjectFunctions.GetScriptableObject(path, "SampleRate"));
                Assert.IsTrue(read.Value<bool>("success"), read.ToString());
                Assert.AreEqual(typeof(AnimationClip).FullName, read["data"].Value<string>("type"));

                var text = folder + "/Note.txt";
                System.IO.File.WriteAllText(text, "a");
                AssetDatabase.ImportAsset(text);
                var refused = JObject.FromObject(ScriptableObjectFunctions.SetScriptableObjectProperties(text, @"{""m_Name"": ""b""}"));
                Assert.AreEqual("NOT_A_SCRIPTABLE_OBJECT", refused.Value<string>("code"), refused.ToString());
            }
            finally
            {
                AssetDatabase.DeleteAsset(folder);
            }
        }
#endif

        // The answer said saved, and the next import of the file took the change back.
        [Test]
        public void SetScriptableObjectProperties_RefusesAScriptableObjectAnImporterMakes()
        {
            const string path = "Assets/__kwImported.uss";
            try
            {
                System.IO.File.WriteAllText(path, "Label { color: red; }");
                AssetDatabase.ImportAsset(path);
                Assert.IsInstanceOf<ScriptableObject>(AssetDatabase.LoadMainAssetAtPath(path));

                var write = JObject.FromObject(ScriptableObjectFunctions.SetScriptableObjectProperties(path, @"{""m_Name"": ""b""}"));
                Assert.AreEqual("IMPORTED_ASSET", write.Value<string>("code"), write.ToString());
                var read = JObject.FromObject(ScriptableObjectFunctions.GetScriptableObject(path, "Name"));
                Assert.IsTrue(read.Value<bool>("success"), read.ToString());
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void SetScriptableObjectProperties_NothingApplied_NeitherDirtiesNorSaves()
        {
            const string folderName = "__KitWrightScriptableObjectNoWriteTests";
            var folder = "Assets/" + folderName;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", folderName);

            try
            {
                var path = folder + "/Probe.asset";
                var asset = ScriptableObject.CreateInstance<ScriptableObjectReadProbe>();
                AssetDatabase.CreateAsset(asset, path);
                AssetDatabase.SaveAssets();
                EditorUtility.ClearDirty(asset);

                ComponentSerializer.WriteProperties(asset, new JObject { ["noSuchField"] = 5 });
                Assert.IsFalse(EditorUtility.IsDirty(asset));

                // An edit the user has not saved yet must not be written out by a call that did nothing.
                EditorUtility.SetDirty(asset);
                var response = JObject.FromObject(
                    ScriptableObjectFunctions.SetScriptableObjectProperties(path, "{\"noSuchField\":5}"));

                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(EditorUtility.IsDirty(asset));
            }
            finally
            {
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        // set_component_property used to be the tool that failed loudly on a bad field name; with it
        // gone, the plural has to fail too when nothing landed, or a typo reads as success.
        [Test]
        public void SetComponentProperties_NothingApplied_IsAnError()
        {
            var go = new GameObject("__KitWrightPropertyGuardProbe");
            try
            {
                go.AddComponent<Camera>();

                var allBad = JObject.FromObject(ComponentPropertyFunctions.SetComponentProperties(
                    target: go.name, component: "Camera", properties: @"{""noSuchField"": 1}"));
                Assert.IsFalse(allBad.Value<bool>("success"), allBad.ToString());
                Assert.AreEqual("PROPERTY_SET_FAILED", allBad.Value<string>("code"));

                var partial = JObject.FromObject(ComponentPropertyFunctions.SetComponentProperties(
                    target: go.name, component: "Camera",
                    properties: @"{""field of view"": 42, ""noSuchField"": 1}"));
                Assert.IsTrue(partial.Value<bool>("success"), partial.ToString());
                Assert.AreEqual(1, partial["data"].Value<int>("successCount"));
                Assert.AreEqual(1, partial["data"].Value<int>("failCount"),
                    "a partial write stays diagnosable rather than becoming an error");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

#if KITWRIGHT_PARTICLES
        [Test]
        public void MinMaxCurveGivenANumber_ShowsTheConstantShape()
        {
            var go = new GameObject("__KitWrightCurveProbe", typeof(ParticleSystem));
            try
            {
                var result = ComponentSerializer.WriteProperties(go.GetComponent<ParticleSystem>(),
                    JObject.Parse(@"{""InitialModule.startSpeed"": 2}"))[0];
                Assert.IsFalse(result.Success);
                StringAssert.Contains("scalar", result.Error);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
#endif

        [Test]
        public void ObjectReference_GivenASceneObjectName_SaysHowToPassASceneObject()
        {
            var go = new GameObject("__KitWrightNameAsReferenceProbe");
            try
            {
                var result = ComponentSerializer.WriteProperties(go.AddComponent<Camera>(),
                    JObject.Parse(@"{""m_TargetTexture"": ""SomeSceneObject""}"))[0];
                Assert.IsFalse(result.Success);
                StringAssert.Contains("fileID", result.Error);

                var property = ComponentSerializer.WriteProperties(go.GetComponent<Camera>(),
                    JObject.Parse(@"{""targetTexture"": ""SomeSceneObject""}"));
                StringAssert.Contains("fileID", property[0].Error);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // A .png's main asset is a Texture2D, which a Sprite field wrote as null and reported success:
        // a match run swapped a header to the right sprite and rendered a blank box.
        [Test]
        public void SpriteFieldFromPngPath_TakesTheSpriteUnderTheTexture()
        {
            const string folderName = "__KitWrightSpritePathProbe";
            var folder = "Assets/" + folderName;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", folderName);
            var go = new GameObject("__KitWrightSpritePathProbe");
            try
            {
                var path = folder + "/Probe.png";
                System.IO.File.WriteAllBytes(path, new Texture2D(4, 4).EncodeToPNG());
                AssetDatabase.ImportAsset(path);
                var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                importer.textureType = TextureImporterType.Sprite;
                // Scripted assignment doesn't cascade the inspector's default-filling behavior, so
                // spriteImportMode is left at None on some Unity versions and no sub-asset is generated.
                importer.spriteImportMode = SpriteImportMode.Single;
                importer.SaveAndReimport();

                var renderer = go.AddComponent<SpriteRenderer>();
                foreach (var field in new[] { "sprite", "m_Sprite" })
                {
                    renderer.sprite = null;
                    var result = ComponentSerializer.WriteProperties(renderer,
                        JObject.Parse($@"{{""{field}"": {{""assetPath"": ""{path}""}}}}"))[0];
                    Assert.IsTrue(result.Success, result.Error);
                    Assert.IsNotNull(renderer.sprite, field);
                }

                var camera = go.AddComponent<Camera>();
                var wrong = ComponentSerializer.WriteProperties(camera,
                    JObject.Parse($@"{{""m_TargetTexture"": {{""assetPath"": ""{path}""}}}}"))[0];
                Assert.IsFalse(wrong.Success, "a Texture2D in a RenderTexture field is refused, not written as null");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        private sealed class AnyObjectFixture : ScriptableObject
        {
            public UnityEngine.Object Asset;
        }

        [Test]
        public void MeshFieldTakesTheMeshUnderAGameObjectAsset_AndRefusesToGuessBetweenTwo()
        {
            const string folderName = "__KitWrightSubAssetProbe";
            var folder = "Assets/" + folderName;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", folderName);
            var go = new GameObject("__KitWrightSubAssetProbe");
            try
            {
                var path = folder + "/Probe.prefab";
                PrefabUtility.SaveAsPrefabAsset(go, path);
                AssetDatabase.AddObjectToAsset(new Mesh { name = "Lid" }, path);
                AssetDatabase.SaveAssets();

                var filter = go.AddComponent<MeshFilter>();
                var write = JObject.Parse($@"{{""m_Mesh"": {{""assetPath"": ""{path}""}}}}");
                var result = ComponentSerializer.WriteProperties(filter, write)[0];
                Assert.IsTrue(result.Success, result.Error);
                Assert.AreEqual("Lid", filter.sharedMesh.name);

                var holder = ScriptableObject.CreateInstance<AnyObjectFixture>();
                try
                {
                    result = ComponentSerializer.WriteProperties(holder,
                        JObject.Parse($@"{{""Asset"": {{""assetPath"": ""{path}""}}}}"))[0];
                    Assert.IsTrue(result.Success, result.Error);
                    Assert.AreEqual(AssetDatabase.LoadMainAssetAtPath(path), holder.Asset);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(holder);
                }

                AssetDatabase.AddObjectToAsset(new Mesh { name = "Body" }, path);
                AssetDatabase.SaveAssets();
                filter.sharedMesh = null;

                result = ComponentSerializer.WriteProperties(filter, write)[0];
                Assert.IsFalse(result.Success);
                StringAssert.Contains("Lid", result.Error);
                StringAssert.Contains("Body", result.Error);
                Assert.IsNull(filter.sharedMesh);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void AuthoringRoot_ConfinesTheScriptableObjectAndPrefabTools()
        {
            const string folderName = "__KitWrightRootProbe";
            var folder = "Assets/" + folderName;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", folderName);
            var previous = AuthoringRoot.Explicit;
            var go = new GameObject("__KitWrightRootProbe");
            try
            {
                AssetDatabase.CreateFolder(folder, "Root");
                var outside = folder + "/Probe.asset";
                var probe = ScriptableObject.CreateInstance<ScriptableObjectReadProbe>();
                AssetDatabase.CreateAsset(probe, outside);
                var prefab = folder + "/Base.prefab";
                PrefabUtility.SaveAsPrefabAsset(go, prefab);
                AuthoringRoot.Explicit = folder + "/Root";

                foreach (var reply in new[]
                         {
                             ScriptableObjectFunctions.GetScriptableObject(outside),
                             ScriptableObjectFunctions.SetScriptableObjectProperties(outside, @"{""number"": 7}"),
                             PrefabFunctions.CreatePrefabVariant(prefab, folder + "/Variant.prefab"),
                             PrefabFunctions.CreatePrefab(go.name, folder + "/")
                         })
                    Assert.AreEqual("INVALID_PATH", JObject.FromObject(reply).Value<string>("code"));

                Assert.AreEqual(0, probe.number);
                Assert.IsFalse(System.IO.File.Exists(folder + "/Variant.prefab"));

                var created = JObject.FromObject(PrefabFunctions.CreatePrefab(go.name));
                Assert.IsTrue(created.Value<bool>("success"), created.ToString());
                Assert.IsTrue(System.IO.File.Exists(folder + "/Root/" + go.name + ".prefab"));
            }
            finally
            {
                AuthoringRoot.Explicit = previous;
                UnityEngine.Object.DestroyImmediate(go);
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void ReadProperties_AMissingReferenceIsNotReadAsUnassigned()
        {
            var go = new GameObject("__KitWrightMissingRefProbe");
            var mesh = new Mesh();
            try
            {
                var filter = go.AddComponent<MeshFilter>();
                object Read() => ComponentSerializer.ReadProperties(filter, out _).Single(p => p.Name == "m_Mesh").Value;
                Assert.IsNull(Read());

                filter.sharedMesh = mesh;
                UnityEngine.Object.DestroyImmediate(mesh);

                var value = Read();
                Assert.IsNotNull(value);
                Assert.IsTrue(JObject.FromObject(value).Value<bool>("missing"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private sealed class TextValueFixture : ScriptableObject
        {
            public Color Tint;
            public Vector3 Offset;
            public LayerMask Mask;
        }

        [Test]
        public void WriteProperties_TakesColorVectorAndLayerNamesAsText()
        {
            var asset = ScriptableObject.CreateInstance<TextValueFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset, JObject.Parse(
                    @"{""Tint"": ""#FF0000"", ""Offset"": ""0,1,0"", ""Mask"": [""Default"", ""Water""]}"));

                Assert.IsTrue(results.All(r => r.Success), string.Join("; ", results.Select(r => r.Error)));
                Assert.AreEqual(Color.red, asset.Tint);
                Assert.AreEqual(Vector3.up, asset.Offset);
                Assert.AreEqual(LayerMask.GetMask("Default", "Water"), asset.Mask.value);

                results = ComponentSerializer.WriteProperties(asset,
                    JObject.Parse(@"{""Tint"": """", ""Mask"": ""NoSuchLayer""}"));
                Assert.IsTrue(results.All(r => !r.Success));
                StringAssert.Contains("Water", results[1].Error);
                Assert.AreEqual(Color.red, asset.Tint);

                foreach (var blank in new[] { @"""""", @"[""Default"", """"]", "[null]" })
                {
                    var result = ComponentSerializer.WriteProperties(asset, JObject.Parse($@"{{""Mask"": {blank}}}"))[0];
                    Assert.IsFalse(result.Success, blank);
                }
                Assert.AreEqual(LayerMask.GetMask("Default", "Water"), asset.Mask.value);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        // WriteProperties has two callers, so the guard above only half-closed the hole: a typo on
        // an .asset still came back as success, with "asset saved" attached to a write that landed
        // nothing.
        [Test]
        public void SetScriptableObjectProperties_NothingApplied_IsAnError()
        {
            const string folderName = "__KitWrightSoPropertyGuardProbe";
            var folder = "Assets/" + folderName;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", folderName);

            try
            {
                var path = folder + "/Probe.asset";
                AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<ScriptableObjectReadProbe>(), path);

                var allBad = JObject.FromObject(ScriptableObjectFunctions.SetScriptableObjectProperties(
                    path, @"{""noSuchField"": 1}"));
                Assert.IsFalse(allBad.Value<bool>("success"), allBad.ToString());
                Assert.AreEqual("PROPERTY_SET_FAILED", allBad.Value<string>("code"));

                var partial = JObject.FromObject(ScriptableObjectFunctions.SetScriptableObjectProperties(
                    path, @"{""number"": 7, ""noSuchField"": 1}"));
                Assert.IsTrue(partial.Value<bool>("success"), partial.ToString());
                Assert.AreEqual(1, partial["data"].Value<int>("successCount"));
                Assert.AreEqual(1, partial["data"].Value<int>("failCount"));
            }
            finally
            {
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        // NaN/Infinity as a JSON literal, as a string, through the serialized path (m_*) and the
        // reflection fallback (the public property name), and nested in a Color: each is refused on
        // its own, and the finite field after them still lands.
        [Test]
        public void WriteProperties_NonFiniteNumbersAreRefusedPerFieldAndALaterFiniteFieldStillApplies()
        {
            var go = new GameObject("ComponentSerializerNonFiniteProbe");
            try
            {
                var light = go.AddComponent<Light>();
                light.intensity = 1f;
                light.range = 10f;
                light.color = Color.white;

                var results = ComponentSerializer.WriteProperties(light, new JObject
                {
                    ["m_Intensity"] = double.NaN,
                    ["m_Range"] = "Infinity",
                    ["intensity"] = "NaN",
                    ["m_Color"] = new JObject { ["r"] = "NaN", ["g"] = 0, ["b"] = 0 },
                    ["range"] = 25f
                });

                for (var i = 0; i < 4; i++)
                {
                    Assert.IsFalse(results[i].Success, results[i].Field);
                    StringAssert.Contains("finite", results[i].Error, results[i].Field);
                }
                Assert.IsTrue(results[4].Success, results[4].Error);
                Assert.AreEqual(1f, light.intensity);
                Assert.AreEqual(Color.white, light.color);
                Assert.AreEqual(25f, light.range);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // Members left out were written as 0, so {"a":0.5} made a white light black and answered success.
        [Test]
        public void WriteProperties_AColorWithAMissingOrMisspeltMemberIsRefused()
        {
            var go = new GameObject("KwPartialColor");
            try
            {
                var light = go.AddComponent<Light>();
                light.color = Color.white;

                var results = ComponentSerializer.WriteProperties(light, new JObject
                {
                    ["m_Color"] = new JObject { ["a"] = 0.5f },
                    ["color"] = new JObject { ["R"] = 1, ["g"] = 0, ["b"] = 0 }
                });

                Assert.IsFalse(results[0].Success);
                Assert.IsFalse(results[1].Success);
                Assert.AreEqual(Color.white, light.color);

                results = ComponentSerializer.WriteProperties(light, new JObject { ["m_Color"] = new JObject { ["r"] = 1, ["g"] = 0, ["b"] = 0 } });
                Assert.IsTrue(results[0].Success, results[0].Error);
                Assert.AreEqual(Color.red, light.color);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void WriteProperties_NonFiniteVectorAndQuaternionAreRefusedWithoutTouchingTheTransform()
        {
            var go = new GameObject("ComponentSerializerNonFiniteVectorProbe");
            try
            {
                var results = ComponentSerializer.WriteProperties(go.transform, new JObject
                {
                    ["m_LocalPosition"] = new JArray(1, "NaN", 3),
                    ["m_LocalRotation"] = new JObject { ["x"] = 0, ["y"] = 0, ["z"] = 0, ["w"] = double.PositiveInfinity },
                    ["m_LocalScale"] = new JArray(2, 2, 2)
                });

                Assert.IsFalse(results[0].Success);
                Assert.IsFalse(results[1].Success);
                Assert.IsTrue(results[2].Success, results[2].Error);
                Assert.AreEqual(Vector3.zero, go.transform.localPosition);
                Assert.AreEqual(Quaternion.identity, go.transform.localRotation);
                Assert.AreEqual(new Vector3(2f, 2f, 2f), go.transform.localScale);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void WriteProperties_DoubleFieldRefusesNonFiniteButTakesALargeFiniteValue()
        {
            var asset = ScriptableObject.CreateInstance<RoundTripFixture>();
            try
            {
                foreach (var bad in new[] { @"{""Precise"": NaN}", @"{""Precise"": Infinity}", @"{""Precise"": ""-Infinity""}" })
                {
                    var results = ComponentSerializer.WriteProperties(asset, JObject.Parse(bad));

                    Assert.IsFalse(results[0].Success, bad);
                    Assert.AreEqual(0.0, asset.Precise, bad);
                }

                var large = ComponentSerializer.WriteProperties(asset, new JObject { ["Precise"] = 1e300 });

                Assert.IsTrue(large[0].Success, large[0].Error);
                Assert.AreEqual(1e300, asset.Precise);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        private sealed class ExactValueFixture : ScriptableObject
        {
            public int Count;
            public bool Flag;
            public Vector2 Offset;
            public Vector2Int Cell;
        }

        // Each of these was stored as something else (2, (1,2), true) and reported as written.
        [Test]
        public void WriteProperties_AValueTheFieldCannotHoldExactlyIsRefused()
        {
            var asset = ScriptableObject.CreateInstance<ExactValueFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset,
                    JObject.Parse(@"{""Count"": 1.7, ""Flag"": 2, ""Offset"": [1,2,3], ""Cell"": {""x"": 1.5, ""y"": 0}}"));

                Assert.IsTrue(results.All(r => !r.Success), "every one of the four values has to be refused");
                Assert.AreEqual(0, asset.Count);
                Assert.IsFalse(asset.Flag);
                Assert.AreEqual(Vector2.zero, asset.Offset);
                Assert.AreEqual(Vector2Int.zero, asset.Cell);

                results = ComponentSerializer.WriteProperties(asset,
                    JObject.Parse(@"{""Count"": 3.0, ""Flag"": 1, ""Offset"": {""x"": 1, ""y"": 2}, ""Cell"": [4, 5]}"));

                Assert.IsTrue(results.All(r => r.Success), string.Join("; ", results.Select(r => r.Error)));
                Assert.AreEqual(3, asset.Count);
                Assert.IsTrue(asset.Flag);
                Assert.AreEqual(new Vector2(1f, 2f), asset.Offset);
                Assert.AreEqual(new Vector2Int(4, 5), asset.Cell);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Serializable]
        private struct Wave
        {
            public int count;
            public float delay;
        }

        private sealed class NestedFixture : ScriptableObject
        {
            public Wave Single;
            public System.Collections.Generic.List<Wave> Waves = new System.Collections.Generic.List<Wave> { new Wave { count = 1 } };
            public Bounds Area;
            public RectInt Cells;
            public BoundsInt Volume;
        }

        [Test]
        public void ReadProperties_DescendDoesNotRepeatTheMembersOfAWholeValue()
        {
            var go = new GameObject("__KitWrightDescendProbe");
            try
            {
                var names = ComponentSerializer.ReadProperties(go.transform, out _, descend: true)
                    .Select(p => p.Name).ToList();
                CollectionAssert.Contains(names, "m_LocalPosition");
                CollectionAssert.DoesNotContain(names, "m_LocalPosition.x");
                Assert.IsNotNull(ComponentSerializer.ReadProperty(go.transform, "m_LocalPosition.x"),
                    "a dry_run of a member path still has to find it");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void GetScriptableObject_DescendReadsInsideListsAndStructs()
        {
            const string folderName = "__KitWrightSoDescendProbe";
            var folder = "Assets/" + folderName;
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder("Assets", folderName);
            try
            {
                var path = folder + "/Probe.asset";
                AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<NestedFixture>(), path);

                var flat = JObject.FromObject(ScriptableObjectFunctions.GetScriptableObject(path));
                var single = flat["data"]["properties"].First(p => p.Value<string>("Name") == "Single");
                StringAssert.Contains("descend=true", single.Value<string>("Value"));

                var deep = JObject.FromObject(ScriptableObjectFunctions.GetScriptableObject(
                    path, name_filter: "Waves", descend: true));
                var count = deep["data"]["properties"]
                    .First(p => p.Value<string>("Name") == "Waves.Array.data[0].count");
                Assert.AreEqual(1, count.Value<int>("Value"));
            }
            finally
            {
                if (AssetDatabase.IsValidFolder(folder))
                    AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void WriteProperties_StructsListsAndBoundsTakeTheShapesTheyReadAs()
        {
            var asset = ScriptableObject.CreateInstance<NestedFixture>();
            try
            {
                var results = ComponentSerializer.WriteProperties(asset, JObject.Parse(
                    @"{""Single"": {""count"": 3, ""delay"": 1.5}, ""Waves"": [{""count"": 4}, {""count"": 5}],
                       ""Area"": {""center"": {""x"":1,""y"":2,""z"":3}, ""extents"": {""x"":4,""y"":5,""z"":6}},
                       ""Cells"": {""x"":1,""y"":2,""width"":3,""height"":4},
                       ""Volume"": {""position"": {""x"":1,""y"":2,""z"":3}, ""size"": {""x"":4,""y"":5,""z"":6}}}"));

                Assert.IsTrue(results.All(r => r.Success), string.Join("; ", results.Select(r => r.Error)));
                Assert.AreEqual(3, asset.Single.count);
                Assert.AreEqual(1.5f, asset.Single.delay);
                Assert.AreEqual(new[] { 4, 5 }, asset.Waves.Select(w => w.count).ToArray());
                Assert.AreEqual(new Vector3(4, 5, 6), asset.Area.extents);
                Assert.AreEqual(new RectInt(1, 2, 3, 4), asset.Cells);
                Assert.AreEqual(new BoundsInt(1, 2, 3, 4, 5, 6), asset.Volume);

                var read = ComponentSerializer.ReadProperties(asset, out _);
                var back = new JObject();
                foreach (var name in new[] { "Area", "Cells", "Volume" })
                    back[name] = JToken.FromObject(read.Single(p => p.Name == name).Value);
                results = ComponentSerializer.WriteProperties(asset, back);
                Assert.IsTrue(results.All(r => r.Success), string.Join("; ", results.Select(r => r.Error)));

                var bad = ComponentSerializer.WriteProperties(asset,
                    JObject.Parse(@"{""Waves"": [{""count"": 9}, {""cuont"": 9}]}"))[0];
                Assert.IsFalse(bad.Success);
                StringAssert.Contains("cuont", bad.Error);
                StringAssert.Contains("count, delay", bad.Error);
                Assert.AreEqual(new[] { 4, 5 }, asset.Waves.Select(w => w.count).ToArray());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        private enum SmallEnum : byte { Low = 0, High = 255 }
        private enum MaskEnum : uint { None = 0, Top = 0x80000000, All = 0xFFFFFFFF }

        private sealed class NarrowFixture : ScriptableObject
        {
            public byte U8;
            public sbyte I8;
            public short I16;
            public ushort U16;
            public uint U32;
            public SmallEnum Small;
        }

        [TestCase("U8", 0L, 255L)]
        [TestCase("I8", -128L, 127L)]
        [TestCase("I16", -32768L, 32767L)]
        [TestCase("U16", 0L, 65535L)]
        [TestCase("U32", -2147483648L, 4294967295L)]
        public void WriteProperties_AnIntegerPastTheFieldsRangeIsRefusedNotClamped(string field, long min, long max)
        {
            var asset = ScriptableObject.CreateInstance<NarrowFixture>();
            try
            {
                ComponentSerializer.FieldResult Write(long value) =>
                    ComponentSerializer.WriteProperties(asset, new JObject { [field] = value })[0];
                long Held() => new SerializedObject(asset).FindProperty(field).longValue;

                foreach (var edge in new[] { min, max })
                {
                    var result = Write(edge);
                    Assert.IsTrue(result.Success, $"{edge}: {result.Error}");
                }

                var held = Held();
                foreach (var outside in new[] { min - 1, max + 1 })
                {
                    var result = Write(outside);
                    Assert.IsFalse(result.Success, $"{outside} was taken");
                    StringAssert.Contains($"{min}..{max}", result.Error);
                    Assert.AreEqual(held, Held(), $"{outside} changed the field");
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        // Unity logs "Array size must be non-negative", keeps the array and reports nothing.
        [Test]
        public void WriteProperties_ANegativeArraySizeIsRefused()
        {
            var renderer = new GameObject("KwArraySize").AddComponent<MeshRenderer>();
            try
            {
                renderer.sharedMaterials = new Material[2];

                var result = ComponentSerializer.WriteProperties(renderer, new JObject { ["m_Materials.Array.size"] = -1 })[0];

                Assert.IsFalse(result.Success);
                StringAssert.Contains("-1", result.Error);
                Assert.AreEqual(2, renderer.sharedMaterials.Length);
                Assert.IsTrue(ComponentSerializer.WriteProperties(renderer, new JObject { ["m_Materials.Array.size"] = 0 })[0].Success);
                Assert.AreEqual(0, renderer.sharedMaterials.Length);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(renderer.gameObject);
            }
        }

        private sealed class EnumWidthFixture : ScriptableObject
        {
            public SmallEnum Small;
            public MaskEnum Mask;
        }

        // Unity's intValue and enumValueIndex both store 0 for a uint enum's high-bit value.
        [Test]
        public void WriteProperties_AnEnumKeepsAHighBitValueOrIsRefused()
        {
            var asset = ScriptableObject.CreateInstance<EnumWidthFixture>();
            try
            {
                ComponentSerializer.FieldResult Write(string field, JToken value) =>
                    ComponentSerializer.WriteProperties(asset, new JObject { [field] = value })[0];

                foreach (var (value, expected) in new (JToken, MaskEnum)[]
                {
                    (2147483648L, MaskEnum.Top), (-1, MaskEnum.All), (4294967295L, MaskEnum.All),
                    (int.MinValue, MaskEnum.Top), ("None", MaskEnum.None)
                })
                {
                    var result = Write("Mask", value);
                    Assert.IsTrue(result.Success, $"{value}: {result.Error}");
                    Assert.AreEqual(expected, asset.Mask, value.ToString());

                    // As get_component_properties shows it, which shortens most enums to their name.
                    var read = JObject.FromObject(ComponentPropertyFunctions.Lean(
                        ComponentSerializer.ReadProperties(asset, out _).Single(p => p.Name == "Mask")))["Value"];
                    asset.Mask = (MaskEnum)7;
                    Assert.IsTrue(Write("Mask", read).Success, read.ToString());
                    Assert.AreEqual(expected, asset.Mask, "what was read, written back");
                }

                asset.Mask = MaskEnum.Top;
                foreach (var name in new[] { "Top", "All" })
                {
                    // Refused while Unity cannot select it by name; should it learn to, the value has to be right.
                    var result = Write("Mask", name);
                    if (result.Success)
                        Assert.AreEqual(Enum.Parse(typeof(MaskEnum), name), asset.Mask);
                    else
                    {
                        StringAssert.Contains("number", result.Error);
                        Assert.AreEqual(MaskEnum.Top, asset.Mask);
                    }
                }

                Assert.IsFalse(Write("Mask", 4294967296L).Success);
                Assert.IsTrue(Write("Small", 255).Success);
                Assert.IsFalse(Write("Small", 300).Success);
                Assert.IsFalse(Write("Small", -1).Success);
                Assert.AreEqual(SmallEnum.High, asset.Small);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        private sealed class WideIntVectorFixture : ScriptableObject
        {
            public Vector2Int Two;
            public Vector3Int Three;
            public RectInt Rect;
            public BoundsInt Box;
        }

        // Parsed as floats, anything past 2^24 was rounded on the way in.
        [Test]
        public void WriteProperties_IntVectorsKeepEveryDigit()
        {
            var asset = ScriptableObject.CreateInstance<WideIntVectorFixture>();
            try
            {
                var two = new Vector2Int(16777217, int.MaxValue);
                var three = new Vector3Int(100000001, -16777219, int.MinValue);
                var rect = new RectInt(16777217, 33554435, 7, int.MaxValue);
                var box = new BoundsInt(new Vector3Int(16777217, 2, 3), new Vector3Int(100000001, 5, 6));
                asset.Two = two;
                asset.Three = three;
                asset.Rect = rect;
                asset.Box = box;

                var read = ComponentSerializer.ReadProperties(asset, out _);
                var back = new JObject();
                foreach (var name in new[] { "Two", "Three", "Rect", "Box" })
                    back[name] = JToken.FromObject(read.Single(p => p.Name == name).Value);
                asset.Two = default;
                asset.Three = default;
                asset.Rect = default;
                asset.Box = default;

                var results = ComponentSerializer.WriteProperties(asset, back);

                Assert.IsTrue(results.All(r => r.Success), string.Join("; ", results.Select(r => r.Error)));
                Assert.AreEqual(two, asset.Two);
                Assert.AreEqual(three, asset.Three);
                Assert.AreEqual(rect, asset.Rect);
                Assert.AreEqual(box, asset.Box);

                Assert.IsTrue(ComponentSerializer.WriteProperties(asset, new JObject { ["Two"] = "16777217,-3" })[0].Success);
                Assert.AreEqual(new Vector2Int(16777217, -3), asset.Two);

                foreach (var bad in new[]
                {
                    @"{""Two"": [2147483648, 0]}", @"{""Two"": [16777216.5, 0]}",
                    @"{""Rect"": {""x"": 1, ""y"": 2, ""width"": 3}}",
                    @"{""Box"": {""position"": [1, 2, 3], ""size"": [1, 2, 3000000000]}}"
                })
                    Assert.IsFalse(ComponentSerializer.WriteProperties(asset, JObject.Parse(bad))[0].Success, bad);
                Assert.AreEqual(rect, asset.Rect);
                Assert.AreEqual(box, asset.Box);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        private sealed class InfiniteFixture : ScriptableObject
        {
            public float m_BreakForce = 1f;
            public float Reach = float.PositiveInfinity;
            public double Floor = double.NegativeInfinity;
            public float Plain = 1f;
        }

        // A joint's default break force is Infinity: it was shown but could not be written back or restored.
        [Test]
        public void WriteProperties_TakesInfinityForABreakForceAndForAFieldThatHoldsIt()
        {
            var asset = ScriptableObject.CreateInstance<InfiniteFixture>();
            try
            {
                var back = new JObject();
                foreach (var property in ComponentSerializer.ReadProperties(asset, out _))
                    if (property.Name == "Reach" || property.Name == "Floor")
                        back[property.Name] = JToken.FromObject(property.Value.ToString());
                back["m_BreakForce"] = "Infinity";

                var results = ComponentSerializer.WriteProperties(asset, back);

                Assert.IsTrue(results.All(r => r.Success), string.Join("; ", results.Select(r => r.Error)));
                Assert.IsTrue(float.IsPositiveInfinity(asset.m_BreakForce));
                Assert.IsTrue(float.IsPositiveInfinity(asset.Reach));
                Assert.IsTrue(double.IsNegativeInfinity(asset.Floor));

                results = ComponentSerializer.WriteProperties(asset, JObject.Parse(
                    @"{""Plain"": ""Infinity"", ""Reach"": ""-Infinity"", ""m_BreakForce"": ""-Infinity"", ""Floor"": ""NaN""}"));

                Assert.IsTrue(results.All(r => !r.Success), "no field may be poisoned by a value it never held");
                Assert.AreEqual(1f, asset.Plain);
                Assert.IsTrue(float.IsPositiveInfinity(asset.Reach));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        // "color" goes through the property, "m_Color" through the serialized field.
        [TestCase("color")]
        [TestCase("m_Color")]
        public void WriteProperties_TakesAColorAsTextOrArray(string property)
        {
            var go = new GameObject("KwColorText");
            try
            {
                var light = go.AddComponent<Light>();
                ComponentSerializer.FieldResult Write(JToken value) =>
                    ComponentSerializer.WriteProperties(light, new JObject { [property] = value })[0];

                foreach (var (value, expected) in new (JToken, Color)[]
                {
                    ("#00FFFF", Color.cyan), ("red", Color.red), ("0,0,1", Color.blue),
                    (new JArray(0, 1, 0), Color.green), (new JArray(1, 0, 0, 0.5f), new Color(1, 0, 0, 0.5f))
                })
                {
                    var result = Write(value);
                    Assert.IsTrue(result.Success, $"{value}: {result.Error}");
                    Assert.AreEqual(expected, light.color, value.ToString());
                }

                foreach (var bad in new JToken[] { "nope", "", new JArray(), new JArray(1, 0), new JArray(1, 0, 0, 1, 1), new JArray("a", 0, 0) })
                    Assert.IsFalse(Write(bad).Success, bad.ToString());
                StringAssert.Contains("color name", Write("nope").Error);
                Assert.AreEqual(new Color(1, 0, 0, 0.5f), light.color, "a refused color must not be written");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }

    internal sealed class ScriptableObjectReadProbe : ScriptableObject
    {
        public int number;
        public string label;
    }
}
