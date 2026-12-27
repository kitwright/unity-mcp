// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KitWright.Editor.MCP.Server
{
    /// <summary>
    /// One request to the broker over a loopback socket. Not HttpWebRequest: on Unity's Mono it costs tens of
    /// milliseconds a hop on a busy machine, and every tool call takes two.
    /// </summary>
    internal static class MCPBrokerHttp
    {
        internal sealed class Reply
        {
            public int Status;
            public string Body;
            public Dictionary<string, string> Headers;

            public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
        }

        /// <summary>
        /// Sends the request on a fresh <paramref name="client"/>; closing that from another thread ends the call.
        /// Throws <see cref="SocketException"/> only when nothing took the connection.
        /// </summary>
        internal static Reply Send(TcpClient client, int port, string method, string path, int timeoutMs,
            byte[] body, params (string Name, string Value)[] headers)
        {
            var connect = client.BeginConnect(IPAddress.Loopback, port, null, null);
            if (!connect.AsyncWaitHandle.WaitOne(timeoutMs))
                throw new SocketException((int)SocketError.TimedOut);
            client.EndConnect(connect);

            client.NoDelay = true;
            client.SendTimeout = timeoutMs;
            client.ReceiveTimeout = timeoutMs;

            var head = new StringBuilder()
                .Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\nHost: 127.0.0.1:").Append(port)
                .Append("\r\nConnection: close\r\nContent-Length: ").Append(body?.Length ?? 0).Append("\r\n");
            foreach (var header in headers)
            {
                if (!string.IsNullOrEmpty(header.Value))
                    head.Append(header.Name).Append(": ").Append(header.Value).Append("\r\n");
            }

            var headBytes = Encoding.ASCII.GetBytes(head.Append("\r\n").ToString());
            var request = new byte[headBytes.Length + (body?.Length ?? 0)];
            headBytes.CopyTo(request, 0);
            body?.CopyTo(request, headBytes.Length);

            var stream = client.GetStream();
            stream.Write(request, 0, request.Length);
            return Read(stream);
        }

        // The broker gives every answer a Content-Length, so a connection that ends before it is a lost answer.
        private static Reply Read(Stream stream)
        {
            var raw = new MemoryStream();
            var buffer = new byte[8192];
            Reply reply = null;
            var bodyStart = 0;
            var bodyLength = 0;

            while (reply == null || raw.Length < bodyStart + bodyLength)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    throw new IOException("The broker closed the connection before its answer was complete.");
                raw.Write(buffer, 0, read);
                if (reply != null)
                    continue;

                var text = Encoding.ASCII.GetString(raw.GetBuffer(), 0, (int)raw.Length);
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end < 0)
                    continue;

                var lines = text.Substring(0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
                reply = new Reply
                {
                    Status = int.Parse(lines[0].Split(' ')[1]),
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                };
                for (var i = 1; i < lines.Length; i++)
                {
                    var separator = lines[i].IndexOf(':');
                    if (separator > 0)
                        reply.Headers[lines[i].Substring(0, separator)] = lines[i].Substring(separator + 1).Trim();
                }

                bodyStart = end + 4;
                int.TryParse(reply.Header("Content-Length"), out bodyLength);
            }

            reply.Body = Encoding.UTF8.GetString(raw.GetBuffer(), bodyStart, bodyLength);
            return reply;
        }
    }
}
