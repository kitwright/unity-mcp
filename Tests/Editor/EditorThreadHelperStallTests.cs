// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Threading;
using NUnit.Framework;
using UnityEditor.PackageManager;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    public sealed class EditorThreadHelperStallTests
    {
        [Test]
        public void LooksBlocked_SeparatesAStalledEditorFromAMerelySlowTool()
        {
            Assert.IsFalse(Blocked(TimeSpan.FromMilliseconds(200)),
                "A slow but pumping editor must not be reported as blocked.");
            Assert.IsFalse(Blocked(TimeSpan.FromSeconds(4)),
                "Under the staleness threshold is still healthy.");

            Assert.IsTrue(Blocked(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(Blocked(TimeSpan.FromMinutes(2)));

            Assert.IsFalse(
                EditorThreadHelper.LooksBlocked(true, TimeSpan.FromMinutes(2), false, false),
                "A call that already returned must never be failed after the fact.");
        }

        // CoplayDev/unity-mcp #1130, #1341.
        [Test]
        public void LooksBlocked_LeavesOurOwnLongSynchronousToolToItsTimeoutBudget()
        {
            Assert.IsFalse(
                EditorThreadHelper.LooksBlocked(false, TimeSpan.FromMinutes(6), true, false),
                "A six-minute build is not a blocked editor; its [LongRunningTool] ceiling owns it.");

            Assert.IsTrue(
                EditorThreadHelper.LooksBlocked(false, TimeSpan.FromMinutes(6), true, true),
                "A modal our own work item opened is still a block - that is what the probe is for.");

            Assert.IsTrue(
                EditorThreadHelper.LooksBlocked(false, TimeSpan.FromMinutes(6), false, false),
                "Nothing of ours is running, so a stale pump is someone else blocking the editor.");
        }

        // An import, a domain reload or a play-mode transition stops the pump exactly like a modal
        // does, and leaves nothing of ours counted once whatever started it has returned.
        [Test]
        public void LooksBlocked_LeavesTheEditorAloneWhileItIsImportingOrReloading()
        {
            Assert.IsTrue(
                EditorThreadHelper.LooksBlocked(false, TimeSpan.FromSeconds(24), false, false, false),
                "Baseline: a stale pump with nothing of ours running is the case this guards.");

            Assert.IsFalse(
                EditorThreadHelper.LooksBlocked(false, TimeSpan.FromSeconds(24), false, false, true),
                "The editor stopped pumping to do its own work, so nobody is blocking it.");

            Assert.IsTrue(
                EditorThreadHelper.LooksBlocked(false, TimeSpan.FromSeconds(24), false, true, true),
                "A dialog that was actually found owns the loop whatever the editor was doing.");
        }

        // The watchdog looked once, at 20 s, so a dialog that opened later was never reported.
        [Test]
        public void LaterProbes_ReportOnlyADialogTheyCanSee()
        {
            var stale = TimeSpan.FromSeconds(30);

            Assert.IsTrue(EditorThreadHelper.ProbeFails(true, false, stale, false, false, false, false),
                "the first look still reports a stall it cannot explain");
            Assert.IsFalse(EditorThreadHelper.ProbeFails(false, false, stale, false, false, false, false),
                "a later guess would fail an import that merely started late");
            Assert.IsTrue(EditorThreadHelper.ProbeFails(false, false, stale, true, true, false, false),
                "a dialog that opened after the first look must be reported");
            Assert.IsFalse(EditorThreadHelper.ProbeFails(true, false, stale, false, false, true, false),
                "a progress bar is not a blocked editor");
            Assert.IsTrue(EditorThreadHelper.ProbeFails(true, false, stale, true, true, true, false),
                "a question on top of a progress bar is still a question");
        }

        // Run through run_tests, the suite itself sits under tool calls that are still counted.
        private sealed class NoOtherWorkItems : IDisposable
        {
            private static readonly System.Reflection.FieldInfo Depth = typeof(EditorThreadHelper).GetField(
                "s_workItemDepth", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

            private readonly int _others = (int)Depth.GetValue(null);

            public NoOtherWorkItems() => Depth.SetValue(null, 0);

            public void Dispose() => Depth.SetValue(null, (int)Depth.GetValue(null) + _others);
        }

        [Test]
        public void WorkItemRunning_IsTrueInsideTheWorkItemAndFalseOutsideIt()
        {
            using var alone = new NoOtherWorkItems();
            Assert.IsFalse(EditorThreadHelper.WorkItemRunning, "Nothing is mid-flight before the pump.");

            PumpOnce(cancelBeforePump: false, out var sawWorkItemRunning);

            Assert.IsTrue(sawWorkItemRunning,
                "The flag has to be set around the invoke, or the probe cannot see a build.");
            Assert.IsFalse(EditorThreadHelper.WorkItemRunning, "The finally must clear it again.");
        }

        // The pump's count drops when the queued lambda returns, which for an async tool is its first
        // real await, not its end. Read naively the watchdog then sees "nothing of ours is running"
        // over a stale pump and fails a call that was only waiting on a compile.
        [Test]
        public void WorkItemRunning_StaysTrueWhileAnAsyncToolIsStillAwaiting()
        {
            using var alone = new NoOtherWorkItems();
            using (var helper = new EditorThreadHelper())
            {
                var gate = new TaskCompletionSource<bool>();

                using (var handoff = new ManualResetEventSlim())
                {
                    Task.Run(() =>
                    {
                        helper.ExecuteAsyncOnEditorThreadAsync(async () => await gate.Task);
                        handoff.Set();
                    });

                    Assert.IsTrue(handoff.Wait(TimeSpan.FromSeconds(5)), "The work item was never queued.");
                }

                helper.ProcessQueues();

                Assert.IsTrue(EditorThreadHelper.WorkItemRunning,
                    "The tool is still awaiting, so the watchdog must not read the editor as idle.");

                gate.SetResult(true);

                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (EditorThreadHelper.WorkItemRunning && DateTime.UtcNow < deadline)
                    Thread.Sleep(10);

                Assert.IsFalse(EditorThreadHelper.WorkItemRunning,
                    "The count has to come back down once the tool finishes, or nothing ever looks blocked again.");
            }
        }

        private static bool Blocked(TimeSpan sinceLastPump) =>
            EditorThreadHelper.LooksBlocked(false, sinceLastPump, false, false);

        [Test]
        public void BlockedMessage_NamesTheCauseAndTheWayOut()
        {
            var message = EditorThreadHelper.BlockedMessage(TimeSpan.FromSeconds(21), null, canListDialogs: false);

            StringAssert.Contains("EDITOR_NOT_PUMPING", message);
            StringAssert.Contains("21s", message);
            StringAssert.Contains("modal dialog", message);
            StringAssert.Contains("Scene(s) Have Been Modified", message);
            StringAssert.Contains("ask the user", message, "an agent told to dismiss the dialog itself polled the blocked editor instead");
            StringAssert.Contains("check what it did", message,
                "a later probe fails calls that are already running, and a blind retry applies them twice");
        }

        // Where the windows were listed and none is a dialog, a long frame or import must not stop an agent.
        [Test]
        public void BlockedMessage_WithNoDialogWindowSaysToCallAgain()
        {
            var message = EditorThreadHelper.BlockedMessage(TimeSpan.FromSeconds(21), null, canListDialogs: true);

            StringAssert.Contains("No dialog window was found", message);
            StringAssert.Contains("Call again", message);
            StringAssert.DoesNotContain("do not retry", message);
        }

        [Test]
        public void BlockedMessage_NamesARunningBuildInsteadOfADialog()
        {
            EditorThreadHelper.BusyWith = "A player build is running. Poll build_status.";
            try
            {
                var message = EditorThreadHelper.BlockedMessage(TimeSpan.FromSeconds(21), "Building Player");

                StringAssert.Contains("build_status", message);
                StringAssert.Contains("Building Player", message, "a prompt raised during the build has to be mentioned");
                StringAssert.DoesNotContain("dismiss", message);
            }
            finally
            {
                EditorThreadHelper.BusyWith = null;
            }
        }

        [Test]
        public void BlockedMessage_NamesTheDialogWhenTheProbeIdentifiedOne()
        {
            var message = EditorThreadHelper.BlockedMessage(
                TimeSpan.FromSeconds(21), "Scene(s) Have Been Modified [buttons: Save | Don't Save | Cancel]");

            StringAssert.Contains("EDITOR_NOT_PUMPING", message);
            StringAssert.Contains("Scene(s) Have Been Modified [buttons: Save | Don't Save | Cancel]", message);
            Assert.IsFalse(message.Contains("The usual cause"),
                "A named dialog must replace the guess, not sit next to it.");
        }

        // A dialog left open for hours cost every call the full 20 s before the same answer.
        [Test]
        public void ACallArrivingBehindADialog_IsAnsweredAtOnceAndNeverRuns()
        {
            var ran = false;
            Task<bool> call;
            using (var helper = new EditorThreadHelper())
            {
                call = CallFromAStalledLoop(helper, "Prefab Has Been Modified [buttons: Save | Cancel]",
                    () => ran = true);
                Assert.IsTrue(call.IsFaulted, "the answer must not wait for the probe");
                helper.ProcessQueues();
            }

            Assert.IsFalse(ran, "a refused call must not run once the dialog closes");
            Assert.IsInstanceOf<EditorNotPumpingException>(call.Exception?.InnerException);
            var message = call.Exception.InnerException.Message;
            StringAssert.Contains("Prefab Has Been Modified [buttons: Save | Cancel]", message);
            StringAssert.Contains("get_editor_dialog", message);
            StringAssert.Contains("dismiss_editor_dialog", message);
            StringAssert.Contains("the choice is the user's", message);
            Assert.That(MCPToolExportPolicy.DefaultCoreTools,
                Does.Contain("get_editor_dialog").And.Contain("dismiss_editor_dialog"),
                "a tool named behind a dialog cannot be unlocked then, so the default profile has to carry it");
        }

        [Test]
        public void ACallArrivingAtAStalledLoopWithNoDialog_IsStillQueued()
        {
            var ran = false;
            using (var helper = new EditorThreadHelper())
            {
                var call = CallFromAStalledLoop(helper, null, () => ran = true);
                Assert.IsFalse(call.IsCompleted, "a stall with no dialog may be an import that is about to end");
                helper.ProcessQueues();
            }

            Assert.IsTrue(ran);
        }

        private static Task<bool> CallFromAStalledLoop(EditorThreadHelper helper, string dialog, Action body)
        {
            helper.Idle = () => TimeSpan.FromSeconds(30);
            helper.ReadDialog = () => dialog;

            Task<bool> call = null;
            Assert.IsTrue(Task.Run(() =>
            {
                call = helper.ExecuteAsyncOnEditorThreadAsync(() =>
                {
                    body();
                    return Task.FromResult(true);
                });
            }).Wait(TimeSpan.FromSeconds(5)));
            return call;
        }

        [Test]
        public void DialogDescription_CarriesTheMessageOnOneBoundedLine()
        {
            Assert.AreEqual("Title: line one line two [buttons: Save | Cancel]",
                Win32Dialogs.Describe("Title", "line one\r\nline two", new[] { "Save", "Cancel" }));
            Assert.Less(Win32Dialogs.Describe("Title", new string('x', 2000), Array.Empty<string>()).Length, 320);
        }

        [Test]
        public void FailBlockedCall_CancelsTheItemItJustGaveUpOn()
        {
            var tcs = new TaskCompletionSource<string>();
            using (var queuedItem = new CancellationTokenSource())
            {
                Assert.IsTrue(EditorThreadHelper.FailBlockedCall(tcs, TimeSpan.FromSeconds(21), null, queuedItem));

                Assert.IsInstanceOf<TimeoutException>(
                    tcs.Task.Exception?.InnerException, "the caller has to see why it was given up on");
                Assert.IsTrue(queuedItem.IsCancellationRequested,
                    "an item left queued runs once the modal closes - and again on the client's retry");
            }
        }

        // ExecuteAsyncOnEditorThreadAsync disposes the item's source in a synchronous continuation
        // of the call's own task, so completing the call first left Cancel throwing on a disposed
        // source and the item queued to run once the modal closed.
        [Test]
        public void FailBlockedCall_CancelsTheItemEvenWhenCompletingTheCallDisposesIt()
        {
            var tcs = new TaskCompletionSource<string>();
            var queuedItem = new CancellationTokenSource();
            var itemToken = queuedItem.Token;
            tcs.Task.ContinueWith(_ => queuedItem.Dispose(), TaskContinuationOptions.ExecuteSynchronously);

            Assert.IsTrue(EditorThreadHelper.FailBlockedCall(tcs, TimeSpan.FromSeconds(21), null, queuedItem));

            Assert.IsTrue(itemToken.IsCancellationRequested,
                "an item left queued runs once the modal closes - and again on the client's retry");
            Assert.IsInstanceOf<EditorNotPumpingException>(tcs.Task.Exception?.InnerException);
        }

        [Test]
        public void EditorNotPumpingResponse_AnswersTheWatchdogVerdictAsATimeoutNotAnInternalError()
        {
            var request = new MCPRequest { Id = 7 };
            var blocked = Task.FromException<MCPResponse>(new EditorNotPumpingException("EDITOR_NOT_PUMPING: stalled"));

            var response = MCPServerService.EditorNotPumpingResponse(request, blocked);

            Assert.AreEqual(-32001, response.Error.Code);
            Assert.AreEqual("EDITOR_NOT_PUMPING: stalled", response.Error.Message);
            Assert.AreEqual(7, response.Id);

            Assert.IsNull(MCPServerService.EditorNotPumpingResponse(
                    request, Task.FromException<MCPResponse>(new TimeoutException("the tool's own"))),
                "a tool's own timeout is not the watchdog's verdict");
            Assert.IsNull(MCPServerService.EditorNotPumpingResponse(request, Task.FromResult(new MCPResponse())));
        }

        [Test]
        public void EditorNotPumpingResponse_DropsACallThatHasNotStartedAndLeavesARunningOne()
        {
            var blocked = Task.FromException<MCPResponse>(new EditorNotPumpingException("EDITOR_NOT_PUMPING: stalled"));
            var request = new MCPRequest { Id = 7 };

            using (var waiting = new CancellationTokenSource())
            using (var ceiling = new CancellationTokenSource())
            using (RequestCancellation.Register("stall", 7L, waiting, waiting.Token, ceiling.Token))
            {
                MCPServerService.EditorNotPumpingResponse(request, blocked, waiting.Token, ceiling);

                Assert.IsTrue(ceiling.IsCancellationRequested, "the gate waiter must leave the gate queue");
                Assert.IsFalse(RequestCancellation.TryStart(waiting.Token),
                    "the answer says it was dropped, so a retry would apply it twice");
            }

            using (var running = new CancellationTokenSource())
            using (var ceiling = new CancellationTokenSource())
            using (RequestCancellation.Register("stall", 8L, running, running.Token, ceiling.Token))
            {
                Assert.IsTrue(RequestCancellation.TryStart(running.Token));

                MCPServerService.EditorNotPumpingResponse(request, blocked, running.Token, ceiling);

                Assert.IsFalse(ceiling.IsCancellationRequested, "a running call keeps the mutation gate");
            }
        }

        [Test]
        public async Task ExpireCeilingAsync_FreesTheGateOfACallAnsweredEarlyOnlyOnceTheCeilingPasses()
        {
            using (var ceiling = new CancellationTokenSource())
            {
                var expiry = MCPServerService.ExpireCeilingAsync(ceiling, 50);
                Assert.IsFalse(ceiling.IsCancellationRequested, "the tool may still be running");

                await expiry;

                Assert.IsTrue(ceiling.IsCancellationRequested, "a hung tool must not hold the gate for good");
            }
        }

        [Test]
        public void FailBlockedCall_LeavesAFinishedCallAlone()
        {
            var tcs = new TaskCompletionSource<string>();
            tcs.SetResult("done");

            using (var queuedItem = new CancellationTokenSource())
            {
                Assert.IsFalse(EditorThreadHelper.FailBlockedCall(tcs, TimeSpan.FromSeconds(21), null, queuedItem));
                Assert.IsFalse(queuedItem.IsCancellationRequested,
                    "the work already ran, so cancelling would only report a lie to the caller");
            }
        }

        [Test]
        public void ProcessQueues_DropsAnItemTheCallerAlreadyGaveUpOn()
        {
            using (var helper = new EditorThreadHelper())
            using (var callerCts = new CancellationTokenSource())
            {
                var ran = 0;

                // Off the main thread, or the helper runs the body inline instead of queueing it.
                var queued = Task.Run(() => helper.ExecuteAsyncOnEditorThreadAsync<string>(
                    () =>
                    {
                        Interlocked.Increment(ref ran);
                        return Task.FromResult("ran");
                    },
                    callerCts.Token));
                queued.Wait(TimeSpan.FromSeconds(5));

                callerCts.Cancel();
                helper.ProcessQueues();

                Assert.AreEqual(0, Volatile.Read(ref ran),
                    "the body must not run after the caller was told the call failed");
            }
        }

        [Test]
        public void BlockingDialog_ReportsNothingWhileTheEditorIsUnblocked()
        {
            Assert.IsNull(Win32Dialogs.BlockingDialog(),
                "No modal is open while this test runs, so the probe must not name one.");
        }

        private static Win32Dialogs.DialogWindow Window(bool enabled, bool dialog = false, bool visible = true,
            bool ownerDisabled = false, bool ownerMinimized = false) => new Win32Dialogs.DialogWindow
        {
            IsDialog = dialog,
            Visible = visible,
            Enabled = enabled,
            OwnerDisabled = ownerDisabled,
            OwnerMinimized = ownerMinimized
        };

        private static int Pick(params Win32Dialogs.DialogWindow[] windows) => Win32Dialogs.PickBlockingDialog(windows);

        [Test]
        public void PickBlockingDialog_NamesANativeDialogBesideAnEnabledFloatingWindow()
        {
            Assert.AreEqual(1, Pick(Window(true), Window(true, dialog: true, ownerDisabled: true), Window(false)));
        }

        [Test]
        public void PickBlockingDialog_FindsTheDialogAMinimizedEditorHides()
        {
            Assert.AreEqual(0, Pick(
                Window(true, dialog: true, visible: false, ownerDisabled: true, ownerMinimized: true),
                Window(false, visible: false, ownerMinimized: true),
                Window(false)));
            Assert.AreEqual(-1, Pick(Window(true, dialog: true, visible: false, ownerDisabled: true), Window(false)),
                "a hidden window of a restored editor is not on screen to be answered");
        }

        [Test]
        public void PickBlockingDialog_NamesAUnityModalOnlyWhenItIsTheOneEnabledWindow()
        {
            Assert.AreEqual(1, Pick(Window(false), Window(true)));
            Assert.AreEqual(-1, Pick(Window(false), Window(true), Window(true)));
            Assert.AreEqual(-1, Pick(Window(true)), "nothing is disabled, so nothing is modal");
            Assert.AreEqual(-1, Pick(Window(true, dialog: true), Window(true)), "a dialog that disables nothing");
            Assert.AreEqual(-1, Pick());
        }

        // The watchdog told the user to dismiss the progress bar of their own build.
        [Test]
        public void AProgressBar_IsReportedAsWorkAndNotAsAQuestion()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor || Application.isBatchMode)
                Assert.Ignore("Needs the native progress window of a Windows editor.");

            try
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                bool showing;
                do
                {
                    UnityEditor.EditorUtility.DisplayProgressBar("KitWright test", "progress probe", 0.5f);
                    showing = Win32Dialogs.ProgressBarShowing();
                } while (!showing && DateTime.UtcNow < deadline);

                Assert.IsTrue(showing, "the progress window was not recognised");
                Assert.IsNull(Win32Dialogs.BlockingDialog(), "a progress bar is not a dialog to answer");
            }
            finally
            {
                UnityEditor.EditorUtility.ClearProgressBar();
            }
        }

        [Test]
        public void DialogProbe_NeverSendsAWindowMessageWithoutATimeout()
        {
            var path = ResolveEditorSourcePath("Threading/Win32Dialogs.cs");
            var source = File.ReadAllText(path);

            // GetWindowText on a window of this process sends WM_GETTEXT and waits forever for the
            // owning thread to pump. The probe runs on a thread pool thread, and during a domain
            // reload the editor thread does not pump -- so the call parks in user32 where Mono
            // cannot abort it, and the domain unload waits on that job for the rest of the session.
            // The trailing "(" matches a declaration or a call but not the prose explaining why
            // these are banned, which has to be free to name them.
            Assert.That(source, Does.Not.Contain("GetWindowTextW("),
                "Read window titles with SendMessageTimeoutW(WM_GETTEXT), not GetWindowText: " + path);
            Assert.That(source, Does.Contain("SendMessageTimeoutW"), path);
            Assert.That(source, Does.Contain("WM_GETTEXT"), path);

            // Both dialog tools are [OffEditorThread], so the click path is on a pool thread too.
            Assert.That(source, Does.Not.Contain("SendMessageW("),
                "Every send from here waits on the editor thread's message loop, so all of them "
                + "need a timeout: " + path);
        }

        [Test]
        public void LooksBlocked_CanBeRuledOutBeforeAnyWindowIsEnumerated()
        {
            // FailIfEditorIsBlocked asks with dialogOpen: true first so it can skip the Win32 walk.
            // That shortcut is only sound if a "no" under the most pessimistic dialog answer is
            // also a "no" under the real one.
            foreach (var completed in new[] { true, false })
            foreach (var running in new[] { true, false })
            foreach (var busy in new[] { true, false })
            foreach (var idle in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(4), TimeSpan.FromMinutes(2) })
            {
                if (EditorThreadHelper.LooksBlocked(completed, idle, running, true, busy))
                    continue;

                Assert.IsFalse(
                    EditorThreadHelper.LooksBlocked(completed, idle, running, false, busy),
                    $"completed={completed} running={running} busy={busy} idle={idle}: ruled out with " +
                    "a dialog assumed open, so it must stay ruled out without one.");
            }
        }

        private static string ResolveEditorSourcePath(string relative)
        {
            var packageInfo = PackageInfo.FindForAssembly(typeof(EditorThreadHelper).Assembly);
            var root = packageInfo != null
                ? Path.Combine(packageInfo.resolvedPath, "Editor")
                : Path.Combine(Application.dataPath, "unity-mcp", "Editor");
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(path), "Source was not found at " + path);
            return path;
        }

        [Test]
        public void SinceLastPump_IsFreshWhileTheEditorIsRunningThisTest()
        {
            // Batchmode drives the loop only between tests, so the live pump clock is meaningless
            // here — CI measured 23s while the run was perfectly healthy.
            if (Application.isBatchMode)
                Assert.Ignore("The editor loop does not tick during a batchmode test body.");

            Assert.Less(EditorThreadHelper.SinceLastPump.TotalSeconds, 5,
                "The editor is pumping while this test runs, so the watchdog must see it as healthy.");
        }

        // A posted callback waits for the very tick it was meant to hurry, up to 100 ms unfocused.
        [Test]
        public void AnOffThreadCall_SignalsTheEditorFromItsOwnThread()
        {
            using (var helper = new EditorThreadHelper())
            {
                Assert.IsNotNull(helper.Signal, "EditorApplication.SignalTick was not found on this Unity.");

                var signalThread = 0;
                var callerThread = 0;
                helper.Signal = () => signalThread = Thread.CurrentThread.ManagedThreadId;

                Assert.IsTrue(Task.Run(() =>
                {
                    callerThread = Thread.CurrentThread.ManagedThreadId;
                    helper.ExecuteOnEditorThreadAsync(() => 1);
                }).Wait(TimeSpan.FromSeconds(5)));

                Assert.AreEqual(callerThread, signalThread, "the signal must not wait for an editor tick");
                helper.ProcessQueues();
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AnAwaitingTool_IsTickedUntilItsCallIsAnswered(bool finishes)
        {
            using (var helper = new EditorThreadHelper())
            using (var callerCts = new CancellationTokenSource())
            {
                var ticks = 0;
                helper.Signal = () => Interlocked.Increment(ref ticks);

                var gate = new TaskCompletionSource<bool>();
                Task<bool> call = null;
                Assert.IsTrue(Task.Run(() =>
                {
                    call = helper.ExecuteAsyncOnEditorThreadAsync(() => gate.Task, callerCts.Token);
                }).Wait(TimeSpan.FromSeconds(5)));
                helper.ProcessQueues();

                var before = Volatile.Read(ref ticks);
                Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref ticks) >= before + 3, TimeSpan.FromSeconds(5)),
                    "an awaiting tool must not wait for the throttled tick");

                // Answered either by the tool finishing or by the caller giving up on one that never does.
                if (finishes)
                    gate.SetResult(true);
                else
                    callerCts.Cancel();

                Thread.Sleep(200);
                var after = Volatile.Read(ref ticks);
                Thread.Sleep(200);
                Assert.AreEqual(after, Volatile.Read(ref ticks), "nothing in flight must not keep the editor ticking");

                gate.TrySetResult(true);
            }
        }

        [Test]
        public void QueuedWork_RunsOnTheNextPump()
        {
            Assert.IsTrue(PumpOnce(cancelBeforePump: false),
                "A live work item must still run, or the abandon check is passing vacuously.");
        }

        [Test]
        public void QueuedWork_IsDroppedWhenItsCallerAlreadyGaveUp()
        {
            Assert.IsFalse(PumpOnce(cancelBeforePump: true),
                "A call whose deadline passed must never mutate the project after the fact.");
        }

        private static bool PumpOnce(bool cancelBeforePump) =>
            PumpOnce(cancelBeforePump, out _);

        private static bool PumpOnce(bool cancelBeforePump, out bool sawWorkItemRunning)
        {
            var ran = false;
            var sawFlag = false;

            using (var helper = new EditorThreadHelper())
            using (var cts = new CancellationTokenSource())
            {
                // Queued from a worker thread so it lands in the queue instead of running inline.
                // Wait for the CALL to return, not the task it returns: that one only completes once
                // ProcessQueues runs the item, and this thread is the one that has to pump it.
                using (var handoff = new ManualResetEventSlim())
                {
                    Task.Run(() =>
                    {
                        helper.ExecuteAsyncOnEditorThreadAsync(() =>
                        {
                            ran = true;
                            sawFlag = EditorThreadHelper.WorkItemRunning;
                            return Task.FromResult(true);
                        }, cts.Token);
                        handoff.Set();
                    });

                    Assert.IsTrue(handoff.Wait(TimeSpan.FromSeconds(5)), "The work item was never queued.");
                }

                if (cancelBeforePump)
                    cts.Cancel();

                helper.ProcessQueues();
            }

            sawWorkItemRunning = sawFlag;
            return ran;
        }
    }
}
