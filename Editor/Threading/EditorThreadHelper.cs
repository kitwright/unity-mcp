// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.Services;
using UnityEditor;

namespace KitWright.Editor.Threading
{
    internal class EditorThreadHelper : IDisposable
    {
        private readonly ConcurrentQueue<(Func<object> func, TaskCompletionSource<object> tcs, CancellationToken ct)> _funcQueue
            = new ConcurrentQueue<(Func<object>, TaskCompletionSource<object>, CancellationToken)>();

        private readonly int _mainThreadId;
        private volatile SynchronizationContext _syncContext;
        private bool _disposed;

        private static long s_lastPumpTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        // Under the 30s most MCP clients allow, so our explanation beats their bare timeout.
        private const int StallProbeMs = 20_000;
        private const int ReprobeMs = 5_000;

        // A slow tool keeps the pump ticking while it awaits; only a stalled pump means blocked.
        private const int PumpStaleMs = 5_000;

        // An awaiting tool only moves on a tick, so an unfocused editor charged it 100 ms per await.
        private const int AwaitingTickMs = 15;

        public bool IsMainThread => Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        internal static TimeSpan SinceLastPump =>
            TimeSpan.FromSeconds((double)(System.Diagnostics.Stopwatch.GetTimestamp() - Interlocked.Read(ref s_lastPumpTicks)) / System.Diagnostics.Stopwatch.Frequency);

        private static int s_workItemDepth;

        internal static bool WorkItemRunning => Volatile.Read(ref s_workItemDepth) > 0;

        private static bool s_busyAtLastPump;

        // Sampled on the editor thread because the probe runs off it, where these are unreadable.
        internal static bool EditorBusyAtLastPump => Volatile.Read(ref s_busyAtLastPump);

        // A tool blocking the main thread synchronously (BuildPlayer, SwitchActiveBuildTarget)
        // stalls the pump exactly like a modal does. Failing it here would defeat its
        // [LongRunningTool] budget and make the client retry into a second build (CoplayDev #1130).
        // An import, a domain reload or a play-mode transition stops the pump exactly like a modal
        // does, and leaves no work item counted when whatever started it has already returned.
        // Resolved compile state on purpose: a deferred reload's raw isCompiling never clears, and
        // reading it here would suppress the probe for good.
        internal static bool LooksBlocked(
            bool alreadyCompleted, TimeSpan sinceLastPump, bool workItemRunning, bool dialogOpen,
            bool busyAtLastPump = false)
        {
            if (alreadyCompleted || sinceLastPump.TotalMilliseconds < PumpStaleMs)
                return false;

            // A dialog that was actually found still wins: it owns the loop until someone clicks it,
            // whatever the editor was doing on the way in.
            if (dialogOpen)
                return true;

            return !workItemRunning && !busyAtLastPump;
        }

        internal static string BlockedMessage(TimeSpan sinceLastPump)
        {
            return BlockedMessage(sinceLastPump, Win32Dialogs.BlockingDialog());
        }

        // What a tool knows is holding the main thread, outside any work item: a player build stalls the
        // pump as a dialog does, and its progress window can pass for one.
        internal static volatile string BusyWith;

#if UNITY_EDITOR_WIN
        private const bool CanListDialogs = true;
#else
        private const bool CanListDialogs = false;
#endif

        internal static string BlockedMessage(TimeSpan sinceLastPump, string dialog, bool canListDialogs = CanListDialogs)
        {
            var busy = BusyWith;
            if (busy != null)
            {
                // The build's own progress bar passes for a dialog, so this cannot say which one it is.
                var window = string.IsNullOrEmpty(dialog)
                    ? ""
                    : " If it stays building, this window may be a prompt waiting for a click, or only the " +
                      $"progress bar: {dialog}. Ask the user to look at Unity.";
                return $"EDITOR_NOT_PUMPING: the Unity editor loop has not ticked for {sinceLastPump.TotalSeconds:F0}s. {busy} " +
                       "The queued call is dropped, so call it again then." + window;
            }

            if (string.IsNullOrEmpty(dialog) && canListDialogs)
                return $"EDITOR_NOT_PUMPING: the Unity editor loop has not ticked for {sinceLastPump.TotalSeconds:F0}s, " +
                       "so this call cannot finish now. No dialog window was found: the main thread is busy (import, " +
                       "reload, game code). Call again in about 30 seconds; ask the user to look at Unity only if this " +
                       "lasts for minutes. A call still queued is dropped; one already running carries on, so check " +
                       "what it did before running it again.";

            var cause = string.IsNullOrEmpty(dialog)
                ? "The usual cause is a modal dialog waiting for a click in the Unity window - most often " +
                  "'Scene(s) Have Been Modified' after something tried to replace a scene with unsaved changes. " +
                  "Every call fails the same way until someone answers it, so do not retry or poll: stop and ask the " +
                  "user to bring Unity to the front and dismiss it, and retry once they say it is done."
                : $"A modal dialog is open and owns the editor's message loop: {dialog}. " +
                  "Do not retry or poll: every call fails the same way until it is answered. get_editor_dialog reads " +
                  "it and dismiss_editor_dialog clicks a button (if you do not have them, ask the user). Where a button " +
                  "can lose work (Save, Discard), the choice is the user's: ask them.";

            return $"EDITOR_NOT_PUMPING: the Unity editor loop has not ticked for {sinceLastPump.TotalSeconds:F0}s, " +
                   $"so this call cannot finish now. {cause} " +
                   "A call still queued is dropped; one already running carries on once the dialog is " +
                   "answered, so check what it did before running it again.";
        }

        // Test seams: what a call reads about the loop as it arrives.
        internal Func<TimeSpan> Idle = () => SinceLastPump;
        internal Func<string> ReadDialog = Win32Dialogs.BlockingDialog;

        // Behind a dialog that is already up, waiting out the probe only delays the same answer: one
        // left open for hours cost every call 20 s.
        private EditorNotPumpingException AlreadyBlocked()
        {
            var idle = Idle();
            if (idle.TotalMilliseconds < PumpStaleMs)
                return null;

            var dialog = ReadDialog();
            return dialog == null ? null : new EditorNotPumpingException(BlockedMessage(idle, dialog));
        }

        public EditorThreadHelper()
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _syncContext = SynchronizationContext.Current;
            EditorApplication.update += ProcessQueues;
        }

        // Built from an [InitializeOnLoad] constructor, this runs before Unity installs the main-thread
        // context, so the constructor's capture can be null for good: take it again on the editor thread.
        internal static SynchronizationContext CaptureIfMissing(SynchronizationContext captured) =>
            captured ?? SynchronizationContext.Current;

        // Internal, but callable from any thread: it wakes the editor's own loop, where a posted
        // callback only runs on the next tick (10 a second while Unity is unfocused).
        // A field so a test can count the signals; null when this Unity has no such method.
        internal Action Signal = FindSignalTick();

        private static Action FindSignalTick()
        {
            try
            {
                return (Action)typeof(EditorApplication)
                    .GetMethod("SignalTick", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null, Type.EmptyTypes, null)
                    ?.CreateDelegate(typeof(Action));
            }
            catch
            {
                return null;
            }
        }

        private void SignalEditorTick()
        {
            try
            {
                Signal?.Invoke();
            }
            catch
            {
                Signal = null; // the posted wake still works
            }
        }

        // QueuePlayerLoopUpdate is main-thread-only, so off-thread callers go through the
        // captured sync context.
        private void WakeEditorLoop()
        {
            SignalEditorTick();

            if (IsMainThread)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                return;
            }

            _syncContext?.Post(static _ => EditorApplication.QueuePlayerLoopUpdate(), null);
        }

        // A dialog can open after the first look, so look again until the call is answered.
        private async Task FailIfEditorIsBlocked<T>(TaskCompletionSource<T> tcs, CancellationTokenSource queuedItem)
        {
            // An answered call stops its probe: an uncancelled 20 s timer kept every call's result,
            // a screenshot included, reachable for 20 s after the client already had it.
            var answered = new CancellationTokenSource();
            _ = tcs.Task.ContinueWith(static (_, state) => ((CancellationTokenSource)state).Cancel(), answered,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            for (var first = true; !_disposed; first = false)
            {
                try
                {
                    await Task.Delay(first ? StallProbeMs : ReprobeMs, answered.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var idle = SinceLastPump;

                // Reading window titles is the expensive half and it talks to the editor thread's
                // message loop, so ask the free questions first: a finished request or a pump that
                // ticked recently rules a block out on its own, whatever any dialog says.
                if (!LooksBlocked(tcs.Task.IsCompleted, idle, WorkItemRunning, true, EditorBusyAtLastPump))
                    continue;

                var dialog = Win32Dialogs.BlockingDialog();
                if (!ProbeFails(first, tcs.Task.IsCompleted, idle, WorkItemRunning, dialog != null,
                        dialog == null && Win32Dialogs.ProgressBarShowing(), EditorBusyAtLastPump))
                    continue;

                FailBlockedCall(tcs, idle, dialog, queuedItem);
                return;
            }
        }

        // A progress bar is Unity working, so the call's ceiling owns that wait. Only the first look
        // may fail a call without a dialog in sight: a later one would fail an import that started late.
        internal static bool ProbeFails(
            bool firstProbe, bool alreadyCompleted, TimeSpan sinceLastPump, bool workItemRunning,
            bool dialogOpen, bool progressBar, bool busyAtLastPump)
        {
            if (!dialogOpen && (progressBar || !firstProbe))
                return false;

            return LooksBlocked(alreadyCompleted, sinceLastPump, workItemRunning, dialogOpen, busyAtLastPump);
        }

        // Split out of the timer so a test can drive it without waiting StallProbeMs for the probe.
        internal static bool FailBlockedCall<T>(
            TaskCompletionSource<T> tcs, TimeSpan idle, string dialog, CancellationTokenSource queuedItem)
        {
            if (tcs.Task.IsCompleted)
                return false;

            // The caller gets its answer below, so the item must not still be waiting to mutate the
            // project once the editor resumes - ProcessQueues drops a cancelled item, and the
            // client's retry is then the only thing that runs. Cancel first: completing tcs runs a
            // synchronous continuation that disposes queuedItem, after which Cancel throws.
            try
            {
                queuedItem.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Disposed only once the call completed, so there is nothing left to fail.
                return false;
            }

            return tcs.TrySetException(new EditorNotPumpingException(BlockedMessage(idle, dialog)));
        }

        public Task<T> ExecuteOnEditorThreadAsync<T>(Func<T> func)
        {
            if (_disposed)
                return CreateCanceledTask<T>();

            if (IsMainThread)
            {
                try
                {
                    return Task.FromResult(func());
                }
                catch (Exception ex)
                {
                    return Task.FromException<T>(ex);
                }
            }

            var outerTcs = new TaskCompletionSource<T>();
            var tcs = new TaskCompletionSource<object>();
            tcs.Task.ContinueWith(
                task =>
                {
                    if (task.IsCanceled)
                        outerTcs.TrySetCanceled();
                    else if (task.IsFaulted)
                        outerTcs.TrySetException(task.Exception?.InnerException ?? task.Exception ?? new Exception("Unknown error"));
                    else
                        outerTcs.TrySetResult((T)task.Result);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            var itemCts = new CancellationTokenSource();
            _funcQueue.Enqueue((() => func(), tcs, itemCts.Token));
            WakeEditorLoop();
            _ = FailIfEditorIsBlocked(outerTcs, itemCts);
            return outerTcs.Task;
        }

        public Task<T> ExecuteAsyncOnEditorThreadAsync<T>(Func<Task<T>> asyncFunc, CancellationToken ct = default)
        {
            if (_disposed || ct.IsCancellationRequested)
                return CreateCanceledTask<T>();

            if (IsMainThread)
            {
                return asyncFunc();
            }

            var blocked = AlreadyBlocked();
            if (blocked != null)
                return Task.FromException<T>(blocked);

            var outerTcs = new TaskCompletionSource<T>();
            var ctRegistration = ct.CanBeCanceled
                ? ct.Register(() => outerTcs.TrySetCanceled(ct))
                : default(CancellationTokenRegistration?);

            // Linked, so the caller's own cancellation still drops the queued item, and the stall
            // watchdog gets a handle to drop it too.
            var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var tcs = new TaskCompletionSource<object>();
            tcs.Task.ContinueWith(
                task =>
                {
                    if (task.IsCanceled)
                        outerTcs.TrySetCanceled();
                    else if (task.IsFaulted)
                        outerTcs.TrySetException(task.Exception?.InnerException ?? task.Exception ?? new Exception("Unknown error"));
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            _funcQueue.Enqueue((() =>
            {
                var running = asyncFunc();

                // ProcessQueues' own count drops the moment this returns, which for a tool that
                // awaits is its first real await rather than its end. The stall watchdog reads that
                // count to tell a blocked editor from a tool still working, so carry it until this
                // one finishes. A tool that already finished inside asyncFunc needs none of this,
                // and must not be left counted after ProcessQueues returns.
                if (!running.IsCompleted)
                {
                    Interlocked.Increment(ref s_workItemDepth);
                    running.ContinueWith(
                        _ => Interlocked.Decrement(ref s_workItemDepth),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);

                    TickUntilAnswered(running, outerTcs.Task);
                }

                running.ContinueWith(task =>
                {
                    if (task.IsFaulted)
                        outerTcs.TrySetException(task.Exception?.InnerException ?? task.Exception ?? new Exception("Unknown error"));
                    else if (task.IsCanceled)
                        outerTcs.TrySetCanceled();
                    else
                        outerTcs.TrySetResult(task.Result);
                });
                return (object)null;
            }, tcs, itemCts.Token));
            WakeEditorLoop();

            // Dispose the linked CTS when the operation completes to avoid leaking the callback
            // registration on the parent token for the lifetime of the server.
            outerTcs.Task.ContinueWith(_ =>
            {
                try { itemCts.Dispose(); } catch { /* best effort */ }
            }, TaskContinuationOptions.ExecuteSynchronously);

            if (ctRegistration.HasValue)
                outerTcs.Task.ContinueWith(_ => ctRegistration.Value.Dispose(), TaskContinuationOptions.ExecuteSynchronously);

            _ = FailIfEditorIsBlocked(outerTcs, itemCts);
            return outerTcs.Task;
        }

        // Stops with the caller's answer too: a tool that never finishes must not tick for good.
        private void TickUntilAnswered(Task running, Task answer)
        {
            if (Signal == null)
                return;

            var ticker = new Timer(_ =>
            {
                if (!_disposed)
                    SignalEditorTick();
            }, null, AwaitingTickMs, AwaitingTickMs);

            Task.WhenAny(running, answer).ContinueWith(_ => ticker.Dispose(),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        // For what must also happen while Unity is in the background, where it is during an agent's work: Unity holds
        // EditorApplication.delayCall back until its window is active again, and update keeps ticking.
        internal static void OnNextUpdate(Action action)
        {
            EditorApplication.CallbackFunction once = null;
            once = () =>
            {
                EditorApplication.update -= once;
                action();
            };
            EditorApplication.update += once;
        }

        internal void ProcessQueues()
        {
            Interlocked.Exchange(ref s_lastPumpTicks, System.Diagnostics.Stopwatch.GetTimestamp());
            _syncContext = CaptureIfMissing(_syncContext);
            Volatile.Write(ref s_busyAtLastPump,
                CompilationService.IsActuallyCompiling || EditorApplication.isUpdating);
            if (_disposed) return;

            int processedCount = 0;
            const int maxPerFrame = 10;

            while (processedCount < maxPerFrame && _funcQueue.TryDequeue(out var item))
            {
                // The caller's deadline passed while this sat in the queue, so running it now would
                // apply a mutation the client already gave up on - and double-apply on its retry.
                if (item.ct.IsCancellationRequested)
                {
                    item.tcs.TrySetCanceled();
                    continue;
                }

                Interlocked.Increment(ref s_workItemDepth);
                try
                {
                    var result = item.func();
                    item.tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    item.tcs.TrySetException(ex);
                }
                finally
                {
                    Interlocked.Decrement(ref s_workItemDepth);
                }
                processedCount++;
            }

            // Items past the per-frame cap get the next tick now, not after the throttle interval.
            if (!_funcQueue.IsEmpty)
                WakeEditorLoop();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            EditorApplication.update -= ProcessQueues;

            while (_funcQueue.TryDequeue(out var item))
                item.tcs.TrySetCanceled();
        }

        private static Task<T> CreateCanceledTask<T>()
        {
            var tcs = new TaskCompletionSource<T>();
            tcs.SetCanceled();
            return tcs.Task;
        }
    }

    // Its own type so the server can answer the stall watchdog's verdict apart from a timeout
    // thrown by the tool itself.
    internal sealed class EditorNotPumpingException : TimeoutException
    {
        public EditorNotPumpingException(string message) : base(message) { }
    }
}
