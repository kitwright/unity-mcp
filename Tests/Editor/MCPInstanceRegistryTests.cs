// Copyright (C) KitWright. Licensed under MIT.

using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.DI;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    // The JSON files are the interface — nothing in the package reads them back, they exist for a
    // person or an agent pointing an MCP client at the right port. So the assertions read the
    // directory the same way that reader would.
    public sealed class MCPInstanceRegistryTests
    {
        private const string ProjectA = "C:/Projects/Alpha";
        private const string ProjectB = "C:/Projects/Beta";
        private const int DeadPid = int.MaxValue;

        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "KitWrightInstanceRegistryTests", Path.GetRandomFileName());
            Directory.CreateDirectory(_root);
            MCPInstanceRegistry.RootOverride = _root;
        }

        [TearDown]
        public void TearDown()
        {
            MCPInstanceRegistry.RootOverride = null;
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }

        private JObject[] Entries() =>
            Directory.GetFiles(_root, "*.json").Select(f => JObject.Parse(File.ReadAllText(f))).ToArray();

        [Test]
        public void PublishWritesThePortAndProjectForThisEditor()
        {
            MCPInstanceRegistry.Publish(8765, ProjectA, "Alpha", "identity-a");

            var entry = Entries().Single();

            Assert.AreEqual(8765, (int)entry["port"]);
            Assert.AreEqual(ProjectA, (string)entry["projectPath"]);
            Assert.AreEqual("Alpha", (string)entry["projectName"]);
            Assert.AreEqual("identity-a", (string)entry["projectIdentity"]);
            Assert.Greater((int)entry["pid"], 0);
        }

        [Test]
        public void TwoProjectsGetSeparateEntries()
        {
            MCPInstanceRegistry.Publish(8765, ProjectA, "Alpha", "identity-a");
            MCPInstanceRegistry.Publish(8766, ProjectB, "Beta", "identity-b");

            var ports = Entries().Select(e => (int)e["port"]).OrderBy(p => p).ToArray();

            Assert.AreEqual(new[] { 8765, 8766 }, ports);
        }

        [Test]
        public void RepublishingTheSameProjectOverwritesRatherThanAccumulates()
        {
            MCPInstanceRegistry.Publish(8765, ProjectA, "Alpha", "identity-a");
            MCPInstanceRegistry.Publish(8770, ProjectA, "Alpha", "identity-a");

            Assert.AreEqual(8770, (int)Entries().Single()["port"]);
        }

        [Test]
        public void RemoveDeletesOnlyThatProjectsEntry()
        {
            MCPInstanceRegistry.Publish(8765, ProjectA, "Alpha", "identity-a");
            MCPInstanceRegistry.Publish(8766, ProjectB, "Beta", "identity-b");

            MCPInstanceRegistry.Remove(ProjectA);

            Assert.AreEqual(8766, (int)Entries().Single()["port"]);
        }

        // A crashed editor never runs Remove, so the file it left behind must not survive the
        // next write — otherwise the registry keeps naming a port nothing is listening on.
        [Test]
        public void EntryFromADeadProcessIsPrunedOnNextPublish()
        {
            var stale = Path.Combine(_root, "deadbeef.json");
            File.WriteAllText(stale,
                $"{{\"port\":9999,\"projectPath\":\"C:/Projects/Ghost\",\"projectName\":\"Ghost\",\"pid\":{DeadPid}}}");

            MCPInstanceRegistry.Publish(8765, ProjectA, "Alpha", "identity-a");

            Assert.IsFalse(File.Exists(stale), "Stale entry should be pruned.");
            Assert.AreEqual(8765, (int)Entries().Single()["port"]);
        }

        [Test]
        public void UnparsableFilesAreLeftAlone()
        {
            var foreign = Path.Combine(_root, "not-ours.json");
            File.WriteAllText(foreign, "this is not json");

            MCPInstanceRegistry.Publish(8765, ProjectA, "Alpha", "identity-a");

            Assert.IsTrue(File.Exists(foreign), "Files the registry cannot parse are not its own to delete.");
        }

        [Test]
        public void PublishCreatesTheRegistryDirectory()
        {
            var missing = Path.Combine(_root, "does-not-exist");
            MCPInstanceRegistry.RootOverride = missing;

            MCPInstanceRegistry.Publish(8765, ProjectA, "Alpha", "identity-a");

            Assert.AreEqual(1, Directory.GetFiles(missing, "*.json").Length);
        }

        // The server publishes off the editor thread, so a stop can arrive before the file is written.
        [Test]
        public void StoppingWhileTheEntryIsStillBeingPublishedLeavesNone()
        {
            WithPublishingServer(
                () =>
                {
                    Thread.Sleep(200);
                    MCPInstanceRegistry.Publish(8765, ApplicationPaths.ProjectRoot, "Alpha", "identity-a");
                },
                (server, publishing) =>
                {
                    server.StopSync();

                    Assert.IsTrue(publishing.Wait(5000));
                    Assert.IsEmpty(Entries());
                });
        }

        [Test]
        public void StoppingAfterAPublishThatThrewStillStops()
        {
            var notADirectory = Path.Combine(_root, "a-file");
            File.WriteAllText(notADirectory, string.Empty);
            MCPInstanceRegistry.RootOverride = notADirectory;

            WithPublishingServer(
                () => MCPInstanceRegistry.Publish(8765, ApplicationPaths.ProjectRoot, "Alpha", "identity-a"),
                (server, publishing) =>
                {
                    server.StopSync();

                    Assert.IsFalse(server.IsRunning);
                });
        }

        // A service in the state a start leaves it in: running, its publish on a pool thread.
        private static void WithPublishingServer(System.Action publish, System.Action<MCPServerService, Task> test)
        {
            var services = new ServiceCollection();
            services.RegisterServices();
            using (var provider = services.BuildServiceProvider())
            {
                var server = (MCPServerService)provider.GetService(typeof(MCPServerService));
                const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(MCPServerService).GetField("_isRunning", Private).SetValue(server, true);
                var publishing = Task.Run(publish);
                typeof(MCPServerService).GetField("_publishing", Private).SetValue(server, publishing);

                test(server, publishing);
            }
        }
    }
}
