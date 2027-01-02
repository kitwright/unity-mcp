// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace KitWright.Editor.MCP.Server
{
    internal static class RequestCancellation
    {
        private static readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, CancellationToken Call, bool Redelivered)> Running =
            new ConcurrentDictionary<string, (CancellationTokenSource, CancellationToken, bool)>();

        internal static CancellationToken EntryToken { get; private set; }

        internal static string EntryCallKey { get; private set; }

        private static readonly ConcurrentDictionary<CancellationToken, CancellationToken> Ceilings =
            new ConcurrentDictionary<CancellationToken, CancellationToken>();

        internal static IDisposable Register(string sessionId, object requestId, CancellationTokenSource cts,
            CancellationToken callToken = default, CancellationToken ceilingToken = default, bool redelivered = false)
        {
            if (callToken.CanBeCanceled)
                Ceilings[callToken] = ceilingToken;
            if (requestId == null || string.IsNullOrEmpty(sessionId))
                return new Unregister(null, default, callToken);

            var key = Key(sessionId, requestId);
            var call = (cts, callToken, redelivered);
            Running[key] = call;
            return new Unregister(key, call, callToken);
        }

        internal static CancellationToken CeilingFor(CancellationToken callToken) =>
            Ceilings.TryGetValue(callToken, out var ceiling) ? ceiling : callToken;

        private static readonly ConcurrentDictionary<CancellationToken, bool> Claims =
            new ConcurrentDictionary<CancellationToken, bool>();

        internal static bool TryStart(CancellationToken callToken) =>
            !Ceilings.ContainsKey(callToken) || Claims.TryAdd(callToken, true);

        internal static bool TryAbandon(CancellationToken callToken) =>
            Ceilings.ContainsKey(callToken) && Claims.TryAdd(callToken, false);

        internal static IEnumerable<string> KeysNotStarted() =>
            Running.Where(call => !call.Value.Redelivered && !Claims.ContainsKey(call.Value.Call) &&
                                  !call.Value.Call.IsCancellationRequested && Running.ContainsKey(call.Key))
                .Select(call => call.Key);

        internal static bool Cancel(string sessionId, object requestId)
        {
            if (requestId == null || !Running.TryGetValue(Key(sessionId, requestId), out var running))
                return false;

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

        internal static string CallKey(string sessionId, object requestId) =>
            requestId == null || string.IsNullOrEmpty(sessionId) ? null : Key(sessionId, requestId);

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
