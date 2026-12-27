// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace KitWright.PatchServer
{
    // The csc arguments Bee writes for one assembly. Paths stay as written (mostly project-relative);
    // Resolve turns them into absolute ones.
    internal sealed class Rsp
    {
        public string ProjectRoot;
        public string RspPath;
        public string Target = "library";
        public string Out;
        public string LangVersion;
        public bool Optimize;
        public bool AllowUnsafe;
        public bool Deterministic;
        public string Nullable;
        public string RuntimeMetadataVersion;
        public bool WarnAsError;
        public readonly List<string> Defines = new List<string>();
        public readonly List<string> References = new List<string>();
        public readonly List<string> Analyzers = new List<string>();
        public readonly List<string> AdditionalFiles = new List<string>();
        public readonly List<string> AnalyzerConfigs = new List<string>();
        public readonly List<string> Sources = new List<string>();
        public readonly List<string> NoWarn = new List<string>();
        public readonly List<string> WarnAsErrorIds = new List<string>();

        public string AssemblyName => Path.GetFileNameWithoutExtension(Out);

        public string Resolve(string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(ProjectRoot, path));

        public static Rsp Read(string projectRoot, string rspPath)
        {
            var rsp = new Rsp { ProjectRoot = projectRoot, RspPath = rspPath };
            foreach (var file in new[] { rspPath, rspPath + "2" })
                if (File.Exists(file))
                    foreach (var line in File.ReadAllLines(file))
                        foreach (var token in Tokenize(line))
                            rsp.Add(token);
            return rsp;
        }

        private static IEnumerable<string> Tokenize(string line)
        {
            var current = new StringBuilder();
            var quoted = false;
            foreach (var c in line)
            {
                if (c == '"') { quoted = !quoted; continue; }
                if (char.IsWhiteSpace(c) && !quoted)
                {
                    if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                    continue;
                }
                current.Append(c);
            }
            if (current.Length > 0) yield return current.ToString();
        }

        private void Add(string token)
        {
            if (!IsOption(token))
            {
                Sources.Add(token);
                return;
            }

            var body = token.Substring(1);
            var colon = body.IndexOf(':');
            var name = (colon < 0 ? body : body.Substring(0, colon)).ToLowerInvariant();
            var value = colon < 0 ? null : body.Substring(colon + 1);

            switch (name)
            {
                case "target": case "t": Target = value; break;
                case "out": Out = value; break;
                case "langversion": LangVersion = value; break;
                case "define": case "d": Defines.AddRange(Split(value)); break;
                case "r": case "reference": References.AddRange(Split(value)); break;
                case "analyzer": case "a": Analyzers.AddRange(Split(value)); break;
                case "additionalfile": AdditionalFiles.AddRange(Split(value)); break;
                case "analyzerconfig": AnalyzerConfigs.AddRange(Split(value)); break;
                case "nowarn": NoWarn.AddRange(Split(value)); break;
                case "optimize+": case "optimize": Optimize = true; break;
                case "optimize-": Optimize = false; break;
                case "unsafe": case "unsafe+": AllowUnsafe = true; break;
                case "unsafe-": AllowUnsafe = false; break;
                case "deterministic": case "deterministic+": Deterministic = true; break;
                case "deterministic-": Deterministic = false; break;
                case "nullable": Nullable = value ?? "enable"; break;
                case "runtimemetadataversion": RuntimeMetadataVersion = value; break;
                case "warnaserror": case "warnaserror+":
                    if (value == null) WarnAsError = true; else WarnAsErrorIds.AddRange(Split(value));
                    break;
                case "refout": case "debug": case "nologo": case "utf8output": case "preferreduilang": case "fullpaths":
                case "warn": case "nostdlib": case "nostdlib+": case "noconfig":
                    break;
                default: break;
            }
        }

        private bool IsOption(string token)
        {
            if (token.StartsWith("-")) return true;
            if (!token.StartsWith("/")) return false;
            // An absolute path on macOS/Linux also starts with '/'.
            return !File.Exists(token);
        }

        private static IEnumerable<string> Split(string value) =>
            (value ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(v => v.Trim());

        // Bee writes the Editor build of each assembly into a dag folder whose name ends in "E".
        public static string FindEditorRsp(string projectRoot, string assemblyName)
        {
            var artifacts = Path.Combine(projectRoot, "Library", "Bee", "artifacts");
            if (!System.IO.Directory.Exists(artifacts)) return null;
            var candidates = System.IO.Directory.GetDirectories(artifacts, "*E.dag").Concat(System.IO.Directory.GetDirectories(artifacts, "*EDbg.dag"))
                .Select(dir => (isDebug: dir.EndsWith("Dbg.dag", StringComparison.Ordinal), rsp: Path.Combine(dir, assemblyName + ".rsp")))
                .Where(c => File.Exists(c.rsp))
                .ToList();
            // Reading the dll of each of a few hundred assemblies held a cold start up for half a minute, so only when there is a choice.
            var debug = candidates.Any(c => c.isDebug) && candidates.Any(c => !c.isDebug) && LoadedIsDebug(projectRoot, assemblyName);
            return candidates
                .OrderByDescending(c => c.isDebug == debug)
                .ThenByDescending(c => File.GetLastWriteTimeUtc(c.rsp))
                .Select(c => c.rsp)
                .FirstOrDefault();
        }

        // Debug and Release code optimization keep separate Bee dags whose rsp differ only in /optimize, and the
        // state machines they emit differ in shape (class vs struct), so the baseline must follow the loaded build.
        private static bool LoadedIsDebug(string projectRoot, string assemblyName)
        {
            try
            {
                var dll = Path.Combine(projectRoot, "Library", "ScriptAssemblies", assemblyName + ".dll");
                if (!File.Exists(dll)) return false;
                using var module = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(File.ReadAllBytes(dll)));
                var attribute = module.Assembly.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "System.Diagnostics.DebuggableAttribute");
                const int disableOptimizations = 256;
                return attribute != null && attribute.ConstructorArguments.Count == 1 && attribute.ConstructorArguments[0].Value is int modes && (modes & disableOptimizations) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
