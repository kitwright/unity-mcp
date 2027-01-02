// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using KitWright.Editor.Tools.Helpers;
using KitWright.Editor.Tools.Scripting;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.Compilation;

namespace KitWright.Editor.Services
{
    [InitializeOnLoad]
    internal class CompilationService
    {
        private static readonly object SyncRoot = new object();
        private static readonly List<CompilerMessage> LatestMessages = new List<CompilerMessage>();
        private static TaskCompletionSource<bool> _compilationFinishedTcs = CreateCompletionSource();
        private static bool _subscribed;
        private const string WarningsKey = "KitWright.Compilation.Warnings";
        private static string _savedWarnings;
        private static volatile bool _pipelineCompilationRunning;
        private static DateTime _compiledUtc;
        internal const string GoodCompileKey = "KitWright.Compilation.GoodCompileUtc";

        public static CompilationService Instance { get; private set; }

        internal static DateTime LastGoodCompileUtc =>
            DateTime.TryParse(SessionState.GetString(GoodCompileKey, string.Empty), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var utc) ? utc : default;

        internal static DateTime FailedCompileUtc { get; private set; }

        public bool IsCompiling => IsActuallyCompiling;
        public EditorRefreshResult LastRefreshResult { get; private set; }

        internal static bool? IsCompilingOverride;

        // Adapted from CoplayDev/unity-mcp, MCPForUnity/Editor/Services/EditorStateCache.cs (MIT).
        internal static bool IsActuallyCompiling =>
            IsCompilingOverride ?? ResolveIsCompiling(EditorApplication.isCompiling, _pipelineCompilationRunning);

        internal static bool? RawIsCompilingOverride;

        private static bool RawIsCompiling => RawIsCompilingOverride ?? EditorApplication.isCompiling;

        internal static bool ResolveIsCompiling(bool rawIsCompiling, bool pipelineRunning) => rawIsCompiling && pipelineRunning;

        static CompilationService()
        {
            EnsureInitialized();
            Instance = new CompilationService();
        }

        public CompilationService()
        {
            EnsureInitialized();
            Instance = this;
        }

        public async Task<bool> WaitForCompilationAsync(bool forceRefresh, int timeoutSeconds)
        {
            if (forceRefresh)
            {
                LastRefreshResult = await EditorRefreshPipeline.RefreshAndRequestCompilationAsync(
                    forceUpdate: true,
                    verifyScriptChanges: true);

                if (LastRefreshResult.ScriptChangesStillPending)
                    return false;

                if (!LastRefreshResult.CompilationOrImportStarted &&
                    (!LastRefreshResult.LatestScriptState.HasPendingScriptChanges ||
                     !await WaitForCompilationToStartAsync(timeoutSeconds).ConfigureAwait(false)))
                {
                    return true;
                }

                if (!EditorApplication.isCompiling)
                    await WaitForCompilationToStartAsync(timeoutSeconds).ConfigureAwait(false);
            }
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            do
            {
                TaskCompletionSource<bool> waitSource;
                lock (SyncRoot)
                {
                    if (!RawIsCompiling)
                        return true;

                    if (_compilationFinishedTcs == null || _compilationFinishedTcs.Task.IsCompleted)
                    {
                        _compilationFinishedTcs = CreateCompletionSource();
                    }

                    waitSource = _compilationFinishedTcs;
                }

                var left = deadline - DateTime.UtcNow;
                var completedTask = await Task.WhenAny(
                    waitSource.Task,
                    Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero));

                if (completedTask != waitSource.Task || !waitSource.Task.IsCompletedSuccessfully)
                    return false;
            }
            while (await QueuedCompileStartsAsync());

            return true;
        }

        private static async Task<bool> QueuedCompileStartsAsync()
        {
            var waitUntil = DateTime.UtcNow.AddSeconds(5);
            while (RawIsCompiling && DateTime.UtcNow < waitUntil)
            {
                if (_pipelineCompilationRunning)
                    return true;

                await Task.Delay(100);
            }

            return false;
        }

        public async Task<bool> WaitAfterRefreshAsync(int timeoutSeconds)
        {
            if (!EditorApplication.isCompiling)
                await WaitForCompilationToStartAsync(timeoutSeconds);

            return await WaitForCompilationAsync(forceRefresh: false, timeoutSeconds: timeoutSeconds);
        }

        public string GetCompilationErrors(int maxEntries = 50, bool includeWarnings = false, int cursor = 0)
        {
            maxEntries = Math.Max(1, maxEntries);

            List<CompilerMessage> messages;
            lock (SyncRoot)
            {
                ReadSavedWarnings();
                messages = LatestMessages.ToList();
            }

            var matching = messages
                .Where(message => message.type == CompilerMessageType.Error ||
                                  (includeWarnings && message.type == CompilerMessageType.Warning))
                .ToList();

            var filtered = Paging.Page(matching, cursor, maxEntries);

            if (filtered.Count == 0)
            {
                if (matching.Count > 0)
                    return $"Compilation issues ({matching.Count} total).{Paging.Suffix(cursor, 0, matching.Count)}";

                return includeWarnings
                    ? "No compilation errors or warnings detected."
                    : "No compilation errors detected.";
            }

            var lines = filtered.Select(message =>
            {
                var location = string.IsNullOrEmpty(message.file) || message.message.StartsWith(message.file, StringComparison.Ordinal)
                    ? string.Empty
                    : $" ({message.file}:{message.line})";
                return $"- [{message.type}] {message.message}{location}";
            });

            var header = filtered.Count < matching.Count
                ? $"Compilation issues ({matching.Count} total).{Paging.Suffix(cursor, filtered.Count, matching.Count)}"
                : $"Compilation issues ({matching.Count} total):";

            return header + "\n" + CompileErrorHelp.WithSource(lines, _compiledUtc);
        }

        private static void EnsureInitialized()
        {
            if (_subscribed)
                return;

            _subscribed = true;
            CompilationPipeline.compilationStarted += HandleCompilationStarted;
            CompilationPipeline.assemblyCompilationFinished += HandleAssemblyCompilationFinished;
            CompilationPipeline.compilationFinished += HandleCompilationFinished;
            RestoreWarnings();
        }

        internal static void RestoreWarnings() => _savedWarnings = SessionState.GetString(WarningsKey, string.Empty);

        private static void ReadSavedWarnings()
        {
            if (!string.IsNullOrEmpty(_savedWarnings))
                LatestMessages.InsertRange(0, ServerJson.Deserialize<CompilerMessage[]>(_savedWarnings));
            _savedWarnings = null;
        }

        private static async Task<bool> WaitForCompilationToStartAsync(int timeoutSeconds)
        {
            if (EditorApplication.isCompiling)
                return true;

            var waitUntil = DateTime.UtcNow.AddSeconds(Math.Min(timeoutSeconds, 2));
            while (DateTime.UtcNow < waitUntil)
            {
                if (EditorApplication.isCompiling)
                    return true;

                await Task.Delay(100).ConfigureAwait(false);
            }

            return false;
        }

        private static void HandleCompilationStarted(object context)
        {
            _pipelineCompilationRunning = true;
            _compiledUtc = DateTime.UtcNow;
            FailedCompileUtc = default;
            lock (SyncRoot)
            {
                LatestMessages.Clear();
                _savedWarnings = null;
                SessionState.EraseString(WarningsKey);

                if (_compilationFinishedTcs == null || _compilationFinishedTcs.Task.IsCompleted)
                    _compilationFinishedTcs = CreateCompletionSource();
            }
        }

        private static void HandleAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
        {
            if (messages == null || messages.Length == 0)
            {
                return;
            }

            lock (SyncRoot)
            {
                LatestMessages.AddRange(messages);
            }
        }

        private static void HandleCompilationFinished(object obj)
        {
            _pipelineCompilationRunning = false;
            TaskCompletionSource<bool> waitSource = null;
            lock (SyncRoot)
            {
                waitSource = _compilationFinishedTcs;
                ReadSavedWarnings();
                SessionState.SetString(WarningsKey, ServerJson.Serialize(
                    LatestMessages.Where(message => message.type == CompilerMessageType.Warning).ToArray()));

                if (!BuildPipeline.isBuildingPlayer)
                {
                    var errors = LatestMessages.Where(message => message.type == CompilerMessageType.Error).ToArray();
                    if (errors.Length == 0)
                        SessionState.SetString(GoodCompileKey, _compiledUtc.ToString("O", CultureInfo.InvariantCulture));
                    else if (errors.Any(error => error.line > 0))
                        FailedCompileUtc = _compiledUtc;
                }
            }

            waitSource?.TrySetResult(true);
        }

        private static TaskCompletionSource<bool> CreateCompletionSource()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
