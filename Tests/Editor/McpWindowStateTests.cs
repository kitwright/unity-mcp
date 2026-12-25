// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Reflection;
using KitWright.Editor.MCP.Server;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace KitWright.Editor.Tests
{
    public sealed class McpWindowStateTests
    {
        private sealed class CountingPanel : IMCPWindowPanel
        {
            public int Disposed;
            public void Build(VisualElement parent) { }
            public void Dispose() => Disposed++;
        }

        // A domain reload calls OnDisable and never OnDestroy, so preview textures leaked each time.
        [Test]
        public void TheWindow_ReleasesItsPanelWhenDisabled()
        {
            var window = ScriptableObject.CreateInstance<MCPWindow>();
            try
            {
                var panel = new CountingPanel();
                Field("_activePanel").SetValue(window, panel);

                var disable = typeof(MCPWindow).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(disable, "the panel is only released where a reload reaches");
                disable.Invoke(window, null);

                Assert.AreEqual(1, panel.Disposed);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public void APlayModeChange_KeepsTheCardsWhenNoPreviewCanHaveGoneBlack()
        {
            WithActivityPanel((log, panel, cards) =>
            {
                log.Add("get_editor_state", MCPToolCallStatus.Success, "ok");
                Call(panel, "RenderEntries");
                var first = cards[0];

                Call(panel, "OnPlayModeStateChanged", PlayModeStateChange.EnteredPlayMode);

                Assert.AreSame(first, cards[0]);
            });
        }

        // The log key is the live editor's own activity, so it is set aside and put back.
        private static void WithActivityPanel(Action<MCPInteractionLog, RecentActivityPanel, VisualElement> body)
        {
            var live = SessionState.GetString(MCPInteractionLog.SessionStateKey, null);
            SessionState.EraseString(MCPInteractionLog.SessionStateKey);
            RecentActivityPanel panel = null;
            try
            {
                var log = new MCPInteractionLog(50);
                panel = new RecentActivityPanel(log);
                var root = new VisualElement();
                panel.AddTo(root);
                body(log, panel, root.Q<ScrollView>().contentContainer);
            }
            finally
            {
                panel?.Dispose();
                if (live != null)
                    SessionState.SetString(MCPInteractionLog.SessionStateKey, live);
                else
                    SessionState.EraseString(MCPInteractionLog.SessionStateKey);
            }
        }

        private static void Call(object target, string method, params object[] arguments) =>
            target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(target, arguments);

        private static FieldInfo Field(string name) =>
            typeof(MCPWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
    }
}
