// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using KitWright.Editor.Services;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace KitWright.Editor.MCP.Server
{
    internal static class ServerToken
    {
        public const string Marker = "t";
        public const int Length = 32;

        private const string KeyPrefix = "KitWright.MCP.ServerToken.";

        public static string Get()
        {
            var key = KeyPrefix + ProjectIdentity.PinFromProjectPath(ApplicationPaths.ProjectRoot);
            var existing = EditorPrefs.GetString(key, string.Empty);
            if (existing.Length == Length)
                return existing;

            var minted = Mint();
            EditorPrefs.SetString(key, minted);
            return minted;
        }

        internal static string Mint()
        {
            var bytes = new byte[Length / 2];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        public static string ExtractToken(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;

            var query = path.IndexOf('?');
            if (query >= 0)
                path = path.Substring(0, query);

            var segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length - 1; i++)
                if (string.Equals(segments[i], Marker, StringComparison.OrdinalIgnoreCase))
                    return segments[i + 1];

            return string.Empty;
        }

        public enum Verdict
        {
            Ok,

            Missing,

            Mismatch
        }

        public static Verdict Check(string path, string expected)
        {
            if (string.IsNullOrEmpty(expected))
                return Verdict.Ok;

            var presented = ExtractToken(path);
            if (presented.Length == 0)
                return Verdict.Missing;

            return FixedTimeEquals(presented, expected) ? Verdict.Ok : Verdict.Mismatch;
        }

        public static string RefusalMessage(Verdict verdict) => verdict == Verdict.Missing
            ? "This editor only answers a URL that carries its access token. Press Configure in the KitWright " +
              "window, or restart the editor, to write the current URL into the client's config, then restart the client."
            : "That access token is not this project's. Press Configure in the KitWright window " +
              "to rewrite the client's config with the current URL.";

        public static string Redact(string url)
        {
            var token = ExtractToken(url);
            return token.Length == 0 ? url : url.Replace("/" + token, "/<token>");
        }

        public static void WarnIfGitWouldCommit(string path)
        {
            if (GitWouldCommit(path))
                Debug.LogWarning($"[KitWright MCP Server] {path} carries this editor's access token, and git would commit it. " +
                                 "Add it to .gitignore, and run `git rm --cached` on it if it is already tracked.");
        }

        internal static bool GitWouldCommit(string path)
        {
            var start = new ProcessStartInfo("git", "check-ignore -q -- \"" + Path.GetFileName(path) + "\"")
            {
                WorkingDirectory = Path.GetDirectoryName(path),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };

            try
            {
                using (var git = Process.Start(start))
                {
                    if (git.WaitForExit(5000))
                        return git.ExitCode == 1;

                    git.Kill();
                    return false;
                }
            }
            catch (Win32Exception)
            {
                return false;
            }
        }

        private static bool FixedTimeEquals(string candidate, string expected)
        {
            if (candidate.Length != expected.Length)
                return false;

            var difference = 0;
            for (var i = 0; i < candidate.Length; i++)
                difference |= candidate[i] ^ expected[i];
            return difference == 0;
        }
    }
}
