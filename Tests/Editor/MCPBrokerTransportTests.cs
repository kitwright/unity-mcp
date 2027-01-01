// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.State;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace KitWright.Editor
{
    public sealed class MCPBrokerTransportTests
    {
        [UnityTest]
        public IEnumerator BrokerProcess_StartsWithHealthTokenAndStops()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                Assert.IsFalse(MCPBrokerProcessManager.TryProbeBroker(port, "wrong-token", out _));
                Assert.IsTrue(MCPBrokerProcessManager.TryProbeBroker(port, connection.Token, out var health));
                Assert.AreEqual(connection.Pid, health.Pid);
                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), "a running broker is kept");
                Assert.IsTrue(MCPBrokerProcessManager.TryProbeBroker(port, connection.Token, out var kept));
                Assert.AreEqual(connection.Pid, kept.Pid);
                Assert.IsFalse(File.Exists(Path.Combine(paths.CacheDirectory, "keepalive-broker.exe")),
                    "an older package would reuse it, and cannot start this broker");

                MCPBrokerProcessManager.Stop(paths);
                yield return null;

                Assert.IsFalse(MCPBrokerProcessManager.TryProbeBroker(port, connection.Token, out _));
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // After a reload the server's await resumes a tick after the broker answered: one that went meanwhile must be
        // started again, not left for the in-process fallback.
        [UnityTest]
        public IEnumerator BrokerProcess_GoneBeforeTheConnectResumesIsStartedAgain()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");
                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var first));

                // Holds back what comes after the probe off the editor thread until the broker is gone.
                var editor = SynchronizationContext.Current;
                var held = new HeldContext();
                Task<MCPBrokerProcessManager.BrokerConnectionInfo> connect;
                SynchronizationContext.SetSynchronizationContext(held);
                try { connect = MCPBrokerProcessManager.ConnectAsync(port, string.Empty, paths); }
                finally { SynchronizationContext.SetSynchronizationContext(editor); }

                Assert.IsTrue(held.Posts.TryTake(out var resume, 10000), "the probe did not answer");
                using (var broker = Process.GetProcessById(first.Pid))
                {
                    broker.Kill();
                    Assert.IsTrue(broker.WaitForExit(5000));
                }

                var clock = Stopwatch.StartNew();
                resume();
                while (!connect.IsCompleted && clock.ElapsedMilliseconds < 60000)
                {
                    while (held.Posts.TryTake(out resume))
                        resume();
                    yield return null;
                }

                Assert.IsTrue(connect.IsCompleted);
                Assert.IsNotNull(connect.Result, MCPBrokerProcessManager.LastError);
                Assert.AreNotEqual(first.Pid, connect.Result.Pid);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        private sealed class HeldContext : SynchronizationContext
        {
            public readonly BlockingCollection<Action> Posts = new BlockingCollection<Action>();

            public override void Post(SendOrPostCallback callback, object state) => Posts.Add(() => callback(state));
        }

        [Test]
        public void BrokerProcess_KeepsItsTokenFileFromOtherUsers()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
                Assert.Ignore("Unix file modes.");

            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);

                var mac = Application.platform == RuntimePlatform.OSXEditor;
                var start = new ProcessStartInfo(mac ? "/usr/bin/stat" : "stat",
                    (mac ? "-f %Lp" : "-c %a") + " \"" + paths.PidFilePath + "\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true
                };
                using (var stat = Process.Start(start))
                    Assert.AreEqual("600", stat.StandardOutput.ReadToEnd().Trim());
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [UnityTest]
        public IEnumerator BrokerProcess_DoesNotAdoptArbitraryOpenPort()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            var listener = new TcpListener(IPAddress.Loopback, port);

            try
            {
                listener.Start();

                Assert.IsFalse(MCPBrokerProcessManager.TryProbeBroker(port, "token", out _));
                Assert.IsFalse(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths));
                StringAssert.Contains("Port is already in use", MCPBrokerProcessManager.LastError);
            }
            finally
            {
                listener.Stop();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }

            yield return null;
        }

        [UnityTest]
        public IEnumerator BrokerProcess_PortChangeStopsRecordedBroker()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var oldPort = GetFreeTcpPort();
            var newPort = GetFreeTcpPort();
            while (newPort == oldPort) newPort = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(oldPort, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, oldPort, out var oldConnection));

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(newPort, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, newPort, out var newConnection));

                Assert.IsFalse(MCPBrokerProcessManager.TryProbeBroker(oldPort, oldConnection.Token, out _));
                Assert.IsTrue(MCPBrokerProcessManager.TryProbeBroker(newPort, newConnection.Token, out var health));
                Assert.AreEqual(newConnection.Pid, health.Pid);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }

            yield return null;
        }

        [UnityTest]
        public IEnumerator BrokerProcess_DoesNotKillUnverifiedPidFromStaleState()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var recordedPort = GetFreeTcpPort();
            var requestedPort = GetFreeTcpPort();
            while (requestedPort == recordedPort) requestedPort = GetFreeTcpPort();
            var recordedPortOwner = new TcpListener(IPAddress.Loopback, recordedPort);
            var requestedPortOwner = new TcpListener(IPAddress.Loopback, requestedPort);
            Process unrelatedProcess = null;

            try
            {
                recordedPortOwner.Start();
                requestedPortOwner.Start();
                unrelatedProcess = StartLongRunningProcess();
                WriteBrokerState(paths, unrelatedProcess.Id, recordedPort, "stale-token");

                Assert.IsFalse(MCPBrokerProcessManager.EnsureRunning(requestedPort, string.Empty, paths));
                StringAssert.Contains("Port is already in use", MCPBrokerProcessManager.LastError);
                Assert.IsFalse(unrelatedProcess.HasExited, "A stale pid file must not let broker cleanup kill an unverified process.");
            }
            finally
            {
                recordedPortOwner.Stop();
                requestedPortOwner.Stop();
                StopProcess(unrelatedProcess);
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }

            yield return null;
        }

        [Test]
        public void BrokerProcessStateReader_AllowsStaleProtocolForUpgradeCleanup()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);

            try
            {
                WriteBrokerState(paths, pid: 12345, port: 8765, token: "stale-token", protocol: MCPBrokerProtocol.Version - 1);

                var method = typeof(MCPBrokerProcessManager).GetMethod(
                    "TryReadState",
                    BindingFlags.Static | BindingFlags.NonPublic);
                Assert.NotNull(method);

                var args = new object[] { paths.PidFilePath, null };
                Assert.IsTrue((bool)method.Invoke(null, args),
                    "Stale protocol records must stay readable so upgrades can shut down old brokers.");
            }
            finally
            {
                DeleteTempRoot(root);
            }
        }

        [Test]
        public void ShouldStopOnQuit_LeavesTheBrokerRunningForBatchModeEditors()
        {
            Assert.IsFalse(MCPBrokerProcessManager.ShouldStopOnQuit(true),
                "A -batchmode editor shares the broker with an interactive one, so quitting must not stop it.");
            Assert.IsTrue(MCPBrokerProcessManager.ShouldStopOnQuit(false));
        }

        [UnityTest]
        public IEnumerator BrokerTransport_LongRunningRequestIsNotRedeliveredWithinSameSession()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                var calls = 0;
                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnRequestReceived += (request, sendResponse) =>
                {
                    calls++;
                    Task.Run(async () =>
                    {
                        await Task.Delay(2200);
                        sendResponse(CreateToolTextResponse(request.Id, "done"));
                    });
                };

                var startTask = transport.StartAsync();
                yield return WaitForTask(startTask);
                Assert.IsTrue(startTask.Result);

                var requestTask = SendToolCallBodyAsync(port, "get_editor_state");
                yield return WaitForTask(requestTask, 8f);

                Assert.That(requestTask.Result, Does.Contain("done"));
                Assert.AreEqual(1, calls, "The broker must not redeliver a slow request while the same Unity session is still active.");
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_RedeliversActiveRequestToNewSession()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport firstTransport = null;
            MCPBrokerClientTransport secondTransport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                var firstReceived = new TaskCompletionSource<bool>();
                var totalCalls = 0;
                firstTransport = new MCPBrokerClientTransport(port, connection.Token);
                firstTransport.OnRequestReceived += (request, sendResponse) =>
                {
                    totalCalls++;
                    firstReceived.TrySetResult(true);
                    // Simulate domain reload: the first AppDomain disappears before it can respond.
                };

                var firstStart = firstTransport.StartAsync();
                yield return WaitForTask(firstStart);
                Assert.IsTrue(firstStart.Result);

                var requestTask = SendToolCallBodyAsync(port, "execute_code");
                yield return WaitForTask(firstReceived.Task, 5f);

                firstTransport.Dispose();

                secondTransport = new MCPBrokerClientTransport(port, connection.Token);
                secondTransport.OnRequestReceived += (request, sendResponse) =>
                {
                    totalCalls++;
                    Assert.IsTrue(request.IsBrokerRedelivery);
                    sendResponse(CreateToolTextResponse(request.Id, "redelivered"));
                };

                var secondStart = secondTransport.StartAsync();
                yield return WaitForTask(secondStart);
                Assert.IsTrue(secondStart.Result);

                yield return WaitForTask(requestTask, 8f);

                Assert.That(requestTask.Result, Does.Contain("redelivered"));
                Assert.AreEqual(2, totalCalls);
            }
            finally
            {
                secondTransport?.Dispose();
                firstTransport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // A domain reload aborts the long poll without a detach, so the broker still holds the dead
        // pull when the next call comes in.
        [UnityTest]
        public IEnumerator BrokerTransport_KeepsACallForTheNextSessionWhenThePullDiedInAReload()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                SendRawAndLeave(port, "GET " + MCPBrokerProtocol.PullPath + " HTTP/1.1\r\nHost: 127.0.0.1\r\n" +
                                      MCPBrokerProtocol.TokenHeader + ": " + connection.Token + "\r\n" +
                                      MCPBrokerProtocol.SessionHeader + ": reloading\r\n\r\n");
                yield return new WaitForSecondsRealtime(0.25f);

                const string abandonedBody =
                    "{\"jsonrpc\":\"2.0\",\"id\":\"gone\",\"method\":\"tools/call\",\"params\":{\"name\":\"abandoned\",\"arguments\":{}}}";
                SendRawAndLeave(port, "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: " + abandonedBody.Length +
                                      "\r\n\r\n" + abandonedBody);
                yield return new WaitForSecondsRealtime(0.25f);

                var sentAt = DateTime.UtcNow;
                var call = SendToolCallBodyAsync(port, "execute_code");
                yield return new WaitForSecondsRealtime(1f);
                Assert.IsFalse(call.IsCompleted, "the call was answered although no session had run it");

                var received = new List<MCPRequest>();
                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnRequestReceived += (request, sendResponse) =>
                {
                    lock (received)
                        received.Add(request);
                    sendResponse(CreateToolTextResponse(request.Id, "served"));
                };
                var start = transport.StartAsync();
                yield return WaitForTask(start);
                yield return WaitForTask(call, 8f);

                Assert.That(call.Result, Does.Contain("served"));
                Assert.AreEqual(1, received.Count, "a call whose client had left was run anyway");
                Assert.IsFalse(received[0].IsBrokerRedelivery, "no session had this call, so it must run, not be reported as interrupted");
                Assert.That(received[0].BrokerEnqueuedAtUtc, Is.EqualTo(sentAt).Within(TimeSpan.FromMilliseconds(700)));
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // Claude Code drops a POST that has had no response headers for 60 s, so a slow call gets them early.
        [UnityTest]
        public IEnumerator BrokerTransport_OpensAStreamForACallThatTakesLong()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                Action finish = null;
                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnRequestReceived += (request, sendResponse) =>
                    finish = () => sendResponse(CreateToolTextResponse(request.Id, "slow result"));
                yield return WaitForTask(transport.StartAsync());

                using (var client = new HttpClient())
                using (var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/"))
                {
                    request.Headers.Add("Accept", "application/json, text/event-stream");
                    request.Content = new StringContent(
                        "{\"jsonrpc\":\"2.0\",\"id\":\"slow\",\"method\":\"tools/call\",\"params\":{\"name\":\"slow\",\"arguments\":{}}}",
                        Encoding.UTF8, "application/json");

                    var headers = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                    yield return WaitForTask(headers, 15f);
                    Assert.AreEqual("text/event-stream", headers.Result.Content.Headers.ContentType.MediaType);

                    Assert.IsNotNull(finish, "the call never reached the editor");
                    finish();
                    var body = headers.Result.Content.ReadAsStringAsync();
                    yield return WaitForTask(body);
                    // A tools/list_changed notification may come first on the same stream.
                    var data = Array.Find(body.Result.Split('\n'), line => line.StartsWith("data: ") && line.Contains("\"id\":\"slow\""));
                    Assert.That(data, Does.Contain("slow result"), body.Result);
                }
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // A crashed Editor sends no detach, and its calls used to wait half an hour for it to come back.
        [UnityTest]
        public IEnumerator BrokerTransport_AnswersCallsOnceTheEditorProcessIsGone()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                SendRawAndLeave(port, "GET " + MCPBrokerProtocol.PullPath + " HTTP/1.1\r\nHost: 127.0.0.1\r\n" +
                                      MCPBrokerProtocol.TokenHeader + ": " + connection.Token + "\r\n" +
                                      MCPBrokerProtocol.UnityPidHeader + ": 999999999\r\n" +
                                      MCPBrokerProtocol.SessionHeader + ": crashed\r\n\r\n");

                var call = SendToolCallBodyAsync(port, "get_scene_info");
                yield return WaitForTask(call, 8f);
                Assert.That(call.Result, Does.Contain("not running"));

                var list = SendToolsListAsync(port);
                yield return WaitForTask(list, 8f);
                Assert.That(list.Result, Does.Contain("Editor is not running"), "a protocol call was told to wait for a reload");
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // The real deadline is half an hour, so this runs a copy of the broker with a short one.
        [UnityTest]
        public IEnumerator BrokerTransport_SaysWhatHappenedToACallHeldPastTheDeadline()
        {
            var root = CreateTempRoot();
            var port = GetFreeTcpPort();
            var source = File.ReadAllText(ResolveBrokerSourcePath());
            var shortened = source.Replace("HoldDeadlineMs = 1920000;", "HoldDeadlineMs = 1000;");
            Assert.AreNotEqual(source, shortened);
            var sourcePath = Path.Combine(root, "broker.cs.txt");
            File.WriteAllText(sourcePath, shortened);
            var paths = new MCPBrokerProcessManager.MCPBrokerRuntimePaths(
                Path.Combine(root, "broker.pid"), Path.Combine(root, "cache"), sourcePath);

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                SendRawAndLeave(port, "POST " + MCPBrokerProtocol.AttachPath + " HTTP/1.1\r\nHost: 127.0.0.1\r\n" +
                                      MCPBrokerProtocol.TokenHeader + ": " + connection.Token + "\r\n" +
                                      MCPBrokerProtocol.SessionHeader + ": busy\r\nContent-Length: 0\r\n\r\n");

                var call = SendToolCallBodyAsync(port, "get_scene_info");
                yield return WaitForTask(call, 8f);
                Assert.That(call.Result, Does.Contain("did not run"));
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_ReportsABrokerThatIsGone()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;
            var lostAfter = MCPBrokerClientTransport.LostBrokerSeconds;
            MCPBrokerClientTransport.LostBrokerSeconds = 1;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                var lost = 0;
                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnBrokerLost += () => Interlocked.Increment(ref lost);
                yield return WaitForTask(transport.StartAsync());

                MCPBrokerProcessManager.Stop(paths);
                // Twice: the restart the first one asks for is dropped when the editor is blocked at that moment.
                for (var i = 0; i < 120 && Volatile.Read(ref lost) < 2; i++)
                    yield return new WaitForSecondsRealtime(0.5f);

                Assert.GreaterOrEqual(lost, 2, "nothing starts a new broker unless the transport says that the old one is gone");
            }
            finally
            {
                MCPBrokerClientTransport.LostBrokerSeconds = lostAfter;
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // The port used to move by one on a package upgrade, which cut off every client that was connected.
        [Test]
        public void BrokerProcess_OfAnOlderProtocolIsReplacedOnItsOwnPort()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            Process old = null;

            try
            {
                var mono = MCPBrokerProcessManager.ResolveMono(string.Empty);
                Assume.That(!string.IsNullOrEmpty(mono), "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                MCPBrokerProcessManager.Stop(paths);
                Assert.IsFalse(MCPBrokerProcessManager.HoldsPort(paths, port));

                var exe = Path.Combine(paths.CacheDirectory, "keepalive-broker-env.exe");
                var oldInfo = new ProcessStartInfo
                {
                    FileName = mono,
                    Arguments = MCPBrokerProcessManager.BuildSpawnArguments(exe, port, "pin")
                        .Replace("--protocol " + MCPBrokerProtocol.Version, "--protocol 1"),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                oldInfo.EnvironmentVariables[MCPBrokerProcessManager.TokenVariable] = "oldtoken";
                old = Process.Start(oldInfo);
                File.WriteAllText(paths.PidFilePath, old.Id + "\n" + port + "\noldtoken\n1\n");
                for (var i = 0; i < 50 && !MCPBrokerProcessManager.HoldsPort(paths, port); i++) Thread.Sleep(100);

                Assert.IsTrue(MCPBrokerProcessManager.HoldsPort(paths, port));
                Assert.IsFalse(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out _));

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                Assert.AreNotEqual(old.Id, connection.Pid);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                if (old != null && !old.HasExited) old.Kill();
                old?.Dispose();
                DeleteTempRoot(root);
            }
        }

        // It used to be compiled a second time, on the editor thread and with the older broker already stopped.
        [Test]
        public void BrokerProcess_ThatDoesNotCompileIsTriedOnceWhileTheOlderBrokerStillRuns()
        {
            var root = CreateTempRoot();
            var paths = new MCPBrokerProcessManager.MCPBrokerRuntimePaths(
                Path.Combine(root, "broker.pid"), Path.Combine(root, "cache"), ResolveBrokerSourcePath());
            var port = GetFreeTcpPort();

            try
            {
                WriteBrokerState(paths, pid: 12345, port: port, token: "oldtoken", protocol: MCPBrokerProtocol.Version - 1);
                var mono = CreateFakeMono(root, hangs: false);

                Assert.IsFalse(MCPBrokerProcessManager.EnsureRunning(port, mono, paths));

                StringAssert.StartsWith("Broker compile failed", MCPBrokerProcessManager.LastError);
                CollectionAssert.AreEqual(new[] { "older broker recorded" },
                    File.ReadAllLines(Path.Combine(Path.GetDirectoryName(mono), "runs.txt")).Select(line => line.Trim()));
                Assert.IsFalse(File.Exists(paths.PidFilePath), "the in-process server takes over the older broker's port");
            }
            finally
            {
                DeleteTempRoot(root);
            }
        }

        [Test]
        public void BrokerExe_OfACompilerThatHangsIsGivenUp()
        {
            var root = CreateTempRoot();
            var paths = new MCPBrokerProcessManager.MCPBrokerRuntimePaths(
                Path.Combine(root, "broker.pid"), Path.Combine(root, "cache"), ResolveBrokerSourcePath());

            try
            {
                Assert.IsNull(MCPBrokerProcessManager.EnsureBrokerExe(paths, CreateFakeMono(root, hangs: true), timeoutMs: 1000));
                Assert.AreEqual("Broker compile timed out.", MCPBrokerProcessManager.LastError);
            }
            finally
            {
                DeleteTempRoot(root);
            }
        }

        [Test]
        public void EnsureBrokerExe_BuildsANewVersionOverReadOnlyFilesOfTheLastOne()
        {
            var mono = MCPBrokerProcessManager.ResolveMono(string.Empty);
            Assume.That(!string.IsNullOrEmpty(mono), "Unity-bundled Mono is required for broker process tests.");

            var root = CreateTempRoot();
            var source = Path.Combine(root, "broker.cs.txt");
            var cache = Path.Combine(root, "cache");
            var paths = new MCPBrokerProcessManager.MCPBrokerRuntimePaths(Path.Combine(root, "broker.pid"), cache, source);
            try
            {
                foreach (var version in new[] { "1", "2" })
                {
                    if (File.Exists(source))
                        File.SetAttributes(source, FileAttributes.Normal);
                    File.WriteAllText(source, "class P { static int Main() { return " + version + "; } }");
                    File.SetAttributes(source, FileAttributes.ReadOnly);

                    Assert.IsNotNull(MCPBrokerProcessManager.EnsureBrokerExe(paths, mono), MCPBrokerProcessManager.LastError);
                    Assert.AreEqual(File.ReadAllText(source), File.ReadAllText(Path.Combine(cache, "keepalive-broker.built.txt")));
                }
            }
            finally
            {
                foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                DeleteTempRoot(root);
            }
        }

        // Stands in for Unity's Mono: notes whether an older broker is still recorded, then fails or hangs.
        private static string CreateFakeMono(string root, bool hangs)
        {
            var bin = Path.Combine(root, "mono", "bin");
            var compiler = Path.Combine(root, "mono", "lib", "mono", "4.5", "mcs.exe");
            Directory.CreateDirectory(bin);
            Directory.CreateDirectory(Path.GetDirectoryName(compiler));
            File.WriteAllText(compiler, string.Empty);

            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                var batch = Path.Combine(bin, "mono.bat");
                File.WriteAllText(batch, "@echo off\r\n" +
                    "if exist \"%~dp0..\\..\\broker.pid\" (echo older broker recorded>>\"%~dp0runs.txt\") else (echo no broker>>\"%~dp0runs.txt\")\r\n" +
                    (hangs ? ":again\r\ngoto again\r\n" : "exit /b 1\r\n"));
                return batch;
            }

            var script = Path.Combine(bin, "mono.sh");
            File.WriteAllText(script, "#!/bin/sh\nhere=$(dirname \"$0\")\n" +
                "if [ -f \"$here/../../broker.pid\" ]; then echo older broker recorded; else echo no broker; fi >> \"$here/runs.txt\"\n" +
                (hangs ? "exec sleep 60\n" : "exit 1\n"));
            using (var chmod = Process.Start(new ProcessStartInfo("/bin/chmod", "755 \"" + script + "\"") { UseShellExecute = false }))
                chmod.WaitForExit();
            return script;
        }

        // A broker that stops answering still holds the port its clients are configured with.
        [Test]
        public void BrokerProcess_ThatDoesNotAnswerIsReplacedOnItsOwnPort()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            var hung = 0;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var first));
                hung = first.Pid;

                // With the wrong token it answers nothing the editor can use, like a hung one.
                var lines = File.ReadAllLines(paths.PidFilePath);
                lines[2] = "unanswered";
                File.WriteAllLines(paths.PidFilePath, lines);

                Assert.IsTrue(MCPBrokerProcessManager.HoldsPort(paths, port));
                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var second));
                Assert.AreNotEqual(first.Pid, second.Pid);
                // Windows still hands out an exited process while the handle that started it is open.
                try
                {
                    using (var old = Process.GetProcessById(first.Pid))
                        Assert.IsTrue(old.HasExited);
                }
                catch (ArgumentException)
                {
                }
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                KillIfAlive(hung);
                DeleteTempRoot(root);
            }
        }

        [Test]
        public void BrokerProcess_OfAnotherProjectIsLeftAlone()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            string[] own = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                // The pid file as a copy of the project finds it: written by the original.
                own = File.ReadAllLines(paths.PidFilePath);
                var foreign = (string[])own.Clone();
                foreign[4] = "0badc0de";
                File.WriteAllLines(paths.PidFilePath, foreign);

                Assert.IsFalse(MCPBrokerProcessManager.HoldsPort(paths, port));
                Assert.IsFalse(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out _));
                MCPBrokerProcessManager.Stop(paths);
                Assert.IsTrue(MCPBrokerProcessManager.TryProbeBroker(port, connection.Token, out _));
            }
            finally
            {
                if (own != null)
                    File.WriteAllLines(paths.PidFilePath, own);
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [Test]
        public void BrokerProcess_ThatExitsAtOnceSaysWhereItsLogIs()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);

            // Bound but not listening: nothing answers there, and the broker cannot bind it either.
            var squatter = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                // Mono sets it on every socket, and Linux lets two such sockets share a port nobody listens on.
                squatter.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
                squatter.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var port = ((IPEndPoint)squatter.LocalEndPoint).Port;

                Assert.IsFalse(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths));
                StringAssert.Contains("exited with code", MCPBrokerProcessManager.LastError);
                StringAssert.EndsWith(".log", MCPBrokerProcessManager.LastError);
            }
            finally
            {
                squatter.Close();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [Test]
        public void BrokerProcess_LeavesItsCacheFolderDeletable()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);

                Directory.Delete(paths.CacheDirectory, true);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        private static void KillIfAlive(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    if (!process.HasExited && process.ProcessName.IndexOf("mono", StringComparison.OrdinalIgnoreCase) >= 0)
                        process.Kill();
                }
            }
            catch (ArgumentException)
            {
            }
        }

        // .NET's JsonContent, and so the C# MCP SDK, posts chunked: it was read as an empty body.
        [UnityTest]
        public IEnumerator BrokerTransport_ReadsAChunkedBody()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnRequestReceived += (request, sendResponse) =>
                    sendResponse(CreateToolTextResponse(request.Id, "got " + request.Method));
                yield return WaitForTask(transport.StartAsync());

                using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) })
                using (var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/"))
                {
                    request.Headers.TransferEncodingChunked = true;
                    request.Content = new StringContent(
                        "{\"jsonrpc\":\"2.0\",\"id\":\"test\",\"method\":\"tools/call\",\"params\":{\"name\":\"x\"}}",
                        Encoding.UTF8, "application/json");
                    var reply = client.SendAsync(request);
                    yield return WaitForTask(reply, 15f);
                    var body = reply.Result.Content.ReadAsStringAsync();
                    yield return WaitForTask(body);
                    StringAssert.Contains("got tools/call", body.Result);
                }

                var garbled = SendRawForReplyAsync(port,
                    "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 4\r\n\r\nnope");
                yield return WaitForTask(garbled, 15f);
                StringAssert.Contains("-32700", garbled.Result);
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // A push cut short used to reach the client as the whole answer, and the call was forgotten.
        [UnityTest]
        public IEnumerator BrokerTransport_KeepsACallWhosePushWasCutShort()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                var auth = MCPBrokerProtocol.TokenHeader + ": " + connection.Token + "\r\n" +
                           MCPBrokerProtocol.SessionHeader + ": raw\r\n";

                using (var pull = new TcpClient())
                {
                    pull.Connect(IPAddress.Loopback, port);
                    var ask = Encoding.ASCII.GetBytes("GET " + MCPBrokerProtocol.PullPath + " HTTP/1.1\r\n" + auth + "\r\n");
                    pull.GetStream().Write(ask, 0, ask.Length);
                    Thread.Sleep(200);

                    var call = SendToolCallBodyAsync(port, "slow");
                    var dispatched = new StreamReader(pull.GetStream()).ReadToEndAsync();
                    yield return WaitForTask(dispatched, 10f);
                    var reqId = System.Text.RegularExpressions.Regex.Match(
                        dispatched.Result, MCPBrokerProtocol.ReqIdHeader + ": (\\d+)").Groups[1].Value;
                    var push = "POST " + MCPBrokerProtocol.PushPath + " HTTP/1.1\r\n" + auth +
                               MCPBrokerProtocol.ReqIdHeader + ": " + reqId + "\r\nContent-Length: ";

                    using (var cut = new TcpClient())
                    {
                        cut.Connect(IPAddress.Loopback, port);
                        var bytes = Encoding.ASCII.GetBytes(push + "100\r\n\r\n{\"half\":");
                        cut.GetStream().Write(bytes, 0, bytes.Length);
                    }

                    yield return new WaitForSecondsRealtime(0.5f);
                    Assert.IsFalse(call.IsCompleted, "the client was answered with half a result");

                    SendRawAndLeave(port, push + "14\r\n\r\n{\"whole\":true}");
                    yield return WaitForTask(call, 10f);
                    Assert.AreEqual("{\"whole\":true}", call.Result);
                }
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // It came back as 200 with a JSON-RPC result nobody had asked for.
        [UnityTest]
        public IEnumerator BrokerTransport_AcceptsANotificationWithNoBody()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnRequestReceived += (request, sendResponse) => sendResponse(null);
                yield return WaitForTask(transport.StartAsync());

                var reply = SendRawForReplyAsync(port, RawPost(
                    "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"));
                yield return WaitForTask(reply, 15f);
                StringAssert.StartsWith("HTTP/1.1 202", reply.Result);
                StringAssert.EndsWith("\r\n\r\n", reply.Result);
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // The broker owns the port and keeps its own copy of the check the direct transport is tested for.
        [UnityTest]
        public IEnumerator BrokerTransport_RefusesAForeignHost()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);

                var reply = SendRawForReplyAsync(port,
                    "POST / HTTP/1.1\r\nHost: evil.example:" + port + "\r\nContent-Length: 2\r\n\r\n{}");
                yield return WaitForTask(reply, 10f);
                StringAssert.StartsWith("HTTP/1.1 403", reply.Result);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        private static string RawPost(string body, string extraHeaders = "") =>
            "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\n" + extraHeaders +
            "Content-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n\r\n" + body;

        // Stopping the server cut the connection, and the agent could not tell whether its call had run.
        [UnityTest]
        public IEnumerator BrokerTransport_AnswersARunningCallWhenTheBrokerIsStopped()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                var received = 0;
                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnRequestReceived += (request, sendResponse) => Interlocked.Increment(ref received);
                yield return WaitForTask(transport.StartAsync());

                var call = SendToolCallBodyAsync(port, "slow");
                for (var i = 0; i < 100 && Volatile.Read(ref received) == 0; i++)
                    yield return new WaitForSecondsRealtime(0.1f);
                Assert.AreEqual(1, received, "the call never reached the editor");

                MCPBrokerProcessManager.Stop(paths);
                yield return WaitForTask(call, 10f);
                StringAssert.Contains("stopped or restarted", call.Result);
                StringAssert.Contains("\"isError\":true", call.Result);
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // The call used to stay queued and ran once the editor was back.
        [UnityTest]
        public IEnumerator BrokerTransport_DropsAQueuedCallItsClientCancels()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                // A backend that is attached and not asking for work, as during a compile.
                SendRawAndLeave(port, "POST " + MCPBrokerProtocol.AttachPath + " HTTP/1.1\r\nHost: 127.0.0.1\r\n" +
                                      MCPBrokerProtocol.TokenHeader + ": " + connection.Token + "\r\n" +
                                      MCPBrokerProtocol.SessionHeader + ": busy\r\nContent-Length: 0\r\n\r\n");

                var call = SendToolCallAsync(port, "delete_asset", mcpSessionId: "client-1");
                yield return new WaitForSecondsRealtime(0.5f);
                Assert.IsFalse(call.IsCompleted, "the call should be queued");

                var cancel = SendRawForReplyAsync(port, RawPost(
                    "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":\"test\"}}",
                    "Mcp-Session-Id: client-1\r\n"));
                yield return WaitForTask(cancel, 10f);
                StringAssert.StartsWith("HTTP/1.1 202", cancel.Result);
                yield return WaitForTask(call, 10f);
                var body = call.Result.Content.ReadAsStringAsync();
                yield return WaitForTask(body);
                StringAssert.Contains("-32800", body.Result);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        private static Task<string> SendRawForReplyAsync(int port, string request) => Task.Run(() =>
        {
            using (var client = new TcpClient())
            {
                client.Connect(IPAddress.Loopback, port);
                client.ReceiveTimeout = 12000;
                var bytes = Encoding.ASCII.GetBytes(request);
                client.GetStream().Write(bytes, 0, bytes.Length);
                return new StreamReader(client.GetStream()).ReadToEnd();
            }
        });

        // A domain reload between dispatch and answer: parallel calls must not come back last to first.
        [UnityTest]
        public IEnumerator BrokerTransport_RedeliversCallsInTheOrderTheyArrived()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            var names = new[] { "first", "second", "third" };

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));
                Func<string, Task<string>> pull = session => SendRawForReplyAsync(port,
                    "GET " + MCPBrokerProtocol.PullPath + " HTTP/1.1\r\nHost: 127.0.0.1\r\n" +
                    MCPBrokerProtocol.TokenHeader + ": " + connection.Token + "\r\n" +
                    MCPBrokerProtocol.SessionHeader + ": " + session + "\r\n\r\n");

                foreach (var name in names)
                {
                    var dispatched = pull("old");
                    yield return new WaitForSecondsRealtime(0.3f);
                    _ = SendToolCallAsync(port, name);
                    yield return WaitForTask(dispatched);
                    StringAssert.Contains("\"name\":\"" + name + "\"", dispatched.Result);
                }

                foreach (var name in names)
                {
                    var redelivered = pull("new");
                    yield return WaitForTask(redelivered);
                    StringAssert.Contains("\"name\":\"" + name + "\"", redelivered.Result);
                }
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        private static void SendRawAndLeave(int port, string request)
        {
            using (var client = new TcpClient())
            {
                client.Connect(IPAddress.Loopback, port);
                var bytes = Encoding.ASCII.GetBytes(request);
                client.GetStream().Write(bytes, 0, bytes.Length);
                Thread.Sleep(200);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_TellsToolCallsToRetryButErrorsProtocolCallsWhenBackendIsUnavailable()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);

                var startedAt = DateTime.UtcNow;
                var requestTask = SendToolCallBodyAsync(port, "get_editor_state");
                yield return WaitForTask(requestTask, 3f);
                var elapsed = DateTime.UtcNow - startedAt;

                Assert.Less(elapsed.TotalSeconds, 2.0, "Unavailable backend responses should not wait for the client timeout.");
                AssertToolCallToldToRetry(requestTask.Result);

                var listTask = SendToolsListAsync(port);
                yield return WaitForTask(listTask, 3f);
                AssertProtocolCallErrored(listTask.Result);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_DetachMakesNewRequestsFailFast()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                transport = new MCPBrokerClientTransport(port, connection.Token);
                var startTask = transport.StartAsync();
                yield return WaitForTask(startTask);
                Assert.IsTrue(startTask.Result);

                yield return new WaitForSecondsRealtime(0.25f);
                transport.Dispose();
                transport = null;

                var startedAt = DateTime.UtcNow;
                var requestTask = SendToolCallBodyAsync(port, "get_editor_state");
                yield return WaitForTask(requestTask, 3f);
                var elapsed = DateTime.UtcNow - startedAt;

                Assert.Less(elapsed.TotalSeconds, 2.0, "Detached backend responses should not wait for the client timeout.");
                AssertToolCallToldToRetry(requestTask.Result);
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_HoldsProtocolCallsAcrossAReattachInsteadOfErroring()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport firstTransport = null;
            MCPBrokerClientTransport secondTransport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                firstTransport = new MCPBrokerClientTransport(port, connection.Token);
                var firstStart = firstTransport.StartAsync();
                yield return WaitForTask(firstStart);
                Assert.IsTrue(firstStart.Result);

                yield return new WaitForSecondsRealtime(0.25f);

                // Exactly what OnBeforeAssemblyReload does: detach, then vanish for the reload.
                firstTransport.Dispose();
                firstTransport = null;

                var listTask = SendToolsListAsync(port);
                yield return new WaitForSecondsRealtime(1f);

                secondTransport = new MCPBrokerClientTransport(port, connection.Token);
                secondTransport.OnRequestReceived += (request, sendResponse) =>
                    sendResponse(CreateToolTextResponse(request.Id, "tools-after-reload"));

                var secondStart = secondTransport.StartAsync();
                yield return WaitForTask(secondStart);
                Assert.IsTrue(secondStart.Result);

                yield return WaitForTask(listTask, 10f);

                Assert.That(listTask.Result, Does.Contain("\"result\""));
                Assert.That(listTask.Result, Does.Contain("tools-after-reload"));
                Assert.That(listTask.Result, Does.Not.Contain("-32001"));
            }
            finally
            {
                secondTransport?.Dispose();
                firstTransport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // The transport no longer waits for one call before pulling the next, so the request behind
        // the interrupted one is pulled too - active in the broker, not queued - and a detach hands
        // both to the next session instead of telling the second to retry. The server answers a
        // redelivered call as interrupted and not re-run, so neither can be applied twice.
        [UnityTest]
        public IEnumerator BrokerTransport_DetachRedeliversEveryRequestTheInterruptedSessionHadPulled()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport firstTransport = null;
            MCPBrokerClientTransport secondTransport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                var received = 0;
                var bothReceived = new TaskCompletionSource<bool>();
                firstTransport = new MCPBrokerClientTransport(port, connection.Token);
                firstTransport.OnRequestReceived += (request, sendResponse) =>
                {
                    // Never answered: a domain reload lands before either returns.
                    if (Interlocked.Increment(ref received) == 2)
                        bothReceived.TrySetResult(true);
                };

                var firstStart = firstTransport.StartAsync();
                yield return WaitForTask(firstStart);
                Assert.IsTrue(firstStart.Result);

                var interruptedRequest = SendToolCallBodyAsync(port, "execute_code");
                var pulledBehindIt = SendToolCallBodyAsync(port, "get_editor_state");
                yield return WaitForTask(bothReceived.Task, 5f);

                firstTransport.Dispose();
                firstTransport = null;

                secondTransport = new MCPBrokerClientTransport(port, connection.Token);
                secondTransport.OnRequestReceived += (request, sendResponse) =>
                {
                    Assert.IsTrue(request.IsBrokerRedelivery);
                    sendResponse(CreateToolTextResponse(request.Id, "redelivered"));
                };

                var secondStart = secondTransport.StartAsync();
                yield return WaitForTask(secondStart);
                Assert.IsTrue(secondStart.Result);

                yield return WaitForTask(interruptedRequest, 8f);
                yield return WaitForTask(pulledBehindIt, 8f);
                Assert.That(interruptedRequest.Result, Does.Contain("redelivered"));
                Assert.That(pulledBehindIt.Result, Does.Contain("redelivered"));
            }
            finally
            {
                secondTransport?.Dispose();
                firstTransport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_RejectsEveryRequestThatCarriesAnOrigin()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);

                var hostile = SendToolCallAsync(port, "execute_code", "http://evil.example.com");
                yield return WaitForTask(hostile, 5f);
                Assert.AreEqual(HttpStatusCode.Forbidden, hostile.Result.StatusCode,
                    "A web page must not be able to drive broker tool calls.");

                // A loopback origin used to be accepted. It is still a web page - anything the user
                // has open on their own dev server could drive the editor through the broker.
                var loopback = SendToolCallAsync(port, "execute_code", "http://localhost:" + port);
                yield return WaitForTask(loopback, 5f);
                Assert.AreEqual(HttpStatusCode.Forbidden, loopback.Result.StatusCode,
                    "A page served from localhost is a web page too.");

                // Native clients send no Origin at all, and they still get through.
                var native = SendToolCallAsync(port, "execute_code", null);
                yield return WaitForTask(native, 5f);
                Assert.AreEqual(HttpStatusCode.OK, native.Result.StatusCode);
            }
            finally
            {
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        // The refusal has to be an HTTP 404, not a JSON-RPC error inside a 200: 404 is what makes a
        // client re-initialize, and a client served 200 keeps the dead id and fails every later call
        // while the connection still looks healthy. Broker mode could not answer 404 until the editor
        // was given a way to name the status, so pin the status here rather than the decision --
        // BrokerSession_InitializeMintsAnIdAndUnknownIdsAreRefused already covers the decision.
        [UnityTest]
        public IEnumerator BrokerTransport_RefusesADeadSessionWithNotFound()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            MCPBrokerClientTransport transport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                transport = new MCPBrokerClientTransport(port, connection.Token);
                transport.OnRequestReceived += (request, sendResponse) =>
                    sendResponse(CreateToolTextResponse(request.Id, "served"));

                var start = transport.StartAsync();
                yield return WaitForTask(start);
                Assert.IsTrue(start.Result);

                var dead = SendToolCallAsync(port, "get_editor_state", mcpSessionId: "kw-not-a-session");
                yield return WaitForTask(dead, 8f);
                Assert.AreEqual(HttpStatusCode.NotFound, dead.Result.StatusCode,
                    "a dead session id must come back as 404, or the client never re-initializes");

                var sessionless = SendToolCallAsync(port, "get_editor_state");
                yield return WaitForTask(sessionless, 8f);
                Assert.AreEqual(HttpStatusCode.OK, sessionless.Result.StatusCode,
                    "a client that sends no id at all is still served, so the refusal cannot be blanket");
            }
            finally
            {
                transport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_RefusesAClientWithoutTheAccessTokenAndFollowsARotation()
        {
            var root = CreateTempRoot();
            var paths = CreateBrokerPaths(root);
            var port = GetFreeTcpPort();
            // Built, not written out: a 32-char hex literal trips the secret scanner.
            var token = new string('a', ServerToken.Length);
            var rotated = new string('b', ServerToken.Length);
            MCPBrokerClientTransport firstTransport = null;
            MCPBrokerClientTransport secondTransport = null;

            try
            {
                Assume.That(!string.IsNullOrEmpty(MCPBrokerProcessManager.ResolveMono(string.Empty)),
                    "Unity-bundled Mono is required for broker process tests.");

                Assert.IsTrue(MCPBrokerProcessManager.EnsureRunning(port, string.Empty, paths), MCPBrokerProcessManager.LastError);
                Assert.IsTrue(MCPBrokerProcessManager.TryGetConnectionInfo(paths, port, out var connection));

                var calls = 0;
                firstTransport = new MCPBrokerClientTransport(port, connection.Token, token);
                firstTransport.OnRequestReceived += (request, sendResponse) =>
                {
                    calls++;
                    sendResponse(CreateToolTextResponse(request.Id, "served"));
                };

                var start = firstTransport.StartAsync();
                yield return WaitForTask(start);
                Assert.IsTrue(start.Result);

                var missing = SendToolCallAsync(port, "execute_code");
                yield return WaitForTask(missing, 8f);
                Assert.AreEqual(HttpStatusCode.Unauthorized, missing.Result.StatusCode,
                    "a caller with no token must not reach the editor through the broker");

                var wrong = SendToolCallAsync(port, "execute_code", path: "/t/deadbeef/");
                yield return WaitForTask(wrong, 8f);
                Assert.AreEqual(HttpStatusCode.Unauthorized, wrong.Result.StatusCode);
                Assert.AreEqual(0, calls, "a refused request is refused before it is queued, not after the editor ran it");

                var right = SendToolCallAsync(port, "get_editor_state", path: "/t/" + token + "/");
                yield return WaitForTask(right, 8f);
                Assert.AreEqual(HttpStatusCode.OK, right.Result.StatusCode);
                Assert.AreEqual(1, calls);

                firstTransport.Dispose();
                firstTransport = null;

                secondTransport = new MCPBrokerClientTransport(port, connection.Token, rotated);
                secondTransport.OnRequestReceived += (request, sendResponse) =>
                    sendResponse(CreateToolTextResponse(request.Id, "served"));
                var restart = secondTransport.StartAsync();
                yield return WaitForTask(restart);
                Assert.IsTrue(restart.Result);

                var stale = SendToolCallAsync(port, "get_editor_state", path: "/t/" + token + "/");
                yield return WaitForTask(stale, 8f);
                Assert.AreEqual(HttpStatusCode.Unauthorized, stale.Result.StatusCode,
                    "a rotated token must retire the old one without restarting the broker");

                var current = SendToolCallAsync(port, "get_editor_state", path: "/t/" + rotated + "/");
                yield return WaitForTask(current, 8f);
                Assert.AreEqual(HttpStatusCode.OK, current.Result.StatusCode);
            }
            finally
            {
                firstTransport?.Dispose();
                secondTransport?.Dispose();
                MCPBrokerProcessManager.Stop(paths);
                DeleteTempRoot(root);
            }
        }

        [Test]
        public void BrokerSession_InitializeMintsAnIdAndUnknownIdsAreRefused()
        {
            Assert.IsTrue(MCPBrokerClientTransport.TryTakeSession(
                new MCPRequest { Method = "initialize" }, out var issued));
            Assert.IsFalse(string.IsNullOrEmpty(issued),
                "initialize must mint a session id, or the broker has none to return to the client");

            var live = new MCPRequest { Method = "tools/list", SessionId = issued };
            Assert.IsTrue(MCPBrokerClientTransport.TryTakeSession(live, out var reissued));
            Assert.IsNull(reissued, "only initialize issues an id");
            Assert.AreEqual(issued, live.SessionId,
                "the client's session has to reach the handler, or every broker client shares one slot");

            Assert.IsFalse(MCPBrokerClientTransport.TryTakeSession(
                new MCPRequest { Method = "tools/list", SessionId = "kw-not-a-session" }, out _),
                "a session the server does not know must be refused, not served");

            Assert.IsTrue(MCPBrokerClientTransport.TryTakeSession(
                new MCPRequest { Method = "tools/list" }, out _),
                "a client that sends no id at all is still served, as it was before sessions crossed the broker");
        }

        [Test]
        public void BrokerRedeliveryResponse_UsesRecoveryInfoAndDoesNotRerunTool()
        {
            DomainReloadHandler.StoreRecoveryInfo("execute_code", MCPToolCallStatus.Success.ToString(), "Compilation finished after reload.");

            var response = MCPServerService.TryCreateBrokerRedeliveryResponse(new MCPRequest
            {
                Id = "1",
                Method = "tools/call",
                IsBrokerRedelivery = true,
                Params = new Dictionary<string, object> { ["name"] = "execute_code" }
            });

            Assert.NotNull(response);
            Assert.IsNull(response.Error);
            var result = response.Result as Dictionary<string, object>;
            Assert.NotNull(result);
            Assert.AreEqual(false, result["isError"]);
            Assert.That(JsonCodec.Serialize(result), Does.Contain("Compilation finished after reload."));
            Assert.That(JsonCodec.Serialize(result), Does.Not.Contain("not re-run"),
                "in front of a success it reads as a request to call the tool again");
        }

        [Test]
        public void BrokerRedeliveryResponse_IgnoresARecordOlderThanTheCall()
        {
            DomainReloadHandler.StoreRecoveryInfo("execute_code", MCPToolCallStatus.Success.ToString(), "an earlier call's outcome");

            var request = Redelivery("execute_code");
            request.BrokerEnqueuedAtUtc = DateTime.UtcNow.AddSeconds(1);
            var stale = JsonCodec.Serialize(MCPServerService.TryCreateBrokerRedeliveryResponse(request).Result);
            Assert.That(stale, Does.Not.Contain("an earlier call's outcome"));
            Assert.That(stale, Does.Contain("was not re-run automatically"));

            request.BrokerEnqueuedAtUtc = DateTime.UtcNow.AddSeconds(-5);
            Assert.That(JsonCodec.Serialize(MCPServerService.TryCreateBrokerRedeliveryResponse(request).Result),
                Does.Contain("an earlier call's outcome"));
        }

        [Test]
        public void BrokerRedeliveryResponse_RunsACallThatWasStillWaitingAndNeverAnswersItWithAnothersRecord()
        {
            DomainReloadHandler.StoreRecoveryInfo("execute_code", MCPToolCallStatus.Interrupted.ToString(), "another call's outcome");
            var request = Redelivery("execute_code");
            request.SessionId = "kw-waiting-session";
            request.Id = 7L;
            var key = RequestCancellation.CallKey(request.SessionId, request.Id);

            try
            {
                DomainReloadHandler.SetWaiting(key, true);
                Assert.IsNull(MCPServerService.TryCreateBrokerRedeliveryResponse(request));
                Assert.IsNull(MCPServerService.TryCreateBrokerRedeliveryResponse(request), "a second reload came before it started");

                DomainReloadHandler.SetWaiting(key, false);
                var started = (Dictionary<string, object>)MCPServerService.TryCreateBrokerRedeliveryResponse(request).Result;
                Assert.AreEqual(true, started["isError"], "an interrupted call is not a success");
            }
            finally
            {
                DomainReloadHandler.SetWaiting(key, false);
                DomainReloadHandler.GetLastRecoveryInfo(consume: true);
            }
        }

        [Test]
        public void BrokerRedeliveryResponse_ReturnsGenericErrorWhenRecoveryIsUnavailable()
        {
            DomainReloadHandler.GetLastRecoveryInfo(consume: true);

            var response = MCPServerService.TryCreateBrokerRedeliveryResponse(new MCPRequest
            {
                Id = "1",
                Method = "tools/call",
                IsBrokerRedelivery = true,
                Params = new Dictionary<string, object> { ["name"] = "execute_code" }
            });

            Assert.NotNull(response);
            var result = response.Result as Dictionary<string, object>;
            Assert.NotNull(result);
            Assert.AreEqual(true, result["isError"]);
            Assert.That(JsonCodec.Serialize(result), Does.Contain("was not re-run automatically"));
        }

        [Test]
        public void BrokerRedeliveryResponse_LetsReplaySafeToolsRunInTheNewDomain()
        {
            foreach (var tool in new[]
                     {
                         "wait_for_compilation", "get_compilation_errors", "get_reload_recovery_status",
                         "get_editor_state", "get_scene_info"
                     })
            {
                var response = MCPServerService.TryCreateBrokerRedeliveryResponse(new MCPRequest
                {
                    Id = "1",
                    Method = "tools/call",
                    IsBrokerRedelivery = true,
                    Params = new Dictionary<string, object> { ["name"] = tool }
                });

                Assert.IsNull(response, tool + " is a pure read: answering it with the interrupted stub is the bug.");
            }
        }

        private static MCPRequest Redelivery(string tool)
        {
            return new MCPRequest
            {
                Id = "1",
                Method = "tools/call",
                IsBrokerRedelivery = true,
                Params = new Dictionary<string, object> { ["name"] = tool }
            };
        }

        [Test]
        public async Task BrokerRedelivery_OfRecompileWaitsWhileItsRecoveryRecordIsStillPending()
        {
            KitWright.Editor.Tools.Builtins.CompilationFunctions.MarkExternalSyncPending();
            try
            {
                DomainReloadHandler.StoreRecoveryInfo("request_recompile", MCPToolCallStatus.Success.ToString(), "compiled after reload");

                var answer = MCPServerService.TryCreateBrokerRedeliveryResponseAsync(
                    Redelivery("request_recompile"), TimeSpan.FromSeconds(30));
                await Task.Delay(600);
                Assert.IsFalse(answer.IsCompleted, "answered while the recompile was still pending");

                KitWright.Editor.Tools.Builtins.CompilationFunctions.ClearExternalSyncPending();
                var response = await answer;

                Assert.NotNull(response);
                Assert.That(JsonCodec.Serialize(response.Result), Does.Contain("compiled after reload"));
            }
            finally
            {
                KitWright.Editor.Tools.Builtins.CompilationFunctions.ClearExternalSyncPending();
                DomainReloadHandler.GetLastRecoveryInfo(consume: true);
            }
        }

        [Test]
        public async Task BrokerRedelivery_OfRecompileGivesUpWaitingAndAnswersTheStub()
        {
            KitWright.Editor.Tools.Builtins.CompilationFunctions.MarkExternalSyncPending();
            try
            {
                DomainReloadHandler.GetLastRecoveryInfo(consume: true);

                var response = await MCPServerService.TryCreateBrokerRedeliveryResponseAsync(
                    Redelivery("request_recompile"), TimeSpan.FromMilliseconds(300));

                Assert.NotNull(response);
                Assert.That(JsonCodec.Serialize(response.Result), Does.Contain("was not re-run automatically"));
            }
            finally
            {
                KitWright.Editor.Tools.Builtins.CompilationFunctions.ClearExternalSyncPending();
            }
        }

        [Test]
        public async Task BrokerRedelivery_OfAnotherToolDoesNotWaitOnAPendingRecompile()
        {
            KitWright.Editor.Tools.Builtins.CompilationFunctions.MarkExternalSyncPending();
            try
            {
                var started = DateTime.UtcNow;
                var response = await MCPServerService.TryCreateBrokerRedeliveryResponseAsync(
                    Redelivery("execute_code"), TimeSpan.FromSeconds(30));

                Assert.NotNull(response);
                Assert.Less((DateTime.UtcNow - started).TotalSeconds, 5, "waited on a recompile that is not this call's");
            }
            finally
            {
                KitWright.Editor.Tools.Builtins.CompilationFunctions.ClearExternalSyncPending();
            }
        }

        [Test]
        public void BrokerSource_IsVisibleToAssetDatabaseForUnityPackageExport()
        {
            var assetPath = ResolveBrokerSourceAssetPath();
            var source = AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath);

            Assert.NotNull(source, "Broker source TextAsset not found at " + assetPath);
            Assert.That(source.text, Does.Contain("kitwright-unity-mcp-broker"));
        }

        [Test]
        public void BrokerSpawn_PassesTheEditorsProtocolVersionToABrokerThatReadsIt()
        {
            var args = MCPBrokerProcessManager.BuildSpawnArguments(@"C:\b\broker.exe", 8765, "abc123");
            StringAssert.Contains("--protocol " + MCPBrokerProtocol.Version, args,
                "without this the broker answers 0, fails every health probe, and the transport " +
                "silently falls back to in-process HTTP");

            var source = AssetDatabase.LoadAssetAtPath<TextAsset>(ResolveBrokerSourceAssetPath());
            Assert.NotNull(source, "Broker source TextAsset not found");
            StringAssert.Contains(MCPBrokerProcessManager.TokenVariable, source.text,
                "without its token the broker exits at once");
            StringAssert.Contains("\"--protocol\"", source.text,
                "the broker must still read the argument the editor sends");
            Assert.That(source.text, Does.Not.Match(@"const\s+int\s+ProtocolVersion"),
                "a second declaration here is what made a one-sided bump possible");
        }

        [Test]
        public void BrokerLog_DoesNotWriteToTheStderrItInheritsFromUnity()
        {
            var source = AssetDatabase.LoadAssetAtPath<TextAsset>(ResolveBrokerSourceAssetPath());
            Assert.NotNull(source, "Broker source TextAsset not found");
            Assert.That(source.text, Does.Not.Contain("Console.Error"),
                "the broker is spawned without redirection, so stderr is Unity's own Editor.log");
            StringAssert.Contains("AppDomain.CurrentDomain.BaseDirectory", source.text,
                "broker diagnostics belong in a file beside the broker exe");
        }

        // Both broker calls run on a thread pool thread and read their response with no timeout Mono
        // honours. Stop() frees them by aborting what Track() recorded, so a call that registers after
        // AbortInFlight has emptied the set is unabortable -- and domain unload waits for thread pool
        // jobs with no timeout, so that one job hangs the editor in "Reloading Domain" forever. The
        // guard is what keeps the window shut, and it was missing from the push side once already.
        [Test]
        public void BrokerCalls_BailOutWhenTheTransportIsAlreadyStopping()
        {
            var transport = Path.Combine(
                Path.GetDirectoryName(ResolveBrokerSourcePath()), "MCPBrokerClientTransport.cs");
            var source = File.ReadAllText(transport);

            // Match the declaration, not a call site: "() => PullOnce()" appears first in the file.
            foreach (var method in new[] { "BrokerPullResult PullOnce(", "void PushOnce(" })
            {
                var start = source.IndexOf(method, StringComparison.Ordinal);
                Assert.Greater(start, 0, method + " not found in " + transport);

                var body = source.Substring(start, Math.Min(2400, source.Length - start));
                var trackAt = body.IndexOf("Track(request)", StringComparison.Ordinal);
                var guardAt = body.IndexOf("!_isRunning", StringComparison.Ordinal);

                Assert.Greater(trackAt, 0, method + " must register its request with Track()");
                Assert.Greater(guardAt, trackAt,
                    method + " must re-check _isRunning after Track(), or a request created while " +
                    "Stop() is running is one nothing can abort: " + transport);
            }
        }

        [Test]
        public void BrokerCompile_DrainsBothPipesConcurrently()
        {
            var manager = Path.Combine(
                Path.GetDirectoryName(ResolveBrokerSourcePath()), "MCPBrokerProcessManager.cs");
            var source = File.ReadAllText(manager);

            // Reading one redirected pipe to the end first lets the compiler fill the other and block,
            // which blocks the editor thread, and WaitForExit's timeout is never reached.
            Assert.That(source, Does.Not.Contain("StandardOutput.ReadToEnd()"), "Use ReadToEndAsync: " + manager);
            Assert.That(source, Does.Not.Contain("StandardError.ReadToEnd()"), "Use ReadToEndAsync: " + manager);
        }

        private static MCPResponse CreateToolTextResponse(object id, string text)
        {
            return new MCPResponse
            {
                Id = id,
                Result = new Dictionary<string, object>
                {
                    ["content"] = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["type"] = "text",
                            ["text"] = text
                        }
                    }
                }
            };
        }

        private const string ReloadingNotice = "Unity is recompiling scripts, so this tool did not run";

        // Broker protocol v3: a tools/call landing while no backend is attached is a wait, not a
        // failure, so it comes back as ordinary tool output. Protocol calls still error, because a
        // fake result for those would corrupt the handshake.
        private static void AssertToolCallToldToRetry(string body)
        {
            Assert.That(body, Does.Contain("\"id\":\"test\""));
            Assert.That(body, Does.Contain("\"isError\":false"));
            Assert.That(body, Does.Contain(ReloadingNotice));
            Assert.That(body, Does.Not.Contain("\"error\""));
        }

        private static void AssertProtocolCallErrored(string body)
        {
            Assert.That(body, Does.Contain("\"code\":-32001"));
            Assert.That(body, Does.Contain("Unity MCP backend is reloading or reconnecting"));
            Assert.That(body, Does.Contain("\"retryable\":true"));
        }

        private static async Task<string> SendToolsListAsync(int port)
        {
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) })
            using (var content = new StringContent(
                       "{\"jsonrpc\":\"2.0\",\"id\":\"test\",\"method\":\"tools/list\",\"params\":{}}",
                       Encoding.UTF8,
                       "application/json"))
            {
                var response = await client.PostAsync("http://127.0.0.1:" + port + "/", content);
                return await response.Content.ReadAsStringAsync();
            }
        }

        private static async Task<HttpResponseMessage> SendToolCallAsync(int port, string toolName,
            string origin = null, string mcpSessionId = null, string path = "/")
        {
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) })
            using (var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + path))
            {
                if (origin != null)
                    request.Headers.Add("Origin", origin);
                if (mcpSessionId != null)
                    request.Headers.Add("Mcp-Session-Id", mcpSessionId);
                request.Content = new StringContent(
                    "{\"jsonrpc\":\"2.0\",\"id\":\"test\",\"method\":\"tools/call\",\"params\":{\"name\":\"" + toolName + "\",\"arguments\":{}}}",
                    Encoding.UTF8,
                    "application/json");

                var response = await client.SendAsync(request);
                // Buffered by SendAsync, so the body survives disposing the client below.
                await response.Content.LoadIntoBufferAsync();
                return response;
            }
        }

        private static async Task<string> SendToolCallBodyAsync(int port, string toolName) =>
            await (await SendToolCallAsync(port, toolName)).Content.ReadAsStringAsync();

        private static IEnumerator WaitForTask(Task task, float timeoutSeconds = 5f)
        {
            var start = Time.realtimeSinceStartup;
            while (!task.IsCompleted)
            {
                if (Time.realtimeSinceStartup - start > timeoutSeconds)
                    throw new TimeoutException("Timed out waiting for async test task.");

                yield return null;
            }

            if (task.IsFaulted)
                throw task.Exception;
        }

        [UnityTest]
        public IEnumerator BrokerTransport_StopAbortsAPullTheBrokerNeverAnswers()
        {
            var port = GetFreeTcpPort();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            Socket heldPull = null;
            var serving = Task.Run(() =>
            {
                while (true)
                {
                    Socket socket;
                    try { socket = listener.AcceptSocket(); }
                    catch { return; }

                    var head = ReadRequestHead(socket);
                    // The pull is accepted and then never answered, which is what a healthy
                    // long poll looks like right up until the editor decides to reload.
                    if (head.Contains(MCPBrokerProtocol.PullPath))
                    {
                        heldPull = socket;
                        continue;
                    }

                    try
                    {
                        socket.Send(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                        socket.Close();
                    }
                    catch { }
                }
            });

            var transport = new MCPBrokerClientTransport(port, "token");
            try
            {
                Assert.IsTrue(transport.StartAsync().Result, "transport should attach to the fake broker");

                var waitForPull = Stopwatch.StartNew();
                while (heldPull == null && waitForPull.ElapsedMilliseconds < 5000)
                    yield return null;
                Assert.IsNotNull(heldPull, "the transport never issued a pull");

                transport.Stop();

                // Peer-closed shows up as readable-with-zero-bytes. Without the abort the client
                // stays parked in the socket wait for the full 35s pull timeout, and a thread in
                // that native wait is one Mono cannot abort for a domain reload.
                var freed = Stopwatch.StartNew();
                var closed = false;
                while (!closed && freed.ElapsedMilliseconds < 5000)
                {
                    closed = heldPull.Poll(0, SelectMode.SelectRead) && heldPull.Available == 0;
                    yield return null;
                }

                Assert.IsTrue(closed, "Stop() left the pull socket open; the editor would hang in Reloading Domain");
            }
            finally
            {
                transport.Dispose();
                try { heldPull?.Close(); } catch { }
                listener.Stop();
                serving.Wait(2000);
            }
        }

        // The test runner fails a test that logs an error, so a stop that logs its own abort is red here.
        [UnityTest]
        public IEnumerator BrokerTransport_StopDuringAPushLogsNoError()
        {
            var port = GetFreeTcpPort();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            var pulls = 0;
            Socket heldPull = null;
            Socket heldPush = null;
            var serving = Task.Run(() =>
            {
                while (true)
                {
                    Socket socket;
                    try { socket = listener.AcceptSocket(); }
                    catch { return; }

                    var head = ReadRequestHead(socket);
                    if (head.Contains(MCPBrokerProtocol.PushPath))
                    {
                        heldPush = socket;
                        continue;
                    }

                    var body = Array.Empty<byte>();
                    if (head.Contains(MCPBrokerProtocol.PullPath))
                    {
                        if (++pulls > 1)
                        {
                            heldPull = socket;
                            continue;
                        }

                        body = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"get_editor_state\",\"arguments\":{}}}");
                    }

                    try
                    {
                        socket.Send(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" + MCPBrokerProtocol.ReqIdHeader +
                            ": 1\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n"));
                        socket.Send(body);
                        socket.Close();
                    }
                    catch { }
                }
            });

            var transport = new MCPBrokerClientTransport(port, "token");
            transport.OnRequestReceived += (request, sendResponse) => sendResponse(CreateToolTextResponse(request.Id, "ok"));
            try
            {
                Assert.IsTrue(transport.StartAsync().Result, "transport should attach to the fake broker");

                var waited = Stopwatch.StartNew();
                while (heldPush == null && waited.ElapsedMilliseconds < 5000)
                    yield return null;
                Assert.IsNotNull(heldPush, "the transport never pushed the answer");

                transport.Stop();
                yield return new WaitForSecondsRealtime(0.5f);
            }
            finally
            {
                transport.Dispose();
                try { heldPull?.Close(); } catch { }
                try { heldPush?.Close(); } catch { }
                listener.Stop();
                serving.Wait(2000);
            }
        }

        // The broker hands one request to each pull and never waits for the one before it, so the
        // only thing that serialized broker mode was the editor awaiting the handler before pulling
        // again: a ping sent behind a slow call sat in the broker queue until that call answered.
        [UnityTest]
        public IEnumerator BrokerTransport_PullsTheNextRequestWhileAHandlerIsStillRunning()
        {
            var port = GetFreeTcpPort();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            var pulls = 0;
            var heldPulls = new List<Socket>();
            var serving = Task.Run(() =>
            {
                while (true)
                {
                    Socket socket;
                    try { socket = listener.AcceptSocket(); }
                    catch { return; }

                    var head = ReadRequestHead(socket);
                    if (head.Contains(MCPBrokerProtocol.PullPath))
                    {
                        if (Interlocked.Increment(ref pulls) > 1)
                        {
                            lock (heldPulls)
                                heldPulls.Add(socket);
                            continue;
                        }

                        var body = Encoding.UTF8.GetBytes(
                            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"get_editor_state\",\"arguments\":{}}}");
                        var response = "HTTP/1.1 200 OK\r\n" +
                                       MCPBrokerProtocol.ReqIdHeader + ": 1\r\n" +
                                       "Content-Type: application/json\r\n" +
                                       "Content-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
                        try
                        {
                            socket.Send(Encoding.ASCII.GetBytes(response));
                            socket.Send(body);
                            socket.Close();
                        }
                        catch { }
                        continue;
                    }

                    try
                    {
                        socket.Send(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                        socket.Close();
                    }
                    catch { }
                }
            });

            var handled = 0;
            var transport = new MCPBrokerClientTransport(port, "token");
            // Never answers, like a tool that takes its time.
            transport.OnRequestReceived += (request, sendResponse) => Interlocked.Increment(ref handled);
            try
            {
                Assert.IsTrue(transport.StartAsync().Result, "transport should attach to the fake broker");

                var waited = Stopwatch.StartNew();
                while ((Volatile.Read(ref pulls) < 2 || Volatile.Read(ref handled) < 1) && waited.ElapsedMilliseconds < 5000)
                    yield return null;

                Assert.AreEqual(1, Volatile.Read(ref handled), "the first request should have reached the handler");
                Assert.GreaterOrEqual(Volatile.Read(ref pulls), 2,
                    "the transport waited for the handler before pulling again, so every broker call queues " +
                    "behind the one before it");
            }
            finally
            {
                transport.Dispose();
                lock (heldPulls)
                {
                    foreach (var socket in heldPulls)
                    {
                        try { socket.Close(); } catch { }
                    }
                }

                listener.Stop();
                serving.Wait(2000);
            }
        }

        [UnityTest]
        public IEnumerator BrokerTransport_SkipsDetachWhileTheDomainIsReloading()
        {
            var port = GetFreeTcpPort();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            var detaches = new List<string>();
            var heldPulls = new List<Socket>();

            int DetachCount()
            {
                lock (detaches)
                    return detaches.Count;
            }

            var serving = Task.Run(() =>
            {
                while (true)
                {
                    Socket socket;
                    try { socket = listener.AcceptSocket(); }
                    catch { return; }

                    var head = ReadRequestHead(socket);
                    if (head.Contains(MCPBrokerProtocol.PullPath))
                    {
                        lock (heldPulls)
                            heldPulls.Add(socket);
                        continue;
                    }

                    if (head.Contains(MCPBrokerProtocol.DetachPath))
                    {
                        lock (detaches)
                            detaches.Add(head);
                    }

                    try
                    {
                        socket.Send(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                        socket.Close();
                    }
                    catch { }
                }
            });

            var reloading = new MCPBrokerClientTransport(port, "token");
            var stopping = new MCPBrokerClientTransport(port, "token");
            try
            {
                MCPBrokerClientTransport.SuppressDetach = true;
                Assert.IsTrue(reloading.StartAsync().Result, "transport should attach to the fake broker");
                reloading.Stop();

                yield return new WaitForSecondsRealtime(0.5f);
                Assert.AreEqual(0, DetachCount(),
                    "beforeAssemblyReload must not POST detach: it blocks the editor thread on a socket " +
                    "the broker answers under the same lock it holds while writing to other clients, and " +
                    "the response read has no timeout Mono honours -- that is the Reloading Domain hang");

                // The other half of the contract: a stop that is not a reload still notifies the
                // broker, so the flag cannot quietly turn detach into dead code.
                MCPBrokerClientTransport.SuppressDetach = false;
                Assert.IsTrue(stopping.StartAsync().Result, "transport should attach to the fake broker");
                stopping.Stop();

                var waited = Stopwatch.StartNew();
                while (DetachCount() == 0 && waited.ElapsedMilliseconds < 3000)
                    yield return null;

                Assert.AreEqual(1, DetachCount(), "an ordinary stop should still tell the broker it is going away");
            }
            finally
            {
                MCPBrokerClientTransport.SuppressDetach = false;
                stopping.Dispose();
                reloading.Dispose();
                lock (heldPulls)
                {
                    foreach (var socket in heldPulls)
                    {
                        try { socket.Close(); } catch { }
                    }
                }

                listener.Stop();
                serving.Wait(2000);
            }
        }

        private static string ReadRequestHead(Socket socket)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (socket.Receive(one, 0, 1, SocketFlags.None) <= 0)
                    break;
                head.Append((char)one[0]);
            }

            return head.ToString();
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        private static MCPBrokerProcessManager.MCPBrokerRuntimePaths CreateBrokerPaths(string root)
        {
            var cache = Path.Combine(root, "cache");
            SeedBrokerCache(cache);
            return new MCPBrokerProcessManager.MCPBrokerRuntimePaths(
                Path.Combine(root, "broker.pid"),
                cache,
                ResolveBrokerSourcePath());
        }

        private static string s_builtBrokerCache;

        // One mcs run for the whole fixture; each test still gets a cache of its own, copied from it.
        private static void SeedBrokerCache(string cache)
        {
            var mono = MCPBrokerProcessManager.ResolveMono(string.Empty);
            if (string.IsNullOrEmpty(mono))
                return;

            if (s_builtBrokerCache == null || !Directory.Exists(s_builtBrokerCache))
            {
                s_builtBrokerCache = CreateTempRoot();
                MCPBrokerProcessManager.EnsureBrokerExe(new MCPBrokerProcessManager.MCPBrokerRuntimePaths(
                    Path.Combine(s_builtBrokerCache, "broker.pid"), s_builtBrokerCache, ResolveBrokerSourcePath()), mono);
            }

            Directory.CreateDirectory(cache);
            // A build that failed leaves nothing to copy, and the test then reports it from its own compile.
            foreach (var name in new[] { "keepalive-broker-env.exe", "keepalive-broker.built.txt" })
            {
                var built = Path.Combine(s_builtBrokerCache, name);
                if (File.Exists(built))
                    File.Copy(built, Path.Combine(cache, name));
            }
        }

        [OneTimeTearDown]
        public void DeleteBuiltBroker()
        {
            if (s_builtBrokerCache != null)
                DeleteTempRoot(s_builtBrokerCache);
            s_builtBrokerCache = null;
        }

        // These tests read the broker source straight off disk (and via AssetDatabase) so a
        // running broker/exported package can be verified against the exact same script. The
        // repo checks this package out at Assets/unity-mcp, but consumers install it as a real
        // UPM package (embedded, git, or registry) rooted at Packages/<name> or
        // Library/PackageCache/<name>@version -- resolve through PackageInfo first and only fall
        // back to the repo's own dev layout.
        private const string BrokerSourceRelativePath = "Editor/MCP/Server/Broker/keepalive-broker.cs.txt";

        private static string ResolveBrokerSourcePath()
        {
            var packageInfo = PackageInfo.FindForAssembly(typeof(MCPBrokerProcessManager).Assembly);
            var path = packageInfo != null
                ? Path.Combine(packageInfo.resolvedPath, BrokerSourceRelativePath.Replace('/', Path.DirectorySeparatorChar))
                : Path.Combine(Application.dataPath, "unity-mcp", BrokerSourceRelativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(path), "Broker source was not found at " + path);
            return path;
        }

        private static string ResolveBrokerSourceAssetPath()
        {
            var packageInfo = PackageInfo.FindForAssembly(typeof(MCPBrokerProcessManager).Assembly);
            return packageInfo != null
                ? packageInfo.assetPath + "/" + BrokerSourceRelativePath
                : "Assets/unity-mcp/" + BrokerSourceRelativePath;
        }

        private static void WriteBrokerState(
            MCPBrokerProcessManager.MCPBrokerRuntimePaths paths,
            int pid,
            int port,
            string token,
            int protocol = MCPBrokerProtocol.Version)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(paths.PidFilePath));
            File.WriteAllText(paths.PidFilePath,
                pid + "\n" +
                port + "\n" +
                token + "\n" +
                protocol + "\n");
        }

        private static Process StartLongRunningProcess()
        {
            var startInfo = Application.platform == RuntimePlatform.WindowsEditor
                ? new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/C ping -n 60 127.0.0.1 > nul",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
                : new ProcessStartInfo
                {
                    FileName = "/bin/sleep",
                    Arguments = "60",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

            var process = Process.Start(startInfo);
            Assert.NotNull(process, "Failed to start a long-running test process.");
            return process;
        }

        private static void StopProcess(Process process)
        {
            if (process == null)
                return;

            try
            {
                if (!process.HasExited)
                    process.Kill();
                process.WaitForExit(2000);
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        private static string CreateTempRoot()
        {
            var path = Path.Combine(Path.GetTempPath(), "KitWrightBrokerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteTempRoot(string path)
        {
            // On a busy machine Windows keeps the files of a broker that was just killed locked for a moment.
            for (var attempt = 0; Directory.Exists(path); attempt++)
            {
                try { Directory.Delete(path, true); }
                catch (Exception e) when (attempt < 50 && (e is IOException || e is UnauthorizedAccessException)) { Thread.Sleep(100); }
            }
        }

        [Test]
        public void KeepWithinBrokerLimit_PassesASmallReplyThroughUntouched()
        {
            const string reply = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}";

            Assert.AreSame(reply, MCPBrokerClientTransport.KeepWithinBrokerLimit(reply, 1));
        }

        [Test]
        public void KeepWithinBrokerLimit_AnswersAReplyTheBrokerWouldDropWithAnErrorForTheSameRequest()
        {
            var tooBig = new string('x', 33 * 1024 * 1024);

            var answer = MCPBrokerClientTransport.KeepWithinBrokerLimit(tooBig, 7);

            Assert.Less(answer.Length, 1024);
            var parsed = JObject.Parse(answer);
            Assert.AreEqual(7, (int)parsed["id"]);
            Assert.AreEqual(-32000, (int)parsed["error"]["code"]);
            StringAssert.Contains("32 MB", (string)parsed["error"]["message"]);
        }
    }
}
