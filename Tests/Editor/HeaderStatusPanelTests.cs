// Copyright (C) KitWright. Licensed under MIT.

using KitWright.Editor.MCP.Server;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace KitWright.Editor.Tests
{
    public sealed class HeaderStatusPanelTests
    {
        private const string Warn = "⚠";

        [Test]
        public void AlertLabelIsMountedAheadOfTheStatusAndStartsHidden()
        {
            var row = new VisualElement();
            var host = new VisualElement();
            row.Add(host);

            new HeaderStatusPanel(null, null).AddTo(row, host);

            var labels = host.Query<Label>().ToList();
            Assert.GreaterOrEqual(labels.Count, 2,
                "the host should carry the alert label as well as the status label");

            var alert = labels[0];
            Assert.AreEqual(DisplayStyle.None, alert.resolvedStyle.display,
                "nothing is wrong yet, so the alert must not take space in the row");
            Assert.AreEqual(TextAnchor.MiddleRight, labels[1].style.unityTextAlign.value,
                "the status stays last and right-aligned, so the alert sits in the gap before it");
        }

        [Test]
        public void HealthyServerShowsNothing()
        {
            Assert.IsNull(HeaderStatusPanel.DescribeProblem(
                isRunning: true, isTransitioning: false, brokerMode: true, brokerRunning: true,
                brokerError: null, configuredPort: 8765, boundPort: 8765));
        }

        [Test]
        public void StoppedOrTransitioningShowsNothing()
        {
            Assert.IsNull(HeaderStatusPanel.DescribeProblem(
                isRunning: false, isTransitioning: false, brokerMode: true, brokerRunning: false,
                brokerError: "boom", configuredPort: 8765, boundPort: 0));

            Assert.IsNull(HeaderStatusPanel.DescribeProblem(
                isRunning: true, isTransitioning: true, brokerMode: true, brokerRunning: false,
                brokerError: "boom", configuredPort: 8765, boundPort: 0));
        }

        [Test]
        public void BrokerDownIsReportedWithItsReasonWhenThereIsOne()
        {
            var withReason = HeaderStatusPanel.DescribeProblem(
                isRunning: true, isTransitioning: false, brokerMode: true, brokerRunning: false,
                brokerError: "mono is missing", configuredPort: 8765, boundPort: 8765);
            StringAssert.StartsWith(Warn, withReason);
            StringAssert.Contains("mono is missing", withReason);

            var withoutReason = HeaderStatusPanel.DescribeProblem(
                isRunning: true, isTransitioning: false, brokerMode: true, brokerRunning: false,
                brokerError: null, configuredPort: 8765, boundPort: 8765);
            StringAssert.StartsWith(Warn, withoutReason);
            StringAssert.Contains("Broker not running", withoutReason);
        }

        [Test]
        public void DirectTransportIgnoresBrokerState()
        {
            Assert.IsNull(HeaderStatusPanel.DescribeProblem(
                isRunning: true, isTransitioning: false, brokerMode: false, brokerRunning: false,
                brokerError: "stale error from a previous broker mode run",
                configuredPort: 8765, boundPort: 8765));
        }

        [Test]
        public void PortFallForwardNamesBothPorts()
        {
            var message = HeaderStatusPanel.DescribeProblem(
                isRunning: true, isTransitioning: false, brokerMode: true, brokerRunning: true,
                brokerError: null, configuredPort: 8765, boundPort: 8767);

            StringAssert.StartsWith(Warn, message);
            StringAssert.Contains("8765", message);
            StringAssert.Contains("8767", message);
        }

        [Test]
        public void BrokerDownOutranksAMovedPort()
        {
            var message = HeaderStatusPanel.DescribeProblem(
                isRunning: true, isTransitioning: false, brokerMode: true, brokerRunning: false,
                brokerError: null, configuredPort: 8765, boundPort: 8767);

            StringAssert.Contains("Broker not running", message);
            StringAssert.DoesNotContain("8767", message);
        }
    }
}
