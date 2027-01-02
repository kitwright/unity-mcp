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

        private const int StallProbeMs = 20_000;
        private const int ReprobeMs = 5_000;

        private const int PumpStaleMs = 5_000;

        private const int AwaitingTickMs = 15;

        public bool IsMainThread => Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        internal static TimeSpan SinceLastPump =>
            TimeSpan.FromSeconds((double)(System.Diagnostics.Stopwatch.GetTimestamp() - Interlocked.Read(ref s_lastPumpTicks)) / System.Diagnostics.Stopwatch.Frequency);

        private static int s_workItemDepth;

        internal static bool WorkItemRunning => Volatile.Read(ref s_workItemDepth) > 0;

        private static bool s_busyAtLastPump;

        internal static bool EditorBusyAtLastPump => Volatile.Read(ref s_busyAtLastPump);

        internal static bool LooksBlocked(
            bool alreadyCompleted, TimeSpan sinceLastPump, bool workItemRunning, bool dialogOpen,
            bool busyAtLastPump = false)
        {
            if (alreadyCompleted || sinceLastPump.TotalMilliseconds < PumpStaleMs)
                return false;

            if (dialogOpen)
                return true;

            return !workItemRunning && !busyAtLastPump;
        }

        internal static string BlockedMessage(TimeSpan sinceLastPump)
        {
            return BlockedMessage(sinceLastPump, Win32Dialogs.BlockingDialog());
        }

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

        internal Func<TimeSpan> Idle = () => SinceLastPump;
        internal Func<string> ReadDialog = Win32Dialogs.BlockingDialog;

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

        internal static SynchronizationContext CaptureIfMissing(SynchronizationContext captured) =>
            captured ?? SynchronizationContext.Current;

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
                Signal = null;
            }
        }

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

        private async Task FailIfEditorIsBlocked<T>(TaskCompletionSource<T> tcs, CancellationTokenSource queuedItem)
        {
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

        internal static bool ProbeFails(
            bool firstProbe, bool alreadyCompleted, TimeSpan sinceLastPump, bool workItemRunning,
            bool dialogOpen, bool progressBar, bool busyAtLastPump)
        {
            if (!dialogOpen && (progressBar || !firstProbe))
                return false;

            return LooksBlocked(alreadyCompleted, sinceLastPump, workItemRunning, dialogOpen, busyAtLastPump);
        }

        internal static bool FailBlockedCall<T>(
            TaskCompletionSource<T> tcs, TimeSpan idle, string dialog, CancellationTokenSource queuedItem)
        {
            if (tcs.Task.IsCompleted)
                return false;

            try
            {
                queuedItem.Cancel();
            }
            catch (ObjectDisposedException)
            {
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

            outerTcs.Task.ContinueWith(_ =>
            {
                try { itemCts.Dispose(); } catch { }
            }, TaskContinuationOptions.ExecuteSynchronously);

            if (ctRegistration.HasValue)
                outerTcs.Task.ContinueWith(_ => ctRegistration.Value.Dispose(), TaskContinuationOptions.ExecuteSynchronously);

            _ = FailIfEditorIsBlocked(outerTcs, itemCts);
            return outerTcs.Task;
        }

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

    internal sealed class EditorNotPumpingException : TimeoutException
    {
        public EditorNotPumpingException(string message) : base(message) { }
    }
}
