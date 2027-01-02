// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace KitWright.Editor.MCP.Server
{
    internal interface IMCPTransport : IDisposable
    {
        bool IsRunning { get; }
        bool IsAttachedToExistingServer { get; }
        Task<bool> StartAsync(CancellationToken ct = default);

        void Stop();

        event Action<MCPRequest, Action<MCPResponse>> OnRequestReceived;
    }

    internal class MCPRequest
    {
        public string JsonRpc { get; set; } = "2.0";
        public object Id { get; set; }
        public string Method { get; set; }
        public Dictionary<string, object> Params { get; set; }
        public bool IsBrokerRedelivery { get; set; }
        public DateTime? BrokerEnqueuedAtUtc { get; set; }
        public string SessionId { get; set; }
    }

    internal class MCPResponse
    {
        public string JsonRpc { get; set; } = "2.0";
        public object Id { get; set; }
        public object Result { get; set; }
        public MCPError Error { get; set; }
    }

    internal class MCPError
    {
        public int Code { get; set; }
        public string Message { get; set; }
        public object Data { get; set; }
    }
}
