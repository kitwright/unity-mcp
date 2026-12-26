// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using System.IO;
using KitWright.Editor.Tools.Builtins;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tools.Helpers
{
    // A refresh that meets an open scene, or a modified prefab stage, whose file changed on disk raises a modal
    // dialog that holds every call until a human answers it.
    [InitializeOnLoad]
    internal static class OpenFileSync
    {
        // SessionState: a domain reload must not forget what was read from disk.
        private const string Key = "KitWright.OpenFileStamp:";

        static OpenFileSync()
        {
            EditorSceneManager.sceneOpened += (scene, _) => Record(scene.path);
            EditorSceneManager.sceneSaved += scene => Record(scene.path);
            PrefabStage.prefabStageOpened += stage => Record(stage.assetPath);
            for (var i = 0; i < SceneManager.sceneCount; i++)
                Changed(SceneManager.GetSceneAt(i).path);
        }

        private static string Stamp(string path)
        {
            var file = new FileInfo(path);
            return file.LastWriteTimeUtc.Ticks + ":" + file.Length;
        }

        private static void Record(string path)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                SessionState.SetString(Key + path, Stamp(path));
        }

        // A file seen for the first time is taken as it is.
        internal static bool Changed(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;

            var known = SessionState.GetString(Key + path, "");
            if (known.Length == 0)
                Record(path);
            return known.Length > 0 && known != Stamp(path);
        }

        private static List<Scene> ChangedScenes()
        {
            var changed = new List<Scene>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && Changed(scene.path))
                    changed.Add(scene);
            }
            return changed;
        }

        private static string DirtyChangedStage()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            return stage != null && Changed(stage.assetPath) ? PrefabFunctions.DirtyStageRefusal() : null;
        }

        /// <summary>The refusal when a modified scene or prefab stage has a file that changed on disk, else null.</summary>
        internal static string Refusal(bool stageOnly = false)
        {
            var refusal = DirtyChangedStage();
            if (refusal != null || stageOnly)
                return refusal;

            var dirty = ChangedScenes().FindAll(s => s.isDirty).ConvertAll(s => s.path);
            return dirty.Count == 0 ? null : ChangedOnDiskError(dirty);
        }

        internal static string ChangedOnDiskError(List<string> scenes) =>
            ToolResultFormatter.Error("SCENE_CHANGED_ON_DISK", new { scenes }, "Nothing was done: the file changed outside Unity and " +
                "the open scene has unsaved changes. " + (SceneManager.sceneCount == 1
                    ? "To keep the editor's version over the file: save_scene. To take the file's and drop the editor's changes: " +
                      "open_scene with discard_unsaved=true."
                    // save_scene reaches only the active scene, and open_scene would drop every scene's changes.
                    : "For each scene listed: set_active_scene, then save_scene, keeps the editor's version over the file; close_scene " +
                      "with discard_unsaved=true, then open_scene with additive=true, takes the file's."));

        /// <summary>True when a full refresh could raise the dialog.</summary>
        internal static bool Blocked() => ChangedScenes().Count > 0 || DirtyChangedStage() != null;

        /// <summary>Call before a refresh. Takes the clean changed scenes from disk again, listing them in
        /// <paramref name="reloaded"/>; returns the refusal when a modified one stands in the way, else null.</summary>
        internal static string Sync(out string[] reloaded)
        {
            reloaded = null;
            if (EditorApplication.isPlaying)
                return null;

            var refusal = Refusal();
            if (refusal != null)
                return refusal;

            var changed = ChangedScenes();
            if (changed.Count == 0)
                return null;

            // Opening a scene leaves Prefab Mode, which asks about unsaved edits in a dialog of its own.
            refusal = PrefabFunctions.DirtyStageRefusal();
            if (refusal != null)
                return refusal;

            var paths = changed.ConvertAll(s => s.path);
            // Imported first: a scene reopened before the refresh sees its file change is still asked about.
            paths.ForEach(p => AssetDatabase.ImportAsset(p));
            paths.ForEach(Reload);
            reloaded = paths.ToArray();
            return null;
        }

        private static void Reload(string path)
        {
            var loaded = 0;
            var index = 0;
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isLoaded) loaded++;
                if (s.path == path) index = i;
            }

            if (SceneManager.sceneCount == 1)
                EditorSceneManager.OpenScene(path);
            // The last loaded scene cannot be closed; the others here are unloaded, so nothing of theirs is lost.
            else if (loaded == 1)
                EditorSceneManager.RestoreSceneManagerSetup(EditorSceneManager.GetSceneManagerSetup());
            else
            {
                var scene = SceneManager.GetSceneByPath(path);
                var wasActive = scene == SceneManager.GetActiveScene();
                var next = index + 1 < SceneManager.sceneCount ? SceneManager.GetSceneAt(index + 1) : default;
                EditorSceneManager.CloseScene(scene, true);
                var added = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                if (next.IsValid())
                    EditorSceneManager.MoveSceneBefore(added, next);
                if (wasActive)
                    SceneManager.SetActiveScene(added);
            }
        }

        // SaveAsPrefabAsset raises no stage event, and the file it wrote is not an outside change.
        private sealed class StageImports : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(
                string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
            {
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                if (stage != null && System.Array.IndexOf(importedAssets, stage.assetPath) >= 0)
                    Record(stage.assetPath);
            }
        }
    }
}
