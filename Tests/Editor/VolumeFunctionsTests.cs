// Copyright (C) KitWright. Licensed under MIT.

using KitWright.Editor.Tools.Builtins;
using NUnit.Framework;
using UnityEngine;
#if KITWRIGHT_URP
using UnityEngine.Rendering.Universal;
#endif

namespace KitWright.Editor.Tests
{
    public sealed class VolumeFunctionsTests
    {
#if KITWRIGHT_URP
        [Test]
        public void ResolveOverrideType_KnownEffectsCaseInsensitive()
        {
            Assert.AreEqual(typeof(Bloom), VolumeFunctions.ResolveOverrideType("bloom"));
            Assert.AreEqual(typeof(Tonemapping), VolumeFunctions.ResolveOverrideType("Tonemapping"));
            Assert.AreEqual(typeof(Vignette), VolumeFunctions.ResolveOverrideType("VIGNETTE"));
        }

        [Test]
        public void PostProcessingWarning_NamesACameraThatDoesNotRenderIt()
        {
            var go = new GameObject("KwNoPostCamera");
            try
            {
                var camera = go.AddComponent<Camera>();
                var warning = VolumeFunctions.PostProcessingWarning(new[] { camera }, 0);
                StringAssert.Contains("KwNoPostCamera", warning);
                StringAssert.Contains("add_component", warning);
                Assert.IsNull(go.GetComponent<UniversalAdditionalCameraData>(), "Looking must not add the component.");

                var data = go.AddComponent<UniversalAdditionalCameraData>();
                StringAssert.DoesNotContain("add_component", VolumeFunctions.PostProcessingWarning(new[] { camera }, 0));

                data.renderPostProcessing = true;
                Assert.IsNull(VolumeFunctions.PostProcessingWarning(new[] { camera }, 0));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void PostProcessingWarning_NamesTheVolumeMaskThatLeavesTheVolumeOut()
        {
            var go = new GameObject("KwMaskCamera");
            var other = new GameObject("KwNoPostCamera");
            try
            {
                var camera = go.AddComponent<Camera>();
                var data = go.AddComponent<UniversalAdditionalCameraData>();
                data.renderPostProcessing = true;
                data.volumeLayerMask = 1 << 5;
                var cameras = new[] { other.AddComponent<Camera>(), camera };

                Assert.IsNull(VolumeFunctions.PostProcessingWarning(cameras, 5));

                var warning = VolumeFunctions.PostProcessingWarning(cameras, 0);
                StringAssert.Contains("'Default'", warning);
                StringAssert.Contains("m_VolumeLayerMask", warning);
                StringAssert.Contains("'KwMaskCamera'", warning, "The camera that renders post-processing is the one to change.");

                data.volumeLayerMask = 1 | 1 << 5;
                Assert.IsNull(VolumeFunctions.PostProcessingWarning(cameras, 0));

                data.volumeLayerMask = 1 << 31;
                Assert.IsNull(VolumeFunctions.PostProcessingWarning(cameras, 31), "The highest layer makes the mask negative.");
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(other);
            }
        }

        [Test]
        public void ResolveOverrideType_UnknownReturnsNull()
        {
            Assert.IsNull(VolumeFunctions.ResolveOverrideType("NotAnEffect_ZZZ"));
        }

        [Test]
        public void ResolveOverrideType_EmptyReturnsNull()
        {
            Assert.IsNull(VolumeFunctions.ResolveOverrideType(""));
            Assert.IsNull(VolumeFunctions.ResolveOverrideType(null));
        }
#else
        [Test]
        public void WithoutUrp_ReturnsUrpRequiredError()
        {
            dynamic r = VolumeFunctions.CreateVolume();
            Assert.AreEqual("URP_REQUIRED", (string)r.code);
        }
#endif
    }
}
