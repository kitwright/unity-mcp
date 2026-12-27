// Copyright (C) KitWright. Licensed under MIT.

using System.Linq;
using KitWright.Editor.Tools.Builtins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    public sealed class ProjectSettingsFunctionsTests
    {
        // TimeManager rather than the more obvious PhysicsManager: the tool works on any settings page,
        // so its test should not disappear along with an optional module.
        private const string Singleton = "TimeManager";

        private float _originalTimeScale;

        [SetUp]
        public void SetUp() => _originalTimeScale = Time.timeScale;

        // Restore through the tool, not through Time.timeScale: the setter moves the live value but
        // leaves the project file holding the test's value until Unity next saves.
        [TearDown]
        public void TearDown() => ProjectSettingsFunctions.SetProjectSettings(
            Singleton, $"{{\"m_TimeScale\": {_originalTimeScale}}}");

        // The whole tool rests on one assumption the compiler cannot check: a SerializedObject over a
        // native settings singleton actually moves the live value, not a detached copy.
        [Test]
        public void SetProjectSettings_WriteReachesTheLiveSingleton()
        {
            var result = ProjectSettingsFunctions.SetProjectSettings(
                Singleton, "{\"m_TimeScale\": 0.25}").ToString();

            StringAssert.Contains("Applied 1 of 1", result);
            Assert.AreEqual(0.25f, Time.timeScale, 0.0001f);
        }

        [Test]
        public void SetProjectSettings_UnknownPathFailsLoudlyInsteadOfReportingSuccess()
        {
            var result = ProjectSettingsFunctions.SetProjectSettings(
                Singleton, "{\"m_NoSuchTimeField\": 1}").ToString();

            StringAssert.Contains("PROPERTY_SET_FAILED", result);
            Assert.AreEqual(_originalTimeScale, Time.timeScale, 0.0001f);
        }

        [Test]
        public void SetProjectSettings_DryRunReportsTheChangeAndWritesNothing()
        {
            var result = JObject.Parse(JsonConvert.SerializeObject(ProjectSettingsFunctions.SetProjectSettings(
                Singleton, "{\"m_TimeScale\": 0.25, \"m_NoSuchTimeField\": 1}", dry_run: true)));

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var field = result["data"]["fields"].Single();
            Assert.AreEqual("m_TimeScale", field.Value<string>("field"));
            Assert.AreEqual(_originalTimeScale, field.Value<float>("current"), 0.0001f);
            Assert.AreEqual(0.25f, field.Value<float>("requested"), 0.0001f);
            CollectionAssert.AreEqual(new[] { "m_NoSuchTimeField" }, result["data"]["notFound"].Select(t => (string)t).ToArray());
            Assert.AreEqual(_originalTimeScale, Time.timeScale, 0.0001f, "dry_run must not write.");

            StringAssert.Contains("PROPERTY_SET_FAILED", JsonConvert.SerializeObject(
                ProjectSettingsFunctions.SetProjectSettings(Singleton, "{\"m_NoSuchTimeField\": 1}", dry_run: true)));
        }

        // The dump is how an agent discovers the paths the writer takes, so anything the writer can
        // reach has to appear here. Hidden properties used to be missing from it entirely.
        [Test]
        public void GetProjectSettings_DumpIncludesPropertiesTheInspectorHides()
        {
            var dump = JObject.Parse(JsonConvert.SerializeObject(ProjectSettingsFunctions.GetProjectSettings(Singleton)));

            var names = dump["data"]["properties"].Select(p => p["Name"].Value<string>()).ToArray();
            CollectionAssert.Contains(names, "m_ObjectHideFlags");
            CollectionAssert.Contains(names, "m_TimeScale");
        }

        [Test]
        public void GetProjectSettings_NameFilterAndCursorReachPastTheFirstPage()
        {
            string[] Names(string singleton, string filter, int cursor) =>
                JObject.Parse(JsonConvert.SerializeObject(ProjectSettingsFunctions.GetProjectSettings(singleton, filter, cursor)))
                    ["data"]["properties"].Select(p => p["Name"].Value<string>()).ToArray();

            CollectionAssert.AreEqual(new[] { "m_TimeScale" }, Names(Singleton, "timescale", 0));

            var first = Names("PlayerSettings", null, 0);
            var second = Names("PlayerSettings", null, first.Length);
            Assert.IsNotEmpty(second);
            CollectionAssert.IsEmpty(first.Intersect(second));
        }

        [Test]
        public void SetProjectSettings_UnknownSingletonIsReportedNotSilentlySkipped()
        {
            StringAssert.Contains("SETTINGS_SINGLETON_NOT_FOUND",
                ProjectSettingsFunctions.SetProjectSettings("NoSuchManager", "{\"m_TimeScale\": 1}").ToString());
        }
    }
}
