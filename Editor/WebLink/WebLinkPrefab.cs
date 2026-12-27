// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using KitWright.Editor.Services;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace KitWright.Editor.WebLink
{
    internal sealed class WebLinkException : Exception
    {
        public readonly int Status;
        public readonly string Code;

        public WebLinkException(int status, string code, string message = "") : base(message)
        {
            Status = status;
            Code = code;
        }
    }

    /// <summary>
    /// One prefab and its pictures as the page sent them. Parse refuses anything else before a byte
    /// reaches the disk, and Import writes only into Assets/SpriteLens/&lt;name&gt;.
    /// </summary>
    internal sealed class WebLinkPrefab
    {
        internal const string Root = "Assets/SpriteLens";
        private const int MaxNameLength = 100;
        private const int MaxFiles = 500;

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private static readonly Regex Reserved = new Regex(
            @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // A key at the start of a line picks the importer: any other than these could run another one.
        private static readonly Regex MetaTopLine = new Regex(
            @"^(fileFormatVersion: 2|guid: [0-9a-f]{32}|TextureImporter:)$", RegexOptions.CultureInvariant);

        private string _name;
        private bool _replace;
        private Dictionary<string, byte[]> _files;

        internal static bool IsSafeName(string name)
        {
            return !string.IsNullOrEmpty(name) && name.Length <= MaxNameLength &&
                   name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0 &&
                   !name.Any(char.IsControl) &&
                   // Unity skips a name that starts with a dot or ends with a tilde; Windows drops a dot or space at the end.
                   name[0] != '.' && name[0] != ' ' &&
                   name[name.Length - 1] != '.' && name[name.Length - 1] != ' ' && name[name.Length - 1] != '~' &&
                   !Reserved.IsMatch(name);
        }

        internal static string FreeName(string name)
        {
            var free = name;
            for (var n = 2; Taken(free); n++)
                free = $"{name} {n}";
            return free;
        }

        private static bool Taken(string name)
        {
            var path = Resolve($"{Root}/{name}");
            return Directory.Exists(path) || File.Exists(path);
        }

        internal static WebLinkPrefab Parse(byte[] body)
        {
            Payload payload;
            try
            {
                payload = JsonUtility.FromJson<Payload>(Encoding.UTF8.GetString(body));
            }
            catch (ArgumentException)
            {
                throw new WebLinkException(400, "json");
            }

            if (payload?.files == null)
                throw new WebLinkException(400, "json");
            if (!IsSafeName(payload.name))
                throw new WebLinkException(400, "name");
            if (payload.files.Length > MaxFiles)
                throw new WebLinkException(413, "size");

            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in payload.files)
            {
                if (file == null || !IsSafeName(file.name) || files.ContainsKey(file.name))
                    throw new WebLinkException(400, "file", file?.name);
                try
                {
                    files.Add(file.name, Convert.FromBase64String(file.base64 ?? string.Empty));
                }
                catch (FormatException)
                {
                    throw new WebLinkException(400, "file", file.name);
                }
            }

            var prefab = payload.name + ".prefab";
            if (!files.ContainsKey(prefab))
                throw new WebLinkException(400, "file", prefab);
            foreach (var file in files)
            {
                if (!IsExpected(file.Key, file.Value, prefab, files))
                    throw new WebLinkException(400, "file", file.Key);
            }

            return new WebLinkPrefab { _name = payload.name, _replace = payload.replace, _files = files };
        }

        private static bool IsExpected(string name, byte[] bytes, string prefab, Dictionary<string, byte[]> files)
        {
            if (name == prefab)
                return Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 5)) == "%YAML";
            if (name.EndsWith(".png", StringComparison.Ordinal))
                return bytes.Take(PngSignature.Length).SequenceEqual(PngSignature);
            return name.EndsWith(".png.meta", StringComparison.Ordinal) &&
                   files.ContainsKey(name.Substring(0, name.Length - ".meta".Length)) &&
                   IsPictureMeta(Encoding.UTF8.GetString(bytes));
        }

        private static bool IsPictureMeta(string meta)
        {
            // YAML also breaks lines at a lone CR and a few Unicode characters, which would hide a key from this check.
            if (meta.Any(c => c != '\n' && (c < ' ' || c > '~')))
                return false;

            var top = meta.Split('\n').Where(line => line.Length > 0 && line[0] != ' ').ToArray();
            return top.Length == 3 && top.Distinct().Count() == 3 && top.All(line => MetaTopLine.IsMatch(line)) && GuidOf(meta) != null;
        }

        private static string GuidOf(string meta)
        {
            var match = Regex.Match(meta, @"^guid: ([0-9a-f]{32})$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// Editor thread only. Returns the JSON answer, or throws a WebLinkException having written nothing.
        internal string Import()
        {
            if (CompilationService.IsActuallyCompiling || EditorApplication.isUpdating)
                throw new WebLinkException(503, "busy");

            var folder = $"{Root}/{_name}";
            var prefabPath = $"{folder}/{_name}.prefab";
            if (!_replace && Taken(_name))
                throw new WebLinkException(409, "exists");

            // Importing over unsaved edits opens a dialog that holds the whole Editor until it is clicked.
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.scene.isDirty && string.Equals(stage.assetPath, prefabPath, StringComparison.OrdinalIgnoreCase))
                throw new WebLinkException(409, "unsaved");

            var targets = _files.ToDictionary(file => file.Key, file => Resolve($"{folder}/{file.Key}"));
            foreach (var file in _files.Where(file => file.Key.EndsWith(".meta", StringComparison.Ordinal)))
                RefuseTakenGuid(GuidOf(Encoding.UTF8.GetString(file.Value)), targets[file.Key]);

            try
            {
                Directory.CreateDirectory(Resolve(folder));
                foreach (var file in _files)
                {
                    // A .meta already there may hold import settings changed in Unity since.
                    if (!file.Key.EndsWith(".meta", StringComparison.Ordinal) || !File.Exists(targets[file.Key]))
                        File.WriteAllBytes(targets[file.Key], file.Value);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new WebLinkException(500, "write", ex.Message);
            }

            AssetDatabase.ImportAsset(Root);
            AssetDatabase.ImportAsset(folder);
            // The pictures first: the prefab points at their sprites.
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (var name in _files.Keys.Where(name => name.EndsWith(".png", StringComparison.Ordinal)))
                    AssetDatabase.ImportAsset($"{folder}/{name}");
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }

            AssetDatabase.ImportAsset(prefabPath);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (prefab == null)
                throw new WebLinkException(500, "import");

            EditorGUIUtility.PingObject(prefab);
            return JsonUtility.ToJson(new Made
            {
                path = prefabPath,
                missingScripts = prefab.GetComponentsInChildren<Transform>(true)
                    .Sum(part => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(part.gameObject))
            });
        }

        // Two assets with one guid: Unity would give the new picture another, and the prefab would show the old one.
        private static void RefuseTakenGuid(string guid, string metaTarget)
        {
            var owner = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(owner) || !File.Exists(Path.Combine(ApplicationPaths.ProjectRoot, owner)))
                return;
            if (!string.Equals(Path.GetFullPath(Path.Combine(ApplicationPaths.ProjectRoot, owner + ".meta")), metaTarget, StringComparison.OrdinalIgnoreCase))
                throw new WebLinkException(409, "moved", owner);
        }

        private static string Resolve(string assetPath)
        {
            try
            {
                return PathSafety.ResolveAssetPath(assetPath);
            }
            catch (PathOutsideProjectException ex)
            {
                throw new WebLinkException(400, "path", ex.Message);
            }
        }

#pragma warning disable 0649 // Filled by JsonUtility.
        [Serializable]
        private sealed class Payload
        {
            public string name;
            public bool replace;
            public Entry[] files;
        }

        [Serializable]
        private sealed class Entry
        {
            public string name;
            public string base64;
        }
#pragma warning restore 0649

        [Serializable]
        private sealed class Made
        {
            public string path;
            public int missingScripts;
        }
    }
}
