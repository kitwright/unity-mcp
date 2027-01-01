// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using KitWright.Editor.Settings;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Scripting
{
    internal enum ScriptCompilationStatus
    {
        Success,
        CompilationFailed,
        Unavailable
    }

    internal sealed class ScriptCompilationError
    {
        public int line;
        public int column;
        public string text;
        public string code;
    }

    internal sealed class ScriptCompilerAttempt
    {
        public string compiler;
        public string status;
        public string message;
    }

    internal sealed class ScriptCompilationResult
    {
        public ScriptCompilationStatus Status { get; private set; }
        public string CompilerName { get; private set; }
        public Assembly Assembly { get; private set; }
        public List<ScriptCompilationError> Errors { get; private set; } = new List<ScriptCompilationError>();
        public List<ScriptCompilationError> Warnings { get; private set; } = new List<ScriptCompilationError>();
        public string Message { get; private set; }
        public List<ScriptCompilerAttempt> Attempts { get; private set; }
        public bool IsHandOff { get; private set; }

        public static ScriptCompilationResult Success(string compilerName, Assembly assembly,
            List<ScriptCompilationError> warnings = null)
        {
            return new ScriptCompilationResult
            {
                Status = ScriptCompilationStatus.Success,
                CompilerName = compilerName,
                Assembly = assembly,
                Warnings = warnings ?? new List<ScriptCompilationError>(),
                Message = "Compiled successfully."
            };
        }

        public static ScriptCompilationResult CompilationFailed(
            string compilerName,
            List<ScriptCompilationError> errors,
            string message = null)
        {
            return new ScriptCompilationResult
            {
                Status = ScriptCompilationStatus.CompilationFailed,
                CompilerName = compilerName,
                Errors = errors ?? new List<ScriptCompilationError>(),
                Message = message ?? "Compilation failed."
            };
        }

        public static ScriptCompilationResult Unavailable(string compilerName, string message)
        {
            return new ScriptCompilationResult
            {
                Status = ScriptCompilationStatus.Unavailable,
                CompilerName = compilerName,
                Message = message ?? "Compiler unavailable."
            };
        }

        // Not an attempt worth reporting: the next compiler does the same job and its answer is the one that counts.
        public static ScriptCompilationResult HandOff(string compilerName, string message, List<ScriptCompilationError> errors = null)
        {
            var result = Unavailable(compilerName, message);
            result.IsHandOff = true;
            result.Errors = errors;
            return result;
        }

        public ScriptCompilationResult WithAttempts(List<ScriptCompilerAttempt> attempts)
        {
            Attempts = attempts ?? new List<ScriptCompilerAttempt>();
            return this;
        }
    }

    internal interface IScriptCompiler
    {
        string Name { get; }
        ScriptCompilationResult Compile(string code);
    }

    internal static class ScriptCompilerPipeline
    {
        public static ScriptCompilationResult Compile(string code)
        {
            return Compile(code, new IScriptCompiler[]
            {
                new PatchServerScriptCompiler(),
                new RoslynServerScriptCompiler(),
                new InProcessRoslynScriptCompiler(),
                new RoslynCscScriptCompiler(),
                new CodeDomScriptCompiler()
            });
        }

        internal static ScriptCompilationResult Compile(string code, IEnumerable<IScriptCompiler> compilers)
        {
            var attempts = new List<ScriptCompilerAttempt>();
            ScriptCompilationResult lastUnavailable = null;
            ScriptCompilationResult handedOff = null;

            foreach (var compiler in compilers ?? Array.Empty<IScriptCompiler>())
            {
                if (compiler == null)
                    continue;

                ScriptCompilationResult result;
                try
                {
                    result = compiler.Compile(code);
                }
                catch (Exception ex)
                {
                    // CodeDom is driven through reflection, so its real failure arrives wrapped in a
                    // TargetInvocationException whose own message says nothing.
                    result = ScriptCompilationResult.Unavailable(compiler.Name,
                        Builtins.ScriptExecutionFunctions.UnwrapTargetInvocationException(ex).Message);
                }

                if (!result.IsHandOff)
                {
                    attempts.Add(new ScriptCompilerAttempt
                    {
                        compiler = compiler.Name,
                        status = result.Status.ToString(),
                        message = result.Message
                    });
                }

                if (result.Status == ScriptCompilationStatus.Success)
                {
                    PluginDebugLogger.Log($"[KitWright MCP Server] execute_code compiled with {compiler.Name}.");
                    return result.WithAttempts(attempts);
                }

                if (result.Status == ScriptCompilationStatus.CompilationFailed)
                {
                    PluginDebugLogger.Log($"[KitWright MCP Server] execute_code compilation failed with {compiler.Name}.");
                    return result.WithAttempts(attempts);
                }

                lastUnavailable = result;
                PluginDebugLogger.Log($"[KitWright MCP Server] {compiler.Name} unavailable for execute_code: {result.Message}");

                if (result.IsHandOff)
                {
                    handedOff = result.Errors?.Count > 0 ? result : handedOff;
                    continue;
                }

                if (handedOff == null)
                    continue;

                // csc was the compiler that could still have accepted the snippet. The one after it knows less C# than
                // the one that already found these errors.
                attempts.Add(new ScriptCompilerAttempt
                {
                    compiler = handedOff.CompilerName,
                    status = nameof(ScriptCompilationStatus.CompilationFailed),
                    message = handedOff.Message
                });
                return ScriptCompilationResult.CompilationFailed(handedOff.CompilerName, handedOff.Errors).WithAttempts(attempts);
            }

            return (lastUnavailable ?? ScriptCompilationResult.Unavailable("none", "No script compiler was configured."))
                .WithAttempts(attempts);
        }
    }

    internal static class ScriptCompilerReferences
    {
        // CSharpCodeProvider cannot resolve type-forwarding, so referencing netstandard.dll next
        // to these makes types like List<T> resolve in several assemblies and every snippet fails.
        private static readonly HashSet<string> CodeDomDuplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mscorlib",
            "System.Runtime",
            "System.Private.CoreLib",
            "System.Collections"
        };

        // The paths and the count they were read at. One reference, since the compiler's warm-up fills it off the main thread.
        private static Tuple<int, string[]> _loaded;

        // Mono loads BCL assemblies lazily, so the set grows between domain reloads. The count of
        // file-backed assemblies says when it did; a compiled snippet is loaded from bytes, has no
        // location and so does not count, which keeps the cache warm across execute_code calls.
        internal static string[] GetLoadedPaths()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(IsFileBacked).ToArray();
            var loaded = _loaded;
            if (loaded?.Item1 == assemblies.Length)
                return loaded.Item2;

            var best = new Dictionary<string, KeyValuePair<Version, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in assemblies)
            {
                try
                {
                    var location = assembly.Location;
                    if (string.IsNullOrEmpty(location) || !File.Exists(location))
                        continue;

                    var name = assembly.GetName();
                    var version = name.Version ?? new Version();
                    if (best.TryGetValue(name.Name, out var current) && current.Key >= version)
                        continue;

                    best[name.Name] = new KeyValuePair<Version, string>(version, location);
                }
                catch
                {
                }
            }

            var paths = best.Values
                .Select(entry => entry.Value)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _loaded = Tuple.Create(assemblies.Length, paths);
            return paths;
        }

        private static bool IsFileBacked(Assembly assembly)
        {
            try { return !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location); }
            catch { return false; }
        }

        internal static string[] GetCodeDomPaths()
        {
            return FilterForCodeDom(RoslynCscScriptCompiler.GetReferencePaths(
                GetLoadedPaths(), RoslynCscScriptCompiler.ResolveMonoLibRoot()));
        }

        internal static string[] FilterForCodeDom(string[] paths)
        {
            var hasNetstandard = paths.Any(path =>
                string.Equals(Path.GetFileNameWithoutExtension(path), "netstandard", StringComparison.OrdinalIgnoreCase));
            if (!hasNetstandard)
                return paths;

            return paths
                .Where(path => !CodeDomDuplicates.Contains(Path.GetFileNameWithoutExtension(path)))
                .ToArray();
        }
    }

    internal sealed class RoslynCscScriptCompiler : IScriptCompiler
    {
        private const int DefaultTimeoutMilliseconds = 15000;
        private const int OutputDrainMilliseconds = 5000;
        internal const string TimedOut = "Roslyn csc timed out";

        // A compile that was killed (editor closed mid-run, domain reload) never reaches its own cleanup.
        private static readonly TimeSpan StaleTempDirAge = TimeSpan.FromHours(1);
        private static int _sweptStaleTempDirs;

        // Not the system temp: on Linux that is /tmp, where another user can own a fixed folder name and swap the
        // assembly before it is loaded. The names are short for the Windows path limit.
        internal static string CompileRoot => Path.Combine(Services.ApplicationPaths.ProjectRoot, "Temp", "KwExec");

        private readonly string _compilerHostPathOverride;
        private readonly string _cscPathOverride;
        private readonly string _monoLibRootOverride;
        private readonly int _timeoutMilliseconds;

        public string Name => "Roslyn";

        public RoslynCscScriptCompiler(
            string compilerHostPath = null,
            string cscPath = null,
            string monoLibRoot = null,
            int timeoutMilliseconds = DefaultTimeoutMilliseconds)
        {
            _compilerHostPathOverride = compilerHostPath;
            _cscPathOverride = cscPath;
            _monoLibRootOverride = monoLibRoot;
            _timeoutMilliseconds = timeoutMilliseconds <= 0 ? DefaultTimeoutMilliseconds : timeoutMilliseconds;
        }

        public ScriptCompilationResult Compile(string code)
        {
            if (!TryResolveToolchain(out var compilerHostPath, out var cscPath, out var monoLibRoot, out var toolchainError))
                return ScriptCompilationResult.Unavailable(Name, toolchainError);

            var compileRoot = CompileRoot;
            if (System.Threading.Interlocked.Exchange(ref _sweptStaleTempDirs, 1) == 0)
                Helpers.Housekeeping.DeleteStaleDirectories(compileRoot, StaleTempDirAge);

            var tempRoot = Path.Combine(compileRoot, Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(tempRoot);

            try
            {
                var sourcePath = Path.Combine(tempRoot, "Snippet.cs");
                var outputPath = Path.Combine(tempRoot, "Snippet.dll");
                var responsePath = Path.Combine(tempRoot, "csc.rsp");

                File.WriteAllText(sourcePath, code ?? string.Empty, Encoding.UTF8);
                File.WriteAllText(responsePath, BuildResponseFile(sourcePath, outputPath, monoLibRoot), Encoding.UTF8);

                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                string compilerOutput;
                var psi = new ProcessStartInfo
                {
                    FileName = compilerHostPath,
                    Arguments = BuildCompilerArguments(cscPath, responsePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = tempRoot
                };

                using (var stdoutClosed = new System.Threading.ManualResetEventSlim())
                using (var stderrClosed = new System.Threading.ManualResetEventSlim())
                using (var process = new Process { StartInfo = psi })
                {
                    process.OutputDataReceived += (_, args) =>
                    {
                        if (args.Data == null)
                            stdoutClosed.Set();
                        else
                            stdout.AppendLine(args.Data);
                    };
                    process.ErrorDataReceived += (_, args) =>
                    {
                        if (args.Data == null)
                            stderrClosed.Set();
                        else
                            stderr.AppendLine(args.Data);
                    };

                    try
                    {
                        process.Start();
                    }
                    catch (Exception ex)
                    {
                        return ScriptCompilationResult.Unavailable(Name, $"Failed to start Roslyn csc: {ex.Message}");
                    }

                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    if (!process.WaitForExit(_timeoutMilliseconds))
                    {
                        try { process.Kill(); }
                        catch { }
                        return ScriptCompilationResult.Unavailable(Name, $"{TimedOut} after {_timeoutMilliseconds} ms.");
                    }

                    // The readers reach end-of-stream after the process has exited, not when it does: a
                    // fixed 500 ms wait could return first, and the Linux CI then got "exited with code 1"
                    // and no line to report. Bounded, so a child holding the pipe cannot hang the editor.
                    stdoutClosed.Wait(OutputDrainMilliseconds);
                    stderrClosed.Wait(OutputDrainMilliseconds);

                    compilerOutput = (stdout.ToString() + stderr.ToString()).Trim();
                    if (process.ExitCode != 0)
                    {
                        var errors = ParseDiagnostics(compilerOutput, "error");
                        if (errors.Count == 0)
                        {
                            errors.Add(new ScriptCompilationError
                            {
                                line = 0,
                                column = 0,
                                text = string.IsNullOrEmpty(compilerOutput)
                                    ? $"Roslyn csc exited with code {process.ExitCode}."
                                    : compilerOutput,
                                code = "CS0000"
                            });
                        }

                        return ScriptCompilationResult.CompilationFailed(Name, errors, "Roslyn csc reported compilation errors.");
                    }
                }

                if (!File.Exists(outputPath))
                    return ScriptCompilationResult.Unavailable(Name, "Roslyn csc completed without producing an output assembly.");

                var assemblyBytes = File.ReadAllBytes(outputPath);
                var assembly = Assembly.Load(assemblyBytes);
                return ScriptCompilationResult.Success(Name, assembly, ParseDiagnostics(compilerOutput, "warning"));
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); }
                catch (Exception ex) { UnityEngine.Debug.LogWarning($"[KitWright] Failed to clean up temp compile dir '{tempRoot}': {ex.Message}"); }
            }
        }

        internal bool TryResolveToolchain(
            out string compilerHostPath,
            out string cscPath,
            out string monoLibRoot,
            out string error)
        {
            compilerHostPath = _compilerHostPathOverride;
            cscPath = _cscPathOverride;
            monoLibRoot = _monoLibRootOverride;

            if (string.IsNullOrEmpty(compilerHostPath) || string.IsNullOrEmpty(cscPath))
                TryResolvePreferredCompilerHost(out compilerHostPath, out cscPath);
            if (string.IsNullOrEmpty(monoLibRoot))
                monoLibRoot = ResolveMonoLibRoot();

            if (string.IsNullOrEmpty(compilerHostPath))
            {
                error = "Unity Roslyn compiler host executable was not found.";
                return false;
            }

            if (string.IsNullOrEmpty(cscPath))
            {
                error = "Unity Roslyn compiler was not found.";
                return false;
            }

            if (string.IsNullOrEmpty(monoLibRoot))
            {
                error = "Unity Mono reference profile was not found.";
                return false;
            }

            error = null;
            return true;
        }

        private string BuildResponseFile(string sourcePath, string outputPath, string monoLibRoot)
        {
            var sb = new StringBuilder();
            sb.AppendLine("-nologo");
            sb.AppendLine("-target:library");
            sb.AppendLine("-langversion:preview");
            sb.AppendLine("-nostdlib");
            sb.AppendLine("-optimize-");
            // A runtime stack then names the line.
            sb.AppendLine("-debug:embedded");
            sb.AppendLine("-unsafe-");
            // Without these a snippet's #if UNITY_EDITOR block is silently left out.
            sb.AppendLine("-define:" + string.Join(";", UnityEditor.EditorUserBuildSettings.activeScriptCompilationDefines));
            // Assembly-unification notes from ~450 mixed netstandard/Mono references; Unity's own rsp mutes them too.
            sb.AppendLine("-nowarn:1701,1702");
            sb.AppendLine("-out:" + QuoteResponseFileValue(outputPath));

            foreach (var reference in GetReferencePaths(ScriptCompilerReferences.GetLoadedPaths(), monoLibRoot))
                sb.AppendLine("-r:" + QuoteResponseFileValue(reference));

            sb.AppendLine(QuoteResponseFileValue(sourcePath));
            return sb.ToString();
        }

        // No compiler server. "/shared:false" named a pipe rather than turning the server off, so every
        // editor on this code shared one VBCSCompiler: a sub-second snippet queued behind it past the
        // timeout, and killing the client left the server holding the output file. In-process costs
        // about the same (~0.75s against ~0.6s measured with 448 references).
        // English, whatever the OS speaks: the error texts are matched on (an added using's CS0104), and a redirected
        // console garbles other scripts.
        internal static string BuildCompilerArguments(string cscPath, string responsePath)
        {
            return $"{QuoteArgument(cscPath)} -noconfig -preferreduilang:en-US @{QuoteArgument(responsePath)}";
        }

        private static bool TryResolvePreferredCompilerHost(out string compilerHostPath, out string cscPath)
        {
            // dotnet first: newer Roslyn, and its host starts far faster than mono JITting csc.exe.
            compilerHostPath = FindFirstExisting(GetDotnetCandidates());
            cscPath = FindFirstExisting(GetCscDllCandidates());
            if (!string.IsNullOrEmpty(compilerHostPath) && !string.IsNullOrEmpty(cscPath))
                return true;

            foreach (var root in GetUnityToolRoots())
            {
                var monoPath = Path.Combine(root, "MonoBleedingEdge", "bin", MonoExecutableName());
                var cscExePath = Path.Combine(root, "MonoBleedingEdge", "lib", "mono", "msbuild", "Current", "bin", "Roslyn", "csc.exe");
                if (File.Exists(monoPath) && File.Exists(cscExePath))
                {
                    compilerHostPath = monoPath;
                    cscPath = cscExePath;
                    return true;
                }
            }

            return false;
        }

        // The BCL assemblies a snippet is likely to name. Mono loads these lazily, so one nothing has
        // touched yet is absent from the loaded set and its types fail with CS1069/CS0012 (ZipFile lives
        // in System.IO.Compression.FileSystem). A curated list rather than the whole profile folder:
        // that also holds Mono.Cecil and other copies of types a loaded Unity package already defines.
        private static readonly string[] ProfileAssemblies =
        {
            "mscorlib",
            "System",
            "System.Core",
            "System.Data",
            "System.IO.Compression",
            "System.IO.Compression.FileSystem",
            "System.Net.Http",
            "System.Numerics",
            "System.Runtime.Serialization",
            "System.Xml",
            "System.Xml.Linq",
            "Microsoft.CSharp"
        };

        // In-process Roslyn loads the implementations beside it, which define Span<T> and IValueTaskSource a second time
        // next to mscorlib's (CS0433). The profile's facades of the same names forward to mscorlib.
        private static readonly string[] FacadeAssemblies = { "System.Memory.dll", "System.Threading.Tasks.Extensions.dll" };

        internal static string ResolveMonoLibRoot() => FindFirstExisting(GetMonoLibRootCandidates());

        // The CodeDom fallback takes this list too, so a snippet resolves the same BCL types with either compiler.
        internal static string[] GetReferencePaths(IEnumerable<string> loadedPaths, string monoLibRoot)
        {
            var references = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in loadedPaths)
                references[Path.GetFileName(path)] = path;

            if (!string.IsNullOrEmpty(monoLibRoot))
            {
                foreach (var name in ProfileAssemblies)
                    AddProfileReferenceIfMissing(references, monoLibRoot, name + ".dll");

                foreach (var name in FacadeAssemblies)
                {
                    var facade = Path.Combine(monoLibRoot, "Facades", name);
                    if (references.ContainsKey(name) && File.Exists(facade))
                        references[name] = facade;
                }
            }

            return references.Values
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static void AddProfileReferenceIfMissing(
            IDictionary<string, string> references,
            string monoLibRoot,
            string fileName)
        {
            if (references.ContainsKey(fileName))
                return;

            var path = Path.Combine(monoLibRoot, fileName);
            if (File.Exists(path))
                references[fileName] = path;
        }

        private static List<ScriptCompilationError> ParseDiagnostics(string output, string severity)
        {
            var errors = new List<ScriptCompilationError>();
            if (string.IsNullOrEmpty(output))
                return errors;

            var withLocation = new Regex(
                @"^(?<file>.+?)\((?<line>\d+),(?<column>\d+)\):\s*(?<severity>error|warning)\s*(?<code>CS\d+):\s*(?<text>.*)$",
                RegexOptions.IgnoreCase);
            var withoutLocation = new Regex(
                @"^(?<severity>error|warning)\s*(?<code>CS\d+):\s*(?<text>.*)$",
                RegexOptions.IgnoreCase);

            foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                var match = withLocation.Match(line);
                if (!match.Success)
                    match = withoutLocation.Match(line);
                if (!match.Success ||
                    !string.Equals(match.Groups["severity"].Value, severity, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int.TryParse(match.Groups["line"].Value, out var lineNumber);
                int.TryParse(match.Groups["column"].Value, out var columnNumber);
                errors.Add(new ScriptCompilationError
                {
                    line = lineNumber,
                    column = columnNumber,
                    code = match.Groups["code"].Value,
                    text = match.Groups["text"].Value
                });
            }

            return errors;
        }

        private static IEnumerable<string> GetDotnetCandidates()
        {
            foreach (var root in GetUnityToolRoots())
                yield return Path.Combine(root, "NetCoreRuntime", DotnetExecutableName());
        }

        private static IEnumerable<string> GetCscDllCandidates()
        {
            foreach (var root in GetUnityToolRoots())
                yield return Path.Combine(root, "DotNetSdkRoslyn", "csc.dll");
        }

        private static IEnumerable<string> GetMonoLibRootCandidates()
        {
            var platformSuffix = GetMonoPlatformSuffix();
            foreach (var root in GetUnityToolRoots())
            {
                var monoRoot = Path.Combine(root, "MonoBleedingEdge", "lib", "mono");
                yield return Path.Combine(monoRoot, "net_4_x-" + platformSuffix);
                yield return Path.Combine(monoRoot, "unityjit-" + platformSuffix);
                yield return Path.Combine(monoRoot, "unity");
                yield return Path.Combine(monoRoot, "4.8-api");
                yield return Path.Combine(monoRoot, "4.7.2-api");
                yield return Path.Combine(monoRoot, "4.7.1-api");
            }
        }

        internal static IEnumerable<string> GetUnityToolRoots()
        {
            var roots = new List<string>();
            var applicationContentsPath = EditorApplication.applicationContentsPath;
            AddRoot(roots, applicationContentsPath);

            try
            {
                var directory = new DirectoryInfo(applicationContentsPath);
                if (string.Equals(directory.Name, "Resources", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(directory.Name, "Scripting", StringComparison.OrdinalIgnoreCase))
                {
                    AddRoot(roots, directory.Parent?.FullName);
                    AddRoot(roots, directory.Parent?.Parent?.FullName);
                }
            }
            catch
            {
            }

            var baseRoots = roots.ToArray();
            for (var i = 0; i < baseRoots.Length; i++)
            {
                var root = baseRoots[i];
                AddRoot(roots, Path.Combine(root, "Resources", "Scripting"));
            }

            return roots;
        }

        private static void AddRoot(List<string> roots, string path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            string normalized;
            try { normalized = Path.GetFullPath(path); }
            catch { return; }

            if (!roots.Any(existing => string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase)))
                roots.Add(normalized);
        }

        private static string GetMonoPlatformSuffix()
        {
            switch (Application.platform)
            {
                case RuntimePlatform.WindowsEditor:
                    return "win32";
                case RuntimePlatform.LinuxEditor:
                    return "linux";
                default:
                    return "macos";
            }
        }

        private static string DotnetExecutableName()
        {
            return Application.platform == RuntimePlatform.WindowsEditor ? "dotnet.exe" : "dotnet";
        }

        private static string MonoExecutableName()
        {
            return Application.platform == RuntimePlatform.WindowsEditor ? "mono.exe" : "mono";
        }

        private static string FindFirstExisting(IEnumerable<string> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrEmpty(candidate) && (File.Exists(candidate) || Directory.Exists(candidate)))
                    return candidate;
            }

            return null;
        }

        private static string QuoteArgument(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }

        private static string QuoteResponseFileValue(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }
    }

    internal sealed class CodeDomScriptCompiler : IScriptCompiler
    {
        private static Type _providerType;
        private static Type _paramsType;
        private static bool _typesResolved;
        private static string _typeLoadError;

        private readonly IReadOnlyList<string> _referencePathsOverride;

        public string Name => "CodeDom";

        // referencePaths is only passed by tests; production references every loaded assembly.
        public CodeDomScriptCompiler(IReadOnlyList<string> referencePaths = null)
        {
            _referencePathsOverride = referencePaths;
        }

        public ScriptCompilationResult Compile(string code)
        {
            if (!EnsureCodeDomTypes())
                return ScriptCompilationResult.Unavailable(Name, _typeLoadError);

            var provider = Activator.CreateInstance(_providerType);
            var outputPath = Path.Combine(Path.GetTempPath(), $"kitwright-codedom-{Guid.NewGuid():N}.dll");
            var responsePath = Path.ChangeExtension(outputPath, ".rsp");
            try
            {
                var parameters = Activator.CreateInstance(_paramsType);
                _paramsType.GetProperty("GenerateInMemory")?.SetValue(parameters, false, null);
                _paramsType.GetProperty("OutputAssembly")?.SetValue(parameters, outputPath, null);
                _paramsType.GetProperty("GenerateExecutable")?.SetValue(parameters, false, null);
                _paramsType.GetProperty("TreatWarningsAsErrors")?.SetValue(parameters, false, null);

                // Mono's CodeDom writes every ReferencedAssemblies entry onto mcs's command line, and a
                // project with a few hundred loaded assemblies passes the 32,767-character CreateProcess
                // limit ("The filename or extension is too long"). mcs reads the same /r: from a file.
                var references = _referencePathsOverride ?? ScriptCompilerReferences.GetCodeDomPaths();
                File.WriteAllLines(responsePath, references.Select(path => "/r:\"" + path + "\""));
                _paramsType.GetProperty("CompilerOptions")?.SetValue(parameters, "@\"" + responsePath + "\"", null);

                var compileMethod = _providerType.GetMethod("CompileAssemblyFromSource", new[] { _paramsType, typeof(string[]) });
                var results = compileMethod?.Invoke(provider, new object[] { parameters, new[] { code } });
                if (results == null)
                    return ScriptCompilationResult.Unavailable(Name, "CodeDom returned a null compilation result.");

                var resultsType = results.GetType();
                var errors = resultsType.GetProperty("Errors")?.GetValue(results, null);
                var realErrors = GetCodeDomErrors(errors);
                if (realErrors.Count > 0)
                    return ScriptCompilationResult.CompilationFailed(Name, realErrors, "CodeDom reported compilation errors.");

                // Mono leaves CompiledAssembly null whenever Errors is non-empty, and the phantom BOM
                // diagnostic alone is enough to trigger that, so load the DLL we asked for from disk.
                return File.Exists(outputPath)
                    ? ScriptCompilationResult.Success(Name, Assembly.Load(File.ReadAllBytes(outputPath)))
                    : ScriptCompilationResult.Unavailable(Name, "CodeDom reported success but produced no assembly.");
            }
            finally
            {
                if (provider is IDisposable disposable)
                    disposable.Dispose();

                try { if (File.Exists(outputPath)) File.Delete(outputPath); }
                catch { }
                try { if (File.Exists(responsePath)) File.Delete(responsePath); }
                catch { }
            }
        }

        // mcs prints a stray BOM line on stdout that Mono's CodeDom can't parse, so it fabricates a
        // bogus error (no error number, text is just the BOM) even though mcs exits 0 and wrote the DLL.
        // Adapted from CoplayDev/unity-mcp, MCPForUnity/Editor/Tools/ExecuteCode.cs (MIT).
        internal static bool IsPhantomDiagnostic(string errorNumber, string errorText)
            => string.IsNullOrEmpty(errorNumber) &&
               string.IsNullOrEmpty((errorText ?? string.Empty).Trim('\uFEFF', ' ', '\t', '\r', '\n'));

        internal static List<ScriptCompilationError> GetCodeDomErrors(object errors)
        {
            var errorList = new List<ScriptCompilationError>();
            if (!(errors is IEnumerable entries))
                return errorList;

            foreach (var error in entries)
            {
                var errorType = error.GetType();
                var isWarning = (bool)(errorType.GetProperty("IsWarning")?.GetValue(error, null) ?? false);
                if (isWarning)
                    continue;

                var code = errorType.GetProperty("ErrorNumber")?.GetValue(error, null)?.ToString();
                var text = errorType.GetProperty("ErrorText")?.GetValue(error, null)?.ToString();
                if (IsPhantomDiagnostic(code, text))
                    continue;

                errorList.Add(new ScriptCompilationError
                {
                    line = (int)(errorType.GetProperty("Line")?.GetValue(error, null) ?? 0),
                    column = (int)(errorType.GetProperty("Column")?.GetValue(error, null) ?? 0),
                    code = code,
                    text = text ?? "Unknown error"
                });
            }

            return errorList;
        }

        private static bool EnsureCodeDomTypes()
        {
            if (_typesResolved)
                return _providerType != null;

            _typesResolved = true;

            try
            {
                _providerType = Type.GetType("Microsoft.CSharp.CSharpCodeProvider, System");
                _paramsType = Type.GetType("System.CodeDom.Compiler.CompilerParameters, System");

                if (_providerType == null || _paramsType == null)
                {
                    try
                    {
                        var codeDomAssembly = Assembly.Load("System.CodeDom");
                        _providerType = _providerType ?? codeDomAssembly.GetType("Microsoft.CSharp.CSharpCodeProvider");
                        _paramsType = _paramsType ?? codeDomAssembly.GetType("System.CodeDom.Compiler.CompilerParameters");
                    }
                    catch
                    {
                    }
                }

                if (_providerType == null || _paramsType == null)
                {
                    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (assembly.IsDynamic)
                            continue;

                        try
                        {
                            _providerType = _providerType ?? assembly.GetType("Microsoft.CSharp.CSharpCodeProvider");
                            _paramsType = _paramsType ?? assembly.GetType("System.CodeDom.Compiler.CompilerParameters");
                            if (_providerType != null && _paramsType != null)
                                break;
                        }
                        catch
                        {
                        }
                    }
                }

                if (_providerType == null || _paramsType == null)
                {
                    _typeLoadError = "CSharpCodeProvider or CompilerParameters types not found in any loaded assembly";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                _typeLoadError = ex.Message;
                return false;
            }
        }
    }
}
