// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Asset")]
    internal static class ReferenceFunctions
    {
        private const long YieldEveryMs = 50;
        private const int MaxAssetsScanned = 200000;

        [Description("Find asset references in both directions. 'depends_on' = the target's direct forward " +
                     "dependencies. 'referenced_by' = assets that depend on it, from a bounded scan of 'Assets/'; if " +
                     "the scan stops at its time or asset limit, Unity's Search index adds possibly stale hits. " +
                     "Set include_referenced_by=false for a fast forward-only query.")]
        [ReadOnlyTool]
        public static async Task<object> FindReferences(
            [ToolParam("Project-relative asset path (e.g. 'Assets/Art/hero.prefab')")] string path,
            [ToolParam("Maximum entries to collect per direction (default 200)", Required = false)] int max_results = 200,
            [ToolParam("Whether to scan the project for assets that reference this target. Set false for a fast forward-dependency-only query.", Required = false)] bool include_referenced_by = true,
            [ToolParam("Whether to also scan currently loaded scenes for GameObjects/components that reference the target asset (finds scene usages the asset index cannot see).", Required = false)] bool include_scene = true,
            [ToolParam("Maximum asset files to inspect during the reverse scan (default and max 200000).", Required = false)] int max_assets_scanned = MaxAssetsScanned,
            [ToolParam("Maximum wall-clock seconds for the reverse scan, and again for the scene scan (default 10, range 1-60).", Required = false)] int max_scan_seconds = 10,
            [ToolParam("Leave Unity's Search index out of the answer. Default false.", Required = false)] bool prefer_manual_scan = false)
        {
            try
            {
                if (string.IsNullOrEmpty(path))
                    return Response.Error("PATH_REQUIRED", new { hint = "Pass a project-relative asset path under 'Assets/'." });

                if (max_results < 1) max_results = 200;
                max_assets_scanned = Mathf.Clamp(max_assets_scanned, 1, MaxAssetsScanned);
                max_scan_seconds = Mathf.Clamp(max_scan_seconds, 1, 60);

                var target = path.Replace('\\', '/');

                // Guard: the target must actually exist as an asset (file or folder).
                var mainType = AssetDatabase.GetMainAssetTypeAtPath(target);
                bool isFolder = AssetDatabase.IsValidFolder(target);
                if (mainType == null && !isFolder)
                    return Response.Error("ASSET_NOT_FOUND",
                        new { path = target, hint = "No asset exists at this project-relative path. Use forward slashes and an 'Assets/' prefix." });

                // Forward: direct dependencies (exclude the asset itself, which GetDependencies always includes).
                var directDeps = AssetDatabase.GetDependencies(target, false);
                var dependsOn = new List<string>();
                bool dependsOnTruncated = false;
                foreach (var d in directDeps)
                {
                    if (d == target) continue;
                    if (dependsOn.Count >= max_results) { dependsOnTruncated = true; break; }
                    dependsOn.Add(d);
                }

                var referencedBy = new List<string>();
                var fromIndex = new List<string>();
                int scanned = 0;
                bool referencedByTruncated = false;
                string reverseScanStopReason = null;
                string reverseScanMethod = null;
                int scanCandidates = 0;
                var stopwatch = Stopwatch.StartNew();
                if (include_referenced_by)
                {
                    reverseScanMethod = "manual_scan";
                    long lastYieldMs = 0;
                    var candidates = Array.FindAll(AssetDatabase.GetAllAssetPaths(),
                        x => !string.IsNullOrEmpty(x) && x.StartsWith("Assets/", StringComparison.Ordinal));
                    scanCandidates = candidates.Length;
                    ForgetDependenciesOfEditedFiles();
                    foreach (var p in candidates)
                    {
                        if (p == target) continue;
                        if (AssetDatabase.IsValidFolder(p)) continue;

                        if (scanned >= max_assets_scanned)
                        {
                            referencedByTruncated = true;
                            reverseScanStopReason = "asset_limit";
                            break;
                        }

                        if (stopwatch.Elapsed.TotalSeconds >= max_scan_seconds)
                        {
                            referencedByTruncated = true;
                            reverseScanStopReason = "time_limit";
                            break;
                        }

                        scanned++;
                        var deps = DirectDependencies(p);
                        if (Array.IndexOf(deps, target) >= 0)
                        {
                            referencedBy.Add(p);
                            if (referencedBy.Count >= max_results)
                            {
                                referencedByTruncated = true;
                                reverseScanStopReason = "result_limit";
                                break;
                            }
                        }

                        // Keep the Editor responsive and let broker traffic/UI updates run during
                        // large reverse scans instead of monopolizing the main thread. By time, not
                        // count: an unfocused editor resumes a yield on its next tick, up to 100 ms
                        // away, and 64 assets were a few ms of work - the scan spent most of its
                        // budget waiting.
                        if (stopwatch.ElapsedMilliseconds - lastYieldMs >= YieldEveryMs)
                        {
                            EditorApplication.QueuePlayerLoopUpdate();
                            await Task.Yield();
                            lastYieldMs = stopwatch.ElapsedMilliseconds;
                        }
                    }

                    // The index lags behind the project, so it never stands in for a scan that finished.
                    if (!prefer_manual_scan && (reverseScanStopReason == "asset_limit" || reverseScanStopReason == "time_limit"))
                    {
                        var seen = new HashSet<string>(referencedBy, StringComparer.Ordinal) { target };
                        foreach (var hit in SearchIndex(target))
                        {
                            if (referencedBy.Count >= max_results) break;
                            if (!seen.Add(hit)) continue;
                            referencedBy.Add(hit);
                            fromIndex.Add(hit);
                        }
                    }
                }

                // Scene usages: the asset index only covers files on disk, so a GameObject in a
                // loaded (possibly unsaved) scene that references the target is otherwise invisible.
                var referencedByScene = new List<object>();
                bool referencedBySceneTruncated = false;
                int sceneObjectsScanned = 0;
                bool sceneTimedOut = false;
                var targetAsset = include_scene ? AssetDatabase.LoadMainAssetAtPath(target) : null;
                if (include_scene && targetAsset != null)
                    sceneTimedOut = !ScanLoadedScenesForAssetRefs(targetAsset, referencedByScene, max_results,
                        max_scan_seconds, ref sceneObjectsScanned, ref referencedBySceneTruncated);

                var message = $"'{target}': {dependsOn.Count} direct dependency(ies), {referencedBy.Count} referencing asset(s) (scanned {scanned}), {referencedByScene.Count} scene usage(s).";
                if (reverseScanStopReason == "asset_limit" || reverseScanStopReason == "time_limit")
                    message += $" INCOMPLETE: the reverse scan stopped ({reverseScanStopReason}) after {scanned} of about {scanCandidates} path(s), " +
                               "so this does not show the asset is unused. Call again with a larger " +
                               (reverseScanStopReason == "time_limit" ? "max_scan_seconds." : "max_assets_scanned.");
                if (fromIndex.Count > 0)
                    message += $" {fromIndex.Count} of the referencing asset(s) come from Unity's Search index and may be stale.";
                if (sceneTimedOut)
                    message += $" INCOMPLETE: the scene scan ran out of time after {sceneObjectsScanned} object(s). Call again with a larger max_scan_seconds.";
                if (dependsOnTruncated || reverseScanStopReason == "result_limit" || (referencedBySceneTruncated && !sceneTimedOut))
                    message += " Truncated at max_results; there may be more.";

                return Response.Success(
                    message,
                    new
                    {
                        target,
                        depends_on = dependsOn,
                        referenced_by = referencedBy,
                        from_search_index = fromIndex.Count > 0 ? fromIndex : null,
                        referenced_by_scene = referencedByScene,
                        reverse_scan_requested = include_referenced_by,
                        reverse_scan_method = reverseScanMethod,
                        scene_scan_requested = include_scene,
                        scanned,
                        truncated = dependsOnTruncated || referencedByTruncated || referencedBySceneTruncated,
                        depends_on_truncated = dependsOnTruncated,
                        referenced_by_truncated = referencedByTruncated,
                        referenced_by_scene_truncated = referencedBySceneTruncated,
                        reverse_scan_stop_reason = reverseScanStopReason,
                        elapsed_ms = stopwatch.ElapsedMilliseconds
                    });
            }
            catch (Exception ex)
            {
                return Response.Error("TOOL_EXCEPTION", new { message = ex.Message });
            }
        }

        [Description("Scan for broken references: (a) missing MonoBehaviour scripts (a null Component entry) and " +
                     "(b) dangling Object references (a serialized ObjectReference whose instanceID is non-zero but whose " +
                     "resolved value is null). scope='scene' walks every root GameObject of all loaded scenes recursively; " +
                     "scope='assets' requires 'path' to one asset file, not a scene or folder (a prefab's whole hierarchy " +
                     "is walked, any other asset with its sub-assets). truncated=true when max_results or the " +
                     "scene time budget cut the scan short.")]
        [ReadOnlyTool]
        public static object FindBrokenReferences(
            [ToolParam("Scan scope: 'assets' (a single prefab/asset via 'path') or 'scene' (all loaded scenes)", Required = false)] string scope = "assets",
            [ToolParam("Asset path to scan (required when scope='assets')", Required = false)] string path = null,
            [ToolParam("Maximum findings to collect (default 200)", Required = false)] int max_results = 200,
            [ToolParam("Time budget for scope='scene' (default 10, range 1-60)", Required = false)] int max_scan_seconds = 10)
        {
            try
            {
                if (max_results < 1) max_results = 200;
                var normalizedScope = (scope ?? "assets").Trim().ToLowerInvariant();

                var findings = new List<object>();
                bool truncated = false;

                if (normalizedScope == "scene")
                {
                    max_scan_seconds = Mathf.Clamp(max_scan_seconds, 1, 60);
                    int scenesScanned = 0;
                    int objectsScanned = 0;
                    bool timedOut = false;
                    var stopwatch = Stopwatch.StartNew();
                    for (int i = 0; i < SceneManager.sceneCount; i++)
                    {
                        var s = SceneManager.GetSceneAt(i);
                        if (!s.IsValid() || !s.isLoaded) continue;
                        scenesScanned++;
                        foreach (var root in s.GetRootGameObjects())
                        {
                            timedOut = !ScanGameObjectHierarchy(root, findings, max_results, ref truncated,
                                stopwatch, max_scan_seconds, ref objectsScanned);
                            if (truncated) break;
                        }
                        if (truncated) break;
                    }

                    var message = $"Found {findings.Count} broken-reference issue(s) across {scenesScanned} loaded scene(s).";
                    if (timedOut)
                        message += $" INCOMPLETE: ran out of time after {objectsScanned} object(s), so the rest is unchecked. Call again with a larger max_scan_seconds.";
                    else if (truncated)
                        message += " Truncated at max_results; there may be more.";
                    return Response.Success(message,
                        new { scope = normalizedScope, findings, count = findings.Count, scenes_scanned = scenesScanned, objects_scanned = objectsScanned, truncated });
                }

                if (normalizedScope == "assets")
                {
                    if (string.IsNullOrEmpty(path))
                        return Response.Error("PATH_REQUIRED",
                            new { hint = "For scope='assets', pass 'path' to a prefab/asset. Use scope='scene' to scan loaded scenes." });

                    var target = path.Replace('\\', '/');
                    // A SceneAsset or a folder holds none of the objects asked about: scanning it found nothing.
                    var isScene = target.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
                    if (isScene || AssetDatabase.IsValidFolder(target))
                        return Response.Error("INVALID_PARAM", new
                        {
                            path = target,
                            hint = isScene
                                ? "Open the scene and call again with scope='scene'."
                                : "Pass one asset file; find_assets lists a folder's assets."
                        });

                    var main = AssetDatabase.LoadMainAssetAtPath(target);
                    if (main is GameObject rootGo)
                    {
                        var ignored = 0;
                        ScanGameObjectHierarchy(rootGo, findings, max_results, ref truncated, null, 0, ref ignored);
                    }
                    else
                    {
                        // An asset whose script is gone has a null main object and a null entry here.
                        var assets = AssetDatabase.LoadAllAssetsAtPath(target);
                        if (main == null && assets.Length == 0)
                            return Response.Error("ASSET_NOT_FOUND", new { path = target });

                        foreach (var asset in assets)
                        {
                            if (truncated) break;
                            if (asset == null)
                                AddFinding(findings, max_results, ref truncated,
                                    new { object_path = target, kind = "missing_script", component = "<missing script>" });
                            else
                                ScanSerializedObjectRefs(asset, asset == main ? target : $"{target}::{asset.name}",
                                    asset.GetType().Name, findings, max_results, ref truncated);
                        }
                    }

                    return Response.Success(
                        $"Found {findings.Count} broken-reference issue(s) in '{target}'.",
                        new { scope = normalizedScope, path = target, findings, count = findings.Count, truncated });
                }

                return Response.Error("INVALID_SCOPE",
                    new { scope, expected = new[] { "assets", "scene" } });
            }
            catch (Exception ex)
            {
                return Response.Error("TOOL_EXCEPTION", new { message = ex.Message });
            }
        }

        // -------- Helpers --------

        // GetDependencies for every asset was nearly all of a reverse scan's time. One change can alter the
        // answer for assets that were not touched (a moved or newly imported dependency), so any change drops all.
        private static readonly Dictionary<string, string[]> s_dependencies = new Dictionary<string, string[]>(StringComparer.Ordinal);
        private static uint s_dependencyVersion;
        private static long s_assetFilesStamp;

        // GetDependencies reads a YAML asset from disk, edits Unity has not imported included, and no version or
        // callback reports those. The files' stamps do, for far less than asking about every asset again.
        private static void ForgetDependenciesOfEditedFiles()
        {
            long stamp = 0;
            try
            {
                foreach (var file in new DirectoryInfo("Assets").EnumerateFiles("*", SearchOption.AllDirectories))
                    stamp = unchecked(stamp * 31 + file.LastWriteTimeUtc.Ticks + file.Length * 397 + file.FullName.GetHashCode());
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                s_dependencies.Clear();
            }

            if (stamp != s_assetFilesStamp) s_dependencies.Clear();
            s_assetFilesStamp = stamp;
        }

        internal static string[] DirectDependencies(string path)
        {
            var version = AssetDatabase.GlobalArtifactDependencyVersion;
            if (version != s_dependencyVersion)
            {
                s_dependencies.Clear();
                s_dependencyVersion = version;
            }

            if (!s_dependencies.TryGetValue(path, out var deps))
                s_dependencies[path] = deps = AssetDatabase.GetDependencies(path, false);
            return deps;
        }

        // The version only moves on a Refresh; AssetDatabase calls that import, move or delete arrive here.
        private sealed class DependencyCacheReset : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom) =>
                s_dependencies.Clear();
        }

        // Replaced by tests. Empty when the index is unavailable.
        internal static Func<string, IReadOnlyList<string>> SearchIndex = QuerySearchIndex;

        private static IReadOnlyList<string> QuerySearchIndex(string target)
        {
            var hits = new List<string>();
            // In batch mode the index is built inside the synchronous query: minutes on the main thread.
            if (Application.isBatchMode) return hits;
            try
            {
                using (var context = UnityEditor.Search.SearchService.CreateContext(
                           "asset", "ref=\"" + target + "\""))
                using (var request = UnityEditor.Search.SearchService.Request(
                           context, UnityEditor.Search.SearchFlags.Synchronous))
                {
                    foreach (var item in request)
                    {
                        if (item == null) continue;
                        var p = UnityEditor.Search.SearchUtils.GetAssetPath(item);
                        if (!string.IsNullOrEmpty(p)) hits.Add(p);
                    }
                }
            }
            catch
            {
                hits.Clear();
            }
            return hits;
        }

        // Entering only what can hold a reference: Next(true) visits every number of a large array and
        // every character of a string, which froze the Editor on large scenes.
        internal static IEnumerable<SerializedProperty> ObjectReferences(SerializedObject serialized)
        {
            var sp = serialized.GetIterator();
            var enterChildren = true;
            while (sp.Next(enterChildren))
            {
                if (sp.propertyType == SerializedPropertyType.ObjectReference)
                    yield return sp;
                enterChildren = MayHoldReference(sp) &&
                                !(sp.isArray && sp.arraySize > 0 && !IsReferenceOrHolder(sp.GetArrayElementAtIndex(0)));
            }
        }

        private static bool MayHoldReference(SerializedProperty sp) =>
            sp.propertyType == SerializedPropertyType.Generic ||
            sp.propertyType == SerializedPropertyType.ManagedReference ||
            sp.propertyType == SerializedPropertyType.ExposedReference;

        private static bool IsReferenceOrHolder(SerializedProperty sp) =>
            sp.propertyType == SerializedPropertyType.ObjectReference || MayHoldReference(sp);

        // Walk every loaded scene for components whose serialized ObjectReference resolves to the
        // target asset (or a sub-asset / sprite of it). Catches scene usages the on-disk asset
        // index cannot see, including in unsaved scenes.
        // False when the time budget ran out.
        private static bool ScanLoadedScenesForAssetRefs(Object targetAsset, List<object> findings,
            int maxResults, int maxSeconds, ref int objectsScanned, ref bool truncated)
        {
            var stopwatch = Stopwatch.StartNew();
            var targetPath = AssetDatabase.GetAssetPath(targetAsset);
            // Hashed and compared by instance id.
            var targets = new HashSet<Object>();
            foreach (var sub in AssetDatabase.LoadAllAssetsAtPath(targetPath))
            {
                if (sub != null)
                    targets.Add(sub);
            }

            var guid = AssetDatabase.AssetPathToGUID(targetPath);
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                if (truncated) return true;
                var s = SceneManager.GetSceneAt(i);
                if (!s.IsValid() || !s.isLoaded) continue;

                foreach (var root in s.GetRootGameObjects())
                {
                    if (truncated) return true;
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        if (truncated) return true;
                        if (stopwatch.Elapsed.TotalSeconds >= maxSeconds)
                        {
                            truncated = true;
                            return false;
                        }
                        objectsScanned++;
                        foreach (var comp in t.GetComponents<Component>())
                        {
                            if (truncated) return true;
                            if (comp == null || !MayReference(comp, guid, targets)) continue;
                            ScanComponentForAssetRef(comp, s.name, targets, findings, maxResults, ref truncated);
                        }
                    }
                }
            }
            return true;
        }

        // A "no" for a fifth of the price of reading every property: the JSON names each referenced asset by
        // guid. The three fields it leaves out are asked for directly.
        internal static bool MayReference(Component comp, string guid, HashSet<Object> targets)
        {
            if (targets.Contains(PrefabUtility.GetCorrespondingObjectFromSource(comp))) return true;
            if (comp is MeshRenderer renderer && targets.Contains(renderer.enlightenVertexStream)) return true;
            if (comp is MonoBehaviour behaviour && targets.Contains(MonoScript.FromMonoBehaviour(behaviour))) return true;
            var type = comp.GetType();
            if (s_bulkyTypes.Contains(type)) return true;
            try
            {
                var json = EditorJsonUtility.ToJson(comp);
                // A Tilemap's arrays do hold references, which the property walk reads one by one.
                if (json.Length > BulkyJsonLength && type.Name != "Tilemap") s_bulkyTypes.Add(type);
                return json.Contains(guid);
            }
            catch (Exception) { return true; }
        }

        // The property walk skips an array of plain numbers whole, where the JSON spells out a million of them.
        private const int BulkyJsonLength = 100000;
        private static readonly HashSet<Type> s_bulkyTypes = new HashSet<Type>();

        private static void ScanComponentForAssetRef(Component comp, string sceneName,
            HashSet<Object> targets, List<object> findings, int maxResults, ref bool truncated)
        {
            try
            {
                using (var so = new SerializedObject(comp))
                {
                    foreach (var sp in ObjectReferences(so))
                    {
                        var value = sp.objectReferenceValue;
                        if (value == null || !targets.Contains(value)) continue;

                        if (!AddFinding(findings, maxResults, ref truncated,
                                new { scene = sceneName, object_path = ObjectsHelper.GetGameObjectPath(comp.gameObject), component = comp.GetType().Name, field = sp.propertyPath }))
                            return;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright.References] Failed to scan scene component '{comp.name}' ({comp.GetType().Name}): {ex.Message}");
            }
        }

        // Walk a GameObject subtree (inactive included). Reports missing scripts (null components)
        // and dangling object references on every component.
        // False when the time budget (a null stopwatch has none) ran out.
        private static bool ScanGameObjectHierarchy(GameObject root, List<object> findings, int maxResults, ref bool truncated,
            Stopwatch stopwatch, int maxSeconds, ref int objectsScanned)
        {
            if (truncated || root == null) return true;

            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (truncated) return true;
                if (stopwatch != null && stopwatch.Elapsed.TotalSeconds >= maxSeconds)
                {
                    truncated = true;
                    return false;
                }
                objectsScanned++;
                var go = t.gameObject;
                var objectPath = ObjectsHelper.GetGameObjectPath(go);
                var comps = go.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    if (truncated) return true;
                    var comp = comps[i];
                    if (comp == null)
                    {
                        // Null entry = missing MonoBehaviour script.
                        if (!AddFinding(findings, maxResults, ref truncated,
                                new { object_path = objectPath, kind = "missing_script", component = "<missing script>" }))
                            return true;
                        continue;
                    }

                    ScanSerializedObjectRefs(comp, objectPath, comp.GetType().Name, findings, maxResults, ref truncated);
                }
            }
            return true;
        }

        // Walk one Object's serialized properties, reporting dangling object references
        // (instanceID set but resolved value null).
        private static void ScanSerializedObjectRefs(Object obj, string objectPath, string componentName,
            List<object> findings, int maxResults, ref bool truncated)
        {
            if (obj == null || truncated) return;

            try
            {
                using (var so = new SerializedObject(obj))
                {
                    foreach (var sp in ObjectReferences(so))
                    {
                        if (ObjectIdCodec.HasSerializedObjectReferenceId(sp) && sp.objectReferenceValue == null)
                        {
                            if (!AddFinding(findings, maxResults, ref truncated,
                                    new { object_path = objectPath, kind = "broken_reference", component = componentName, field = sp.propertyPath }))
                                return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[KitWright.References] Failed to scan '{objectPath}' ({componentName}): {ex.Message}");
            }
        }

        // Append a finding unless the cap is reached; returns false (and sets truncated) when the caller should stop.
        private static bool AddFinding(List<object> findings, int maxResults, ref bool truncated, object finding)
        {
            if (findings.Count >= maxResults)
            {
                truncated = true;
                return false;
            }
            findings.Add(finding);
            return true;
        }
    }
}
