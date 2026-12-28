// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.MCP.Server;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Scene")]
    internal static class SceneFunctions
    {
        [Description("Save the current scene. A scene that has never been saved needs an explicit path, " +
                     "otherwise Unity would open a file picker.")]
        public static string SaveScene(
            [ToolParam("Where to save (e.g. 'Assets/Scenes/Main.unity'). Only for a scene that has no path yet; a different path for an already-saved scene is refused.", Required = false)] string path = null)
        {
            var scene = EditorSceneManager.GetActiveScene();

            var tooLong = AssetFunctions.LongNameError(path);
            if (tooLong != null)
                return tooLong;

            if (string.IsNullOrEmpty(path) && string.IsNullOrEmpty(scene.path))
                return ToolResultFormatter.Error("SCENE_HAS_NO_PATH", new
                {
                    scene = scene.name,
                    hint = "This scene was never saved. Pass path (e.g. 'Assets/Scenes/Main.unity')."
                });

            // SaveScene(scene, otherPath) is Save As, not a copy: it repoints the open scene at a
            // new asset with a new GUID and leaves the original holding the pre-edit content, while
            // every SceneAsset reference and the build list still names the original.
            if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(scene.path) &&
                !string.Equals(path, scene.path, StringComparison.OrdinalIgnoreCase))
                return ToolResultFormatter.Error("SCENE_ALREADY_HAS_PATH", new
                {
                    scene = scene.name,
                    scene_path = scene.path,
                    requested = path,
                    hint = "Call save_scene with no path to save it where it already lives."
                });

            if (string.IsNullOrEmpty(path))
                path = scene.path;
            else if (string.IsNullOrEmpty(scene.path) && System.IO.File.Exists(PathSafety.ResolveProjectPath(path)))
                return ToolResultFormatter.Error("SCENE_EXISTS", new { path },
                    "save_scene never overwrites another asset. Pass another path, or delete that asset first (delete_asset).");

            return EditorSceneManager.SaveScene(scene, path)
                ? $"Saved scene '{scene.name}' to {path}"
                : ToolResultFormatter.Error("SCENE_SAVE_FAILED", new { scene = scene.name, path });
        }

        internal const string DiscardedWithPlayMode =
            "Play Mode is active, so this change is discarded when it ends (saving the scene now does not keep it).";

        // Clearing the flag is what stops Unity raising its own save prompt. The API is internal.
        internal static readonly MethodInfo ClearSceneDirtiness = typeof(EditorSceneManager)
            .GetMethod("ClearSceneDirtiness", BindingFlags.Static | BindingFlags.NonPublic);

        private static string DiscardUnavailableError()
        {
            return ToolResultFormatter.Error("DISCARD_UNAVAILABLE", new
            {
                hint = "This Unity version does not expose EditorSceneManager.ClearSceneDirtiness, so discarding " +
                       "would leave Unity to raise its own save dialog and block the editor. Use save_first=true instead."
            });
        }

        private const string PathlessSceneHint =
            "A scene that has never been saved has no path, so Unity would raise its save file picker - " +
            "a modal that blocks the editor loop. Save it by hand in Unity, or pass discard_unsaved=true.";

        // A scene with a path failed to write, so offering to discard would lose what can still be saved.
        internal static string SaveFailedHint(bool hasPath) => hasPath
            ? "Unity could not write the file (read-only or locked?); see get_console_logs. Nothing was discarded."
            : PathlessSceneHint;

        private const string DirtySceneHint =
            "Pass discard_unsaved=true to drop the changes, or save_first=true to save them.";

        // Never call SaveCurrentModifiedScenesIfUserWantsTo: its modal dialog blocks the editor
        // main loop, which stalls the MCP request pump until a human clicks a button.
        internal static string UnsavedChangesError(bool discardUnsaved, bool saveFirst, bool stageOnly = false)
        {
            // Saving is only the default here, and would write over what a git pull has just brought.
            var changedOnDisk = saveFirst && !discardUnsaved ? OpenFileSync.Refusal(stageOnly) : null;
            if (changedOnDisk != null)
                return changedOnDisk;

            var failed = new List<string>();
            var writeFailed = false;
            var stageFileGone = false;

            // Not one of the loaded scenes, and Unity asks about it in a dialog of its own, additive opens included.
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.scene.isDirty)
            {
                if (discardUnsaved)
                {
                    stage.ClearDirtiness();
                    StageUtility.GoToMainStage();
                }
                // Saving a deleted prefab would bring it back under a new GUID.
                else if (saveFirst && System.IO.File.Exists(stage.assetPath) && PrefabFunctions.SaveStage(stage) != null)
                    stage.ClearDirtiness();
                else
                {
                    failed.Add(stage.assetPath);
                    writeFailed = true;
                    stageFileGone = !System.IO.File.Exists(stage.assetPath);
                }
            }

            for (int i = 0; !stageOnly && i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (!s.isDirty)
                    continue;

                // Asked for explicitly, so it beats the save-by-default.
                if (discardUnsaved)
                {
                    if (ClearSceneDirtiness == null)
                        return DiscardUnavailableError();
                    ClearSceneDirtiness.Invoke(null, new object[] { s });
                }
                else if (!saveFirst || string.IsNullOrEmpty(s.path) || !EditorSceneManager.SaveScene(s))
                {
                    failed.Add(DisplayName(s));
                    writeFailed |= !string.IsNullOrEmpty(s.path);
                }
            }

            if (failed.Count == 0)
                return null;

            return ToolResultFormatter.Error(saveFirst ? "SCENE_SAVE_FAILED" : "SCENE_HAS_UNSAVED_CHANGES", new
            {
                scenes = failed.ToArray(),
                // Only when it is the one failure: discard_unsaved drops the scenes' changes as well.
                hint = stageFileGone && failed.Count == 1 ? "The open prefab's file is gone, so it cannot be saved. Pass discard_unsaved=true to drop its edits."
                    : saveFirst ? SaveFailedHint(writeFailed) : DirtySceneHint
            });
        }

        private static string DisplayName(Scene s) => string.IsNullOrEmpty(s.path) ? s.name : s.path;

        [Description("Open a scene in Edit Mode. Modified scenes are saved first by default.")]
        public static string OpenScene(
            [ToolParam("Scene asset path, e.g. 'Assets/Scenes/Main.unity'")] string path,
            [ToolParam("Drop unsaved changes instead; overrides save_first. Default false.", Required = false)] bool discard_unsaved = false,
            [ToolParam("Default true; false fails on unsaved changes. A never-saved scene fails either way.", Required = false)] bool save_first = true,
            [ToolParam("Keep the open scenes loaded, unsaved changes and all; only unsaved Prefab Mode edits are still saved or " +
                       "dropped. set_active_scene (extended profile) activates it. Default false.", Required = false)] bool additive = false)
        {
            if (!System.IO.File.Exists(path))
                return ToolResultFormatter.Error("SCENE_FILE_NOT_FOUND", new { path });

            // Both make OpenScene throw, which is too late: the open scenes have lost their unsaved changes by then.
            if (!path.EndsWith(".unity", System.StringComparison.OrdinalIgnoreCase))
                return ToolResultFormatter.Error("NOT_A_SCENE", new { path }, "open_scene takes a .unity file.");
            if (EditorApplication.isPlaying)
                return ToolResultFormatter.Error("EDIT_MODE_REQUIRED", new { path }, "Call exit_play_mode first.");

            var blocked = UnsavedChangesError(discard_unsaved, save_first, stageOnly: additive);
            if (blocked != null)
                return blocked;

            // Unimported, the next refresh would still ask about the scene that was just read from disk.
            if (OpenFileSync.Changed(path) && !(additive && SceneManager.GetSceneByPath(path).isLoaded))
                AssetDatabase.ImportAsset(path);

            if (additive)
            {
                var added = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                return $"Loaded scene additively: {added.name} ({SceneManager.sceneCount} scene(s) open)";
            }

            EditorSceneManager.OpenScene(path);
            return $"Opened scene: {path}";
        }

        [Description("Set which open scene is the active scene (new objects go here; lighting/nav settings follow it). The scene must already be open. Identify by name or path.")]
        public static string SetActiveScene(
            [ToolParam("Open scene name or path")] string scene)
        {
            var error = FindOpenScene(scene, out var s);
            if (error != null)
                return error;
            if (!s.isLoaded)
                return ToolResultFormatter.Error("SCENE_NOT_LOADED", new { scene });
            SceneManager.SetActiveScene(s);
            return $"Active scene: {s.name}";
        }

        // A path is exact; a name only counts when one open scene has it.
        private static string FindOpenScene(string scene, out Scene found)
        {
            found = default;
            var named = new System.Collections.Generic.List<Scene>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.path == scene)
                {
                    found = s;
                    return null;
                }
                if (s.name == scene)
                    named.Add(s);
            }

            if (named.Count == 0)
                return ToolResultFormatter.Error("SCENE_NOT_OPEN", new { scene, hint = "Open it first (open_scene with additive=true)." });
            if (named.Count > 1)
                return ToolResultFormatter.Error("AMBIGUOUS_SCENE", new { scene, paths = named.ConvertAll(DisplayName) },
                    "Several open scenes have this name; pass the path.");

            found = named[0];
            return null;
        }

        [Description("Close/unload an open scene (used in multi-scene editing). Cannot close the only open scene. Identify by name or path; optionally remove it from the Hierarchy entirely. A modified scene is saved first by default; pass discard_unsaved to drop it instead, or save_first=false to fail rather than write.")]
        public static string CloseScene(
            [ToolParam("Open scene name or path")] string scene,
            [ToolParam("Remove the scene from the Hierarchy (true) or just unload it (false)", Required = false)] bool remove = true,
            [ToolParam("Drop unsaved changes in that scene. Takes precedence over save_first.", Required = false)] bool discard_unsaved = false,
            [ToolParam("Save that scene before closing (default). A scene never saved to disk still fails, because saving it needs a modal file picker.", Required = false)] bool save_first = true)
        {
            if (SceneManager.sceneCount <= 1)
                return ToolResultFormatter.Error("CANNOT_CLOSE_LAST_SCENE", new { hint = "At least one scene must stay open." });

            var error = FindOpenScene(scene, out var s);
            if (error != null)
                return error;

            if (s.isDirty && discard_unsaved)
            {
                if (ClearSceneDirtiness == null)
                    return DiscardUnavailableError();
                ClearSceneDirtiness.Invoke(null, new object[] { s });
            }
            else if (s.isDirty && save_first && OpenFileSync.Changed(s.path))
                return OpenFileSync.ChangedOnDiskError(new List<string> { s.path });
            else if (s.isDirty && (!save_first || string.IsNullOrEmpty(s.path) || !EditorSceneManager.SaveScene(s)))
                return ToolResultFormatter.Error(save_first ? "SCENE_SAVE_FAILED" : "SCENE_HAS_UNSAVED_CHANGES", new
                {
                    scene = DisplayName(s),
                    hint = save_first ? SaveFailedHint(!string.IsNullOrEmpty(s.path)) : DirtySceneHint
                });

            EditorSceneManager.CloseScene(s, remove);
            return $"Closed scene: {scene}";
        }

        // Spelled out: Path.GetInvalidFileNameChars holds little more than '/' outside Windows.
        private static readonly char[] NotInASceneName = { '<', '>', ':', '"', '|', '?', '*' };

        // A name may add folders. A package is asked of Unity: a file: one is served from outside Packages/.
        internal static bool CanSaveSceneAt(string name, string fullPath, string resolved) =>
            name != null && name.IndexOfAny(NotInASceneName) < 0 &&
            !string.IsNullOrWhiteSpace(System.IO.Path.GetFileName(name)) &&
            (fullPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                ? MaterialFunctions.IsWritablePackageAsset(fullPath)
                : PathSafety.IsInsideDirectory(resolved, System.IO.Path.Combine(ApplicationPaths.ProjectRoot, "Assets")));

        [Description("Create a new scene and save it. template 'default' adds a Main Camera and a Directional Light, 'empty' adds nothing. " +
                     "Modified scenes are saved first by default; pass discard_unsaved to drop them instead, or save_first=false to fail rather than write. " +
                     "additive opens it next to the open scenes and leaves them as they are; only unsaved Prefab Mode edits are still saved or dropped.")]
        public static string CreateNewScene(
            [ToolParam("Name for the new scene")] string name,
            [ToolParam("Path to save (e.g. 'Assets/Scenes/')", Required = false)] string save_path = "Assets/Scenes/",
            [ToolParam("Drop unsaved changes in the currently open scenes. Takes precedence over save_first.", Required = false)] bool discard_unsaved = false,
            [ToolParam("Save modified open scenes before switching (default). A scene never saved to disk still fails, because saving it needs a modal file picker.", Required = false)] bool save_first = true,
            [ToolParam("Open it next to the open scenes instead of replacing them. Default false.", Required = false)] bool additive = false,
            [ToolParam("'default' (Main Camera + Directional Light, the default) or 'empty'", Required = false)] string template = "default")
        {
            var seeded = string.IsNullOrEmpty(template) || string.Equals(template, "default", StringComparison.OrdinalIgnoreCase);
            if (!seeded && !string.Equals(template, "empty", StringComparison.OrdinalIgnoreCase))
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "template", provided = template, expected = "default or empty" });

            var asFolder = AssetFunctions.FileAsFolderError(save_path, ".unity");
            if (asFolder != null)
                return asFolder;

            var fullPath = System.IO.Path.Combine(save_path, name + ".unity").Replace('\\', '/');
            var resolved = PathSafety.ResolveProjectPath(fullPath);
            var tooLong = AssetFunctions.LongNameError(fullPath);
            if (tooLong != null)
                return tooLong;

            // Saving over an existing scene asset keeps its GUID, so the build list and every
            // SceneAsset reference would silently resolve to the new empty scene. Refuse before
            // NewScene runs, so a refusal leaves the open scene alone.
            if (System.IO.File.Exists(fullPath))
                return ToolResultFormatter.Error("SCENE_EXISTS", new { path = fullPath },
                    "create_new_scene never overwrites. Open it with open_scene, or pick another name.");
            if (EditorApplication.isPlaying)
                return ToolResultFormatter.Error("EDIT_MODE_REQUIRED", new { path = fullPath }, "Call exit_play_mode first.");

            // NewScene replaces the open scene, so a SaveScene that is bound to fail must be caught here.
            if (!CanSaveSceneAt(name, fullPath, resolved))
                return ToolResultFormatter.Error("INVALID_PATH", new { path = fullPath },
                    "The scene goes under Assets/ or an editable package, and its name may not hold < > : \" | ? *");

            var folder = System.IO.Path.GetDirectoryName(fullPath)?.Replace('\\', '/');
            // Before the unsaved check, which may already have dropped changes.
            var blocked = AssetFunctions.FileInTheWayError(folder)
                ?? UnsavedChangesError(discard_unsaved, save_first, stageOnly: additive);
            if (blocked != null)
                return blocked;

            if (!string.IsNullOrEmpty(folder) && !AssetDatabase.IsValidFolder(folder))
                AssetFunctions.CreateFolderRecursive(folder);

            var scene = EditorSceneManager.NewScene(seeded ? NewSceneSetup.DefaultGameObjects : NewSceneSetup.EmptyScene,
                additive ? NewSceneMode.Additive : NewSceneMode.Single);

            return EditorSceneManager.SaveScene(scene, fullPath)
                ? $"Created and saved new scene: {fullPath}"
                : ToolResultFormatter.Error("SCENE_SAVE_FAILED", new { path = fullPath });
        }

        [Description("Get information about every loaded scene (the active scene plus any additively loaded ones), " +
                     "including path, dirty state, and a shallow root-object hierarchy per scene.")]
        [ReadOnlyTool]
        [ReplaySafeTool]
        public static string GetSceneInfo()
        {
            var activeScene = EditorSceneManager.GetActiveScene();
            var sb = new System.Text.StringBuilder();
            var left = SceneInfoChildBudget;
            var omitted = 0;

            var dontDestroyOnLoad = ObjectsHelper.DontDestroyOnLoadScene();
            foreach (var scene in ObjectsHelper.EnumerateLoadedScenes())
            {
                var rootObjects = scene.GetRootGameObjects();
                sb.AppendLine(scene == activeScene ? $"Scene: {scene.name} (active)"
                    : scene == dontDestroyOnLoad ? $"Scene: {scene.name} (Play Mode only)"
                    : $"Scene: {scene.name} (additive)");
                sb.AppendLine($"Path: {scene.path}");
                sb.AppendLine($"Is Dirty: {scene.isDirty}");
                sb.AppendLine($"Root Objects ({rootObjects.Length}):");

                foreach (var go in rootObjects)
                {
                    AppendHierarchy(sb, go.transform, 1, 3, ref left, ref omitted);
                }
            }

            if (omitted > 0)
                sb.AppendLine($"{omitted} more objects not listed; use get_hierarchy.");

            return sb.ToString();
        }

        [Description("Enter play mode in the editor. Entry is asynchronous: the reply means it was requested, so read " +
                     "get_editor_state (isPlaying) before relying on it. Refused while the scripts have compile errors, " +
                     "and while an exit from play mode is still in flight.")]
        [ToolProvider("PlayMode")]
        public static async Task<string> EnterPlayMode()
        {
            // The patch engine compiles edits itself, so Unity's flag never learns that one is broken.
            var stale = !EditorApplication.isPlayingOrWillChangePlaymode && Interop.KitWrightEngine.IsEnabled
                ? await CompilationFunctions.WaitForPatchBeforeSnippetAsync(scanForNewScripts: true)
                : null;

            // The flag describes the last finished compile, so it means nothing while a newer one runs.
            var compileFailed = EditorUtility.scriptCompilationFailed && !CompilationService.IsActuallyCompiling;
            var reply = EnterPlayModeReply(
                EditorApplication.isPlaying, EditorApplication.isPlayingOrWillChangePlaymode, compileFailed);
            if (reply != null)
                return reply;

            var refusal = EngineRefusal(stale, "enter_play_mode");
            if (refusal != null)
                return refusal;

            EditorApplication.isPlaying = true;
            return "Entering play mode (requested, not yet playing: poll get_editor_state until isPlaying is true)." +
                   (stale == null ? "" : " The last script edits may not be in the running code; request_recompile with exit_play_mode=true compiles them.");
        }

        [Description("Exit play mode in the editor. Refused while an entry into play mode is still in flight.")]
        [ToolProvider("PlayMode")]
        public static string ExitPlayMode()
        {
            var reply = ExitPlayModeReply(EditorApplication.isPlaying, EditorApplication.isPlayingOrWillChangePlaymode);
            if (reply != null)
                return reply;

            EditorApplication.isPlaying = false;
            return "Exiting play mode";
        }

        // isPlaying flips only at the end of the editor tick, so a request made earlier in the same
        // tick (batch_execute runs its commands back to back) is invisible to it. isPlayingOrWillChangePlaymode
        // already says "entering" but, measured, goes false the moment an exit is requested, so
        // (isPlaying, willChange) = (true, false) is an exit in flight and (false, true) an entry in flight.
        // Null means the request should go ahead.
        internal static string EnterPlayModeReply(bool isPlaying, bool isPlayingOrWillChange, bool scriptCompilationFailed)
        {
            if (isPlaying)
                return isPlayingOrWillChange ? "Already in play mode" : PlayModeTransitionPending("exiting", "enter_play_mode");
            if (isPlayingOrWillChange)
                return "Already entering play mode";
            return scriptCompilationFailed ? CompileErrorsBlockPlayMode() : null;
        }

        internal static string EngineRefusal(string stale, string tool) =>
            stale == null || !stale.StartsWith(CompilationFunctions.DoesNotCompile, StringComparison.Ordinal)
                ? null
                : ToolResultFormatter.Error("COMPILATION_FAILED", new { issues = stale.Substring(stale.IndexOf(": ", StringComparison.Ordinal) + 2) },
                    $"Fix them, then call {tool} again.");

        internal static string ExitPlayModeReply(bool isPlaying, bool isPlayingOrWillChange)
        {
            if (!isPlaying)
                return isPlayingOrWillChange ? PlayModeTransitionPending("entering", "exit_play_mode") : "Not in play mode";
            return isPlayingOrWillChange ? null : "Already exiting play mode";
        }

        private static string PlayModeTransitionPending(string pending, string tool)
        {
            return ToolResultFormatter.Error("PLAY_MODE_TRANSITION_PENDING", new { pending },
                $"Play Mode is still {pending}. Poll get_editor_state until the transition ends, then call {tool} again.");
        }

        private static string CompileErrorsBlockPlayMode()
        {
            var issues = CompilationService.Instance?.GetCompilationErrors(10);
            if (string.IsNullOrEmpty(issues) || issues.StartsWith("No compilation errors", StringComparison.Ordinal))
                issues = "Unity reports a failed script compilation, but its error list is empty in this session. Read the console errors.";

            return ToolResultFormatter.Error("COMPILATION_FAILED", new { issues },
                "Unity does not enter Play Mode while scripts have compile errors. Fix them" +
                (MCPToolExportPolicy.IsToolExposed("request_recompile") ? ", then call request_recompile." : "."));
        }

        [Description("Pause or resume play mode. Requires being in play mode. Use step_frame to advance one frame while paused.")]
        [ToolProvider("PlayMode")]
        public static string SetPaused(
            [ToolParam("true to pause, false to resume")] bool paused)
        {
            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.Error("PLAY_MODE_REQUIRED", new { hint = "Enter play mode first." });

            EditorApplication.isPaused = paused;
            return paused ? "Paused play mode" : "Resumed play mode";
        }

        private const int MaxStepFrames = 100;

        [Description("Advance play mode frame by frame (one by default). Auto-pauses if running. Requires being in play mode. Useful for frame-by-frame debugging.")]
        [ToolProvider("PlayMode")]
        public static async Task<string> StepFrame(
            [ToolParam("1 (default) to 100, one per editor update.", Required = false)] int frames = 1)
        {
            if (frames < 1 || frames > MaxStepFrames)
                return ToolResultFormatter.Error("INVALID_PARAM",
                    new { param = "frames", provided = frames, expected = $"1 to {MaxStepFrames}" });

            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.Error("PLAY_MODE_REQUIRED", new { hint = "Enter play mode first." });

            var cancellation = RequestCancellation.EntryToken;
            EditorApplication.isPaused = true;
            var stepped = await StepFrames(frames,
                () => EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode,
                EditorApplication.Step, cancellation);
            if (stepped < frames)
                return ToolResultFormatter.Error("STEP_INTERRUPTED", new { stepped, frames },
                    "Play Mode ended or the call was cancelled.");
            return frames == 1 ? "Stepped one frame" : $"Stepped {frames} frames";
        }

        // The first step is taken at once; each further one waits for an editor update, or they would merge into one.
        internal static Task<int> StepFrames(int frames, Func<bool> playing, Action step,
            System.Threading.CancellationToken cancellation)
        {
            var done = new TaskCompletionSource<int>();
            var stepped = 0;

            void Tick()
            {
                if (stepped < frames && playing() && !cancellation.IsCancellationRequested)
                {
                    step();
                    if (++stepped < frames) return;
                }

                EditorApplication.update -= Tick;
                done.TrySetResult(stepped);
            }

            EditorApplication.update += Tick;
            Tick();
            return done.Task;
        }

        [Description("Set the game time scale. Use 0 to pause, 1 for normal speed, " +
                     "2 for double speed, etc. Useful for testing or slow-motion debugging. Requires being in play mode: " +
                     "outside it Time.timeScale is the project's TimeManager setting, which this tool does not change.")]
        [ToolProvider("PlayMode")]
        public static string SetTimeScale(
            [ToolParam("Time scale value (0=paused, 1=normal, 2=double speed, etc.)")] float scale)
        {
            if (float.IsNaN(scale) || scale < 0f)
                return ToolResultFormatter.Error("INVALID_TIME_SCALE", new { scale = float.IsNaN(scale) ? "NaN" : (object)scale, min = 0f });
            if (scale > 100f)
                return ToolResultFormatter.Error("INVALID_TIME_SCALE", new { scale, max = 100f });

            if (!EditorApplication.isPlaying)
                return ToolResultFormatter.Error("PLAY_MODE_REQUIRED", new
                {
                    hint = "Enter play mode first. In Edit Mode Time.timeScale is the project's TimeManager value, " +
                           "so writing it would change the project setting the next Play Mode starts with."
                });

            float previousScale = UnityEngine.Time.timeScale;
            UnityEngine.Time.timeScale = scale;
            return FormattableString.Invariant($"Time.timeScale changed from {previousScale:F2} to {scale:F2}");
        }

        // Children only: a root that ran out of budget would vanish from the overview.
        private const int SceneInfoChildBudget = 500;

        private static void AppendHierarchy(System.Text.StringBuilder sb, Transform t, int depth, int maxDepth,
            ref int left, ref int omitted)
        {
            if (depth > maxDepth) return;
            if (depth > 1)
            {
                if (left == 0)
                {
                    omitted++;
                    for (int i = 0; i < t.childCount; i++)
                        AppendHierarchy(sb, t.GetChild(i), depth + 1, maxDepth, ref left, ref omitted);
                    return;
                }
                left--;
            }
            var indent = new string(' ', depth * 2);
            var components = t.GetComponents<Component>();
            var compNames = new System.Collections.Generic.List<string>();
            foreach (var c in components)
            {
                if (c != null && !(c is Transform))
                    compNames.Add(c.GetType().Name);
            }
            var compStr = compNames.Count > 0 ? $" [{string.Join(", ", compNames)}]" : "";
            var hidden = depth == maxDepth && t.childCount > 0 ? $" ({t.childCount} children)" : "";
            sb.AppendLine($"{indent}- {t.name}{compStr}{hidden}");

            for (int i = 0; i < t.childCount; i++)
            {
                AppendHierarchy(sb, t.GetChild(i), depth + 1, maxDepth, ref left, ref omitted);
            }
        }
    }
}
