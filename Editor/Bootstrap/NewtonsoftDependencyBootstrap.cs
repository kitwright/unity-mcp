// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;

namespace KitWright.Editor.Bootstrap
{
    [InitializeOnLoad]
    internal static class NewtonsoftDependencyBootstrap
    {
        private const string PackageId = "com.unity.nuget.newtonsoft-json";
        private const string PackageVersion = "3.2.1";
        private const string InstallFailedKey = "KitWright.MCP.Bootstrap.NewtonsoftInstallFailed";

        private static AddRequest _addRequest;
        private static ListRequest _listRequest;

        static NewtonsoftDependencyBootstrap()
        {
            if (Application.isBatchMode || NewtonsoftIsPresent())
                return;

            EditorApplication.delayCall += BeginCheck;
        }

        private static bool NewtonsoftIsPresent()
        {
            return AppDomain.CurrentDomain.GetAssemblies()
                .Any(a => a.GetType("Newtonsoft.Json.JsonConvert", false) != null);
        }

        private static void BeginCheck()
        {
            if (_listRequest != null || _addRequest != null)
                return;

            _listRequest = Client.List(offlineMode: true, includeIndirectDependencies: true);
            EditorApplication.update += PollList;
        }

        private static void PollList()
        {
            if (_listRequest == null || !_listRequest.IsCompleted)
                return;

            EditorApplication.update -= PollList;

            var installed = _listRequest.Status == StatusCode.Success &&
                            _listRequest.Result.Any(p => p.name == PackageId);
            _listRequest = null;

            if (installed)
                return;

            Install();
        }

        private static void Install()
        {
            if (SessionState.GetBool(InstallFailedKey, false))
                return;

            Debug.Log(
                $"[KitWright MCP] {PackageId} is missing, so KitWright scripts cannot compile. " +
                $"Installing {PackageId}@{PackageVersion} from the Unity registry.");

            _addRequest = Client.Add($"{PackageId}@{PackageVersion}");
            EditorApplication.update += PollAdd;
        }

        private static void PollAdd()
        {
            if (_addRequest == null || !_addRequest.IsCompleted)
                return;

            EditorApplication.update -= PollAdd;
            var request = _addRequest;
            _addRequest = null;

            if (request.Status == StatusCode.Success)
            {
                Debug.Log($"[KitWright MCP] Installed {request.Result.packageId}. Recompiling.");
                return;
            }

            SessionState.SetBool(InstallFailedKey, true);
            Debug.LogError(
                $"[KitWright MCP] Could not install {PackageId}: {request.Error?.message}\n" +
                $"Install it manually from Window > Package Manager (Add package by name: {PackageId}).");
        }
    }
}
