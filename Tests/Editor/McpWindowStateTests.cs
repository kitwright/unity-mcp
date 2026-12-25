// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Reflection;
using KitWright.Editor.MCP.Server;
using NUnit.Framework;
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

        private static FieldInfo Field(string name) =>
            typeof(MCPWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
    }
}
