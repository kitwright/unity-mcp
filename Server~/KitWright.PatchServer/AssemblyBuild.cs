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
        // Held only from RunGenerators to the emit after it: once emitted it keeps every bound symbol of the assembly alive.
        private Compilation generatedCompilation;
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
            generatedCompilation = output;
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
            for (var round = 0; ; round++)
            {
                var image = EmitSlimFiles(files, baseline, out errors, out var neverTrue);
                if (!WidenBySplitTypes(files, image == null ? errors : neverTrue)) return image;
                if (round == MaxWidenings || files.Count > MaxSlimFiles) return null;
            }
        }

        private const int MaxWidenings = 8;
        // Past this the whole assembly is not much slower, and its answer needs no check.
        private const int MaxSlimFiles = 200;

        // Only a warning, but the test is compiled away: `mechanic is Mask` is false for good when Mask is the baseline's
        // and its base class the source's.
        private const string NeverOfType = "CS0184";

        // What the compiler says when a type exists twice, as the source of an edited file and as the baseline's: `Foo` is not `Foo`.
        private static readonly HashSet<string> SplitTypeErrors = new HashSet<string>
        {
            "CS0019", "CS0029", "CS0030", "CS0039", "CS0115", NeverOfType, "CS0123", "CS0266", "CS0311", "CS0407", "CS0411", "CS0508", "CS0535", "CS0738", "CS1503", "CS1929", "CS8121",
        };

        // The member that still speaks of the baseline's copy belongs to a type that was left out: with its file in, it speaks
        // of the source. False when no error names such a type, so that building again would fail the same way.
        private bool WidenBySplitTypes(HashSet<string> files, List<Diagnostic> errors)
        {
            if (errors.Count == 0) return false;
            var before = files.Count;
            foreach (var group in errors.Where(e => SplitTypeErrors.Contains(e.Id) && e.Location.SourceTree != null).GroupBy(e => e.Location.SourceTree))
            {
                var model = slim.GetSemanticModel(group.Key);
                var root = group.Key.GetRoot();
                foreach (var error in group)
                    foreach (var type in TypesAround(model, root.FindNode(error.Location.SourceSpan)))
                    {
                        if (type.ContainingAssembly?.Name != Rsp.AssemblyName) continue;
                        if (filesOfType.TryGetValue(FullName(type), out var declaring)) files.UnionWith(declaring);
                    }
            }
            return files.Count > before;
        }

        private static IEnumerable<INamedTypeSymbol> TypesAround(SemanticModel model, SyntaxNode at)
        {
            var found = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var scopes = new Queue<SyntaxNode>();
            var seen = new HashSet<SyntaxNode>();
            void Enter(SyntaxNode node)
            {
                var scope = node.AncestorsAndSelf().FirstOrDefault(n => n is StatementSyntax and not BlockSyntax || n is MemberDeclarationSyntax || n is BaseListSyntax);
                if (scope is TypeDeclarationSyntax type) scope = type.BaseList;
                if (scope != null && seen.Add(scope)) scopes.Enqueue(scope);
            }
            void Add(ISymbol symbol)
            {
                switch (symbol)
                {
                    case null: return;
                    case IArrayTypeSymbol array: Add(array.ElementType); return;
                    case INamedTypeSymbol named:
                        if (!found.Add(named.OriginalDefinition)) return;
                        foreach (var argument in named.TypeArguments) Add(argument);
                        return;
                    // Where a local got its type from is in the statement that declares it.
                    case ILocalSymbol local:
                        foreach (var reference in local.DeclaringSyntaxReferences) Enter(reference.GetSyntax());
                        Add(local.Type);
                        return;
                    default: Add(symbol.ContainingType); return;
                }
            }

            Enter(at);
            // An override that matches nothing: the signature it should match is a base type's.
            var member = at.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault();
            if (member != null)
                for (var type = (model.GetDeclaredSymbol(member) as ISymbol)?.ContainingType?.BaseType; type != null; type = type.BaseType) Add(type);

            while (scopes.Count > 0)
                foreach (var node in scopes.Dequeue().DescendantNodesAndSelf().Where(n => n is ExpressionSyntax))
                {
                    var info = model.GetSymbolInfo(node);
                    Add(info.Symbol);
                    foreach (var candidate in info.CandidateSymbols) Add(candidate);
                    Add(model.GetTypeInfo(node).Type);
                }
            return found.OfType<INamedTypeSymbol>();
        }

        // As DeclaredTypes names it.
        private static string FullName(INamedTypeSymbol type)
        {
            var name = type.Name;
            for (var outer = type.ContainingType; outer != null; outer = outer.ContainingType) name = outer.Name + "." + name;
            return type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + name : name;
        }

        private Image EmitSlimFiles(HashSet<string> files, byte[] baseline, out List<Diagnostic> errors, out List<Diagnostic> neverTrue)
        {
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
            foreach (var generated in generatedTrees)
            {
                if (!generatedDeclared.TryGetValue(generated, out var mine)) generatedDeclared[generated] = mine = DeclaredTypes(generated);
                if (mine.Overlaps(names)) trees.Add(generated);
            }

            if (slim == null)
            {
                baselineReference = MetadataReference.CreateFromImage(baseline);
                var options = Compilation.Options.WithSpecificDiagnosticOptions(
                    Compilation.Options.SpecificDiagnosticOptions.SetItem("CS0436", ReportDiagnostic.Suppress).SetItem(NeverOfType, ReportDiagnostic.Warn));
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
            neverTrue = result.Diagnostics.Where(d => d.Id == NeverOfType).ToList();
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

        public EmitResult Emit(Stream pe, Stream pdb) => EmitFrom(TakeGenerated(), pe, pdb);

        private Compilation TakeGenerated()
        {
            var taken = generatedCompilation ?? throw new InvalidOperationException("RunGenerators comes before every emit");
            generatedCompilation = null;
            return taken;
        }

        // Compiles against the edited source of other assemblies instead of their loaded dlls, so a member they gained resolves.
        public Image EmitAgainst(IEnumerable<AssemblyBuild> dependencies, out List<Diagnostic> errors)
        {
            var compilation = TakeGenerated();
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

        private EmitResult EmitFrom(Compilation compilation, Stream pe, Stream pdb, CancellationToken cancel = default) =>
            compilation.Emit(pe, pdb,
                win32Resources: compilation.CreateDefaultWin32Resources(versionResource: true, noManifest: Rsp.Target != "exe", manifestContents: null, iconInIcoFormat: null),
                options: new EmitOptions(
                debugInformationFormat: DebugInformationFormat.PortablePdb,
                pdbFilePath: Rsp.Resolve(Path.ChangeExtension(Rsp.Out, ".pdb")),
                runtimeMetadataVersion: Rsp.RuntimeMetadataVersion), cancellationToken: cancel);

        // A compilation and a generator driver never change, so another thread can build the whole assembly of this
        // moment while the server goes on editing.
        public (Compilation compilation, GeneratorDriver driver) Snapshot() => (Compilation, driver);

        public Image EmitSnapshot((Compilation compilation, GeneratorDriver driver) snapshot, CancellationToken cancel, out List<Diagnostic> errors)
        {
            snapshot.driver.RunGeneratorsAndUpdateCompilation(snapshot.compilation, out var output, out _, cancel);
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = EmitFrom(output, pe, pdb, cancel);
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
