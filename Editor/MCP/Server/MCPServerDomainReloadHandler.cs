// Copyright (C) KitWright. Licensed under MIT.

using System;
using KitWright.Editor.Services;
using KitWright.Editor.Settings;
using UnityEditor;
using KitWright.Editor.DI;
using UnityEngine;

namespace KitWright.Editor.MCP.Server
{
    [InitializeOnLoad]
    internal static class MCPServerDomainReloadHandler
    {
        private const string WasRunningKey = "KitWright_MCPServer_WasRunning";
        private const string PortKey = "KitWright_MCPServer_Port";
        private const string SessionsKey = "KitWright_MCPServer_Sessions";
        private static readonly TimeSpan RestartRetryWindow = TimeSpan.FromMinutes(5);
        private static bool _restartScheduled;
        private static bool _restartInProgress;
        private static DateTime _windowStart, _lastFailure;

        static MCPServerDomainReloadHandler()
        {
            if (Application.isBatchMode)
                return;

            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterReload;

            RestoreSessions();
            if (IsPendingPostReloadRestart())
                SchedulePostReloadRestart();
        }

        internal static void PrepareForReload(IServiceProvider services)
        {
            try
            {
                var mcpServer = services?.GetService(typeof(MCPServerService)) as MCPServerService;
                if (mcpServer == null || !(mcpServer.IsRunning || mcpServer.IsTransitioning))
                    return;

                PluginDebugLogger.Log("[KitWright MCP Server] Saving state before domain reload");
                foreach (var callKey in RequestCancellation.KeysNotStarted())
                    State.DomainReloadHandler.SetWaiting(callKey, true);
                SessionState.SetBool(WasRunningKey, true);
                if (mcpServer.IsRunning && !mcpServer.IsTransitioning)
                    SessionState.SetInt(PortKey, mcpServer.Port);
                SessionState.SetString(SessionsKey, SSE.SSESessionManager.Instance.ExportSnapshot());
            }
            catch (Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Error preparing reload state: {ex.Message}");
            }
        }

        private static void OnBeforeReload()
        {
            MCPBrokerClientTransport.SuppressDetach = true;

            try
            {
                PrepareForReload(RootScopeServices.Services);

                var mcpServer = RootScopeServices.Services?.GetService(typeof(MCPServerService)) as MCPServerService;
                if (mcpServer?.IsRunning == true)
                {
                    mcpServer.StopSync();
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Error in OnBeforeReload: {ex.Message}");
            }
            finally
            {
                HttpMCPTransport.CloseActiveListener();
            }
        }

        internal static bool IsPendingPostReloadRestart()
        {
            return SessionState.GetBool(WasRunningKey, false);
        }

        private static void RestoreSessions()
        {
            var json = SessionState.GetString(SessionsKey, string.Empty);
            if (json.Length == 0)
                return;

            SessionState.EraseString(SessionsKey);
            SSE.SSESessionManager.Instance.ImportSnapshot(json);
        }

        private static void OnAfterReload()
        {
            try
            {
                if (SessionState.GetBool(WasRunningKey, false))
                {
                    PluginDebugLogger.Log("[KitWright MCP Server] Restarting server after domain reload");
                    SchedulePostReloadRestart();
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Error in OnAfterReload: {ex.Message}");
            }
        }

        private static void SchedulePostReloadRestart()
        {
            if (_restartScheduled)
                return;

            _restartScheduled = true;
            EditorApplication.delayCall += RestartWhenEditorIsReady;
            EditorApplication.update += RestartWhenEditorIsReady;
            RestartWhenEditorIsReady();
        }

        private static async void RestartWhenEditorIsReady()
        {
            if (_restartInProgress)
                return;

            if (!SessionState.GetBool(WasRunningKey, false))
            {
                ClearScheduledRestart();
                return;
            }

            if (ShouldWaitForCompilationBeforeRestart())
                return;

            _restartInProgress = true;
            var running = false;
            var began = DateTime.UtcNow;

            try
            {
                var mcpServer = RootScopeServices.Services?.GetService(typeof(MCPServerService)) as MCPServerService;
                int savedPort = SessionState.GetInt(PortKey, -1);
                if (savedPort > 0)
                    MCPServerService.PreferredStartupPort = savedPort;

                if (mcpServer != null && !mcpServer.IsRunning)
                {
                    HttpMCPTransport.ArmOrphanReclaim();
                    running = await mcpServer.StartAsync();
                }
                else running = mcpServer != null;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[KitWright MCP Server] Error restarting after reload: {ex.Message}");
            }
            finally
            {
                _restartInProgress = false;
            }

            if (!running)
            {
                if (!RetryWindowClosed(began, DateTime.UtcNow, ref _windowStart, ref _lastFailure))
                    return;
                Debug.LogError("[KitWright MCP Server] Failed to restart after domain reload.");
            }

            ClearPendingRestart();
            ClearScheduledRestart();
        }

        internal static bool ShouldWaitForCompilationBeforeRestart()
        {
            return CompilationService.IsActuallyCompiling;
        }

        internal static bool RetryWindowClosed(DateTime began, DateTime now, ref DateTime windowStart, ref DateTime lastFailure)
        {
            if (began - lastFailure > TimeSpan.FromMinutes(1))
                windowStart = began;
            lastFailure = now;
            return now - windowStart >= RestartRetryWindow;
        }

        private static void ClearPendingRestart()
        {
            SessionState.EraseBool(WasRunningKey);
            SessionState.EraseInt(PortKey);
        }

        private static void ClearScheduledRestart()
        {
            EditorApplication.delayCall -= RestartWhenEditorIsReady;
            EditorApplication.update -= RestartWhenEditorIsReady;
            _restartScheduled = false;
        }
    }
}
