// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace KitWright.Editor.Tools.Scripting
{
    internal sealed class InProcessRoslynScriptCompiler : IScriptCompiler
    {
        private const string UsedThisSessionKey = "KitWright.InProcessRoslyn.Used";
        private static readonly string[] OwnAssemblies =
        {
            "Microsoft.CodeAnalysis",
            "Microsoft.CodeAnalysis.CSharp",
            "System.Collections.Immutable",
            "System.Reflection.Metadata"
        };

        private static readonly HashSet<string> MutedWarnings = new HashSet<string> { "CS1701", "CS1702" };
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, object> ReferenceCache = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private const int MaxKeptImages = 64;

        private static readonly Dictionary<string, (byte[] Image, List<ScriptCompilationError> Warnings)> Images =
            new Dictionary<string, (byte[], List<ScriptCompilationError>)>(StringComparer.Ordinal);
        private static IList _boundReferences;
        private static string[] _boundPaths;
        private static Tuple<string[], string[]> _referencePaths;

        private static readonly Regex BuiltDifferently = new Regex(
            @"\b(ModuleInitializer|SkipLocalsInit|CallerArgumentExpression|record(?=\s+(class\s+)?\p{Lu}))");

        private static RoslynApi _api;
        private static string _disabledReason;
        private static string[] _defines;
        private const int MainThreadTimeoutSeconds = 15;

        private static volatile bool _warm;
        private static volatile bool _referencesStale;
        private static Task _warmUp = Task.CompletedTask;

        internal const string TypicalSnippet = @"
            var names = new List<string>();
            foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (t == null || !t.gameObject.scene.IsValid()) continue;
                names.Add($""{t.name} {t.position.x:F2}"");
            }
            for (var i = 0; i < names.Count; i++)
                names[i] = names[i].Trim() + i;
            var longest = names.Where(n => n.Length > 0).OrderBy(n => n).Select(n => new { n, size = n.Length }).FirstOrDefault();
            try
            {
                var go = GameObject.Find(""x"");
                if (go != null && go.TryGetComponent<Camera>(out var camera))
                    camera.fieldOfView = Mathf.Clamp(camera.fieldOfView, 1f, 90f);
            }
            catch (Exception e) { Debug.LogWarning(e.Message); }
            return new { count = names.Count, longest, scene = SceneManager.GetActiveScene().name };";

        internal const string CompilerName = "RoslynInProcess";

        internal static bool IsWarm => _warm;

        public string Name => CompilerName;

        [InitializeOnLoadMethod]
        private static void OnLoad()
        {
            if (SessionState.GetBool(UsedThisSessionKey, false) && !RoslynServerScriptCompiler.Serves)
                WarmUp();

            UnityEditor.Compilation.CompilationPipeline.compilationFinished += _ => _referencesStale = true;
        }

        public ScriptCompilationResult Compile(string code)
        {
            SessionState.SetBool(UsedThisSessionKey, true);
            if (_disabledReason != null)
                return ScriptCompilationResult.Unavailable(CompilerName, _disabledReason);

            var different = BuiltDifferently.Match(CSharpMemberEditor.Mask(code ?? ""));
            if (different.Success)
                return ScriptCompilationResult.HandOff(CompilerName, $"Roslyn 3.7 does not fully support '{different.Value}'; compiling with csc.");

            if (!_warm)
            {
                WarmUp();
                return ScriptCompilationResult.HandOff(CompilerName, "In-process Roslyn is warming up; compiling with csc.");
            }

            if (!Monitor.TryEnter(Gate))
                return ScriptCompilationResult.HandOff(CompilerName, "In-process Roslyn is busy; compiling with csc.");
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(MainThreadTimeoutSeconds)))
                    return CompileLocked(code, DefaultRoslynDirectory(), ReferencePaths(), load: true, timeout.Token);
            }
            finally
            {
                Monitor.Exit(Gate);
            }
        }

        internal static Task WarmUp()
        {
            if (_warm || _disabledReason != null || !_warmUp.IsCompleted)
                return _warmUp;

            var directory = DefaultRoslynDirectory();
            var monoLibRoot = RoslynCscScriptCompiler.ResolveMonoLibRoot();
            _defines = UnityEditor.EditorUserBuildSettings.activeScriptCompilationDefines;
            return _warmUp = Task.Run(() =>
            {
                Builtins.ExecuteCodeSafetyPolicy.TryFindViolation(TypicalSnippet, true, out _, out _);
                var typical = LoopGuardInjector.Inject(
                    Builtins.ScriptExecutionFunctions.BuildCodeForCompilation(TypicalSnippet, "KitWrightWarmUp", false, out _));
                var paths = ReferencePaths(monoLibRoot);
                bool Compiles(string code) =>
                    CompileLocked(code, directory, paths, load: false, CancellationToken.None).Status == ScriptCompilationStatus.Success;

                lock (Gate)
                    _warm = Compiles(typical) || Compiles("internal static class KitWrightWarmUp {}");
            });
        }

        internal static string[] ReferencePaths(string monoLibRoot = null)
        {
            var loaded = ScriptCompilerReferences.GetLoadedPaths();
            var kept = _referencePaths;
            if (kept?.Item1 == loaded)
                return kept.Item2;

            var paths = RoslynCscScriptCompiler.GetReferencePaths(loaded, monoLibRoot ?? RoslynCscScriptCompiler.ResolveMonoLibRoot());
            _referencePaths = Tuple.Create(loaded, paths);
            return paths;
        }

        private static ScriptCompilationResult CompileLocked(string code, string roslynDirectory, string[] referencePaths, bool load,
            CancellationToken cancellation)
        {
            if (_api == null)
            {
                try
                {
                    _api = RoslynApi.Load(roslynDirectory);
                }
                catch (Exception ex)
                {
                    var inner = Builtins.ScriptExecutionFunctions.UnwrapTargetInvocationException(ex);
                    _disabledReason = $"In-process Roslyn disabled until the next domain reload: {inner.GetType().Name}: {inner.Message}";
                    return ScriptCompilationResult.Unavailable(CompilerName, _disabledReason);
                }
            }

            try
            {
                return CompileWith(code, referencePaths, load, cancellation);
            }
            catch (Exception ex)
            {
                _boundPaths = null;
                var inner = Builtins.ScriptExecutionFunctions.UnwrapTargetInvocationException(ex);
                return ScriptCompilationResult.HandOff(CompilerName, $"In-process compile failed ({inner.GetType().Name}: {inner.Message}); compiling with csc.");
            }
        }

        private static ScriptCompilationResult CompileWith(string code, string[] referencePaths, bool load, CancellationToken cancellation)
        {
            if (_referencesStale)
            {
                _referencesStale = false;
                ReferenceCache.Clear();
                _boundPaths = null;
            }

            if (_boundPaths != referencePaths)
            {
                _boundPaths = null;
                _api.Unbind();
                Images.Clear();
                var references = _api.NewReferenceList();
                foreach (var path in referencePaths)
                {
                    if (!ReferenceCache.TryGetValue(path, out var reference))
                        ReferenceCache[path] = reference = _api.CreateReference(path);
                    references.Add(reference);
                }

                _boundReferences = references;
                _boundPaths = referencePaths;
            }

            code = code ?? string.Empty;
            if (load && Images.TryGetValue(code, out var image))
                return ScriptCompilationResult.Success(CompilerName, Assembly.Load(image.Image), image.Warnings);

            var emitted = _api.Compile(code, _boundReferences, cancellation, out var diagnostics);

            var errors = new List<ScriptCompilationError>();
            var warnings = new List<ScriptCompilationError>();
            foreach (var diagnostic in diagnostics)
            {
                if (diagnostic.Severity == "Error")
                    errors.Add(diagnostic.Error);
                else if (diagnostic.Severity == "Warning" && !MutedWarnings.Contains(diagnostic.Error.code))
                    warnings.Add(diagnostic.Error);
            }

            if (emitted == null || errors.Count > 0)
            {
                if (errors.Count > 0 && errors.All(error => IsConclusive(error, code)))
                    return ScriptCompilationResult.CompilationFailed(CompilerName, errors, "In-process Roslyn reported compilation errors.");

                var first = errors.FirstOrDefault();
                return ScriptCompilationResult.HandOff(CompilerName,
                    $"{errors.Count} error(s) in-process, retrying with csc" + (first == null ? "." : $" (first: {first.code} {first.text})."),
                    errors);
            }

            if (!load)
                return ScriptCompilationResult.Success(CompilerName, null, warnings);

            if (Images.Count >= MaxKeptImages)
                Images.Clear();
            Images[code] = (emitted, warnings);
            return ScriptCompilationResult.Success(CompilerName, Assembly.Load(emitted), warnings);
        }

        internal static string DefaultRoslynDirectory() => RoslynDirectoryIn(RoslynCscScriptCompiler.GetUnityToolRoots());

        internal static string RoslynDirectoryIn(IEnumerable<string> toolRoots)
        {
            var candidates = toolRoots.Select(root => Path.Combine(root, "MonoBleedingEdge", "lib", "mono", "4.5")).ToList();
            return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
        }

        internal struct Diagnostic
        {
            public string Severity;
            public ScriptCompilationError Error;
        }

        private static readonly HashSet<string> ConclusiveErrors = new HashSet<string>
        {
            "CS0019", "CS0029", "CS0103", "CS0104", "CS0117", "CS0118", "CS0119", "CS0120", "CS0122", "CS0126", "CS0127",
            "CS0128", "CS0144", "CS0161", "CS0176", "CS0234", "CS0246", "CS0266", "CS0305", "CS0308", "CS0535", "CS0619",
            "CS0738", "CS1061", "CS1501", "CS1503", "CS1729", "CS1739", "CS1929", "CS1955", "CS4032", "CS4033", "CS7036"
        };

        private static readonly string[] NewerConversions = { "method group", "lambda expression", "anonymous method", "InterpolatedStringHandler" };

        internal static bool IsConclusive(ScriptCompilationError error, string code) =>
            ConclusiveErrors.Contains(error.code) &&
            !NewerConversions.Any(operand => error.text.Contains(operand)) &&
            !(error.code == "CS0103" && code.Contains("nameof("));

        private sealed class RoslynApi
        {
            private MethodInfo _parse;
            private object _parseOptions;
            private MethodInfo _createReference;
            private MethodInfo _getReference;
            private MethodInfo _addSyntaxTrees;
            private MethodInfo _removeSyntaxTrees;
            private MethodInfo _emit;
            private object _bound;
            private Type _referenceListType;
            private Type _syntaxTreeType;
            private object _compilationOptions;
            private object _emitOptions;
            private MethodInfo _create;

            public static RoslynApi Load(string directory)
            {
                foreach (var name in OwnAssemblies)
                {
                    if (!File.Exists(Path.Combine(directory, name + ".dll")))
                        throw new FileNotFoundException($"Roslyn assembly not found: {Path.Combine(directory, name + ".dll")}");
                }

                AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
                {
                    var requested = new AssemblyName(args.Name).Name;
                    return OwnAssemblies.Contains(requested)
                        ? Assembly.LoadFrom(Path.Combine(directory, requested + ".dll"))
                        : null;
                };

                var core = Assembly.LoadFrom(Path.Combine(directory, "Microsoft.CodeAnalysis.dll"));
                var csharp = Assembly.LoadFrom(Path.Combine(directory, "Microsoft.CodeAnalysis.CSharp.dll"));

                var api = new RoslynApi();
                var parseOptionsType = csharp.GetType("Microsoft.CodeAnalysis.CSharp.CSharpParseOptions", true);
                api._parse = csharp.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree", true).GetMethods()
                    .Single(m => m.Name == "ParseText" && m.GetParameters().Length == 5 &&
                                 m.GetParameters()[0].ParameterType == typeof(string) &&
                                 m.GetParameters()[1].ParameterType == parseOptionsType);
                api._parseOptions = Invoke(parseOptionsType.GetConstructors().Single(c => c.GetParameters().Length == 4), null,
                    ("languageVersion", Enum.Parse(csharp.GetType("Microsoft.CodeAnalysis.CSharp.LanguageVersion", true), "Preview")),
                    ("preprocessorSymbols", _defines));

                var referenceType = core.GetType("Microsoft.CodeAnalysis.MetadataReference", true);
                api._createReference = referenceType.GetMethods().Single(m => m.Name == "CreateFromFile");
                api._referenceListType = typeof(List<>).MakeGenericType(referenceType);
                api._getReference = core.GetType("Microsoft.CodeAnalysis.AssemblyMetadata", true).GetMethods()
                    .Single(m => m.Name == "GetReference" && m.GetParameters().Length == 5);
                api._syntaxTreeType = core.GetType("Microsoft.CodeAnalysis.SyntaxTree", true);

                var optionsType = csharp.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions", true);
                api._compilationOptions = Invoke(
                    optionsType.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First(), null,
                    ("outputKind", Enum.Parse(core.GetType("Microsoft.CodeAnalysis.OutputKind", true), "DynamicallyLinkedLibrary")));
                var emitType = core.GetType("Microsoft.CodeAnalysis.Emit.EmitOptions", true);
                var plain = Invoke(emitType.GetConstructors().Where(c => c.GetParameters().All(p => p.HasDefaultValue))
                    .OrderByDescending(c => c.GetParameters().Length).First(), null);
                api._emitOptions = emitType.GetMethod("WithDebugInformationFormat").Invoke(plain, new[]
                {
                    Enum.Parse(core.GetType("Microsoft.CodeAnalysis.Emit.DebugInformationFormat", true), "Embedded")
                });
                var compilationType = csharp.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation", true);
                api._create = compilationType.GetMethods().Single(m => m.Name == "Create" && m.GetParameters().Length == 4);
                api._addSyntaxTrees = compilationType.GetMethod("AddSyntaxTrees", new[] { api._syntaxTreeType.MakeArrayType() });
                api._removeSyntaxTrees = compilationType.GetMethod("RemoveAllSyntaxTrees",
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                api._emit = compilationType.GetMethods()
                    .Where(m => m.Name == "Emit" && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(Stream))
                    .OrderByDescending(m => m.GetParameters().Length)
                    .First();
                return api;
            }

            public IList NewReferenceList() => (IList)Activator.CreateInstance(_referenceListType);

            public object CreateReference(string path)
            {
                var file = Invoke(_createReference, null, ("path", path));
                var metadata = file.GetType().GetMethod("GetMetadata", Type.EmptyTypes).Invoke(file, null);
                return Invoke(_getReference, metadata, ("display", path));
            }

            public void Unbind() => _bound = null;

            public byte[] Compile(string code, IList references, CancellationToken cancellation, out List<Diagnostic> diagnostics)
            {
                var tree = Invoke(_parse, null, ("text", code), ("options", _parseOptions), ("path", "snippet"),
                    ("encoding", System.Text.Encoding.UTF8), ("cancellationToken", cancellation));
                var trees = Array.CreateInstance(_syntaxTreeType, 1);
                trees.SetValue(tree, 0);
                var compilation = _bound != null
                    ? _addSyntaxTrees.Invoke(_bound, new object[] { trees })
                    : Invoke(_create, null,
                        ("assemblyName", "Snippet"), ("syntaxTrees", trees), ("references", references), ("options", _compilationOptions));

                using (var peStream = new MemoryStream())
                {
                    var result = Invoke(_emit, compilation, ("peStream", peStream), ("options", _emitOptions),
                        ("cancellationToken", cancellation));
                    _bound = _removeSyntaxTrees.Invoke(compilation, null);
                    diagnostics = ReadDiagnostics((IEnumerable)result.GetType().GetProperty("Diagnostics").GetValue(result));
                    return (bool)result.GetType().GetProperty("Success").GetValue(result) ? peStream.ToArray() : null;
                }
            }

            private static List<Diagnostic> ReadDiagnostics(IEnumerable diagnostics)
            {
                var list = new List<Diagnostic>();
                foreach (var diagnostic in diagnostics)
                {
                    var type = diagnostic.GetType();
                    var severity = type.GetProperty("Severity").GetValue(diagnostic).ToString();
                    if (severity != "Error" && severity != "Warning")
                        continue;

                    var location = type.GetProperty("Location").GetValue(diagnostic);
                    var line = 0;
                    var column = 0;
                    if ((bool)location.GetType().GetProperty("IsInSource").GetValue(location))
                    {
                        var span = location.GetType().GetMethod("GetLineSpan", Type.EmptyTypes).Invoke(location, null);
                        var start = span.GetType().GetProperty("StartLinePosition").GetValue(span);
                        line = (int)start.GetType().GetProperty("Line").GetValue(start) + 1;
                        column = (int)start.GetType().GetProperty("Character").GetValue(start) + 1;
                    }

                    list.Add(new Diagnostic
                    {
                        Severity = severity,
                        Error = new ScriptCompilationError
                        {
                            line = line,
                            column = column,
                            code = (string)type.GetProperty("Id").GetValue(diagnostic),
                            text = (string)type.GetMethod("GetMessage", new[] { typeof(IFormatProvider) }).Invoke(diagnostic, new object[] { null })
                        }
                    });
                }

                return list;
            }

            private static object Invoke(MethodBase method, object target, params (string name, object value)[] arguments)
            {
                var parameters = method.GetParameters();
                var values = new object[parameters.Length];
                for (var i = 0; i < parameters.Length; i++)
                {
                    var given = arguments.FirstOrDefault(a => a.name == parameters[i].Name);
                    if (given.name != null)
                        values[i] = given.value;
                    else if (parameters[i].HasDefaultValue)
                        values[i] = parameters[i].DefaultValue;
                    else if (parameters[i].ParameterType.IsValueType)
                        values[i] = Activator.CreateInstance(parameters[i].ParameterType);
                }

                return method is ConstructorInfo constructor ? constructor.Invoke(values) : method.Invoke(target, values);
            }
        }
    }
}
