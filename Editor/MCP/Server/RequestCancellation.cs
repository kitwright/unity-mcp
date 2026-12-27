// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace KitWright.Editor.MCP.Server
{
    // Maps a running tools/call to its client's notifications/cancelled. Static like the bridge's
    // MutatingToolGate: both transports and every session go through one MCPServerService.
    internal static class RequestCancellation
    {
        private static readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, CancellationToken Call, bool Redelivered)> Running =
            new ConcurrentDictionary<string, (CancellationTokenSource, CancellationToken, bool)>();

        // A tool runs on the editor thread through reflection and cannot take a token parameter, so the
        // bridge sets this around the synchronous start of the call; a tool that honours cancellation
        // copies it before its first await (execute_code into LoopBudgetGuard, batch into its op loop).
        internal static CancellationToken EntryToken { get; private set; }

        // Set the same way, for a tool that has more waiting to do before it changes anything (execute_code, for the
        // compile). Null inside a batch: its earlier commands have run, so the batch must not run again.
        internal static string EntryCallKey { get; private set; }

        // The call token also fires on a client cancel, which answers the client at once while the tool may
        // still be running; the bridge's mutation gate has to outlast that, so it listens to the ceiling alone.
        private static readonly ConcurrentDictionary<CancellationToken, CancellationToken> Ceilings =
            new ConcurrentDictionary<CancellationToken, CancellationToken>();

        internal static IDisposable Register(string sessionId, object requestId, CancellationTokenSource cts,
            CancellationToken callToken = default, CancellationToken ceilingToken = default, bool redelivered = false)
        {
            if (callToken.CanBeCanceled)
                Ceilings[callToken] = ceilingToken;
            // Without a session, two clients reusing an id would cancel each other's calls; every MCP client
            // initializes and gets one, so only a bare JSON-RPC caller goes without cancellation.
            if (requestId == null || string.IsNullOrEmpty(sessionId))
                return new Unregister(null, default, callToken);

            var key = Key(sessionId, requestId);
            var call = (cts, callToken, redelivered);
            Running[key] = call;
            return new Unregister(key, call, callToken);
        }

        internal static CancellationToken CeilingFor(CancellationToken callToken) =>
            Ceilings.TryGetValue(callToken, out var ceiling) ? ceiling : callToken;

        // Whether a registered call has started or was given up on first. One TryAdd decides, since the
        // editor thread can start a call in the instant the ceiling answers it.
        private static readonly ConcurrentDictionary<CancellationToken, bool> Claims =
            new ConcurrentDictionary<CancellationToken, bool>();

        // False when the call has already been answered as never run, so it must not run now.
        internal static bool TryStart(CancellationToken callToken) =>
            !Ceilings.ContainsKey(callToken) || Claims.TryAdd(callToken, true);

        // True when the call had not started, and now never will.
        internal static bool TryAbandon(CancellationToken callToken) =>
            Ceilings.ContainsKey(callToken) && Claims.TryAdd(callToken, false);

        // The calls a domain reload is about to drop without having run them or told their clients so. A redelivered one
        // may have run in the domain before, and keeps the mark it came with if it did not.
        internal static IEnumerable<string> KeysNotStarted() =>
            Running.Where(call => !call.Value.Redelivered && !Claims.ContainsKey(call.Value.Call) &&
                                  !call.Value.Call.IsCancellationRequested && Running.ContainsKey(call.Key))
                .Select(call => call.Key);

        internal static bool Cancel(string sessionId, object requestId)
        {
            if (requestId == null || !Running.TryGetValue(Key(sessionId, requestId), out var running))
                return false;

            // A notification gets no answer, so a throwing callback must not turn it into an error response.
            try { running.Cts.Cancel(); }
            catch (Exception) { return false; }
            return true;
        }

        internal static IDisposable Enter(CancellationToken token, string callKey = null)
        {
            var restore = new Restore(EntryToken, EntryCallKey);
            EntryToken = token;
            EntryCallKey = callKey;
            return restore;
        }

        // Null for a call that cannot be told apart from another client's, as in Register.
        internal static string CallKey(string sessionId, object requestId) =>
            requestId == null || string.IsNullOrEmpty(sessionId) ? null : Key(sessionId, requestId);

        // JSON numbers arrive as long or double depending on the parser path, so 5 and 5.0 must meet.
        private static string Key(string sessionId, object requestId)
        {
            var id = requestId is double d && d == Math.Floor(d)
                ? ((long)d).ToString(CultureInfo.InvariantCulture)
                : Convert.ToString(requestId, CultureInfo.InvariantCulture);
            return (sessionId ?? string.Empty) + "|" + id;
        }

        private sealed class Unregister : IDisposable
        {
            private readonly string _key;
            private readonly (CancellationTokenSource, CancellationToken, bool) _call;
            private readonly CancellationToken _callToken;

            internal Unregister(string key, (CancellationTokenSource, CancellationToken, bool) call, CancellationToken callToken)
            {
                _key = key;
                _call = call;
                _callToken = callToken;
            }

            public void Dispose()
            {
                // Removes only this registration: a reused request id may already map to a newer call. Before its claim,
                // or a reload in between would take a call that ran for one that did not start.
                if (_key != null)
                    ((ICollection<KeyValuePair<string, (CancellationTokenSource, CancellationToken, bool)>>)Running)
                        .Remove(new KeyValuePair<string, (CancellationTokenSource, CancellationToken, bool)>(_key, _call));
                if (_callToken.CanBeCanceled)
                {
                    Ceilings.TryRemove(_callToken, out _);
                    Claims.TryRemove(_callToken, out _);
                }
            }
        }

        private sealed class Restore : IDisposable
        {
            private readonly CancellationToken _token;
            private readonly string _callKey;

            internal Restore(CancellationToken token, string callKey)
            {
                _token = token;
                _callKey = callKey;
            }

            public void Dispose()
            {
                EntryToken = _token;
                EntryCallKey = _callKey;
            }
        }
    }
}
