// Copyright (C) KitWright. Licensed under MIT.

using System.Collections;
using System.Threading.Tasks;
using KitWright.Editor.Threading;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace KitWright.Editor
{
    public sealed class EditorThreadHelperLifecycleTests
    {
        [Test]
        public void ExecuteAsyncOnEditorThreadAsync_CancelsQueuedOuterTaskWhenDisposed()
        {
            var helper = new EditorThreadHelper();
            Task<int> queuedTask = null;

            Task.Run(() =>
            {
                queuedTask = helper.ExecuteAsyncOnEditorThreadAsync(async () =>
                {
                    await Task.Yield();
                    return 42;
                });
            }).Wait();

            helper.Dispose();

            Assert.IsNotNull(queuedTask);
            Assert.IsTrue(queuedTask.IsCanceled);
        }

        [Test]
        public void ExecuteOnEditorThreadAsync_CancelsQueuedGenericTaskWhenDisposed()
        {
            var helper = new EditorThreadHelper();
            Task<int> queuedTask = null;

            Task.Run(() =>
            {
                queuedTask = helper.ExecuteOnEditorThreadAsync(() => 42);
            }).Wait();

            helper.Dispose();

            Assert.IsNotNull(queuedTask);
            Assert.IsTrue(queuedTask.IsCanceled);
        }

        [Test]
        public void ExecuteAsyncOnEditorThreadAsync_RejectsNewWorkAfterDispose()
        {
            var helper = new EditorThreadHelper();
            helper.Dispose();

            var rejectedTask = helper.ExecuteAsyncOnEditorThreadAsync(() => Task.FromResult(42));

            Assert.IsTrue(rejectedTask.IsCanceled);
        }

        [UnityTest]
        public IEnumerator OnNextUpdate_RunsTheActionOnce()
        {
            var runs = 0;
            EditorThreadHelper.OnNextUpdate(() => runs++);
            Assert.AreEqual(0, runs);

            for (var i = 0; i < 5; i++)
                yield return null;
            Assert.AreEqual(1, runs);
        }
    }
}
