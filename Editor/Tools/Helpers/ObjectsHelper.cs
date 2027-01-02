// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tools.Helpers
{
    internal sealed class AmbiguousTargetException : Exception
    {
        public string Target { get; }
        public int MatchCount { get; }
        public List<object> Candidates { get; }

        public AmbiguousTargetException(string target, int matchCount, List<object> candidates)
            : base($"'{target}' matched {matchCount} GameObjects; refusing to act on an arbitrary one.")
        {
            Target = target;
            MatchCount = matchCount;
            Candidates = candidates;
        }
    }

    internal sealed class AmbiguousTypeException : Exception
    {
        public string TypeName { get; }
        public string[] Candidates { get; }

        public AmbiguousTypeException(string typeName, string[] candidates)
            : base($"'{typeName}' matches {candidates.Length} loaded types; refusing to search for an arbitrary one.")
        {
            TypeName = typeName;
            Candidates = candidates;
        }
    }

    public static class ObjectsHelper
    {
        public const string MethodById = "by_id";
        public const string MethodByName = "by_name";
        public const string MethodByPath = "by_path";
        public const string MethodByTag = "by_tag";
        public const string MethodByLayer = "by_layer";
        public const string MethodByComponent = "by_component";
        public const string MethodByIdOrNameOrPath = "by_id_or_name_or_path";

        private static readonly string[] ValidMethods =
        {
            MethodById, MethodByName, MethodByPath, MethodByTag, MethodByLayer, MethodByComponent, MethodByIdOrNameOrPath
        };

        public const string FindMethodValues = "omit to auto-detect, or " +
            MethodById + ", " + MethodByName + ", " + MethodByPath + ", " + MethodByTag + ", " +
            MethodByLayer + ", " + MethodByComponent;

        internal static void ValidateFindMethod(string searchMethod)
        {
            if (!string.IsNullOrEmpty(searchMethod) && Array.IndexOf(ValidMethods, searchMethod) < 0)
                throw new ToolArgumentException("INVALID_PARAM", "find_method", searchMethod, "one of " + string.Join(", ", ValidMethods));
        }

        internal static T[] FindObjectsByTypeUnsorted<T>(FindObjectsInactive inactive)
            where T : UnityEngine.Object
        {
#if UNITY_6000_6_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(inactive);
#else
            return UnityEngine.Object.FindObjectsByType<T>(inactive, FindObjectsSortMode.None);
#endif
        }

        public static GameObject FindObject(string target, string searchMethod = null,
            bool searchInactive = false, GameObject root = null)
        {
            var list = FindObjects(target, searchMethod, findAll: false, searchInactive, root);
            if (list.Count == 0 && !searchInactive)
                list = FindObjects(target, searchMethod, findAll: false, searchInactive: true, root);
            return list.Count > 0 ? list[0] : null;
        }

        public static GameObject FindTarget(string target)
        {
            return FindObject(target, MethodByIdOrNameOrPath, searchInactive: true);
        }

        public static List<GameObject> FindObjects(string target, string searchMethod = null,
            bool findAll = true, bool searchInactive = false, GameObject root = null)
        {
            ValidateFindMethod(searchMethod);

            var results = new List<GameObject>();
            if (string.IsNullOrEmpty(target))
                return results;

            if (string.IsNullOrEmpty(searchMethod))
            {
                if (ObjectIdCodec.LooksLikeId(target))
                    searchMethod = ObjectIdCodec.ToObject(target) is GameObject ? MethodById : MethodByName;
                else if (target.Contains('/'))
                    searchMethod = MethodByPath;
                else
                    searchMethod = MethodByName;
            }

            switch (searchMethod)
            {
                case MethodById:
                {
                    var go = ObjectIdCodec.ToObject(target) as GameObject;
                    if (go != null)
                        results.Add(go);
                    break;
                }
                case MethodByName:
                {
                    foreach (var go in EnumerateSearchPool(root, searchInactive))
                    {
                        if (go.name == target)
                            results.Add(go);
                    }
                    break;
                }
                case MethodByPath:
                {
                    target = target.TrimStart('/');
                    if (root != null)
                    {
                        AddPathMatches(root.transform, target, results);
                    }
                    else
                    {
                        foreach (var scene in EnumerateLoadedScenes())
                        {
                            foreach (var sceneRoot in scene.GetRootGameObjects())
                                AddRootedPathMatches(sceneRoot, target, results);
                        }
                        var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
                        if (prefabStage != null && prefabStage.prefabContentsRoot != null)
                        {
                            AddRootedPathMatches(prefabStage.prefabContentsRoot, target, results);
                            foreach (var stageRoot in prefabStage.scene.GetRootGameObjects())
                                AddRootedPathMatches(stageRoot, target, results);
                        }
                    }
                    break;
                }
                case MethodByTag:
                {
                    foreach (var go in EnumerateSearchPool(root, searchInactive))
                    {
                        try
                        {
                            if (go.CompareTag(target))
                                results.Add(go);
                        }
                        catch (UnityException)
                        {
                        }
                    }
                    break;
                }
                case MethodByLayer:
                {
                    int layerIndex;
                    if (!int.TryParse(target, out layerIndex))
                        layerIndex = LayerMask.NameToLayer(target);
                    if (layerIndex >= 0)
                    {
                        foreach (var go in EnumerateSearchPool(root, searchInactive))
                        {
                            if (go.layer == layerIndex)
                                results.Add(go);
                        }
                    }
                    break;
                }
                case MethodByComponent:
                {
                    var compType = TypeResolver.ResolveComponent(target);
                    if (compType == null)
                    {
                        var candidates = TypeResolver.AmbiguousCandidates(target);
                        if (candidates != null)
                            throw new AmbiguousTypeException(target, candidates);
                    }
                    else
                    {
                        foreach (var go in EnumerateSearchPool(root, searchInactive))
                        {
                            if (go.TryGetComponent(compType, out _))
                                results.Add(go);
                        }
                    }
                    break;
                }
                case MethodByIdOrNameOrPath:
                {
                    var byId = ObjectIdCodec.ToObject(target) as GameObject;
                    if (byId != null) { results.Add(byId); break; }
                    if (target.Contains('/'))
                    {
                        return FindObjects(target, MethodByPath, findAll, searchInactive, root);
                    }
                    return FindObjects(target, MethodByName, findAll, searchInactive, root);
                }
            }

            var distinct = results.Distinct().ToList();

            if (findAll && !searchInactive && root == null && searchMethod != MethodById && searchMethod != MethodByPath
                && PrefabStageUtility.GetCurrentPrefabStage() is { } stage)
                distinct.RemoveAll(go => !go.activeInHierarchy && stage.IsPartOfPrefabContents(go));

            if (!findAll && distinct.Count > 1)
            {
                var differ = distinct.Select(go => go.scene).Distinct().Count() > 1;
                throw new AmbiguousTargetException(target, distinct.Count,
                    distinct.Take(MaxCandidates)
                        .Select(go =>
                        {
                            var candidate = new Dictionary<string, object>
                            {
                                ["id"] = ObjectIdCodec.GetSerializableId(go),
                                ["path"] = GetGameObjectPath(go)
                            };
                            if (differ)
                                candidate["scene"] = DescribeScene(go.scene);
                            return (object)candidate;
                        })
                        .ToList());
            }

            return distinct;
        }

        private static string DescribeScene(Scene scene)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && scene == stage.scene)
                return "prefab stage " + stage.assetPath;
            return string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name;
        }

        private static void AddRootedPathMatches(GameObject top, string path, List<GameObject> results)
        {
            var slash = path.IndexOf('/');
            if (top.name != (slash < 0 ? path : path.Substring(0, slash)))
                return;

            if (slash < 0)
                results.Add(top);
            else
                AddPathMatches(top.transform, path.Substring(slash + 1), results);
        }

        private static void AddPathMatches(Transform from, string path, List<GameObject> results)
        {
            var level = new List<Transform> { from };
            foreach (var segment in path.Split('/'))
            {
                if (segment.Length == 0)
                    continue;

                var next = new List<Transform>();
                foreach (var parent in level)
                {
                    if (segment == "..")
                    {
                        if (parent.parent != null)
                            next.Add(parent.parent);
                        continue;
                    }

                    for (var i = 0; i < parent.childCount; i++)
                    {
                        var child = parent.GetChild(i);
                        if (child.name == segment)
                            next.Add(child);
                    }
                }
                level = next.Distinct().ToList();
            }
            results.AddRange(level.Select(t => t.gameObject));
        }

        private static IEnumerable<GameObject> EnumerateSearchPool(GameObject root, bool includeInactive)
        {
            if (root != null)
            {
                if (!includeInactive && !root.activeInHierarchy) yield break;
                foreach (var t in root.GetComponentsInChildren<Transform>(includeInactive))
                    yield return t.gameObject;
                yield break;
            }

            foreach (var scene in EnumerateLoadedScenes())
            {
                foreach (var sceneRoot in scene.GetRootGameObjects())
                {
                    if (!includeInactive && !sceneRoot.activeSelf) continue;
                    foreach (var t in sceneRoot.GetComponentsInChildren<Transform>(includeInactive))
                        yield return t.gameObject;
                }
            }

            var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
            if (prefabStage != null && prefabStage.prefabContentsRoot != null)
            {
                foreach (var t in prefabStage.prefabContentsRoot.GetComponentsInChildren<Transform>(true))
                    yield return t.gameObject;
            }
        }

        internal static IEnumerable<Scene> EnumerateLoadedScenes()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.IsValid() && scene.isLoaded)
                    yield return scene;
            }

            var dontDestroyOnLoad = DontDestroyOnLoadScene();
            if (dontDestroyOnLoad.IsValid() && dontDestroyOnLoad.isLoaded)
                yield return dontDestroyOnLoad;
        }

        private static Scene s_dontDestroyOnLoad;

        internal static Scene DontDestroyOnLoadScene()
        {
            if (!Application.isPlaying)
                return default;

            if (s_dontDestroyOnLoad.IsValid() && s_dontDestroyOnLoad.isLoaded)
                return s_dontDestroyOnLoad;

            var probe = new GameObject("KitWright.DontDestroyOnLoadProbe");
            UnityEngine.Object.DontDestroyOnLoad(probe);
            s_dontDestroyOnLoad = probe.scene;
            UnityEngine.Object.DestroyImmediate(probe);

            return s_dontDestroyOnLoad;
        }

        public const string NotFoundCode = "GAME_OBJECT_NOT_FOUND";

        private const int MaxCandidates = 5;
        private const int MaxEditDistance = 3;
        private const int MaxCandidateScan = 20000;

        public static object NotFound(string paramName, string value, string findMethod = null,
            string code = NotFoundCode)
        {
            var candidates = SuggestTargets(value);
            var idOccupant = DescribeIdOccupant(value);
            return Response.Error(code,
                NotFoundData(paramName, value, findMethod, candidates, idOccupant),
                NotFoundHint(value, candidates.Count, idOccupant));
        }

        public static string NotFoundText(string paramName, string value, string findMethod = null)
        {
            var candidates = SuggestTargets(value);
            var idOccupant = DescribeIdOccupant(value);
            return ToolResultFormatter.Error(NotFoundCode,
                NotFoundData(paramName, value, findMethod, candidates, idOccupant),
                NotFoundHint(value, candidates.Count, idOccupant));
        }

        private static Dictionary<string, object> NotFoundData(string paramName, string value,
            string findMethod, List<string> candidates, string idOccupant)
        {
            var data = new Dictionary<string, object>
            {
                [string.IsNullOrEmpty(paramName) ? "target" : paramName] = value
            };
            if (!string.IsNullOrEmpty(findMethod))
                data["find_method"] = findMethod;
            if (!string.IsNullOrEmpty(idOccupant))
                data["id_refers_to"] = idOccupant;
            if (candidates.Count > 0)
                data["candidates"] = candidates;
            return data;
        }

        private static string DescribeIdOccupant(string value)
        {
            var obj = ObjectIdCodec.ToObject(value);
            if (obj == null)
                return null;

            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            var path = go != null ? GetGameObjectPath(go) : null;
            return string.IsNullOrEmpty(path) || path == obj.name
                ? $"{obj.GetType().Name} '{obj.name}'"
                : $"{obj.GetType().Name} '{obj.name}' at {path}";
        }

        private static string NotFoundHint(string value, int candidateCount, string idOccupant)
        {
            if (!string.IsNullOrEmpty(idOccupant))
                return $"That id resolves to {idOccupant}, which is not the GameObject this call asked for. " +
                       "Instance ids are reassigned on every domain reload (script compile, entering play mode), " +
                       "so re-read get_hierarchy or find_game_objects for current ids.";

            if (ObjectIdCodec.LooksLikeId(value))
                return "Instance ids change on every domain reload (script compile, entering play mode). " +
                       "Re-read get_hierarchy or find_game_objects for current ids.";

            if (candidateCount > 0)
                return "Nothing matched exactly. 'candidates' lists existing objects with similar paths; " +
                       "name matching is case-sensitive.";

            return "No similar object exists either. Call get_hierarchy to see the scene, or " +
                   "find_game_objects with find_method=by_component/by_tag to search another way.";
        }

        internal static List<string> SuggestTargets(string query)
        {
            var suggestions = new List<string>();
            if (string.IsNullOrEmpty(query) || ObjectIdCodec.LooksLikeId(query))
                return suggestions;

            var matchPath = query.Contains('/');
            var scored = new List<KeyValuePair<int, string>>();
            var scanned = 0;

            foreach (var go in EnumerateSearchPool(null, true))
            {
                if (++scanned > MaxCandidateScan)
                    break;

                var path = matchPath ? GetGameObjectPath(go) : null;
                var score = ScoreCandidate(query, matchPath ? path : go.name);
                if (score >= 0)
                    scored.Add(new KeyValuePair<int, string>(score, path ?? GetGameObjectPath(go)));
            }

            return scored
                .OrderBy(pair => pair.Key)
                .Select(pair => pair.Value)
                .Distinct()
                .Take(MaxCandidates)
                .ToList();
        }

        private static int ScoreCandidate(string query, string subject)
        {
            if (string.IsNullOrEmpty(subject))
                return -1;
            if (string.Equals(query, subject, StringComparison.OrdinalIgnoreCase))
                return 0;
            if (subject.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
                query.StartsWith(subject, StringComparison.OrdinalIgnoreCase))
                return 1;
            if (subject.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                query.IndexOf(subject, StringComparison.OrdinalIgnoreCase) >= 0)
                return 2;
            if (Math.Abs(subject.Length - query.Length) > MaxEditDistance)
                return -1;

            var distance = EditDistance(query.ToLowerInvariant(), subject.ToLowerInvariant());
            return distance <= MaxEditDistance ? 2 + distance : -1;
        }

        internal static int EditDistance(string a, string b)
        {
            if (a == b) return 0;
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;

            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++)
                previous[j] = j;

            for (var i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var substitution = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), substitution);
                }
                Array.Copy(current, previous, current.Length);
            }
            return previous[b.Length];
        }

        public static Component FindComponentById(string instanceId)
        {
            return ObjectIdCodec.ToObject(instanceId) as Component;
        }

        public static string GetGameObjectPath(GameObject go)
        {
            if (go == null) return string.Empty;
            var t = go.transform;
            var parts = new List<string> { t.name };
            while (t.parent != null)
            {
                t = t.parent;
                parts.Add(t.name);
            }
            parts.Reverse();
            return string.Join("/", parts);
        }
    }
}
