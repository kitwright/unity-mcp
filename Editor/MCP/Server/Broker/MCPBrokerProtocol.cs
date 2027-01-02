// Copyright (C) KitWright. Licensed under MIT.

namespace KitWright.Editor.MCP.Server
{
    internal static class MCPBrokerProtocol
    {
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
    }
}
