// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Tools.Builtins;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace KitWright.Editor.Tests
{
    public sealed class RequestCancellationTests
    {
        [Test]
        public void Cancel_MatchesTheIdWhetherItArrivesAsALongOrADouble()
        {
            using (var cts = new CancellationTokenSource())
            using (RequestCancellation.Register("session-a", 5L, cts))
            {
                Assert.IsFalse(RequestCancellation.Cancel("session-b", 5L), "another session's id 5 is another call");
                Assert.IsTrue(RequestCancellation.Cancel("session-a", 5.0));
                Assert.IsTrue(cts.IsCancellationRequested);
            }
        }

        [Test]
        public void Cancel_WithoutASession_IsNotRegistered_SoTwoBareCallersCannotHitEachOther()
        {
            using (var cts = new CancellationTokenSource())
            using (RequestCancellation.Register(null, 9L, cts))
            {
                Assert.IsFalse(RequestCancellation.Cancel(null, 9L));
                Assert.IsFalse(cts.IsCancellationRequested);
            }
        }

        [Test]
        public void Cancel_AfterTheCallFinished_FindsNothing()
        {
            using (var cts = new CancellationTokenSource())
            {
                RequestCancellation.Register("session-a", "abc", cts).Dispose();

                Assert.IsFalse(RequestCancellation.Cancel("session-a", "abc"));
                Assert.IsFalse(cts.IsCancellationRequested);
            }
        }

        [Test]
        public void ACallGivenUpOnBeforeItStartedNeverStarts_AndAStartedOneIsNotGivenUpOn()
        {
            using (var queued = new CancellationTokenSource())
            using (var running = new CancellationTokenSource())
            using (var ceiling = new CancellationTokenSource())
            {
                using (RequestCancellation.Register("session-a", 1L, queued, queued.Token, ceiling.Token))
                {
                    Assert.IsTrue(RequestCancellation.TryAbandon(queued.Token));
                    Assert.IsFalse(RequestCancellation.TryStart(queued.Token));
                }

                using (RequestCancellation.Register("session-a", 2L, running, running.Token, ceiling.Token))
                {
                    Assert.IsTrue(RequestCancellation.TryStart(running.Token));
                    Assert.IsFalse(RequestCancellation.TryAbandon(running.Token));
                }

                Assert.IsTrue(RequestCancellation.TryStart(CancellationToken.None));
                Assert.IsTrue(RequestCancellation.TryStart(CancellationToken.None),
                    "a token nothing registered is never claimed, or the second direct caller could not run");
            }
        }

        // "not run" invites the client to send the call again, so only a call that certainly did not run may get it.
        [Test]
        public void ATimedOutCall_IsReportedAsNotRunOnlyWhenItWasStillQueuedAndNeverRedelivered()
        {
            using (var queued = new CancellationTokenSource())
            using (var running = new CancellationTokenSource())
            using (var redelivered = new CancellationTokenSource())
            using (var ceiling = new CancellationTokenSource())
            using (RequestCancellation.Register("kw-timeout", 1L, queued, queued.Token, ceiling.Token))
            using (RequestCancellation.Register("kw-timeout", 2L, running, running.Token, ceiling.Token))
            using (RequestCancellation.Register("kw-timeout", 3L, redelivered, redelivered.Token, ceiling.Token))
            {
                var call = new MCPRequest { Method = "tools/call" };
                Assert.IsFalse(MCPServerService.MayHaveStarted(call, queued.Token));
                Assert.IsFalse(RequestCancellation.TryStart(queued.Token), "reported as not run, so it must never run");

                Assert.IsTrue(RequestCancellation.TryStart(running.Token));
                Assert.IsTrue(MCPServerService.MayHaveStarted(call, running.Token));

                var again = new MCPRequest { Method = "tools/call", IsBrokerRedelivery = true };
                Assert.IsTrue(MCPServerService.MayHaveStarted(again, redelivered.Token));
                Assert.IsTrue(RequestCancellation.TryStart(redelivered.Token), "asking about it must not abandon it");

                Assert.IsTrue(MCPServerService.MayHaveStarted(new MCPRequest { Method = "resources/read" }, CancellationToken.None));
            }
        }

        [Test]
        public void ACallThatStartedOrWasAnsweredIsNotLeftForTheNextDomainToRun()
        {
            using (var queued = new CancellationTokenSource())
            using (var started = new CancellationTokenSource())
            using (var givenUp = new CancellationTokenSource())
            using (var cancelled = new CancellationTokenSource())
            using (var redelivered = new CancellationTokenSource())
            using (RequestCancellation.Register("kw-reload", 5L, redelivered, redelivered.Token, redelivered.Token, redelivered: true))
            using (RequestCancellation.Register("kw-reload", 1L, queued, queued.Token, queued.Token))
            using (RequestCancellation.Register("kw-reload", 2L, started, started.Token, started.Token))
            using (RequestCancellation.Register("kw-reload", 3L, givenUp, givenUp.Token, givenUp.Token))
            using (RequestCancellation.Register("kw-reload", 4L, cancelled, cancelled.Token, cancelled.Token))
            {
                RequestCancellation.TryStart(started.Token);
                RequestCancellation.TryAbandon(givenUp.Token);
                RequestCancellation.Cancel("kw-reload", 4L);

                CollectionAssert.AreEqual(new[] { RequestCancellation.CallKey("kw-reload", 1L) },
                    RequestCancellation.KeysNotStarted().Where(key => key.StartsWith("kw-reload|")));
            }
        }

        [Test]
        public void EntryCallKey_IsTheCallsOwnAndNotSetForACommandInsideABatch()
        {
            using (RequestCancellation.Enter(CancellationToken.None, "session|1"))
            {
                Assert.AreEqual("session|1", RequestCancellation.EntryCallKey);
                using (RequestCancellation.Enter(CancellationToken.None))
                    Assert.IsNull(RequestCancellation.EntryCallKey);
                Assert.AreEqual("session|1", RequestCancellation.EntryCallKey);
            }
        }

        [Test]
        public async Task ExecuteCode_CancelledWhileItWaited_DoesNotRun()
        {
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                Task<object> call;
                using (RequestCancellation.Enter(cancelled.Token))
                    call = ScriptExecutionFunctions.ExecuteCode("new GameObject(\"KwCancelledSnippet\");", skip_refresh: true);

                StringAssert.Contains("\"CANCELLED\"", JsonConvert.SerializeObject(await call));
                Assert.IsNull(GameObject.Find("KwCancelledSnippet"));
            }
        }

        [Test]
        public void LoopGuard_StopsACancelledSnippet_AndTheNextSnippetRunsFree()
        {
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                LoopBudgetGuard.Begin(TimeSpan.FromSeconds(20), cts.Token);
                try
                {
                    Assert.Throws<OperationCanceledException>(() =>
                    {
                        for (var i = 0; i < 10000; i++)
                            LoopBudgetGuard.Check(true);
                    });
                }
                finally
                {
                    LoopBudgetGuard.End();
                }
            }

            LoopBudgetGuard.Begin(TimeSpan.FromSeconds(20));
            try
            {
                Assert.DoesNotThrow(() =>
                {
                    for (var i = 0; i < 10000; i++)
                        LoopBudgetGuard.Check(true);
                });
            }
            finally
            {
                LoopBudgetGuard.End();
            }
        }
    }
}
