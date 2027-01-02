// Copyright (C) KitWright. Licensed under MIT.

using KitWright.Editor.MCP.Server;
using NUnit.Framework;

namespace KitWright.Editor.Tests
{
    public sealed class MCPBrokerSpawnArgumentsTests
    {
        [Test]
        public void BuildSpawnArguments_QuotesAnExecutablePathContainingSpaces()
        {
            var args = MCPBrokerProcessManager.BuildSpawnArguments(
                @"C:\Program Files\KitWright\broker.exe", 8766, "pin123");

            Assert.That(args, Does.StartWith("\"C:\\Program Files\\KitWright\\broker.exe\""),
                "The executable path must be one quoted token so a space does not split it.");
        }

        [Test]
        public void BuildSpawnArguments_CarriesPortPinAndProtocol()
        {
            var args = MCPBrokerProcessManager.BuildSpawnArguments("broker.exe", 8766, "pin123");

            Assert.That(args, Does.Contain("--port 8766"));
            Assert.That(args, Does.Contain("--pin pin123"));
            Assert.That(args, Does.Contain("--protocol "));
        }
    }
}
