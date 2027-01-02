// Copyright (C) KitWright. Licensed under MIT.

using System.Collections;
using KitWright.Editor.Tools.Helpers;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace KitWright.Editor.Tests
{
    public sealed class DontDestroyOnLoadSearchTests
    {
        private const string ProbeName = "KitWrightDontDestroyOnLoadProbeTarget";

        [Test]
        public void DontDestroyOnLoadScene_IsInvalidOutsidePlayMode()
        {
            Assert.IsFalse(ObjectsHelper.DontDestroyOnLoadScene().IsValid(),
                "There is no DontDestroyOnLoad scene in edit mode, so the probe must not run.");
        }

        [UnityTest]
        public IEnumerator SearchFindsAnObjectParkedInDontDestroyOnLoad()
        {
            yield return new EnterPlayMode();

            var probe = new GameObject(ProbeName);
            Object.DontDestroyOnLoad(probe);

            Assert.IsTrue(Application.isPlaying, "EnterPlayMode did not take effect.");
            Assert.AreEqual("DontDestroyOnLoad", probe.scene.name);

            var byName = ObjectsHelper.FindObjects(ProbeName, ObjectsHelper.MethodByName,
                findAll: true, searchInactive: false);

            Assert.IsNotEmpty(byName, "by_name went blind to the DontDestroyOnLoad scene.");
            Assert.Contains(probe, byName);

            yield return new ExitPlayMode();
        }
    }
}
