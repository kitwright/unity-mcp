// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
        // The baseline's classes with extension methods, by the row that marks each; and the ones the slim compile does not see as such.
        private Dictionary<string, int> extensionClasses;
        private HashSet<string> hiddenExtensions = new HashSet<string>();
        // The types each deleted file declared: the parts of them in other files are edited types as well.
        private readonly Dictionary<string, HashSet<string>> deleted = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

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
        private static readonly ConcurrentDictionary<string, ((long, long) Stamp, MetadataReference Reference)> SharedReferences =
            new ConcurrentDictionary<string, ((long, long), MetadataReference)>(StringComparer.OrdinalIgnoreCase);

        public AssemblyBuild(Rsp rsp) => Rsp = rsp;

        internal static MetadataReference SharedReference(string path)
        {
            var file = new FileInfo(path);
            var stamp = (file.LastWriteTimeUtc.Ticks, file.Length);
            if (SharedReferences.TryGetValue(path, out var hit) && hit.Stamp == stamp) return hit.Reference;
            var created = MetadataReference.CreateFromFile(path);
            SharedReferences[path] = (stamp, created);
            return created;
        }

        // Unity can recompile a referenced assembly and not this one (this one's compile failed): what was read at Load is then
        // the old copy, and code using what the other one gained reads as an error. True when a reference changed.
        public bool ReloadReferences()
        {
            var references = Rsp.References.Select(r => SharedReference(Rsp.Resolve(ToRealDll(r)))).ToArray();
            if (references.SequenceEqual(Compilation.ExternalReferences)) return false;
            Compilation = Compilation.WithReferences(references);
            slim = null;
            mainResolver = verifyResolver = null;
            return true;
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
            // Side by side: a virus scanner holds each dll's first read for tens of milliseconds, and a project references hundreds.
            var references = new MetadataReference[Rsp.References.Count];
            Parallel.For(0, references.Length, i => references[i] = SharedReference(Rsp.Resolve(ToRealDll(Rsp.References[i]))));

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
            var edited = new HashSet<string>(editedPaths.Where(treesByPath.ContainsKey), StringComparer.OrdinalIgnoreCase);
            var files = new HashSet<string>(edited, StringComparer.OrdinalIgnoreCase);
            if (lastEdited != null && lastEdited.IsSubsetOf(edited)) files.UnionWith(lastFiles.Where(treesByPath.ContainsKey));
            else Covered.Clear();
            foreach (var name in deleted.Values.SelectMany(names => names))
                if (filesOfType.TryGetValue(name, out var others)) files.UnionWith(others);
            for (var round = 0; ; round++)
            {
                var image = EmitSlimFiles(files, baseline, out errors, out var neverTrue);
                if (!WidenBySplitTypes(files, image == null ? errors : neverTrue))
                {
                    if (image != null) (lastEdited, lastFiles) = (edited, files);
                    return image;
                }
                if (round == MaxWidenings || files.Count > MaxSlimFiles) return null;
            }
        }

        // Edits pile up until Unity compiles, and each one needs the files the one before it was widened to: finding them again took a build per round.
        private HashSet<string> lastEdited, lastFiles;

        // The changes whose effect outside the edited files is in the files the builds start from (PatchResult.Reaches).
        public readonly HashSet<string> Covered = new HashSet<string>();

        // The next slim build compiles the files these changes reach as well. False when that is no help: they are in already, too many, or not known.
        public bool Cover(Dictionary<string, (string Type, string Mention)> reached)
        {
            if (reached.Keys.All(Covered.Contains)) return false;
            var files = new HashSet<string>(lastFiles, StringComparer.OrdinalIgnoreCase);
            foreach (var (type, mention) in reached.Values)
            {
                if (type != null) files.UnionWith(filesOfType.TryGetValue(type, out var declaring) ? declaring : new HashSet<string>());
                else if (mention == null) return false;
                else files.UnionWith(FilesNaming(mention));
            }
            if (files.Count > MaxSlimFiles) return false;
            lastFiles = files;
            Covered.UnionWith(reached.Keys);
            return true;
        }

        // A slim build finds a type whose file was deleted in the baseline, and would compile what no longer compiles.
        public bool UsesDeletedType(byte[] baseline)
        {
            baseline = Befriended(baseline);
            extensionClasses ??= ExtensionClasses(baseline);
            var gone = deleted.Values.SelectMany(names => names).Where(n => !filesOfType.TryGetValue(n, out var declaring) || declaring.Count == 0).ToList();
            // An extension method is called without the name of its class.
            return gone.Any(n => extensionClasses.ContainsKey(n) || FilesNaming(n.Substring(n.LastIndexOf('.') + 1)).Any());
        }

        private IEnumerable<string> FilesNaming(string name)
        {
            var word = new Regex(@"\b" + Regex.Escape(name) + @"\b");
            return treesByPath.Where(t => t.Value.ToString() is var text && text.Contains(name, StringComparison.Ordinal) && word.IsMatch(text)).Select(t => t.Key);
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
            "CS0019", "CS0029", "CS0030", "CS0039", "CS0115", NeverOfType, "CS0123", "CS0266", "CS0311", "CS0407", "CS0411", "CS0508", "CS0535", "CS0738", "CS1503", "CS1715", "CS1929", "CS8121",
        };

        // What it says when the code reaches the baseline's copy and wants a member as the source has it: as a rule a plain mistake.
        private static readonly HashSet<string> MemberErrors = new HashSet<string> { "CS0103", "CS0117", "CS0122", "CS0200", "CS1061", "CS1501", "CS1739", "CS7036" };

        // The member that still speaks of the baseline's copy belongs to a type that was left out: with its file in, it speaks
        // of the source. False when no error names such a type, so that building again would fail the same way.
        private bool WidenBySplitTypes(HashSet<string> files, List<Diagnostic> errors)
        {
            if (errors.Count == 0) return false;
            var before = files.Count;
            bool Declares(INamedTypeSymbol type, out HashSet<string> declaring) => filesOfType.TryGetValue(FullName(type), out declaring);
            foreach (var withBases in new[] { false, true })
            {
                foreach (var group in errors.Where(e => (SplitTypeErrors.Contains(e.Id) || MemberErrors.Contains(e.Id)) && e.Location.SourceTree != null).GroupBy(e => e.Location.SourceTree).ToList())
                {
                    var model = slim.GetSemanticModel(group.Key);
                    var root = group.Key.GetRoot();
                    foreach (var error in group)
                    {
                        var types = TypesAround(model, root.FindNode(error.Location.SourceSpan)).SelectMany(t => withBases ? Bases(t) : new[] { t })
                            .Where(t => t.ContainingAssembly?.Name == Rsp.AssemblyName).ToList();
                        // Worth a build only when the baseline's copy of a type that is compiled here is really in it.
                        if ((withBases || MemberErrors.Contains(error.Id)) && !types.Any(t => Declares(t, out var own) && own.Overlaps(files))) continue;
                        foreach (var type in types)
                            if (Declares(type, out var declaring)) files.UnionWith(declaring);
                    }
                }
                if (files.Count > before) return true;
            }
            return false;
        }

        private static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type)
        {
            for (var t = type; t != null; t = t.BaseType) yield return t;
            foreach (var i in type.AllInterfaces) yield return i;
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

            baseline = Befriended(baseline);
            extensionClasses ??= ExtensionClasses(baseline);
            var hidden = names.Where(extensionClasses.ContainsKey).ToHashSet();
            if (slim == null || !hidden.SetEquals(hiddenExtensions))
            {
                hiddenExtensions = hidden;
                baselineReference = MetadataReference.CreateFromImage(HideExtensions(baseline, hidden));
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

        private byte[] befriendedFrom, befriended;

        // The dll Unity compiled names no friend; the copy that does is only ever a reference, so its tokens do not matter.
        private byte[] Befriended(byte[] image)
        {
            if (image == befriendedFrom) return befriended;
            using var module = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(image), new Mono.Cecil.ReaderParameters { AssemblyResolver = CecilResolver(false) });
            const string name = "System.Runtime.CompilerServices.InternalsVisibleToAttribute";
            var result = image;
            if (!module.Assembly.CustomAttributes.Any(a => a.AttributeType.FullName == name && a.ConstructorArguments[0].Value as string == SlimName))
            {
                var type = new Mono.Cecil.TypeReference("System.Runtime.CompilerServices", "InternalsVisibleToAttribute", module, module.TypeSystem.CoreLibrary);
                var constructor = new Mono.Cecil.MethodReference(".ctor", module.TypeSystem.Void, type) { HasThis = true };
                constructor.Parameters.Add(new Mono.Cecil.ParameterDefinition(module.TypeSystem.String));
                var attribute = new Mono.Cecil.CustomAttribute(constructor);
                attribute.ConstructorArguments.Add(new Mono.Cecil.CustomAttributeArgument(module.TypeSystem.String, SlimName));
                module.Assembly.CustomAttributes.Add(attribute);
                using var written = new MemoryStream();
                module.Write(written);
                result = written.ToArray();
            }
            (befriendedFrom, befriended) = (image, result);
            return result;
        }

        // What Unity's own compiler wrote for these sources, so that the baseline need not be emitted a second time. Null when
        // that dll is not the loaded one (another MVID than ScriptAssemblies) or a source was saved after it, `restored` aside.
        public Image UnityBaseline(ICollection<string> restored = null)
        {
            var dll = Rsp.Resolve(Rsp.Out);
            var pdb = Path.ChangeExtension(dll, ".pdb");
            var loaded = Path.Combine(Rsp.ProjectRoot, "Library", "ScriptAssemblies", Rsp.AssemblyName + ".dll");
            if (!File.Exists(dll) || !File.Exists(pdb) || !File.Exists(loaded)) return null;
            if (NotIn(dll, Rsp.Sources.Select(Rsp.Resolve)).Any(f => restored?.Contains(f) != true)) return null;
            var image = new Image { Pe = File.ReadAllBytes(dll), Pdb = File.ReadAllBytes(pdb) };
            var written = File.ReadAllBytes(loaded);
            if (!written.AsSpan().SequenceEqual(image.Pe)) image.Loaded = written;
            return Mvid(image.Pe) == Mvid(written) ? image : null;
        }

        private static readonly TimeSpan LongestCompile = TimeSpan.FromMinutes(5);

        // The sources whose saved text a dll does not hold. Undoing an edit or switching branches and back leaves a file newer than
        // the dll with the text it was compiled from: Unity compiles nothing then, so the time alone would refuse every edit for good.
        // And a file saved while the compiler ran is older than the dll without being in it; one the debug info does not name
        // (an older compiler leaves out a file with no code) is taken by its time.
        public static List<string> NotIn(string dll, IEnumerable<string> sources)
        {
            var written = File.GetLastWriteTimeUtc(dll);
            var pdb = Path.ChangeExtension(dll, ".pdb");
            if (!File.Exists(pdb)) return sources.Where(f => File.GetLastWriteTimeUtc(f) > written).ToList();
            var late = sources.Where(f => File.GetLastWriteTimeUtc(f) > written - LongestCompile).ToList();
            if (late.Count == 0) return late;
            var compiled = Compiled(pdb);
            return late.Where(f => compiled.Contains(Path.GetFileName(f)) ? !IsIn(compiled, f, File.ReadAllBytes(f)) : File.GetLastWriteTimeUtc(f) > written).ToList();
        }

        // The one of these texts that the dll was compiled from; null when it is none of them.
        public static string TextIn(string dll, string source, IEnumerable<string> texts)
        {
            var pdb = Path.ChangeExtension(dll, ".pdb");
            if (!File.Exists(pdb)) return null;
            var compiled = Compiled(pdb);
            return texts.FirstOrDefault(t => t != null && Encoding.UTF8.GetBytes(t) is var bytes
                && (IsIn(compiled, source, bytes) || IsIn(compiled, source, Encoding.UTF8.GetPreamble().Concat(bytes).ToArray())));
        }

        // Each source's file name, and that name with the hash of the text that was compiled.
        private static HashSet<string> Compiled(string pdb)
        {
            var compiled = new HashSet<string>();
            using var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdb));
            var reader = provider.GetMetadataReader();
            foreach (var handle in reader.Documents)
            {
                var name = Path.GetFileName(reader.GetString(reader.GetDocument(handle).Name));
                compiled.Add(name);
                compiled.Add(name + Convert.ToHexString(reader.GetBlobBytes(reader.GetDocument(handle).Hash)));
            }
            return compiled;
        }

        private static bool IsIn(HashSet<string> compiled, string source, byte[] bytes) =>
            compiled.Contains(Path.GetFileName(source) + Convert.ToHexString(SHA1.HashData(bytes)))
            || compiled.Contains(Path.GetFileName(source) + Convert.ToHexString(SHA256.HashData(bytes)));

        private static Guid Mvid(byte[] image)
        {
            using var pe = new PEReader(new MemoryStream(image));
            var reader = pe.GetMetadataReader();
            return reader.GetGuid(reader.GetModuleDefinition().Mvid);
        }

        private static Dictionary<string, int> ExtensionClasses(byte[] image)
        {
            using var pe = new PEReader(new MemoryStream(image));
            var reader = pe.GetMetadataReader();
            var found = new Dictionary<string, int>();
            foreach (var handle in reader.CustomAttributes)
            {
                var attribute = reader.GetCustomAttribute(handle);
                if (attribute.Parent.Kind != HandleKind.TypeDefinition || !IsExtensionMark(reader, attribute)) continue;
                var type = reader.GetTypeDefinition((TypeDefinitionHandle)attribute.Parent);
                var ns = reader.GetString(type.Namespace);
                found[(ns.Length > 0 ? ns + "." : "") + reader.GetString(type.Name)] = MetadataTokens.GetRowNumber(handle);
            }
            return found;
        }

        private static bool IsExtensionMark(MetadataReader reader, CustomAttribute attribute) =>
            attribute.Constructor.Kind == HandleKind.MemberReference
            && reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent is { Kind: HandleKind.TypeReference } parent
            && reader.StringComparer.Equals(reader.GetTypeReference((TypeReferenceHandle)parent).Name, "ExtensionAttribute");

        // An extension method is looked up in every class that has one, and a class in source does not hide the baseline's copy
        // of it there: every call would be ambiguous (CS0121). The copy's mark becomes some other attribute, in place.
        private byte[] HideExtensions(byte[] image, HashSet<string> classes)
        {
            if (classes.Count == 0) return image;
            using var pe = new PEReader(new MemoryStream(image));
            var reader = pe.GetMetadataReader();
            var other = reader.CustomAttributes.FirstOrDefault(h => !IsExtensionMark(reader, reader.GetCustomAttribute(h)));
            if (other.IsNil) return image;
            var start = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.CustomAttribute);
            var size = reader.GetTableRowSize(TableIndex.CustomAttribute);
            // A row is the parent, then the constructor and the arguments. The parent is one of the tables below and takes
            // five bits to say which (ECMA-335 II.24.2.6).
            var parent = AttributeParents.Any(t => reader.GetTableRowCount(t) >= 1 << 11) ? 4 : 2;
            var patched = (byte[])image.Clone();
            foreach (var name in classes)
                Buffer.BlockCopy(image, start + (MetadataTokens.GetRowNumber(other) - 1) * size + parent, patched, start + (extensionClasses[name] - 1) * size + parent, size - parent);
            return patched;
        }

        private static readonly TableIndex[] AttributeParents =
        {
            TableIndex.MethodDef, TableIndex.Field, TableIndex.TypeRef, TableIndex.TypeDef, TableIndex.Param, TableIndex.InterfaceImpl, TableIndex.MemberRef,
            TableIndex.Module, TableIndex.DeclSecurity, TableIndex.Property, TableIndex.Event, TableIndex.StandAloneSig, TableIndex.ModuleRef, TableIndex.TypeSpec,
            TableIndex.Assembly, TableIndex.AssemblyRef, TableIndex.File, TableIndex.ExportedType, TableIndex.ManifestResource, TableIndex.GenericParam,
            TableIndex.GenericParamConstraint, TableIndex.MethodSpec,
        };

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

        // The first source that has a method body, with a statement added: an unchanged file makes no patch, and so would
        // leave half of the path cold. A null edit when no source has one.
        public (string Path, string Edit) WarmUpEdit()
        {
            foreach (var path in Rsp.Sources.Select(Rsp.Resolve))
            {
                if (!treesByPath.TryGetValue(path, out var tree)) continue;
                var body = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Body != null)?.Body;
                if (body != null) return (path, tree.GetText().ToString().Insert(body.OpenBraceToken.Span.End, "global::System.GC.KeepAlive(null);"));
            }
            return (Rsp.Resolve(Rsp.Sources[0]), null);
        }

        // csc adds the default version resource; Compilation.Emit only does when asked.
        public string CurrentText(string fullPath) =>
            treesByPath.TryGetValue(fullPath, out var tree) ? tree.GetText().ToString() : null;

        // Takes out a file that was never there for good, unlike a deletion.
        public void Unadd(string fullPath)
        {
            SetSource(fullPath, null);
            deleted.Remove(fullPath);
        }

        // null text removes the file; an unknown path adds it.
        public void SetSource(string fullPath, string text)
        {
            treesByPath.TryGetValue(fullPath, out var old);
            // A file that goes leaves lastFiles for good, also when it comes back as it was.
            if (text == null || old == null) Covered.Clear();
            if (text == null)
            {
                if (old == null) return;
                Compilation = Compilation.RemoveSyntaxTrees(old);
                treesByPath.Remove(fullPath);
                deleted[fullPath] = declared[fullPath];
                RemoveFromIndex(fullPath);
                return;
            }
            var updated = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), ParseOptions, fullPath);
            Compilation = old == null ? Compilation.AddSyntaxTrees(updated) : Compilation.ReplaceSyntaxTree(old, updated);
            treesByPath[fullPath] = updated;
            deleted.Remove(fullPath);
            IndexTypes(updated);
        }

        private void RemoveFromIndex(string path)
        {
            if (!declared.Remove(path, out var old)) return;
            foreach (var name in old)
                if (filesOfType.TryGetValue(name, out var set)) set.Remove(path);
        }

        public EmitResult Emit(Stream pe, Stream pdb) => EmitFrom(TakeGenerated(), pe, pdb);

        // What a snippet is compiled against: with what the generators last made of it, or a member they wrote reads as missing.
        public Compilation Source => Compilation.AddSyntaxTrees(generatedTrees);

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
