// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Services;
using KitWright.Editor.Tools;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Package")]
    internal static class PackageFunctions
    {
        [Description("Install a Unity package by name. A git URL, tarball or local folder needs allow_remote_source: " +
                     "it is written into manifest.json, so it outlives the session and lands in version control.")]
        public static async Task<string> InstallPackage(
            [ToolParam("Package identifier (e.g. 'com.unity.textmeshpro', 'com.unity.cinemachine')")] string package_id,
            [ToolParam("Allow a git URL, tarball or local path as the source", Required = false)] bool allow_remote_source = false)
        {
            if (!allow_remote_source && IsRemoteSource(package_id))
                return ToolResultFormatter.Error("REMOTE_PACKAGE_SOURCE", new { package_id },
                    "This installs from outside the package registry and writes that source into " +
                    "manifest.json, where it survives restarts and goes into version control. " +
                    "Pass allow_remote_source=true if that is what you mean.");

            return await Outcome(Client.Add(package_id), $"installation of '{package_id}'");
        }

        // A package that cannot be resolved only fails after a registry round trip, so reading the status
        // right after Client.Add reported every call as started. A domain reload during the wait
        // interrupts the call; get_reload_recovery_status says how it ended.
        private static async Task<string> Outcome(Request request, string what)
        {
            lastRequest = request;
            lastRequestWhat = what;

            for (var i = 0; i < 80 && !request.IsCompleted; i++)
                await Task.Delay(250);

            if (!request.IsCompleted)
                return $"The {what} is still running after 20s. Poll package_status.";

            if (request.Status == StatusCode.Failure)
                return ToolResultFormatter.Error("PACKAGE_REQUEST_FAILED",
                    new { request = what, message = request.Error?.message, error_code = request.Error?.errorCode.ToString() });

            return $"Finished the {what}.";
        }

        /// <summary>
        /// Whether Client.Add would resolve this as something other than a registry package. A registry
        /// id is a reverse-DNS name with an optional @version; everything else - a git URL, a tarball,
        /// a file: path - fetches code Unity then compiles and runs.
        /// </summary>
        internal static bool IsRemoteSource(string packageId)
        {
            var id = (packageId ?? string.Empty).Trim();
            if (id.Length == 0)
                return false;

            foreach (var scheme in new[] { "http://", "https://", "git://", "git@", "ssh://", "file:" })
                if (id.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                    return true;

            // A bare path, absolute or relative, is a local folder or tarball rather than an id.
            return id.Contains("/") || id.Contains("\\") || id.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
        }

        [Description("Remove a Unity package")]
        public static async Task<string> RemovePackage(
            [ToolParam("Package name to remove")] string package_name)
        {
            var name = (package_name ?? string.Empty).Trim().Split('@')[0];
            if (name.Length == 0)
                return ToolResultFormatter.Error("INVALID_PARAM", new { param = "package_name", provided = package_name });

            if (string.Equals(name, "com.kitwright.unity.mcp", StringComparison.OrdinalIgnoreCase))
                return ToolResultFormatter.Error("PACKAGE_PROTECTED", new { package_name },
                    "That package runs this server; removing it ends the connection mid-call. Remove it from the Package Manager window if you mean to.");

            return await Outcome(Client.Remove(name), $"removal of '{name}'");
        }

        private static Request lastRequest;
        private static string lastRequestWhat;

        private static DateTime? resolveRequestedUtc;
        private static DateTime? resolveCompletedUtc;

        [InitializeOnLoadMethod]
        private static void TrackResolveCompletion() => Events.registeredPackages += OnPackagesRegistered;

        internal static void OnPackagesRegistered(PackageRegistrationEventArgs _)
        {
            s_searches.Clear();
            if (resolveRequestedUtc != null)
                resolveCompletedUtc = DateTime.UtcNow;
        }

        // Replaced by tests: a real resolve may reload the domain.
        internal static Action Resolve = Client.Resolve;

        [Description("Resolve and refresh every package in Packages/manifest.json (Client.Resolve): re-fetch and re-link. Returns at once; " +
                     "package_status reports it. It may reload the domain, and it needs the registries in the manifest: an internal " +
                     "registry that sits behind a VPN makes it hang for over a minute and then fail. Unity already resolves when " +
                     "manifest.json changes, so call it only to pick up a change Unity did not notice.")]
        public static object PackageResolve()
        {
            resolveRequestedUtc = DateTime.UtcNow;
            resolveCompletedUtc = null;
            lastRequest = null;
            lastRequestWhat = "resolve";

            s_searches.Clear();
            Resolve();
            return Response.Success("Started resolving the packages. Poll package_status.", new { requestedUtc = resolveRequestedUtc.Value.ToString("o") });
        }

        [Description("Status of the last install_package, remove_package or package_resolve: idle, in_progress, completed, failed or " +
                     "no_change_seen (a resolve), with the installed package or the error. Use it when one of them answered that it was still running after 20s. A domain reload " +
                     "forgets the request, and installing or removing usually causes one: then it reads idle, and list_packages " +
                     "shows whether the manifest changed.")]
        [ReadOnlyTool]
        public static object PackageStatus()
        {
            if (lastRequest == null && lastRequestWhat == "resolve" && resolveRequestedUtc != null)
            {
                // registeredPackages only fires when the package set changes: a resolve that changed
                // nothing, or failed, never raises it.
                var state = resolveCompletedUtc != null ? "completed"
                    : DateTime.UtcNow - resolveRequestedUtc.Value < TimeSpan.FromMinutes(2) ? "in_progress"
                    : "no_change_seen";
                var message = state == "no_change_seen"
                    ? "No package change seen 2 minutes after the resolve: nothing needed changing, it failed, " +
                      "or a slow download is still running. Check get_console_logs and list_packages before polling again."
                    : $"The last package request (resolve) is {state}.";
                return Response.Success(message, new
                {
                    status = state,
                    request = "resolve",
                    requestedUtc = resolveRequestedUtc.Value.ToString("o"),
                    completedUtc = resolveCompletedUtc?.ToString("o")
                });
            }

            if (lastRequest == null)
                return Response.Success("No package request is tracked.", new { status = "idle" });

            var status = !lastRequest.IsCompleted ? "in_progress"
                : lastRequest.Status == StatusCode.Failure ? "failed"
                : "completed";

            return Response.Success($"The last package request ({lastRequestWhat}) is {status}.", new
            {
                status,
                request = lastRequestWhat,
                package = (lastRequest as AddRequest)?.Result?.packageId,
                error = lastRequest.Error?.message
            });
        }

        // A registry can publish at any moment and nothing here sees it, so a reply is repeated only this long.
        // What changes on this machine is in the stamp or clears the cache.
        internal static TimeSpan SearchLifetime = TimeSpan.FromMinutes(5);
        private static readonly Dictionary<(string query, bool offline), (int total, object[] listed, string stamp, DateTime at)> s_searches =
            new Dictionary<(string query, bool offline), (int total, object[] listed, string stamp, DateTime at)>();
        private const int SearchListed = 200;

        internal static void RememberSearch(string query, bool offline, int total, object[] listed, string stamp, DateTime at)
        {
            // An online search refills the local metadata cache an offline one reads.
            if (!offline)
                foreach (var stale in s_searches.Keys.Where(key => key.offline).ToArray())
                    s_searches.Remove(stale);

            s_searches[(query, offline)] = (total, listed, stamp, at);
        }

        /// <summary>The reply to repeat, saying how old it is; null when the Package Manager has to be asked.</summary>
        internal static object RecallSearch(string query, bool offline, string stamp)
        {
            if (!s_searches.TryGetValue((query, offline), out var known) || known.stamp != stamp)
                return null;

            var age = DateTime.UtcNow - known.at;
            return age < SearchLifetime ? SearchReply(known.total, known.listed, (int)age.TotalSeconds) : null;
        }

        private static object SearchReply(int total, object[] listed, int? cachedAge)
        {
            var message = $"{total} package(s) found.";
            var truncated = total > SearchListed;
            return cachedAge == null
                ? Response.Success(message, new { total, truncated, packages = listed })
                : Response.Success(message, new { total, truncated, packages = listed, cached_age_seconds = cachedAge.Value });
        }

        // Replaced by tests.
        internal static Func<string> SearchStamp = PackageFilesStamp;

        private static string PackageFilesStamp()
        {
            var packages = System.IO.Path.Combine(ApplicationPaths.ProjectRoot, "Packages");
            // Where the registries' credentials live.
            var config = Environment.GetEnvironmentVariable("UPM_USER_CONFIG_FILE");
            if (string.IsNullOrEmpty(config))
                config = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".upmconfig.toml");

            return string.Join("|", new[] { System.IO.Path.Combine(packages, "manifest.json"), System.IO.Path.Combine(packages, "packages-lock.json"), config }
                .Select(file => System.IO.File.GetLastWriteTimeUtc(file).Ticks));
        }

        [Description("Search the package registry. A package name (e.g. 'com.unity.timeline') returns that package; an empty " +
                     "query lists every available package, at most 200. offline searches the local cache only. Waits up to 60s " +
                     "for the registry, which may need a VPN or network access. A repeat within 5 minutes gets the same " +
                     "list, marked cached_age_seconds, unless manifest.json or the installed packages changed.")]
        [ReadOnlyTool]
        public static async Task<object> PackageSearch(
            [ToolParam("Package name to search for. Omit to list all available packages.", Required = false)] string query = "",
            [ToolParam("Search the local cache only. Default false.", Required = false)] bool offline = false)
        {
            var name = (query ?? string.Empty).Trim();
            var stamp = SearchStamp();
            var cached = RecallSearch(name, offline, stamp);
            if (cached != null)
                return cached;

            var asked = DateTime.UtcNow;
            var request = name.Length == 0 ? Client.SearchAll(offline) : Client.Search(name, offline);

            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!request.IsCompleted && waited.Elapsed.TotalSeconds < 60)
                await Task.Delay(20);

            if (!request.IsCompleted)
                return Response.Error("PACKAGE_REQUEST_TIMEOUT", new { query = name },
                    "The registry did not answer within 60s. Try offline=true, or check the network connection.");

            if (request.Status == StatusCode.Failure)
                return Response.Error("PACKAGE_REQUEST_FAILED",
                    new { query = name, message = request.Error?.message, error_code = request.Error?.errorCode.ToString() });

            var packages = request.Result;
            var listed = packages.Take(SearchListed).Select(p => (object)new
            {
                name = p.name,
                displayName = p.displayName,
                version = p.version,
                description = p.description != null && p.description.Length > 200 ? p.description.Substring(0, 200) : p.description
            }).ToArray();

            RememberSearch(name, offline, packages.Length, listed, stamp, asked);
            return SearchReply(packages.Length, listed, null);
        }

        [Description("List direct dependencies: Packages/manifest.json in full, plus embedded packages (folders under " +
                     "Packages/). Transitive ones are not listed.")]
        [ReadOnlyTool]
        public static string ListPackages() =>
            ListManifest(System.IO.Path.Combine(ApplicationPaths.ProjectRoot, "Packages", "manifest.json"));

        internal static string ListManifest(string manifestPath)
        {
            if (!System.IO.File.Exists(manifestPath))
                return ToolResultFormatter.Error("MANIFEST_NOT_FOUND", new { path = "Packages/manifest.json" });

            // Unity loads these with no manifest line, and skips '.name' and 'name~' folders.
            var embedded = System.IO.Directory.GetDirectories(System.IO.Path.GetDirectoryName(manifestPath))
                .Where(d => !d.EndsWith("~") && !System.IO.Path.GetFileName(d).StartsWith(".") &&
                            System.IO.File.Exists(System.IO.Path.Combine(d, "package.json")))
                .Select(EmbeddedName).ToArray();
            return $"Package manifest:\n{System.IO.File.ReadAllText(manifestPath)}" +
                   (embedded.Length == 0 ? "" : $"\nEmbedded packages (folders under Packages/): {string.Join(", ", embedded)}");
        }

        private static string EmbeddedName(string folder)
        {
            try
            {
                var name = (string)JsonParse.Object(System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "package.json")))["name"];
                if (!string.IsNullOrEmpty(name)) return name;
            }
            catch (Newtonsoft.Json.JsonException) { }
            return System.IO.Path.GetFileName(folder);
        }
    }
}
