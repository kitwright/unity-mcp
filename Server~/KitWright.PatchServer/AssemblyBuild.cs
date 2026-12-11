// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace KitWright.PatchServer
{
    // One assembly kept warm: its compilation, generator state and analyzers, built from Bee's rsp.
    internal sealed class AssemblyBuild
    {
        public readonly Rsp Rsp;
        public CSharpParseOptions ParseOptions { get; private set; }
        public CSharpCompilation Compilation { get; private set; }
        public Compilation GeneratedCompilation { get; private set; }
        public ImmutableArray<ISourceGenerator> Generators { get; private set; }

        private GeneratorDriver driver;
        private readonly Dictionary<string, SyntaxTree> treesByPath = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);

        // Names of the types each tree declares, with their outer types and namespaces: a partial type is only whole
        // when every file that declares a part of it is compiled together.
        private readonly Dictionary<string, HashSet<string>> declared = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> filesOfType = new Dictionary<string, HashSet<string>>();
        private readonly Dictionary<string, int> treeOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private ImmutableArray<SyntaxTree> generatedTrees = ImmutableArray<SyntaxTree>.Empty;
        private readonly Dictionary<SyntaxTree, HashSet<string>> generatedDeclared = new Dictionary<SyntaxTree, HashSet<string>>();
        private CSharpCompilation slim;
        private MetadataReference baselineReference;

        public List<string> LastSlimFiles { get; private set; }

        // Cecil reads an attribute's arguments through its constructor, so it has to find UnityEngine and the other references.
        // A resolver caches the modules it loads and is not safe across threads: the verification thread has its own.
        private Mono.Cecil.IAssemblyResolver mainResolver;
        private Mono.Cecil.IAssemblyResolver verifyResolver;

        public Mono.Cecil.IAssemblyResolver CecilResolver(bool background)
        {
            if (background ? verifyResolver != null : mainResolver != null) return background ? verifyResolver : mainResolver;
            var resolver = new InMemoryResolver();
            foreach (var reference in Rsp.References)
            {
                var directory = Path.GetDirectoryName(Rsp.Resolve(ToRealDll(reference)));
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory)) resolver.AddSearchDirectory(directory);
            }
            if (background) verifyResolver = resolver;
            else mainResolver = resolver;
            return resolver;
        }

        // Cecil keeps a file-opened module's stream open for good; Unity then cannot rewrite that dll (CS2012).
        internal sealed class InMemoryResolver : Mono.Cecil.DefaultAssemblyResolver
        {
            public override Mono.Cecil.AssemblyDefinition Resolve(Mono.Cecil.AssemblyNameReference name, Mono.Cecil.ReaderParameters parameters)
            {
                parameters.InMemory = true;
                return base.Resolve(name, parameters);
            }
        }

        // A slim compile names the baseline assembly's internals through this friend assembly.
        public string SlimName => Rsp.AssemblyName + ".kwslim";

        // Every assembly of a project references the same few dozen dlls; one copy of each in memory, not one per assembly.
        private static readonly Dictionary<string, (long Stamp, MetadataReference Reference)> SharedReferences =
            new Dictionary<string, (long, MetadataReference)>(StringComparer.OrdinalIgnoreCase);

        public AssemblyBuild(Rsp rsp) => Rsp = rsp;

        private static MetadataReference SharedReference(string path)
        {
            var stamp = File.GetLastWriteTimeUtc(path).Ticks;
            lock (SharedReferences)
            {
                if (SharedReferences.TryGetValue(path, out var hit) && hit.Stamp == stamp) return hit.Reference;
                var created = MetadataReference.CreateFromFile(path);
                SharedReferences[path] = (stamp, created);
                return created;
            }
        }

        public void Load()
        {
            ParseOptions = new CSharpParseOptions(
                ParseLangVersion(Rsp.LangVersion), DocumentationMode.None, SourceCodeKind.Regular, Rsp.Defines);

            var trees = new SyntaxTree[Rsp.Sources.Count];
            Parallel.For(0, trees.Length, i => trees[i] = Parse(Rsp.Sources[i], File.ReadAllText(Rsp.Resolve(Rsp.Sources[i]))));
            foreach (var tree in trees) treesByPath[tree.FilePath] = tree;
            foreach (var tree in trees) IndexTypes(tree);
            for (var i = 0; i < trees.Length; i++) treeOrder[trees[i].FilePath] = i;
            var references = Rsp.References.Select(ToRealDll).Select(p => SharedReference(Rsp.Resolve(p))).ToArray();

            var diagnosticOptions = Rsp.NoWarn.Select(Normalize).Distinct().ToDictionary(id => id, _ => ReportDiagnostic.Suppress);
            foreach (var id in Rsp.WarnAsErrorIds.Select(Normalize)) diagnosticOptions[id] = ReportDiagnostic.Error;

            var options = new CSharpCompilationOptions(
                    Rsp.Target == "exe" ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: Rsp.Optimize ? OptimizationLevel.Release : OptimizationLevel.Debug,
                    allowUnsafe: Rsp.AllowUnsafe,
                    deterministic: Rsp.Deterministic,
                    generalDiagnosticOption: Rsp.WarnAsError ? ReportDiagnostic.Error : ReportDiagnostic.Default,
                    nullableContextOptions: ParseNullable(Rsp.Nullable))
                .WithSpecificDiagnosticOptions(diagnosticOptions);

            // The baseline is only ever a reference for a slim compile, never loaded, so naming a friend in it changes nothing that runs.
            var friend = CSharpSyntaxTree.ParseText(
                SourceText.From($"[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"{SlimName}\")]", Encoding.UTF8), ParseOptions, "<kw-friend>");
            Compilation = CSharpCompilation.Create(Rsp.AssemblyName, trees.Append(friend), references, options);

            var analyzerRefs = Rsp.Analyzers.Select(p => new AnalyzerFileReference(Rsp.Resolve(p), AnalyzerLoader.Instance)).ToArray();
            Generators = analyzerRefs.SelectMany(r => r.GetGenerators(LanguageNames.CSharp)).ToImmutableArray();

            var additional = Rsp.AdditionalFiles.Select(p => (AdditionalText)new FileAdditionalText(Rsp.Resolve(p), p)).ToImmutableArray();
            driver = CSharpGeneratorDriver.Create(Generators, additional, ParseOptions);
        }

        public ImmutableArray<Diagnostic> RunGenerators()
        {
            driver = driver.RunGeneratorsAndUpdateCompilation(Compilation, out var output, out var diagnostics);
            GeneratedCompilation = output;
            var own = new HashSet<SyntaxTree>(Compilation.SyntaxTrees);
            generatedTrees = output.SyntaxTrees.Where(t => !own.Contains(t)).ToImmutableArray();
            generatedDeclared.Clear();
            return diagnostics;
        }

        /// <summary>
        /// Compiles only the edited files, with every other file of their types, against the baseline image: what the
        /// patch needs is the edited types, and rebuilding the whole assembly for them costs seconds on a large project.
        /// The types of the baseline that these files redefine are shadowed by the source; the rest is reached through the
        /// reference. Source generators do not run; the output they gave the baseline stands in for any part of an edited type.
        /// </summary>
        public Image EmitSlim(IEnumerable<string> editedPaths, byte[] baseline, out List<Diagnostic> errors)
        {
            var files = new HashSet<string>(editedPaths.Where(treesByPath.ContainsKey), StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>();
            var queue = new Queue<string>(files);
            while (queue.Count > 0)
            {
                if (!declared.TryGetValue(queue.Dequeue(), out var mine)) continue;
                foreach (var name in mine)
                {
                    if (!names.Add(name) || !filesOfType.TryGetValue(name, out var others)) continue;
                    foreach (var other in others.ToList())
                        if (files.Add(other)) queue.Enqueue(other);
                }
            }

            // Field initializers of a partial type run in the order of its files in the compilation, so that order stays.
            var trees = files.OrderBy(f => treeOrder.TryGetValue(f, out var at) ? at : int.MaxValue).ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f => treesByPath[f]).ToList();
            LastSlimFiles = files.Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToList();
            foreach (var generated in generatedTrees)
            {
                if (!generatedDeclared.TryGetValue(generated, out var mine)) generatedDeclared[generated] = mine = DeclaredTypes(generated);
                if (mine.Overlaps(names)) trees.Add(generated);
            }

            if (slim == null)
            {
                baselineReference = MetadataReference.CreateFromImage(baseline);
                var options = Compilation.Options.WithSpecificDiagnosticOptions(
                    Compilation.Options.SpecificDiagnosticOptions.SetItem("CS0436", ReportDiagnostic.Suppress));
                slim = CSharpCompilation.Create(SlimName, Array.Empty<SyntaxTree>(), Compilation.References.Append(baselineReference), options);
            }
            slim = slim.RemoveAllSyntaxTrees().AddSyntaxTrees(trees);

            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = slim.Emit(pe, pdb, options: new EmitOptions(
                debugInformationFormat: DebugInformationFormat.PortablePdb,
                pdbFilePath: Rsp.Resolve(Path.ChangeExtension(Rsp.Out, ".pdb")),
                runtimeMetadataVersion: Rsp.RuntimeMetadataVersion));
            errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            return result.Success ? new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() } : null;
        }

        private void IndexTypes(SyntaxTree tree)
        {
            var path = tree.FilePath;
            if (declared.TryGetValue(path, out var old))
                foreach (var name in old)
                    if (filesOfType.TryGetValue(name, out var set)) set.Remove(path);
            var names = DeclaredTypes(tree);
            declared[path] = names;
            foreach (var name in names)
            {
                if (!filesOfType.TryGetValue(name, out var set)) filesOfType[name] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(path);
            }
        }

        private static HashSet<string> DeclaredTypes(SyntaxTree tree)
        {
            var names = new HashSet<string>();
            foreach (var type in tree.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax || n is BaseNamespaceDeclarationSyntax || n is BaseTypeDeclarationSyntax).OfType<BaseTypeDeclarationSyntax>())
            {
                var parts = new List<string>();
                for (SyntaxNode n = type; n != null; n = n.Parent)
                {
                    if (n is BaseTypeDeclarationSyntax t) parts.Add(t.Identifier.ValueText);
                    else if (n is BaseNamespaceDeclarationSyntax ns) parts.Add(ns.Name.ToString());
                }
                parts.Reverse();
                names.Add(string.Join(".", parts));
            }
            return names;
        }

        public void ReplaceSource(string rspPath, string text)
        {
            var old = treesByPath[Rsp.Resolve(rspPath)];
            var updated = Parse(rspPath, text);
            Compilation = Compilation.ReplaceSyntaxTree(old, updated);
            treesByPath[updated.FilePath] = updated;
            IndexTypes(updated);
        }

        // csc adds the default version resource; Compilation.Emit only does when asked.
        public string CurrentText(string fullPath) =>
            treesByPath.TryGetValue(fullPath, out var tree) ? tree.GetText().ToString() : null;

        // null text removes the file; an unknown path adds it.
        public void SetSource(string fullPath, string text)
        {
            treesByPath.TryGetValue(fullPath, out var old);
            if (text == null)
            {
                if (old == null) return;
                Compilation = Compilation.RemoveSyntaxTrees(old);
                treesByPath.Remove(fullPath);
                RemoveFromIndex(fullPath);
                return;
            }
            var updated = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), ParseOptions, fullPath);
            Compilation = old == null ? Compilation.AddSyntaxTrees(updated) : Compilation.ReplaceSyntaxTree(old, updated);
            treesByPath[fullPath] = updated;
            IndexTypes(updated);
        }

        private void RemoveFromIndex(string path)
        {
            if (!declared.Remove(path, out var old)) return;
            foreach (var name in old)
                if (filesOfType.TryGetValue(name, out var set)) set.Remove(path);
        }

        public EmitResult Emit(Stream pe, Stream pdb) => EmitFrom(GeneratedCompilation, pe, pdb);

        // Compiles against the edited source of other assemblies instead of their loaded dlls, so a member they gained resolves.
        public Image EmitAgainst(IEnumerable<AssemblyBuild> dependencies, out List<Diagnostic> errors)
        {
            var compilation = GeneratedCompilation;
            foreach (var dependency in dependencies)
            {
                var name = dependency.Rsp.AssemblyName;
                var loaded = compilation.References.OfType<PortableExecutableReference>()
                    .FirstOrDefault(r => compilation.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol symbol && symbol.Name == name);
                if (loaded != null) compilation = compilation.ReplaceReference(loaded, dependency.Compilation.ToMetadataReference());
            }
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = EmitFrom(compilation, pe, pdb);
            errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            return result.Success ? new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() } : null;
        }

        private EmitResult EmitFrom(Compilation compilation, Stream pe, Stream pdb) =>
            compilation.Emit(pe, pdb,
                win32Resources: compilation.CreateDefaultWin32Resources(versionResource: true, noManifest: Rsp.Target != "exe", manifestContents: null, iconInIcoFormat: null),
                options: new EmitOptions(
                debugInformationFormat: DebugInformationFormat.PortablePdb,
                pdbFilePath: Rsp.Resolve(Path.ChangeExtension(Rsp.Out, ".pdb")),
                runtimeMetadataVersion: Rsp.RuntimeMetadataVersion));

        // A compilation and a generator driver never change, so another thread can build the whole assembly of this
        // moment while the server goes on editing.
        public (Compilation compilation, GeneratorDriver driver) Snapshot() => (Compilation, driver);

        public Image EmitSnapshot((Compilation compilation, GeneratorDriver driver) snapshot, out List<Diagnostic> errors)
        {
            snapshot.driver.RunGeneratorsAndUpdateCompilation(snapshot.compilation, out var output, out _);
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = EmitFrom(output, pe, pdb);
            errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            return result.Success ? new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() } : null;
        }

        // csc hands generators absolute paths; MonoScriptInfoGenerator bakes them into the assembly.
        private SyntaxTree Parse(string path, string text) =>
            CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), ParseOptions, Rsp.Resolve(path));

        // A ref.dll has no method bodies and no private members; a patch must bind to the real ones.
        private string ToRealDll(string reference)
        {
            if (!reference.EndsWith(".ref.dll", StringComparison.OrdinalIgnoreCase) || Environment.GetEnvironmentVariable("KW_KEEP_REF_DLL") == "1") return reference;
            var real = reference.Substring(0, reference.Length - ".ref.dll".Length) + ".dll";
            return File.Exists(Rsp.Resolve(real)) ? real : reference;
        }

        private static string Normalize(string id) => int.TryParse(id, out var n) ? "CS" + n.ToString("D4") : id;

        private static LanguageVersion ParseLangVersion(string value) =>
            value != null && LanguageVersionFacts.TryParse(value, out var v) ? v : LanguageVersion.Default;

        private static NullableContextOptions ParseNullable(string value) => value?.ToLowerInvariant() switch
        {
            "enable" or "+" => NullableContextOptions.Enable,
            "warnings" => NullableContextOptions.Warnings,
            "annotations" => NullableContextOptions.Annotations,
            _ => NullableContextOptions.Disable,
        };

        private sealed class FileAdditionalText : AdditionalText
        {
            private readonly string fullPath;
            public FileAdditionalText(string fullPath, string path) { this.fullPath = fullPath; Path = path; }
            public override string Path { get; }
            public override SourceText GetText(CancellationToken cancellationToken = default) =>
                File.Exists(fullPath) ? SourceText.From(File.ReadAllText(fullPath), Encoding.UTF8) : null;
        }

        // One load context per analyzer file, so two packages shipping a same-named generator dll do not clash;
        // Microsoft.CodeAnalysis itself falls through to the default context and is shared.
        private sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
        {
            public static readonly AnalyzerLoader Instance = new AnalyzerLoader();
            private readonly ConcurrentDictionary<string, Assembly> loaded = new ConcurrentDictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

            public void AddDependencyLocation(string fullPath) { }

            public Assembly LoadFromPath(string fullPath) =>
                loaded.GetOrAdd(fullPath, p => new DirectoryContext(System.IO.Path.GetDirectoryName(p)).LoadFromAssemblyPath(p));

            private sealed class DirectoryContext : AssemblyLoadContext
            {
                private readonly string directory;
                public DirectoryContext(string directory) : base(isCollectible: false) => this.directory = directory;

                protected override Assembly Load(AssemblyName name)
                {
                    if (name.Name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) || name.Name.StartsWith("System.", StringComparison.Ordinal))
                        return null;
                    var path = System.IO.Path.Combine(directory, name.Name + ".dll");
                    return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
                }
            }
        }
    }
}
