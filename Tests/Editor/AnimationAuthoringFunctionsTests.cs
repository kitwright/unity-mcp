// Copyright (C) KitWright. Licensed under MIT.

#if KITWRIGHT_ANIMATION
using System.Globalization;
using System.Linq;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    public sealed class AnimationAuthoringFunctionsTests
    {
        private const string Folder = "Assets/__KwAnimAuthoringTests";
        private const string ControllerPath = Folder + "/Ctrl.controller";
        private const string ClipPath = Folder + "/Clip.anim";

        [SetUp]
        public void SetUp()
        {
            AnimationFunctions.CreateAnimatorController("Ctrl", Folder + "/");
            AssetDatabase.CreateAsset(new AnimationClip(), ClipPath);
        }

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.Refresh();
        }

        private static AnimatorController Controller() =>
            AssetDatabase.LoadAssetAtPath<AnimatorController>(ControllerPath);

        private static AnimatorStateMachine StateMachine() => Controller().layers[0].stateMachine;

        [Test]
        public void AddAnimatorParameter_LandsWithItsDefaultValue()
        {
            AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float", "0.5");

            var parameter = Controller().parameters.Single(p => p.name == "Speed");
            Assert.AreEqual(AnimatorControllerParameterType.Float, parameter.type);
            Assert.AreEqual(0.5f, parameter.defaultFloat, 0.0001f);
        }

        // The editor runs under the OS culture, and float.Parse(string) allows group separators, so on a
        // German machine "0.5" used to land as 5 with no exception to catch. The test above only passes
        // because the machine running it happens to use a dot.
        [Test]
        public void AddAnimatorParameter_ReadsItsDefaultValueTheSameUnderAnyCulture()
        {
            var previous = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            try
            {
                AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float", "0.5");

                Assert.AreEqual(0.5f, Controller().parameters.Single(p => p.name == "Speed").defaultFloat, 0.0001f);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Test]
        public void AddAnimatorParameter_RejectsADefaultValueThatIsNotANumber()
        {
            StringAssert.Contains("INVALID_DEFAULT_VALUE",
                AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float", "fast"));
        }

        [Test]
        public void AddAnimatorParameter_RefusedForItsDefaultValue_LeavesNoParameterBehind()
        {
            AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float", "fast");

            // The parameter used to be added before the value was parsed, so the refusal left it on
            // the controller - and the retry below answered PARAMETER_EXISTS, with no way forward
            // through the tool at all.
            Assert.IsEmpty(Controller().parameters.Where(p => p.name == "Speed"));

            AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float", "0.5");

            Assert.AreEqual(0.5f, Controller().parameters.Single(p => p.name == "Speed").defaultFloat, 0.0001f);
        }

        [Test]
        public void AddAnimatorParameter_RejectsADuplicateInsteadOfAddingASecond()
        {
            AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float");

            StringAssert.Contains("PARAMETER_EXISTS",
                AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float"));
            Assert.AreEqual(1, Controller().parameters.Count(p => p.name == "Speed"));
        }

        // create_animator_controller leaves an empty state machine, so "the asset exists" says nothing
        // about whether a state, its clip and the entry point actually got set.
        [Test]
        public void AddAnimatorState_BindsTheClipAndCanClaimTheDefaultState()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "Run", ClipPath, 0, make_default: true);

            var stateMachine = StateMachine();
            var run = stateMachine.states.Single(s => s.state.name == "Run").state;
            Assert.AreEqual(ClipPath, AssetDatabase.GetAssetPath(run.motion));
            Assert.AreEqual("Run", stateMachine.defaultState.name);
        }

        [Test]
        public void AddAnimatorState_MissingClipIsAnErrorNotAStateWithNoMotion()
        {
            var refused = AnimationFunctions.AddAnimatorState(ControllerPath, "Run", Folder + "/NoSuch.anim");
            StringAssert.Contains("ANIMATION_CLIP_NOT_FOUND", refused);
            StringAssert.Contains("find_assets", refused, "With no clip to pick, the hint must say how to find one.");
            StringAssert.Contains("create_asset", refused, "A clip that does not exist yet has to be created.");
        }

        [Test]
        public void AddAnimatorTransition_CarriesItsConditionAndTiming()
        {
            AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float");
            AnimationFunctions.AddAnimatorState(ControllerPath, "Idle");
            AnimationFunctions.AddAnimatorState(ControllerPath, "Run");

            AnimationFunctions.AddAnimatorTransition(ControllerPath, "Idle", "Run",
                "[{\"parameter\":\"Speed\",\"mode\":\"Greater\",\"threshold\":0.1}]", 0, false, 0.25f);

            var idle = StateMachine().states.Single(s => s.state.name == "Idle").state;
            var transition = idle.transitions.Single();
            Assert.AreEqual("Run", transition.destinationState.name);
            Assert.AreEqual(0.25f, transition.duration, 0.0001f);

            var condition = transition.conditions.Single();
            Assert.AreEqual("Speed", condition.parameter);
            Assert.AreEqual(AnimatorConditionMode.Greater, condition.mode);
            Assert.AreEqual(0.1f, condition.threshold, 0.0001f);
        }

        [Test]
        public void AddAnimatorTransition_WithExitTimeWaitsForTheWholeClip()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "Attack");
            AnimationFunctions.AddAnimatorState(ControllerPath, "Idle");

            AnimationFunctions.AddAnimatorTransition(ControllerPath, "Attack", "Idle", has_exit_time: true);

            var transition = FindState(StateMachine(), "Attack").transitions.Single();
            Assert.IsTrue(transition.hasExitTime);
            Assert.AreEqual(1f, transition.exitTime, 0.0001f);
        }

        // Unity drops a condition naming an unknown parameter without a word, leaving a transition that
        // never fires. Refusing the call is the whole reason the guard exists.
        [Test]
        public void AddAnimatorTransition_UnknownParameterIsRejectedNotSilentlyDropped()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "Idle");
            AnimationFunctions.AddAnimatorState(ControllerPath, "Run");

            var message = AnimationFunctions.AddAnimatorTransition(ControllerPath, "Idle", "Run",
                "[{\"parameter\":\"Ghost\",\"mode\":\"Greater\",\"threshold\":0.1}]");

            StringAssert.Contains("PARAMETER_NOT_FOUND", message);
        }

        [Test]
        public void AddAnimatorTransition_RefusedForItsConditions_LeavesNoTransitionBehind()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "Idle");
            AnimationFunctions.AddAnimatorState(ControllerPath, "Run");
            AnimationFunctions.AddAnimatorParameter(ControllerPath, "Speed", "float");

            // The first condition is good and the second names nothing. The transition used to be
            // created before any of this was read, so the refusal left it in place carrying the
            // first condition alone - a rule nobody asked for, on a call that reported failure.
            var message = AnimationFunctions.AddAnimatorTransition(ControllerPath, "Idle", "Run",
                "[{\"parameter\":\"Speed\",\"mode\":\"Greater\",\"threshold\":0.1}," +
                "{\"parameter\":\"Ghost\",\"mode\":\"If\"}]");

            StringAssert.Contains("PARAMETER_NOT_FOUND", message);
            Assert.IsEmpty(FindState(StateMachine(), "Idle").transitions,
                "A refused call must not leave a transition on the source state.");

            // Malformed JSON has to behave the same way.
            var notJson = AnimationFunctions.AddAnimatorTransition(ControllerPath, "Idle", "Run", "not json");
            StringAssert.Contains("INVALID_CONDITIONS_JSON", notJson);
            StringAssert.Contains("threshold", notJson, "The refusal shows the shape conditions take.");
            Assert.IsEmpty(FindState(StateMachine(), "Idle").transitions);
        }

        private static AnimatorState FindState(AnimatorStateMachine machine, string name) =>
            machine.states.Single(s => s.state.name == name).state;

        [Test]
        public void AddAnimatorTransition_AnyStateTransitionAttachesToTheMachineNotAState()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "Hit");

            AnimationFunctions.AddAnimatorTransition(ControllerPath, "any", "Hit", has_exit_time: true);

            Assert.AreEqual("Hit", StateMachine().anyStateTransitions.Single().destinationState.name);
        }

        [Test]
        public void AddAnimatorTransition_WithNoConditionAndNoExitTimeIsRefused_UnityWouldIgnoreIt()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "A");
            AnimationFunctions.AddAnimatorState(ControllerPath, "B");
            var routes = new[] { ("A", "B"), ("any", "B"), ("A", "exit") };

            foreach (var (from, to) in routes)
                foreach (var conditions in new[] { null, "", "[]" })
                    StringAssert.Contains("INVALID_TRANSITION",
                        AnimationFunctions.AddAnimatorTransition(ControllerPath, from, to, conditions), from + " " + to);

            Assert.IsEmpty(FindState(StateMachine(), "A").transitions);
            Assert.IsEmpty(StateMachine().anyStateTransitions);

            foreach (var (from, to) in routes)
                StringAssert.StartsWith("Added transition",
                    AnimationFunctions.AddAnimatorTransition(ControllerPath, from, to, has_exit_time: true));
        }

        [Test]
        public void AddAnimatorTransition_ReachesSubStateMachineStatesByTheNameTheListingGives()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "A");
            var sub = StateMachine().AddStateMachine("Sub");
            var deep = sub.AddState("Deep");
            var deeper = sub.AddStateMachine("In").AddState("Deeper");

            var listing = JsonConvert.SerializeObject(AnimationInspectFunctions.GetAnimatorController(ControllerPath));
            StringAssert.Contains("Sub/In/Deeper", listing);

            AnimationFunctions.AddAnimatorTransition(ControllerPath, "A", "Sub/Deep", has_exit_time: true);
            AnimationFunctions.AddAnimatorTransition(ControllerPath, "Sub/In/Deeper", "A", has_exit_time: true);

            Assert.AreSame(deep, FindState(StateMachine(), "A").transitions.Single().destinationState);
            Assert.AreEqual("A", deeper.transitions.Single().destinationState.name);

            foreach (var missing in new[] { "Nope/Deep", "Sub/Nope", "Sub/", "Deep" })
                StringAssert.Contains("STATE_NOT_FOUND",
                    AnimationFunctions.AddAnimatorTransition(ControllerPath, "A", missing, has_exit_time: true), missing);
        }

        [Test]
        public void AnimationAnswers_UseADotUnderACommaCulture()
        {
            AnimationFunctions.AddAnimatorState(ControllerPath, "Hit");
            string Text(object answer) => answer as string ?? JObject.FromObject(answer).ToString();
            using (new CommaCulture())
            {
                StringAssert.Contains("duration=0.25", AnimationFunctions.AddAnimatorTransition(ControllerPath, "any", "Hit", has_exit_time: true));
                StringAssert.Contains("-0.5", Text(
                    AnimationFunctions.AddAnimatorTransition(ControllerPath, "any", "Hit", duration: -0.5f)));
                StringAssert.Contains("\"1.5\"", Text(
                    AnimationInspectFunctions.AddAnimatorLayer(ControllerPath, "Upper", weight: 1.5f)));
                StringAssert.Contains("length is now 1.5s", Text(UnityCliAssetFunctions.SetAnimationCurve(
                    ClipPath, "Transform", "m_LocalPosition.x", "[{\"time\":0,\"value\":0},{\"time\":1.5,\"value\":1}]")));
                StringAssert.Contains("\"-0.5\"", Text(LightingFunctions.SetLightingSettings(fog_density: -0.5f)));
            }
        }

        // A new clip has length 0; a curve is what makes it an animation.
        [Test]
        public void SetAnimationCurve_GivesTheClipRealLengthAndABinding()
        {
            UnityCliAssetFunctions.SetAnimationCurve(ClipPath, "Transform", "m_LocalPosition.x",
                "[{\"time\":0,\"value\":0},{\"time\":0.5,\"value\":3},{\"time\":1,\"value\":0}]");

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(ClipPath);
            Assert.AreEqual(1f, clip.length, 0.0001f);

            var binding = AnimationUtility.GetCurveBindings(clip).Single();
            Assert.AreEqual("m_LocalPosition.x", binding.propertyName);
            Assert.AreEqual(3, AnimationUtility.GetEditorCurve(clip, binding).length);
        }

        // Fourth tool in this shape: add_animator_parameter and add_animator_transition wrote before
        // validating too. AddState lands on the controller, so a clip_path typo used to leave the
        // state behind - and the retry with a corrected path then answered STATE_EXISTS, which left
        // no way forward through the tool at all.
        [Test]
        public void AddAnimatorState_RefusedForItsClip_LeavesNoStateBehind()
        {
            StringAssert.Contains("ANIMATION_CLIP_NOT_FOUND",
                AnimationFunctions.AddAnimatorState(ControllerPath, "Walk", Folder + "/NoSuch.anim"));

            Assert.IsEmpty(StateMachine().states, "A refused add must not leave the state on the controller.");

            // The retry a caller would actually make has to work.
            AnimationFunctions.AddAnimatorState(ControllerPath, "Walk", ClipPath);
            Assert.AreEqual("Walk", FindState(StateMachine(), "Walk").name);
        }

        [Test]
        public void AClipFileHoldingSeveralClips_NeedsClipName()
        {
            const string path = Folder + "/Idle.asset";
            var idle = new AnimationClip { name = "Idle" };
            AssetDatabase.CreateAsset(idle, path);
            AssetDatabase.AddObjectToAsset(new AnimationClip { name = "Run" }, idle);
            AssetDatabase.SaveAssetIfDirty(idle);
            AssetDatabase.ImportAsset(path);

            var refused = AnimationFunctions.AddAnimatorState(ControllerPath, "Run", path);
            StringAssert.Contains("AMBIGUOUS_CLIP", refused);
            StringAssert.Contains("\"Idle\"", refused);
            StringAssert.Contains("\"Run\"", refused);
            Assert.IsEmpty(StateMachine().states);
            StringAssert.Contains("AMBIGUOUS_CLIP", JsonConvert.SerializeObject(AnimationInspectFunctions.GetAnimationClip(path)));
            StringAssert.Contains("ANIMATION_CLIP_NOT_FOUND",
                AnimationFunctions.AddAnimatorState(ControllerPath, "Run", path, clip_name: "Jump"));

            AnimationFunctions.AddAnimatorState(ControllerPath, "Run", path, clip_name: "Run");

            Assert.AreEqual("Run", FindState(StateMachine(), "Run").motion.name);
        }

        [Test]
        public void GetAnimationClip_CapsTheKeysItReturns()
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(ClipPath);
            var keys = Enumerable.Range(0, 1500).Select(i => new Keyframe(i, i)).ToArray();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition.x"), new AnimationCurve(keys));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Arm", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 1));

            var data = JObject.FromObject(AnimationInspectFunctions.GetAnimationClip(ClipPath, true))["data"];

            Assert.AreEqual(1000, data["bindings"].Sum(b => b["keys"].Count()));
            Assert.AreEqual(502, (int)data["omittedKeys"]);
            Assert.IsTrue((bool)data["truncated"]);

            var arm = JObject.FromObject(AnimationInspectFunctions.GetAnimationClip(ClipPath, true, filter: "arm"))["data"];
            Assert.AreEqual(2, arm["bindings"].Single()["keys"].Count());
            Assert.IsFalse((bool)arm["truncated"]);
        }

        [Test]
        public void SetAnimationCurve_TakesBackSteppedAndWeightedKeysAsGetAnimationClipShowsThem()
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(ClipPath);
            var curves = new[]
            {
                new AnimationCurve(new Keyframe(0, 0, 0, float.PositiveInfinity), new Keyframe(1, 10, float.PositiveInfinity, 0)),
                new AnimationCurve(new Keyframe(0, 0, 0, float.NegativeInfinity), new Keyframe(1, 10, float.NegativeInfinity, 0)),
                new AnimationCurve(
                    new Keyframe(0, 0, 0, 0, 0, 0.9f) { weightedMode = WeightedMode.Out },
                    new Keyframe(1, 10, 0, 0, 0.8f, 0) { weightedMode = WeightedMode.In })
            };
            var bindings = new[] { "x", "y", "z" }
                .Select(axis => EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition." + axis)).ToArray();
            for (var i = 0; i < 3; i++) AnimationUtility.SetEditorCurve(clip, bindings[i], curves[i]);

            float[] Samples(int i)
            {
                var curve = AnimationUtility.GetEditorCurve(clip, bindings[i]);
                return new[] { 0.1f, 0.25f, 0.5f, 0.75f, 0.9f }.Select(curve.Evaluate).ToArray();
            }

            var before = Enumerable.Range(0, 3).Select(Samples).ToArray();
            var read = JObject.FromObject(AnimationInspectFunctions.GetAnimationClip(ClipPath, true))["data"]["bindings"];

            for (var i = 0; i < 3; i++)
            {
                var binding = read.Single(b => (string)b["property"] == bindings[i].propertyName);
                AnimationUtility.SetEditorCurve(clip, bindings[i], null);

                UnityCliAssetFunctions.SetAnimationCurve(ClipPath, "Transform", bindings[i].propertyName, binding["keys"].ToString());

                Assert.That(Samples(i), Is.EqualTo(before[i]).Within(0.001f), bindings[i].propertyName);
            }

            // weightedMode alone gets the weights the curve editor gives a key, not 0.
            UnityCliAssetFunctions.SetAnimationCurve(ClipPath, "Transform", "m_LocalPosition.x",
                "[{\"time\":0,\"value\":0,\"outTangent\":0,\"weightedMode\":\"Out\"},{\"time\":1,\"value\":10,\"inTangent\":0,\"weightedMode\":\"In\"}]");
            var weighted = AnimationUtility.GetEditorCurve(clip, bindings[0]);
            Assert.AreEqual(1f / 3f, weighted.keys[0].outWeight, 0.0001f);
            Assert.AreEqual(1f / 3f, weighted.keys[1].inWeight, 0.0001f);
        }

        [Test]
        public void GetAnimationClip_ListsTheSpritesOfAFlipbook()
        {
            var texture = new Texture2D(4, 4);
            AssetDatabase.CreateAsset(texture, Folder + "/Sheet.asset");
            var sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), Vector2.zero);
            sprite.name = "Frame0";
            AssetDatabase.AddObjectToAsset(sprite, texture);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(ClipPath);
            AnimationUtility.SetObjectReferenceCurve(clip,
                EditorCurveBinding.PPtrCurve(string.Empty, typeof(SpriteRenderer), "m_Sprite"),
                new[] { new ObjectReferenceKeyframe { time = 0.5f, value = sprite } });

            var data = JObject.FromObject(AnimationInspectFunctions.GetAnimationClip(ClipPath, true))["data"];

            var key = data["objectReferenceBindings"].Single()["keys"].Single();
            Assert.AreEqual("Frame0", (string)key["asset"]);
            Assert.AreEqual(0.5f, (float)key["time"], 0.0001f);
        }

        [Test]
        public void SetAnimationCurve_MalformedKeysAreRejectedInsteadOfWritingAnEmptyCurve()
        {
            StringAssert.Contains("INVALID_KEYFRAME", JsonConvert.SerializeObject(
                UnityCliAssetFunctions.SetAnimationCurve(ClipPath, "Transform", "m_LocalPosition.x", "[{\"time\":0}]")));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(ClipPath);
            Assert.IsEmpty(AnimationUtility.GetCurveBindings(clip));
        }
    }
}
#endif
