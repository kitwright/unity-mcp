// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using KitWright.Editor.State;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tools.Helpers
{
    internal static class EditorRefreshPipeline
    {
        private static readonly TimeSpan TimestampTolerance = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan DefaultStartDetectionTimeout = TimeSpan.FromSeconds(2);

        public static async Task<EditorRefreshResult> RefreshAndRequestCompilationAsync(
            bool forceUpdate = true,
            bool verifyScriptChanges = true,
            TimeSpan? startDetectionTimeout = null,
            bool compileOverPatches = false,
            bool retryFailedCompile = true,
            ScriptChangeState stateBefore = null)
        {
            var result = new EditorRefreshResult
            {
                KnownHotReloadDetected = Interop.HotReload.IsSuppressingCompilation,
                PlayModeActive = EditorApplication.isPlaying
            };

            // The caller found the engine's patches do not cover the edit, so the compile is wanted.
            var patchEngineEnabled = Interop.KitWrightEngine.IsEnabled && !compileOverPatches;

            // Escalating a recompile or script reload mid-play destroys runtime state.
            var escalationBlocked = result.KnownHotReloadDetected || result.PlayModeActive || patchEngineEnabled;

            if (verifyScriptChanges && !escalationBlocked)
            {
                result.ScriptStateBefore = stateBefore ??
                    CaptureScriptChangeState(scanForUnknownProjectScripts: false, failedArePending: retryFailedCompile);

                // Code that writes a script on every load would have a call that comes in again after each reload compile for ever.
                if (result.ScriptStateBefore.HasPendingScriptChanges &&
                    !DomainReloadHandler.MayCompileAgain(RequestCancellation.EntryCallKey))
                {
                    result.WrittenOnLoad =
                        $"Scripts were newer than the compile again after each of {DomainReloadHandler.MaxCompilesPerCall} reloads, so " +
                        "code in the project writes them on load; they were left as they are: " +
                        string.Join(", ", result.ScriptStateBefore.OutOfDateSourceExamples) + ".";
                    result.ScriptStateBefore = ScriptChangeState.Empty;
                    return result;
                }
            }

            // An import mid-play can reload the domain, which wipes the runtime state the caller is
            // playing to observe - the same reason escalation is blocked above.
            // The KitWright engine patches the saved edit itself; importing it would compile it over the patch.
            if (!result.PlayModeActive && !patchEngineEnabled)
            {
                var stamp = UnchangedGate.Stamp();
                // A forced refresh was asked for. Both proofs: with scripts pending a refresh is worth repeating, and the answer names it.
                if (forceUpdate || !UnchangedGate.ImportVouched(stamp) || !UnchangedGate.ScriptsVouched(stamp, false))
                {
                    var refreshes = UnchangedGate.RefreshesSeen;
                    try
                    {
                        AssetDatabase.Refresh(forceUpdate ? ImportAssetOptions.ForceUpdate : ImportAssetOptions.Default);
                        result.PrimaryRefreshInvoked = true;
                        UnchangedGate.VouchImport(stamp, refreshes);
                    }
                    catch (Exception ex)
                    {
                        result.PrimaryRefreshError = ex.Message;
                    }
                }
            }

            // No compilation can start that we may wait for, so the detection timeout would be dead time.
            var busy = EditorApplication.isCompiling || EditorApplication.isUpdating;
            if (escalationBlocked || (verifyScriptChanges && !result.ScriptStateBefore.HasPendingScriptChanges && !busy))
            {
                result.CompilationOrImportStarted = busy;
                return result;
            }

            // With nothing edited since a failed compile a refresh starts none, so only the request below can.
            var onlyFailed = !busy && verifyScriptChanges &&
                             !CaptureScriptChangeState(scanForUnknownProjectScripts: false, failedArePending: false).HasPendingScriptChanges;

            if (!onlyFailed && await WaitForEditorBusyAsync(startDetectionTimeout ?? DefaultStartDetectionTimeout))
            {
                result.CompilationOrImportStarted = true;
                return result;
            }

            if (verifyScriptChanges)
                result.ScriptStateAfterPrimary = CaptureScriptChangeState(scanForUnknownProjectScripts: true);

            if (!onlyFailed && ShouldTryFallback(result))
            {
                try
                {
                    result.MenuRefreshInvoked = EditorApplication.ExecuteMenuItem("Assets/Refresh");
                }
                catch (Exception ex)
                {
                    result.MenuRefreshError = ex.Message;
                }

                if (await WaitForEditorBusyAsync(startDetectionTimeout ?? DefaultStartDetectionTimeout))
                {
                    result.CompilationOrImportStarted = true;
                    return result;
                }

                result.ScriptStateAfterMenuRefresh = CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            }

            if (ShouldTryFallback(result))
            {
                try
                {
                    // Not CleanBuildCache: this rung exists because Unity did not notice an edit,
                    // which a plain recompile fixes. Wiping the cache instead rebuilds every
                    // assembly in the project and ends in a "forced synchronous recompile" domain
                    // reload -- observed hanging the editor, and pure waste when, as here, the
                    // edit had in fact already compiled.
                    CompilationPipeline.RequestScriptCompilation();
                    result.ScriptCompilationRequested = true;
                }
                catch (Exception ex)
                {
                    result.ScriptCompilationRequestError = ex.Message;
                }

                if (await WaitForEditorBusyAsync(startDetectionTimeout ?? DefaultStartDetectionTimeout))
                {
                    result.CompilationOrImportStarted = true;
                    return result;
                }

                result.ScriptStateAfterCompilationRequest = CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            }

            if (ShouldTryFallback(result))
            {
                try
                {
                    EditorUtility.RequestScriptReload();
                    result.ScriptReloadRequested = true;
                }
                catch (Exception ex)
                {
                    result.ScriptReloadRequestError = ex.Message;
                }

                if (await WaitForEditorBusyAsync(TimeSpan.FromMilliseconds(500)))
                    result.CompilationOrImportStarted = true;

                result.ScriptStateAfterScriptReload = CaptureScriptChangeState(scanForUnknownProjectScripts: true);
            }

            return result;
        }

        /// <summary>Returns <see cref="EditorRefreshResult.WrittenOnLoad"/>.</summary>
        public static async Task<string> RefreshAndWaitForReadyAsync(TimeSpan timeout)
        {
            var refreshResult = await RefreshAndRequestCompilationAsync(
                forceUpdate: false,
                verifyScriptChanges: true,
                retryFailedCompile: false);

            if (refreshResult.ScriptChangesStillPending)
                throw new EditorRefreshDidNotStartCompilationException(refreshResult);

            if (EditorApplication.isCompiling || EditorApplication.isUpdating || refreshResult.CompilationOrImportStarted)
                await WaitForEditorReadyAsync(timeout);

            return refreshResult.WrittenOnLoad;
        }

        /// <summary>
        /// Lets Unity see a file a tool just wrote. While the KitWright patch engine runs, a refresh would compile the
        /// script over the patch it is about to get, and end in a domain reload: the engine takes scripts itself.
        /// </summary>
        public static void ImportWrittenFile(string fullPath)
        {
            // A full refresh over a changed open file raises Unity's dialog, so only the written file is imported then,
            // and not even that when it is the open scene itself; the next recompile takes it.
            var blocked = OpenFileSync.Blocked();
            if (!Interop.KitWrightEngine.IsEnabled && !blocked)
            {
                AssetDatabase.Refresh();
                return;
            }

            var assetPath = EngineImportPath(fullPath, GetProjectRoot());
            if (assetPath != null && !(blocked && SceneManager.GetSceneByPath(assetPath).isLoaded))
                AssetDatabase.ImportAsset(assetPath);
        }

        // Null for a script, and for a file Unity does not import.
        internal static string EngineImportPath(string fullPath, string projectRoot)
        {
            var path = NormalizePath(fullPath);
            var root = NormalizePath(projectRoot).TrimEnd('/') + "/";
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return null;

            var relative = path.Substring(root.Length);
            return relative.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                   relative.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                ? relative
                : null;
        }

        public static Task WaitForEditorReadyAsync(TimeSpan timeout)
        {
            var tcs = new TaskCompletionSource<bool>();
            var start = DateTime.UtcNow;

            void Tick()
            {
                if (tcs.Task.IsCompleted)
                {
                    EditorApplication.update -= Tick;
                    return;
                }

                if ((DateTime.UtcNow - start) > timeout)
                {
                    EditorApplication.update -= Tick;
                    tcs.TrySetException(new TimeoutException("Editor still busy after timeout"));
                    return;
                }

                if (!EditorApplication.isCompiling && !EditorApplication.isUpdating)
                {
                    EditorApplication.update -= Tick;
                    tcs.TrySetResult(true);
                }
            }

            EditorApplication.update += Tick;
            EditorApplication.QueuePlayerLoopUpdate();
            return tcs.Task;
        }

        internal static ScriptChangeState AnalyzeScriptChangeState(
            IEnumerable<ScriptCompilationArtifact> artifacts,
            IEnumerable<string> projectScriptFiles,
            TimeSpan timestampTolerance,
            Dictionary<string, DateTime> beeOutputTimes = null,
            Func<string, bool> isPending = null,
            DateTime compiledUtc = default,
            Func<string, DateTime, bool> isPatched = null,
            Func<string, bool> isUnseen = null)
        {
            var state = new ScriptChangeState();
            var knownSources = projectScriptFiles == null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var newestOutputTime = DateTime.MinValue;

            foreach (var artifact in artifacts ?? Enumerable.Empty<ScriptCompilationArtifact>())
            {
                if (artifact == null)
                    continue;

                var builtElsewhere = true;
                var outputTime = artifact.OutputTimeUtc ??
                                 ResolveLatestOutputTime(artifact.OutputPath, beeOutputTimes, out builtElsewhere) ??
                                 DateTime.MinValue;
                var outputExists = outputTime != DateTime.MinValue;
                if (outputTime > newestOutputTime)
                    newestOutputTime = outputTime;

                var outOfDateBefore = state.OutOfDateSourceCount;
                var newestSource = DateTime.MinValue;
                HashSet<string> compiledHashes = null;
                // The stats are nearly all a capture costs, and are independent: the thread pool takes them.
                var writeTimes = new DateTime[artifact.SourceFiles.Length];
                Parallel.For(0, writeTimes.Length, i => writeTimes[i] = GetSourceWriteTimeUtc(artifact.SourceFiles[i]));
                for (var i = 0; i < writeTimes.Length; i++)
                {
                    var source = artifact.SourceFiles[i];
                    knownSources?.Add(source);

                    // One stat per source: a missing one stats as 1601, which never reads as newer
                    // than an output that exists, so only a missing output needs the existence check.
                    if (!outputExists && !File.Exists(source))
                        continue;

                    // Saved while Unity compiled, it can be older than the dll without being in it.
                    var writeTime = writeTimes[i];
                    if (writeTime < compiledUtc ||
                        ((compiledUtc == default || builtElsewhere) && outputExists && writeTime - outputTime <= timestampTolerance))
                        continue;

                    if (!builtElsewhere && HoldsWhatWasCompiled(source, writeTime, artifact.OutputPath, outputTime, ref compiledHashes) &&
                        isPatched?.Invoke(source, outputTime) != true)
                    {
                        state.ExcusedByText = true;
                        continue;
                    }

                    state.AddOutOfDateSource(source, writeTime);
                    if (writeTime > newestSource) newestSource = writeTime;
                }

                if (state.OutOfDateSourceCount > outOfDateBefore)
                {
                    var assembly = Path.GetFileNameWithoutExtension(artifact.OutputPath);
                    state.StaleAssemblies[assembly] = outputTime;
                    state.NewestPendingSource[assembly] = newestSource;
                }
            }

            foreach (var scriptPath in projectScriptFiles ?? Enumerable.Empty<string>())
            {
                // Most are compiled ones spelled as their source is, which spares normalizing them.
                if (scriptPath != null && knownSources.Contains(scriptPath))
                    continue;

                var normalizedScript = NormalizePath(scriptPath);
                if (string.IsNullOrEmpty(normalizedScript) || knownSources.Contains(normalizedScript) || !File.Exists(normalizedScript))
                    continue;

                var writeTime = File.GetLastWriteTimeUtc(normalizedScript);
                var newer = newestOutputTime == DateTime.MinValue || writeTime - newestOutputTime > timestampTolerance;
                var unseen = isUnseen?.Invoke(normalizedScript) == true;
                state.HasUnseenScript |= unseen;
                if (unseen || (newer && (isPending == null || isPending(normalizedScript))))
                    state.AddUnknownProjectScript(normalizedScript, writeTime);
            }

            return state;
        }

        private static readonly Dictionary<string, (DateTime Source, DateTime Output, bool Same)> ComparedSources =
            new Dictionary<string, (DateTime, DateTime, bool)>(StringComparer.OrdinalIgnoreCase);

        // Unity builds nothing for a script saved again with the text it had (an edit undone, a branch switched and back), so
        // that script stays newer than its assembly for good. The pdb keeps the SHA-256 of the sources, which tells.
        private static bool HoldsWhatWasCompiled(
            string source, DateTime writeTime, string outputPath, DateTime outputTime, ref HashSet<string> compiledHashes)
        {
            // The error to compile again is in the failed build, not in the pdb from before it.
            if (EditorUtility.scriptCompilationFailed)
                return false;

            if (ComparedSources.TryGetValue(source, out var compared) &&
                compared.Source == writeTime && compared.Output == outputTime)
                return compared.Same;

            try
            {
                compiledHashes = compiledHashes ?? ReadSourceHashes(Path.ChangeExtension(outputPath, ".pdb"));
                if (compiledHashes.Count == 0)
                    return false;

                using (var sha = SHA256.Create())
                {
                    var same = compiledHashes.Contains(Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(source))));
                    ComparedSources[source] = (writeTime, outputTime, same);
                    return same;
                }
            }
            catch
            {
                return false;
            }
        }

        // Every run of 32 bytes behind its length, as a pdb stores a SHA-256; what else fits matches no file.
        internal static HashSet<string> ReadSourceHashes(string pdbPath)
        {
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            if (!File.Exists(pdbPath))
                return hashes;

            var pdb = File.ReadAllBytes(pdbPath);
            for (var i = 0; i + 32 < pdb.Length; i++)
            {
                if (pdb[i] == 32)
                    hashes.Add(Convert.ToBase64String(pdb, i + 1, 32));
            }

            return hashes;
        }

        private static bool ShouldTryFallback(EditorRefreshResult result)
        {
            if (result == null || result.CompilationOrImportStarted)
                return false;

            return result.LatestScriptState.HasPendingScriptChanges;
        }

        internal static async Task<bool> WaitForEditorBusyAsync(TimeSpan timeout)
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                return true;

            var tcs = new TaskCompletionSource<bool>();
            var start = DateTime.UtcNow;

            void Tick()
            {
                if (tcs.Task.IsCompleted)
                {
                    EditorApplication.update -= Tick;
                    return;
                }

                if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                {
                    EditorApplication.update -= Tick;
                    tcs.TrySetResult(true);
                    return;
                }

                if ((DateTime.UtcNow - start) > timeout)
                {
                    EditorApplication.update -= Tick;
                    tcs.TrySetResult(false);
                }
            }

            EditorApplication.update += Tick;
            EditorApplication.QueuePlayerLoopUpdate();
            return await tcs.Task;
        }

        /// <summary>Prefixes a compilation report with a staleness warning, so a clean result read off
        /// stale artifacts cannot be mistaken for "the code on disk compiles".</summary>
        internal static string AnnotatePendingScriptChanges(ScriptChangeState state, string report)
        {
            var pending = state == null
                ? 0
                : state.OutOfDateSourceCount + state.UnknownProjectScriptCount;
            if (pending == 0)
                return report;

            return $"Warning: {pending} script file(s) on disk are newer than the last compilation, so this result " +
                   "predates them. Call request_recompile first.\n" + report;
        }

        /// <param name="failedArePending">False leaves out the scripts whose compile failed and that were not edited since:
        /// their errors are known.</param>
        internal static ScriptChangeState CaptureScriptChangeState(
            bool scanForUnknownProjectScripts, Func<string, bool> isPending = null, bool failedArePending = true)
        {
            try
            {
                HookCacheInvalidation();

                // Taken before anything is read, so a change made while checking shows at the next look.
                var stamp = UnchangedGate.Stamp();
                if (UnchangedGate.ScriptsVouched(stamp, scanForUnknownProjectScripts))
                    return new ScriptChangeState();

                var compiledUtc = failedArePending || CompilationService.FailedCompileUtc == default
                    ? CompilationService.LastGoodCompileUtc
                    : CompilationService.FailedCompileUtc;

                var projectScripts = scanForUnknownProjectScripts ? EnumerateProjectScriptFiles() : null;

                var state = AnalyzeScriptChangeState(CaptureAssemblyProjection(), projectScripts, TimestampTolerance,
                    CaptureBeeOutputTimes(), isPending, compiledUtc, Interop.KitWrightEngine.PatchedCheck(),
                    Interop.KitWrightEngine.IsEnabled ? Interop.KitWrightEngine.IsUnseen : (Func<string, bool>)null);
                // A script excused for its text counts again once a patch runs for it, which changes no file.
                if (isPending == null && !state.HasPendingScriptChanges &&
                    !(state.ExcusedByText && Interop.KitWrightEngine.IsEnabled))
                    UnchangedGate.VouchScripts(stamp, scanForUnknownProjectScripts);
                return state;
            }
            catch (Exception ex)
            {
                var state = new ScriptChangeState { AnalysisError = ex.Message };
                return state;
            }
        }

        private static IEnumerable<string> EnumerateProjectScriptFiles()
        {
            var roots = new[]
            {
                Application.dataPath,
                Path.Combine(GetProjectRoot(), "Packages")
            };

            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                    continue;

                IEnumerable<string> files;
                try
                {
                    // Listed under a full path the files come out full, so only their separators are left to normalize.
                    files = Directory.EnumerateFiles(Path.GetFullPath(root), "*.cs", SearchOption.AllDirectories).ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (var listed in files)
                {
                    var file = listed.Replace('\\', '/');
                    if (IsUnityIgnoredScriptPath(file))
                        continue;

                    yield return file;
                }
            }
        }

        // One refresh calls CaptureScriptChangeState five times, and only a compile can change
        // these timestamps, so the recursive scan of Library/Bee/artifacts ran five times for one
        // answer. Invalidated on compile because that is when the cached answer stops being true.
        private static Dictionary<string, DateTime> s_beeOutputTimes;

        // GetAssemblies rebuilds every assembly's source list on each call, the bulk of a capture
        // on a large project, and only a compile or an import changes that list. Timestamps are
        // still read per capture, since an edit changes those without either.
        private static ScriptCompilationArtifact[] s_assemblyProjection;
        private static bool s_cacheInvalidationHooked;

        private static void HookCacheInvalidation()
        {
            if (s_cacheInvalidationHooked)
                return;

            CompilationPipeline.compilationStarted += InvalidateOnCompilation;
            CompilationPipeline.compilationFinished += InvalidateOnCompilation;
            s_cacheInvalidationHooked = true;
        }

        private static void InvalidateOnCompilation(object context)
        {
            s_beeOutputTimes = null;
            s_assemblyProjection = null;
        }

        // Saves of these cannot change a source list. Anything unlisted, a folder included, drops it.
        private static readonly HashSet<string> s_nonScriptExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".anim", ".asset", ".controller", ".fbx", ".jpg", ".mat", ".png", ".prefab",
            ".shader", ".shadergraph", ".txt", ".unity", ".uss", ".uxml"
        };

        // A script imported while its compile is deferred (Play Mode, auto-refresh off) fires no compile
        // event. This runs inside the import, so a capture in the same tick already sees it.
        private sealed class ImportInvalidator : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(
                string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
            {
                if (new[] { importedAssets, deletedAssets, movedAssets, movedFromAssetPaths }
                    .Any(paths => paths.Any(path => !s_nonScriptExtensions.Contains(Path.GetExtension(path)))))
                    s_assemblyProjection = null;
            }
        }

        private static ScriptCompilationArtifact[] CaptureAssemblyProjection()
        {
            if (s_assemblyProjection != null)
                return s_assemblyProjection;

            s_assemblyProjection = CompilationPipeline
                .GetAssemblies(AssembliesType.Editor)
                .Select(assembly => new ScriptCompilationArtifact(assembly.outputPath, assembly.sourceFiles))
                .ToArray();
            return s_assemblyProjection;
        }

        private static Dictionary<string, DateTime> CaptureBeeOutputTimes()
        {
            // A dll the running compile has written is not loaded, and a script saved right behind it would read as compiled.
            if (EditorApplication.isCompiling)
                return null;

            if (s_beeOutputTimes != null)
                return s_beeOutputTimes;

            s_beeOutputTimes = ScanBeeOutputTimes();
            return s_beeOutputTimes;
        }

        private static Dictionary<string, DateTime> ScanBeeOutputTimes()
        {
            var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            var beeRoot = Path.Combine(GetProjectRoot(), "Library", "Bee", "artifacts");
            if (!Directory.Exists(beeRoot))
                return result;

            try
            {
                // FileInfo carries the time the listing read, where a path would be asked twice more per file.
                foreach (var file in new DirectoryInfo(beeRoot).EnumerateFiles("*.dll", SearchOption.AllDirectories))
                {
                    var writeTime = file.LastWriteTimeUtc;
                    if (!result.TryGetValue(file.Name, out var existing) || writeTime > existing)
                        result[file.Name] = writeTime;
                }
            }
            catch
            {
                result.Clear();
            }

            return result;
        }

        private static DateTime? ResolveLatestOutputTime(
            string outputPath, Dictionary<string, DateTime> beeOutputTimes, out bool builtElsewhere)
        {
            builtElsewhere = false;
            var latest = GetFileWriteTimeUtc(outputPath);
            var name = Path.GetFileName(outputPath);
            if (!string.IsNullOrEmpty(name) &&
                beeOutputTimes != null &&
                beeOutputTimes.TryGetValue(name, out var beeOutputTime) &&
                beeOutputTime > latest)
            {
                latest = beeOutputTime;
                builtElsewhere = true;
            }

            return latest == DateTime.MinValue ? (DateTime?)null : latest;
        }

        private static DateTime GetFileWriteTimeUtc(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return DateTime.MinValue;

            try
            {
                return File.GetLastWriteTimeUtc(path);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        // File.Exists read a path it could not stat as missing, so a throw has to read that way too.
        private static DateTime GetSourceWriteTimeUtc(string path)
        {
            try
            {
                return File.GetLastWriteTimeUtc(path);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        internal static string[] ToTrackedSourcePaths(IEnumerable<string> sourceFiles)
        {
            return (sourceFiles ?? Enumerable.Empty<string>())
                .Select(NormalizePath)
                .Where(path => !string.IsNullOrEmpty(path) && !IsPackageCachePath(path))
                .ToArray();
        }

        // Regenerated on refresh, so their mtime always outruns a dll Unity never rebuilds.
        private static bool IsPackageCachePath(string normalizedPath)
        {
            return normalizedPath.IndexOf("/Library/PackageCache/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // A folder or file that starts with a dot, or a folder that ends with a tilde. Takes a path with forward slashes.
        internal static bool IsUnityIgnoredScriptPath(string path) =>
            path.StartsWith(".", StringComparison.Ordinal) || path.Contains("/.") || path.Contains("~/");

        private static string GetProjectRoot()
        {
            var dataPath = Application.dataPath;
            if (string.IsNullOrEmpty(dataPath))
                return Directory.GetCurrentDirectory();

            return Directory.GetParent(dataPath)?.FullName ?? Directory.GetCurrentDirectory();
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            try
            {
                return Path.GetFullPath(path).Replace('\\', '/');
            }
            catch
            {
                return path.Replace('\\', '/');
            }
        }
    }

    internal sealed class EditorRefreshDidNotStartCompilationException : Exception
    {
        public EditorRefreshDidNotStartCompilationException(EditorRefreshResult refreshResult)
            : base(refreshResult?.BuildPendingScriptMessage() ?? "Editor refresh did not start script compilation.")
        {
            RefreshResult = refreshResult;
        }

        public EditorRefreshResult RefreshResult { get; }
    }

    internal sealed class EditorRefreshResult
    {
        public bool PrimaryRefreshInvoked;
        public bool MenuRefreshInvoked;
        public bool ScriptCompilationRequested;
        public bool ScriptReloadRequested;
        public bool CompilationOrImportStarted;
        public bool KnownHotReloadDetected;
        public bool PlayModeActive;
        /// <summary>Set when the call has had its compiles and scripts are pending still: which, and why they were left.</summary>
        public string WrittenOnLoad;
        public string PrimaryRefreshError;
        public string MenuRefreshError;
        public string ScriptCompilationRequestError;
        public string ScriptReloadRequestError;
        public ScriptChangeState ScriptStateBefore = ScriptChangeState.Empty;
        public ScriptChangeState ScriptStateAfterPrimary = ScriptChangeState.Empty;
        public ScriptChangeState ScriptStateAfterMenuRefresh = ScriptChangeState.Empty;
        public ScriptChangeState ScriptStateAfterCompilationRequest = ScriptChangeState.Empty;
        public ScriptChangeState ScriptStateAfterScriptReload = ScriptChangeState.Empty;

        public ScriptChangeState LatestScriptState
        {
            get
            {
                if (!ScriptStateAfterScriptReload.IsEmpty) return ScriptStateAfterScriptReload;
                if (!ScriptStateAfterCompilationRequest.IsEmpty) return ScriptStateAfterCompilationRequest;
                if (!ScriptStateAfterMenuRefresh.IsEmpty) return ScriptStateAfterMenuRefresh;
                if (!ScriptStateAfterPrimary.IsEmpty) return ScriptStateAfterPrimary;
                return ScriptStateBefore ?? ScriptChangeState.Empty;
            }
        }

        public bool ScriptChangesStillPending =>
            !KnownHotReloadDetected && !PlayModeActive && !CompilationOrImportStarted &&
            LatestScriptState.HasPendingScriptChanges;

        public string BuildStrategySummary()
        {
            var steps = new List<string>();
            if (PrimaryRefreshInvoked) steps.Add("AssetDatabase.Refresh");
            if (MenuRefreshInvoked) steps.Add("Assets/Refresh menu");
            if (ScriptCompilationRequested) steps.Add("RequestScriptCompilation()");
            if (ScriptReloadRequested) steps.Add("RequestScriptReload");
            if (steps.Count == 0) steps.Add("none");
            return string.Join(" -> ", steps);
        }

        public string BuildPendingScriptMessage()
        {
            return "Unity did not start compiling after refreshing external changes. " +
                   "Some script files still look newer than the compiled editor assemblies. " +
                   "A hot-reload or auto-refresh interception plugin may be preventing normal Unity compilation.";
        }

        public object ToResponseData()
        {
            return new
            {
                strategy = BuildStrategySummary(),
                known_hot_reload_detected = KnownHotReloadDetected,
                compilation_or_import_started = CompilationOrImportStarted,
                script_changes_still_pending = ScriptChangesStillPending,
                latest_script_state = LatestScriptState.ToResponseData(),
                errors = new
                {
                    primary_refresh = PrimaryRefreshError,
                    menu_refresh = MenuRefreshError,
                    request_script_compilation = ScriptCompilationRequestError,
                    request_script_reload = ScriptReloadRequestError
                }
            };
        }
    }

    internal sealed class ScriptChangeState
    {
        private const int MaxExamples = 5;
        private readonly List<string> _outOfDateSourceExamples = new List<string>();
        private readonly List<string> _unknownProjectScriptExamples = new List<string>();
        private readonly List<string> _pending = new List<string>();

        public static readonly ScriptChangeState Empty = new ScriptChangeState { IsEmpty = true };

        public bool IsEmpty { get; private set; }
        /// <summary>A script newer than its assembly counted as compiled because its text is the compiled one.</summary>
        public bool ExcusedByText;
        public string AnalysisError;
        public int OutOfDateSourceCount { get; private set; }
        public IReadOnlyList<string> OutOfDateSourceExamples => _outOfDateSourceExamples;
        public int UnknownProjectScriptCount { get; private set; }
        /// <summary>One of them has never been imported; the others belong to no assembly Unity compiles.</summary>
        public bool HasUnseenScript { get; set; }
        public bool HasPendingScriptChanges =>
            OutOfDateSourceCount > 0 || UnknownProjectScriptCount > 0 || !string.IsNullOrEmpty(AnalysisError);
        /// <summary>When the newest pending script was written; null when none is pending or its time is unknown.</summary>
        public DateTime? NewestChangeUtc { get; private set; }
        /// <summary>Each assembly with a pending source, and when Unity last compiled it.</summary>
        public readonly Dictionary<string, DateTime> StaleAssemblies = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public readonly Dictionary<string, DateTime> NewestPendingSource = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> AssembliesEditedSince(DateTime utc) =>
            NewestPendingSource.Where(a => a.Value >= utc).Select(a => a.Key);

        /// <summary>Every pending script: an old write time (cp -p, unzip) does not say it was saved long ago.</summary>
        public IReadOnlyList<string> PendingScripts => _pending;

        public void AddOutOfDateSource(string path, DateTime? writeTimeUtc = null)
        {
            IsEmpty = false;
            _pending.Add(path);
            OutOfDateSourceCount++;
            AddExample(_outOfDateSourceExamples, path);
            NoteWriteTime(writeTimeUtc);
        }

        public void AddUnknownProjectScript(string path, DateTime? writeTimeUtc = null)
        {
            IsEmpty = false;
            _pending.Add(path);
            UnknownProjectScriptCount++;
            AddExample(_unknownProjectScriptExamples, path);
            NoteWriteTime(writeTimeUtc);
        }

        private void NoteWriteTime(DateTime? writeTimeUtc)
        {
            if (writeTimeUtc != null && (NewestChangeUtc == null || writeTimeUtc > NewestChangeUtc))
                NewestChangeUtc = writeTimeUtc;
        }

        public object ToResponseData()
        {
            return new
            {
                out_of_date_sources = OutOfDateSourceCount,
                unknown_project_scripts = UnknownProjectScriptCount,
                out_of_date_examples = _outOfDateSourceExamples.ToArray(),
                unknown_script_examples = _unknownProjectScriptExamples.ToArray(),
                analysis_error = AnalysisError
            };
        }

        private static void AddExample(List<string> list, string path)
        {
            if (list.Count < MaxExamples)
                list.Add(path);
        }
    }

    internal sealed class ScriptCompilationArtifact
    {
        public ScriptCompilationArtifact(string outputPath, IEnumerable<string> sourceFiles)
            : this(outputPath, sourceFiles, null)
        {
        }

        public ScriptCompilationArtifact(string outputPath, IEnumerable<string> sourceFiles, DateTime? outputTimeUtc)
        {
            OutputPath = outputPath;
            // Normalized once here rather than per capture, since the pipeline caches artifacts.
            SourceFiles = EditorRefreshPipeline.ToTrackedSourcePaths(sourceFiles);
            OutputTimeUtc = outputTimeUtc;
        }

        public string OutputPath { get; }
        public string[] SourceFiles { get; }
        public DateTime? OutputTimeUtc { get; }
    }
}
