// Copyright (C) KitWright. Licensed under MIT.

namespace KitWright.Editor.MCP.Server
{
    internal static class MCPBrokerProtocol
    {
        // v2: pull responses carry AcceptSseHeader (client's Accept: text/event-stream),
        //     push requests may carry ContentTypeHeader to override the client-facing
        //     response content type (used for SSE-piggybacked notifications).
        // v3: the broker checks the project pin in the request path -- a v2 broker left running
        //     would keep forwarding another project's requests, so the bump forces it to be
        //     replaced; and a tools/call that arrives while no Unity backend is attached comes
        //     back as an ordinary tool result telling the agent to retry, not a JSON-RPC error.
        // v5: the client's Mcp-Session-Id crosses the broker in both directions (McpSessionHeader).
        //     A v4 broker dropped it, so every broker client shared one sessionless slot in the
        //     editor: whatever revision the last client negotiated applied to all of them, and a
        //     dead session id was served as if it were live. The bump replaces such a broker.
        // v6: pushes may carry StatusHeader, the HTTP status the broker gives the client. A dead
        //     Mcp-Session-Id has to come back as 404 -- that is the status the MCP spec makes a
        //     client re-initialize on, and it is what the direct transport already answers. A v5
        //     broker always wrote 200, so the refusal arrived as a JSON-RPC error the client had no
        //     rule for: it kept the dead id and every later call failed while the connection still
        //     looked healthy. The bump replaces such a broker.
        // v7: pulls and attaches carry ClientTokenHeader, the access token MCP clients must present
        //     in the URL, and the broker refuses a client without it before queueing anything. A v6
        //     broker forwarded every loopback caller to the editor, so the bump replaces it.
        // v8: pull responses carry AgeHeader, how long ago the client's request arrived, so a
        //     redelivered call is only answered with a recovery record written after it was sent.
        //     The broker also keeps a request whose pull died in a reload, where a v7 broker
        //     answered it as unavailable. The bump replaces such a broker.
        // v9: a tools/call that takes longer than 10 s is answered as an event stream opened early,
        //     because Claude Code drops a POST with no response headers after 60 s. A v8 broker sent
        //     the headers with the result, so the bump replaces it.
        // v10: pulls and attaches carry UnityPidHeader, so the broker answers at once when the Editor crashed.
        //     A v9 broker held such a call for half an hour, so the bump replaces it.
        public const int Version = 10;
        public const string Name = "kitwright-unity-mcp-broker";
        public const string HealthPath = "/_kitwright/broker/health";
        public const string AttachPath = "/_kitwright/broker/attach";
        public const string PullPath = "/_kitwright/broker/pull";
        public const string PushPath = "/_kitwright/broker/push";
        public const string DetachPath = "/_kitwright/broker/detach";
        public const string ShutdownPath = "/_kitwright/broker/shutdown";
        public const string TokenHeader = "X-KitWright-Broker-Token";
        public const string SessionHeader = "X-KitWright-Broker-Session";
        public const string ReqIdHeader = "X-KitWright-Broker-ReqId";
        public const string RedeliveryHeader = "X-KitWright-Broker-Redelivery";
        public const string BrokerHeader = "X-KitWright-Broker";
        public const string AcceptSseHeader = "X-KitWright-Broker-Accept-SSE";
        public const string ContentTypeHeader = "X-KitWright-Broker-Content-Type";
        public const string AgeHeader = "X-KitWright-Broker-Age-Ms";
        public const string UnityPidHeader = "X-KitWright-Broker-Unity-Pid";
        public const string McpSessionHeader = "X-KitWright-Broker-Mcp-Session";
        public const string StatusHeader = "X-KitWright-Broker-Status";
        public const string ClientTokenHeader = "X-KitWright-Broker-Client-Token";

        // Mono's default is 2 connections per host, and the long-poll pull already holds one, so
        // concurrent pushes and the health probe queue behind each other -- a probe queued past its
        // 500ms timeout reads as a dead broker. Set on every request: an idle ServicePoint is
        // recycled after MaxServicePointIdleTime and its replacement starts back at the default.
        public const int ConnectionLimit = 16;
    }
}
