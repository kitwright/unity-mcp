// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace KitWright.PatchServer
{
    internal sealed class Detour
    {
        public int Token;
        public List<string> Instantiations = new List<string>();
        public string Original;
        public string HolderMethod;
        public bool Callers;
        public bool Reads;
    }

    internal sealed class Image
    {
        public byte[] Pe;
        public byte[] Pdb;
        public byte[] Loaded;
    }

    internal sealed class BaselineModule
    {
        public readonly ModuleDefinition Module;
        public readonly Dictionary<string, TypeDefinition> Types = new Dictionary<string, TypeDefinition>();
        private readonly Image image;
        private Dictionary<int, List<int>> callers;
        private HashSet<int> genericCallers;
        private HashSet<int> burst;
        private Dictionary<int, int> loadedTokens;
        private readonly HashSet<string> rewritten = new HashSet<string>();

        public BaselineModule(Image image, IAssemblyResolver resolver)
        {
            this.image = image;
            Module = PatchBuilder.ReadModule(image, resolver);
            foreach (var t in PatchBuilder.AllTypes(Module.Types)) Types[t.FullName] = t;
        }

        public IReadOnlyList<int> CallersOf(int token)
        {
            if (callers == null) IndexCallers();
            return callers.TryGetValue(token, out var list) ? list : (IReadOnlyList<int>)Array.Empty<int>();
        }

        public bool InBurstCode(int token)
        {
            if (burst == null)
            {
                burst = new HashSet<int>();
                var queue = new Queue<MethodDefinition>(Types.Values.SelectMany(t => t.Methods).Where(PatchBuilder.IsBurstCompiled));
                while (queue.Count > 0)
                {
                    var method = queue.Dequeue();
                    if (!burst.Add(method.MetadataToken.ToInt32()) || !method.HasBody) continue;
                    foreach (var ins in method.Body.Instructions)
                        if (ins.Operand is FieldDefinition field) burst.Add(field.MetadataToken.ToInt32());
                        else if (ins.Operand is MethodReference reference && OwnMethod(reference) is MethodDefinition called) queue.Enqueue(called);
                }
            }
            return burst.Contains(token);
        }

        private static MethodDefinition OwnMethod(MethodReference reference)
        {
            var element = reference is GenericInstanceMethod gim ? gim.ElementMethod : reference;
            if (element is MethodDefinition target) return target;
            if (!(element.DeclaringType.GetElementType() is TypeDefinition)) return null;
            try { return element.Resolve(); }
            catch (Exception) { return null; }
        }

        public bool IsGenericCaller(int methodToken)
        {
            if (callers == null) IndexCallers();
            return genericCallers.Contains(methodToken);
        }

        public int LoadedToken(MethodDefinition method)
        {
            ReadLoaded();
            var token = method.MetadataToken.ToInt32();
            return loadedTokens.TryGetValue(token, out var loaded) ? loaded : image.Loaded == null ? token : 0;
        }

        // shortcut: the first use of such a member by a type that had none goes unnoticed, until the post-processors run on a patch.
        public bool IsPostProcessed(MethodDefinition edited)
        {
            ReadLoaded();
            return rewritten.Count > 0 && (rewritten.Contains(edited.DeclaringType.FullName) || Uses(edited).Any(rewritten.Contains));
        }

        private void ReadLoaded()
        {
            if (loadedTokens != null) return;
            loadedTokens = new Dictionary<int, int>();
            if (image.Loaded == null) return;
            static string Key(MethodDefinition m) => m.FullName + "`" + m.GenericParameters.Count;
            static IEnumerable<string> Code(MethodDefinition m) =>
                m.HasBody ? m.Body.Instructions.Select(i => i.OpCode.Name + " " + (i.Operand is Instruction || i.Operand is Instruction[] ? "" : i.Operand is MemberReference r ? r.FullName : i.Operand)) : Array.Empty<string>();
            using var compiled = PatchBuilder.ReadModule(new Image { Pe = image.Pe }, null);
            using var loaded = PatchBuilder.ReadModule(new Image { Pe = image.Loaded }, null);
            var now = PatchBuilder.AllTypes(loaded.Types).ToDictionary(t => t.FullName);
            foreach (var type in PatchBuilder.AllTypes(compiled.Types))
            {
                if (!now.TryGetValue(type.FullName, out var written)) { rewritten.Add(type.FullName); continue; }
                var methods = written.Methods.ToLookup(Key);
                var same = written.Methods.Count == type.Methods.Count;
                foreach (var method in type.Methods)
                {
                    var match = methods[Key(method)].FirstOrDefault();
                    if (match != null) loadedTokens[method.MetadataToken.ToInt32()] = match.MetadataToken.ToInt32();
                    same = same && match != null && Code(method).SequenceEqual(Code(match));
                }
                if (same) continue;
                rewritten.Add(type.FullName);
                rewritten.UnionWith(type.Methods.SelectMany(Uses).Except(written.Methods.SelectMany(Uses)));
            }
        }

        private static IEnumerable<string> Uses(MethodDefinition m) =>
            m.HasBody ? m.Body.Instructions.Select(i => i.Operand).OfType<MemberReference>().Where(r => r.DeclaringType != null && !(r is TypeReference)).Select(PatchBuilder.UseKey) : Array.Empty<string>();

        private void IndexCallers()
        {
            var index = new Dictionary<int, List<int>>();
            var generic = new HashSet<int>();
            using var scan = PatchBuilder.ReadModule(new Image { Pe = image.Pe }, null);
            foreach (var type in PatchBuilder.AllTypes(scan.Types))
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody) continue;
                    var genericCaller = type.HasGenericParameters || method.HasGenericParameters;
                    void Add(MetadataToken used)
                    {
                        var key = used.ToInt32();
                        if (!index.TryGetValue(key, out var list)) index[key] = list = new List<int>();
                        if (!list.Contains(method.MetadataToken.ToInt32())) list.Add(method.MetadataToken.ToInt32());
                        if (genericCaller) generic.Add(method.MetadataToken.ToInt32());
                    }
                    foreach (var ins in method.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Ldsfld && ins.Operand is FieldDefinition { IsInitOnly: true } read && !(method.IsConstructor && method.IsStatic)) Add(read.MetadataToken);
                        if (ins.OpCode != OpCodes.Newobj && ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                        if (!(ins.Operand is MethodReference reference) || !(OwnMethod(reference) is MethodDefinition target)) continue;
                        if ((PatchBuilder.IsInlineCandidate(target) && !(target.IsVirtual && !target.IsFinal && ins.OpCode == OpCodes.Callvirt)) || (genericCaller ? PatchBuilder.IsSmallConstructor(target)
                                : (target.IsConstructor && !target.IsStatic) || target.HasGenericParameters || target.DeclaringType.HasGenericParameters))
                            Add(target.MetadataToken);
                    }
                }
            }
            callers = index;
            genericCallers = generic;
        }
    }

    internal sealed class BaselineResolver : IAssemblyResolver
    {
        private readonly AssemblyDefinition baseline;
        private readonly IAssemblyResolver fallback;

        public BaselineResolver(AssemblyDefinition baseline, IAssemblyResolver fallback)
        {
            this.baseline = baseline;
            this.fallback = fallback ?? new DefaultAssemblyResolver();
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name) =>
            name.Name == baseline.Name.Name ? baseline : fallback.Resolve(name);

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters) =>
            name.Name == baseline.Name.Name ? baseline : fallback.Resolve(name, parameters);

        public void Dispose() { }
    }

    internal sealed class EarlierType
    {
        public string Digest;
        public string Assembly;
        public Version Version;
        public string Path;
    }

    internal sealed class Carried
    {
        public readonly ISet<string> RanInits;
        public readonly IReadOnlyDictionary<string, EarlierType> Types;
        public Func<string, IEnumerable<string>> ClosedElsewhere;

        public Carried(IEnumerable<string> ranInits = null, IReadOnlyDictionary<string, EarlierType> types = null)
        {
            RanInits = new HashSet<string>(ranInits ?? new string[0]);
            Types = types == null ? new Dictionary<string, EarlierType>() : new Dictionary<string, EarlierType>(types.ToDictionary(p => p.Key, p => p.Value));
        }
    }

    internal sealed class PatchResult
    {
        public bool NeedsFull;
        public string FullReason;
        public readonly Dictionary<string, (string Type, string Mention)> Reaches = new Dictionary<string, (string, string)>();
        public string Verdict;
        public readonly List<string> Partial = new List<string>();
        public readonly List<string> Unsupported = new List<string>();
        public readonly List<string> Members = new List<string>();
        public readonly List<Detour> Detours = new List<Detour>();
        public readonly SortedDictionary<string, string> Digests = new SortedDictionary<string, string>(StringComparer.Ordinal);
        public readonly List<string> StaticInits = new List<string>();
        public readonly List<string> FieldDefaults = new List<string>();
        public readonly List<string> FieldInitializers = new List<string>();
        public readonly List<string> FieldCarryOvers = new List<string>();
        public readonly List<string> UnityMessages = new List<string>();
        public string HolderType;
        public string PatchAssembly;
        public Version PatchVersion;
        public readonly Dictionary<string, string> NewMethodHolders = new Dictionary<string, string>();
        public readonly Dictionary<string, string> OpenHolders = new Dictionary<string, string>();
        public readonly Dictionary<string, string> Renamed = new Dictionary<string, string>();
        public readonly Dictionary<string, string> NewTypes = new Dictionary<string, string>();
        public readonly Dictionary<string, string> Requires = new Dictionary<string, string>();
        public byte[] Dll;
        public byte[] Pdb;

        public string Summary()
        {
            IEnumerable<string> Sorted(IEnumerable<string> items) => items.OrderBy(x => x, StringComparer.Ordinal);
            return string.Join("|", new[] { Verdict }
                .Concat(Sorted(Members.Select(PatchBuilder.Normalize))).Concat(new[] { "--" })
                .Concat(Sorted(Partial)).Concat(new[] { "--" })
                .Concat(Sorted(Unsupported)).Concat(new[] { "--" })
                .Concat(Sorted(Detours.Select(d => d.Original))).Concat(new[] { "--" })
                .Concat(Sorted(FieldDefaults)).Concat(Sorted(FieldInitializers.Select(f => f.Substring(0, f.LastIndexOf('\t')))))
                .Concat(Sorted(FieldCarryOvers))
                .Concat(Sorted(StaticInits.Select(s => s.Substring(0, s.LastIndexOf('\t')))))
                .Concat(Sorted(UnityMessages.Select(u => u.Substring(0, u.LastIndexOf('\t')))))
                .Concat(Digests.Select(d => d.Key + "=" + d.Value)));
        }
    }

    internal sealed partial class PatchBuilder
    {
        public const string RuntimeAssembly = "KitWright.HotReload.Editor";

        private readonly ModuleDefinition a;
        private readonly ModuleDefinition p;
        private readonly string assemblyName;
        private readonly int seq;
        private readonly PatchResult result = new PatchResult();

        private readonly bool slim;
        private ISet<string> covered;
        private readonly BaselineModule baselineModule;
        private readonly Image baselineImage;
        private Func<string, bool> usedByOthers;
        private Func<string, IEnumerable<string>> closedElsewhere;
        private IReadOnlyDictionary<string, PatchResult> dependencies;
        private ISet<string> ranInits = new HashSet<string>();
        private IReadOnlyDictionary<string, EarlierType> earlierTypes = new Dictionary<string, EarlierType>();
        private readonly Dictionary<TypeDefinition, EarlierType> reusedTypes = new Dictionary<TypeDefinition, EarlierType>();
        private readonly Dictionary<TypeDefinition, TypeReference> reusedRefs = new Dictionary<TypeDefinition, TypeReference>();
        private readonly List<MethodDefinition> rejit = new List<MethodDefinition>();
        private readonly HashSet<MethodDefinition> inlineWalked = new HashSet<MethodDefinition>();
        private readonly HashSet<MethodDefinition> readonlyReaders = new HashSet<MethodDefinition>();
        private readonly List<MethodDefinition> bridged = new List<MethodDefinition>();
        private Dictionary<string, TypeDefinition> aTypes = new Dictionary<string, TypeDefinition>();
        private readonly HashSet<TypeDefinition> existing = new HashSet<TypeDefinition>();
        private readonly HashSet<TypeDefinition> grownStateMachines = new HashSet<TypeDefinition>();
        private readonly Dictionary<MethodDefinition, MethodDefinition> holders = new Dictionary<MethodDefinition, MethodDefinition>();
        private readonly HashSet<MethodDefinition> newMethods = new HashSet<MethodDefinition>();
        private readonly HashSet<FieldDefinition> newFields = new HashSet<FieldDefinition>();
        private readonly List<MethodDefinition> staticCtorsToRun = new List<MethodDefinition>();
        private readonly Dictionary<TypeDefinition, TypeReference> externalTypes = new Dictionary<TypeDefinition, TypeReference>();
        private Dictionary<TypeDefinition, TypeDefinition> typeMap;
        private readonly Dictionary<MethodDefinition, Dictionary<GenericParameter, GenericParameter>> holderGenerics =
            new Dictionary<MethodDefinition, Dictionary<GenericParameter, GenericParameter>>();
        private Dictionary<GenericParameter, GenericParameter> currentGenerics;
        private readonly List<string> sharedBodyConflicts = new List<string>();
        private readonly Dictionary<MethodDefinition, List<string>> sharedConflicts = new Dictionary<MethodDefinition, List<string>>();
        private readonly HashSet<MethodDefinition> callSiteRetargeted = new HashSet<MethodDefinition>();
        private readonly List<(MethodDefinition removed, TypeDefinition type, MethodDefinition overridden)> removedStubs =
            new List<(MethodDefinition, TypeDefinition, MethodDefinition)>();
        private readonly List<FieldDefinition> removedInitializers = new List<FieldDefinition>();
        private readonly HashSet<FieldDefinition> retypedFields = new HashSet<FieldDefinition>();
        private readonly HashSet<MethodDefinition> newConstructors = new HashSet<MethodDefinition>();
        private readonly Dictionary<MethodDefinition, MethodDefinition> factories = new Dictionary<MethodDefinition, MethodDefinition>();
        private readonly Dictionary<MethodDefinition, MethodDefinition> overrideBase = new Dictionary<MethodDefinition, MethodDefinition>();
        private readonly Dictionary<MethodDefinition, List<(TypeDefinition type, MethodDefinition body)>> overridesOf = new Dictionary<MethodDefinition, List<(TypeDefinition, MethodDefinition)>>();
        private readonly Dictionary<MethodDefinition, MethodDefinition> dispatchers = new Dictionary<MethodDefinition, MethodDefinition>();
        private readonly HashSet<MethodDefinition> newSlots = new HashSet<MethodDefinition>();
        private readonly HashSet<MethodDefinition> abstractSlots = new HashSet<MethodDefinition>();
        private readonly Dictionary<MethodDefinition, MethodDefinition> methodMap = new Dictionary<MethodDefinition, MethodDefinition>();
        private readonly Dictionary<FieldDefinition, FieldDefinition> fieldMap = new Dictionary<FieldDefinition, FieldDefinition>();
        private AssemblyNameReference originalRef;
        private AssemblyNameReference runtimeRef;
        private TypeDefinition holder;

        private PatchBuilder(Image baseline, Image updated, string assemblyName, int seq, IAssemblyResolver resolver)
        {
            baselineImage = baseline;
            a = ReadModule(baseline, resolver);
            p = ReadModule(updated, resolver);
            this.assemblyName = assemblyName;
            this.seq = seq;
        }

        private PatchBuilder(BaselineModule baseline, Image slimImage, string assemblyName, int seq, IAssemblyResolver resolver)
        {
            slim = true;
            baselineModule = baseline;
            a = baseline.Module;
            aTypes = baseline.Types;
            p = ReadModule(slimImage, new BaselineResolver(a.Assembly, resolver));
            this.assemblyName = assemblyName;
            this.seq = seq;
        }

        internal static ModuleDefinition ReadModule(Image image, IAssemblyResolver resolver)
        {
            var parameters = new ReaderParameters
            {
                ReadSymbols = image.Pdb != null,
                SymbolStream = image.Pdb == null ? null : new MemoryStream(image.Pdb),
                SymbolReaderProvider = image.Pdb == null ? null : new PortablePdbReaderProvider(),
            };
            if (resolver != null) parameters.AssemblyResolver = resolver;
            return ModuleDefinition.ReadModule(new MemoryStream(image.Pe), parameters);
        }

        public static PatchResult Build(Image baseline, Image updated, string assemblyName, int seq, IAssemblyResolver resolver, Func<string, bool> usedByOthers = null,
            IReadOnlyDictionary<string, PatchResult> dependencies = null, Carried carried = null) =>
            new PatchBuilder(baseline, updated, assemblyName, seq, resolver)
            {
                usedByOthers = usedByOthers, dependencies = dependencies,
                closedElsewhere = carried?.ClosedElsewhere, ranInits = carried?.RanInits ?? new HashSet<string>(), earlierTypes = carried?.Types ?? new Dictionary<string, EarlierType>(),
            }.Run();

        public static PatchResult BuildSlim(BaselineModule baseline, Image updated, string assemblyName, int seq, IAssemblyResolver resolver, Func<string, bool> usedByOthers = null,
            Carried carried = null, ISet<string> covered = null) =>
            new PatchBuilder(baseline, updated, assemblyName, seq, resolver)
            {
                covered = covered ?? new HashSet<string>(),
                usedByOthers = usedByOthers,
                closedElsewhere = carried?.ClosedElsewhere, ranInits = carried?.RanInits ?? new HashSet<string>(), earlierTypes = carried?.Types ?? new Dictionary<string, EarlierType>(),
            }.Run();

        private static bool IsSpecial(TypeDefinition t)
        {
            while (t.DeclaringType != null) t = t.DeclaringType;
            return t.Name == "<Module>" || t.Name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal)
                || t.Name.StartsWith("UnitySourceGeneratedAssemblyMonoScriptTypes", StringComparison.Ordinal);
        }

        private static readonly Regex Ordinals = new Regex(@"(__DisplayClass|>b__|>d__|\|<>9__|<>9__|\||>g__[^|]*\||<>f__AnonymousType)\d+", RegexOptions.Compiled);

        internal static string Normalize(string name) => Ordinals.Replace(name, "$1#");

        private static Dictionary<TP, TA> Match<TP, TA>(IEnumerable<TP> pItems, IEnumerable<TA> aItems, Func<TP, string> pKey, Func<TA, string> aKey)
        {
            var map = new Dictionary<TP, TA>();
            var aList = aItems.ToList();
            var exact = new Dictionary<string, TA>();
            foreach (var x in aList) exact[aKey(x)] = x;
            var pList = pItems.ToList();
            var leftover = new List<TP>();
            var used = new HashSet<string>();
            foreach (var x in pList)
            {
                if (exact.TryGetValue(pKey(x), out var y)) { map[x] = y; used.Add(aKey(y)); }
                else leftover.Add(x);
            }
            var aNorm = aList.Where(x => !used.Contains(aKey(x))).GroupBy(x => Normalize(aKey(x))).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
            var pNormCount = leftover.GroupBy(x => Normalize(pKey(x))).ToDictionary(g => g.Key, g => g.Count());
            foreach (var x in leftover)
            {
                var k = Normalize(pKey(x));
                if (pNormCount[k] == 1 && aNorm.TryGetValue(k, out var y)) map[x] = y;
            }
            return map;
        }

        private static readonly Regex LambdaNumber = new Regex(@"(>b__|>g__[^|]*\|)[\d_]+", RegexOptions.Compiled);

        private readonly Dictionary<TypeDefinition, Dictionary<MethodDefinition, MethodDefinition>> matchedMethods = new Dictionary<TypeDefinition, Dictionary<MethodDefinition, MethodDefinition>>();
        private readonly HashSet<string> rehomedLambdas = new HashSet<string>();

        private Dictionary<MethodDefinition, MethodDefinition> MatchMethods(TypeDefinition tp, TypeDefinition ta)
        {
            if (matchedMethods.TryGetValue(tp, out var map)) return map;
            matchedMethods[tp] = map = Match(tp.Methods, ta.Methods, Key, Key);
            static IEnumerable<IGrouping<string, MethodDefinition>> Lambdas(TypeDefinition t) =>
                t.Methods.Where(m => m.HasBody && LambdaNumber.IsMatch(m.Name)).GroupBy(m => LambdaNumber.Replace(Key(m), "$1"));
            static string Index(MethodDefinition m) => m.Name.Substring(m.Name.LastIndexOfAny(new[] { '_', '|' }) + 1);
            var before = Lambdas(ta).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var group in Lambdas(tp))
            {
                if (!before.TryGetValue(group.Key, out var old)) continue;
                var now = group.ToList();
                var sameCount = now.Count == old.Count;
                foreach (var m in now) map.Remove(m);
                void Pair(Func<MethodDefinition, MethodDefinition, bool> same)
                {
                    foreach (var m in now.ToList())
                    {
                        var match = old.FirstOrDefault(x => same(m, x));
                        if (match == null) continue;
                        map[m] = match;
                        now.Remove(m);
                        old.Remove(match);
                    }
                }
                Pair((m, x) => Index(m) == Index(x) && SameCode(x, m));
                Pair((m, x) => SameCode(x, m));
                if (sameCount && now.Select(Index).SequenceEqual(old.Select(Index))) Pair((m, x) => Index(m) == Index(x));
            }
            return map;
        }

        private PatchResult Run()
        {
            if (!slim) foreach (var t in AllTypes(a.Types)) aTypes[t.FullName] = t;
            bool Named(TypeDefinition t) => !IsSpecial(t) && !Ordinals.IsMatch(t.Name);
            var baselineCandidates = slim
                ? AllTypes(p.Types).Where(Named).Select(t => aTypes.TryGetValue(t.FullName, out var x) ? x : null).Where(x => x != null && Named(x))
                : AllTypes(a.Types).Where(Named);
            typeMap = Match(AllTypes(p.Types).Where(Named), baselineCandidates, t => t.FullName, t => t.FullName);
            PairGeneratedTypesByUse();
            UnpairGrownStateMachines();

            var changed = new List<MethodDefinition>();
            foreach (var tp in AllTypes(p.Types).ToList())
            {
                if (!typeMap.TryGetValue(tp, out var ta)) continue;
                existing.Add(tp);
                CompareType(ta, tp, changed);
            }
            foreach (var lambda in rehomedLambdas) result.Partial.Add("EditLambdaCapture: " + lambda);
            ResolveAddedOverrides(changed);
            ResolveMessagesOfBaseClasses();
            RecompileConstructorCallers(changed);
            ResolveSharedConflicts(changed);
            if (result.NeedsFull) return result;
            var inlineCovered = RejitInlineCallers(changed);
            RejitReadonlyReaders(changed);

            var newTypes = AllTypes(p.Types).Where(t => !IsSpecial(t) && !existing.Contains(t)).ToList();
            foreach (var t in newTypes)
            {
                result.Members.Add("new type " + t.FullName);
                if (t.DeclaringType == null && IsUnityObject(t)) result.Partial.Add($"AddScriptType: {t.FullName}");
                else if (IsLookedUp(t)) result.Partial.Add($"AddDiscoveredType: {t.FullName}");
            }

            FlagUnreachableDependencies(newTypes);
            foreach (var m in changed.Concat(newMethods).Concat(staticCtorsToRun).Concat(newTypes.SelectMany(t => t.Methods)).Distinct().Where(m => m.HasBody))
            {
                if (Index.IsPostProcessed(m)) result.Unsupported.Add($"{Normalize(m.FullName)} needs an IL post-processor (Netcode, Mirror), which a patch does not go through");
                if (m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldtoken && i.Operand is MethodReference named && DefinitionOf(named) is { } md && newMethods.Contains(md)))
                    result.Unsupported.Add($"An expression tree in {Normalize(m.FullName)} uses a new method, which is not supported");
            }

            if (result.Unsupported.Count > 0)
            {
                result.Verdict = "not_applied";
                return result;
            }
            if (changed.Count == 0 && newMethods.Count == 0 && newTypes.Count == 0 && newFields.Count == 0 && staticCtorsToRun.Count == 0
                && removedStubs.Count == 0 && removedInitializers.Count == 0)
            {
                result.Verdict = result.Partial.Count > 0 ? "partial" : "no_change";
                return result;
            }

            originalRef = p.AssemblyReferences.FirstOrDefault(r => r.Name == assemblyName);
            if (originalRef == null)
            {
                originalRef = new AssemblyNameReference(assemblyName, a.Assembly.Name.Version);
                p.AssemblyReferences.Add(originalRef);
            }
            p.Assembly.Name.Name = $"{assemblyName}.kw{seq}";
            result.PatchAssembly = p.Assembly.Name.Name;
            result.PatchVersion = p.Assembly.Name.Version;
            p.Name = p.Assembly.Name.Name + ".dll";
            p.Mvid = Guid.NewGuid();
            p.Assembly.CustomAttributes.Clear();
            p.CustomAttributes.Clear();
            p.Resources.Clear();

            holder = new TypeDefinition("KitWright.HotReload.Patches", "Patch" + seq,
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, p.TypeSystem.Object);
            p.Types.Add(holder);
            result.HolderType = holder.FullName;
            ChooseReusedTypes(newTypes);

            var initializers = new List<(FieldDefinition field, MethodDefinition init)>();
            foreach (var f in newFields.Where(f => !f.IsStatic))
            {
                if (retypedFields.Contains(f)) result.FieldCarryOvers.Add(FieldKey(f));
                if (AddFieldDefault(f)) continue;
                var init = SynthesizeInitializer(f);
                if (init == null)
                {
                    if (AssignedInConstructor(f) && !retypedFields.Contains(f)) result.Partial.Add($"AddFieldInitializer: {FieldKey(f)}");
                    continue;
                }
                initializers.Add((f, init));
                newMethods.Add(init);
            }

            foreach (var m in changed.Concat(newMethods).Concat(staticCtorsToRun).Concat(rejit)) result.Digests[m.FullName] = Digest(m);
            foreach (var t in newTypes)
                foreach (var m in t.Methods)
                    if (m.HasBody) result.Digests["type " + Normalize(m.FullName)] = Digest(m);
            foreach (var m in changed.Concat(newMethods).Concat(staticCtorsToRun)) holders[m] = CreateHolderSignature(m);
            foreach (var c in newConstructors.Where(c => !c.DeclaringType.IsAbstract)) factories[c] = CreateFactory(c);
            foreach (var pair in overridesOf.OrderBy(pair => pair.Key.DeclaringType.IsInterface)) dispatchers[pair.Key] = CreateDispatcher(pair.Key, pair.Value);
            foreach (var m in changed.Concat(newMethods).Concat(staticCtorsToRun)) CopyBody(m, holders[m]);
            foreach (var m in newMethods.Where(m => !m.IsConstructor || !m.IsStatic)) result.OpenHolders[OpenKey(m)] = result.NewMethodHolders[m.FullName] = CodeOf(m).Name;
            foreach (var m in changed.Where(m => holders[m].HasGenericParameters && !m.IsVirtual && !m.IsConstructor)) result.OpenHolders[OpenKey(m)] = holders[m].Name;
            foreach (var m in newSlots.Where(holders.ContainsKey)) result.NewMethodHolders["base:" + m.FullName] = holders[m].Name;
            foreach (var pair in factories) result.OpenHolders["new:" + OpenKey(pair.Key)] = result.NewMethodHolders["new:" + pair.Key.FullName] = pair.Value.Name;
            foreach (var m in staticCtorsToRun) AddStaticInits(m);
            foreach (var (f, init) in initializers) result.FieldInitializers.Add(FieldKey(f) + "\t" + holders[init].Name);
            foreach (var m in bridged) result.UnityMessages.Add($"{m.DeclaringType.FullName}\t{m.Name}\t{CodeOf(m).Name}");

            if (changed.Concat(rejit).Any(m => m.HasGenericParameters || m.DeclaringType.HasGenericParameters)) IndexGenericUses();
            foreach (var t in newTypes.Where(t => !IsReused(t))) RetargetNewType(t);

            foreach (var m in newMethods.Where(m => m.IsConstructor && m.IsStatic).ToList()) AddStaticInits(m);
            foreach (var m in changed)
                result.Detours.Add(new Detour
                {
                    Token = Index.LoadedToken(methodMap[m]), Original = methodMap[m].FullName,
                    HolderMethod = CodeOf(m).Name,
                    Instantiations = m.HasGenericParameters || m.DeclaringType.HasGenericParameters ? Instantiations(methodMap[m], m) : new List<string>(),
                    Callers = inlineCovered.Contains(m),
                });
            if (sharedBodyConflicts.Count > 0)
            {
                foreach (var conflict in sharedBodyConflicts) result.Unsupported.Add(conflict);
                result.Verdict = "not_applied";
                return result;
            }
            foreach (var caller in rejit)
                result.Detours.Add(new Detour
                {
                    Token = Index.LoadedToken(caller), Original = caller.FullName, HolderMethod = "", Callers = caller.IsConstructor || inlineWalked.Contains(caller),
                    Reads = readonlyReaders.Contains(caller),
                    Instantiations = caller.HasGenericParameters || caller.DeclaringType.HasGenericParameters ? Instantiations(caller, null) : new List<string>(),
                });
            foreach (var (removed, type, overridden) in removedStubs)
            {
                var returnsVoid = removed.ReturnType.FullName == "System.Void";
                var stub = new MethodDefinition($"{type.FullName.Replace('.', '_').Replace('/', '_')}__{removed.Name}__removed{holder.Methods.Count}", MethodAttributes.Public | MethodAttributes.Static, returnsVoid ? p.TypeSystem.Void : p.ImportReference(removed.ReturnType));
                stub.Parameters.Add(new ParameterDefinition("this", ParameterAttributes.None, External(type)));
                foreach (var param in removed.Parameters) stub.Parameters.Add(CopyParameter(param, p.ImportReference(param.ParameterType)));
                var il = stub.Body.GetILProcessor();
                if (overridden != null)
                {
                    foreach (var parameter in stub.Parameters) il.Emit(OpCodes.Ldarg, parameter);
                    il.Emit(OpCodes.Call, holders.TryGetValue(overridden, out var added) ? added : p.ImportReference(overridden));
                }
                else if (!returnsVoid) il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                holder.Methods.Add(stub);
                result.Members.Add(removed.FullName);
                result.Detours.Add(new Detour { Token = Index.LoadedToken(removed), Original = removed.FullName, HolderMethod = stub.Name, Instantiations = new List<string>() });
            }
            foreach (var field in removedInitializers)
            {
                var stub = new MethodDefinition($"{field.DeclaringType.FullName.Replace('.', '_').Replace('/', '_')}__{field.Name}__default", MethodAttributes.Public | MethodAttributes.Static, p.TypeSystem.Void);
                var reference = p.ImportReference(field);
                var il = stub.Body.GetILProcessor();
                il.Emit(OpCodes.Ldsflda, reference);
                il.Emit(OpCodes.Initobj, reference.FieldType);
                il.Emit(OpCodes.Ret);
                holder.Methods.Add(stub);
                result.Members.Add($"{field.DeclaringType.FullName}::{field.Name}");
                result.StaticInits.Add($"{field.DeclaringType.FullName}::{field.Name}\t{DefaultInitializerHash}\t{stub.Name}");
            }

            foreach (var t in newTypes.Where(t => t.DeclaringType != null && existing.Contains(t.DeclaringType)).ToList())
            {
                var outer = t.DeclaringType;
                outer.NestedTypes.Remove(t);
                t.Namespace = outer.Namespace;
                t.Name = outer.Name + "$" + t.Name;
                t.Attributes = (t.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.Public;
                p.Types.Add(t);
            }
            foreach (var t in p.Types.Where(t => existing.Contains(t) || reusedTypes.ContainsKey(t) || t.Name.StartsWith("UnitySourceGeneratedAssemblyMonoScriptTypes", StringComparison.Ordinal)).ToList())
                p.Types.Remove(t);

            var pe = new MemoryStream();
            var pdb = new MemoryStream();
            p.Write(pe, new WriterParameters { WriteSymbols = true, SymbolStream = pdb, SymbolWriterProvider = new PortablePdbWriterProvider() });
            result.Dll = pe.ToArray();
            result.Pdb = pdb.ToArray();
            result.Verdict = result.Partial.Count > 0 ? "partial" : "applied";
            return result;
        }

        private void PairGeneratedTypesByUse()
        {
            var matchedA = new HashSet<TypeDefinition>(typeMap.Values);
            var done = new HashSet<TypeDefinition>();
            bool progress;
            do
            {
                progress = false;
                foreach (var pair in typeMap.ToList())
                {
                    if (!done.Add(pair.Key)) continue;
                    foreach (var (pm, am) in MatchMethods(pair.Key, pair.Value))
                    {
                        if (!pm.HasBody || !am.HasBody) continue;
                        var pUsed = GeneratedTypesUsed(pm, p);
                        var aUsed = GeneratedTypesUsed(am, a);
                        if (pUsed.Count != aUsed.Count) continue;
                        for (var i = 0; i < pUsed.Count; i++)
                        {
                            if (typeMap.ContainsKey(pUsed[i]) || matchedA.Contains(aUsed[i])) continue;
                            if (Normalize(TypeKey(pUsed[i])) != Normalize(TypeKey(aUsed[i]))) continue;
                            typeMap[pUsed[i]] = aUsed[i];
                            matchedA.Add(aUsed[i]);
                            progress = true;
                        }
                    }
                }
            } while (progress);
        }

        private void UnpairGrownStateMachines()
        {
            bool HasNoSlot(TypeDefinition tp, TypeDefinition ta) => tp.Fields.Any(f => !f.IsStatic
                && (HoldsGrown(f.FieldType) || ta.Fields.All(x => x.Name != f.Name || Normalize(x.FieldType.FullName) != Normalize(f.FieldType.FullName))));

            var closures = typeMap.Where(pair => pair.Key.Name.Contains("<>c__DisplayClass")).ToList();
            while (closures.RemoveAll(pair =>
            {
                var (tp, ta) = (pair.Key, pair.Value);
                if (tp.IsValueType == ta.IsValueType && !HasNoSlot(tp, ta)) return false;
                typeMap.Remove(tp);
                grownStateMachines.Add(tp);
                if (!ta.IsValueType) rehomedLambdas.Add(Normalize(tp.FullName));
                return true;
            }) > 0) { }

            foreach (var pair in typeMap.ToList())
            {
                var (tp, ta) = (pair.Key, pair.Value);
                var iterator = IsIterator(tp) && IsIterator(ta);
                if (!iterator && !tp.Interfaces.Any(i => i.InterfaceType.FullName == "System.Runtime.CompilerServices.IAsyncStateMachine")) continue;
                if (StateAssignments(tp) == StateAssignments(ta) && !HasNoSlot(tp, ta)) continue;
                typeMap.Remove(tp);
                grownStateMachines.Add(tp);
                result.Partial.Add($"{(iterator ? "EditCoroutine" : "EditAsyncMethod")}: {tp.DeclaringType?.FullName ?? tp.FullName}");
            }
        }

        private bool HoldsGrown(TypeReference type) => type.GetElementType() is TypeDefinition t && grownStateMachines.Contains(t);

        private static bool IsIterator(TypeDefinition t) =>
            t.Fields.Any(f => f.Name == "<>1__state") && t.Interfaces.Any(i => i.InterfaceType.FullName == "System.Collections.IEnumerator");

        private static string StateAssignments(TypeDefinition t)
        {
            var move = t.Methods.FirstOrDefault(m => m.Name == "MoveNext" && m.HasBody);
            if (move == null) return "";
            var ins = move.Body.Instructions;
            var sb = new System.Text.StringBuilder();
            for (var i = 1; i < ins.Count; i++)
                if (ins[i].OpCode == OpCodes.Stfld && ins[i].Operand is FieldReference f && f.Name == "<>1__state")
                    sb.Append(ins[i - 1].OpCode.Name).Append(ins[i - 1].Operand).Append(',');
            return sb.ToString();
        }

        private bool UsesGrownStateMachine(MethodDefinition m) =>
            grownStateMachines.Count > 0 && GeneratedTypesUsed(m, p).Any(grownStateMachines.Contains);

        private static List<TypeDefinition> GeneratedTypesUsed(MethodDefinition m, ModuleDefinition module)
        {
            var list = new List<TypeDefinition>();
            foreach (var ins in m.Body.Instructions)
            {
                var t = ins.Operand switch
                {
                    TypeReference tr => tr,
                    MethodReference mr => mr.DeclaringType,
                    FieldReference fr => fr.DeclaringType,
                    _ => null,
                };
                if (t is GenericInstanceType git) t = git.ElementType;
                if (t is TypeDefinition td && td.Module == module && td.Name.StartsWith("<", StringComparison.Ordinal) && !IsSpecial(td) && !list.Contains(td))
                    list.Add(td);
            }
            foreach (var v in m.Body.Variables)
                if (v.VariableType.GetElementType() is TypeDefinition td && td.Name.StartsWith("<", StringComparison.Ordinal) && !list.Contains(td)) list.Add(td);
            return list;
        }

        internal static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
        {
            foreach (var t in types)
            {
                yield return t;
                foreach (var n in AllTypes(t.NestedTypes)) yield return n;
            }
        }

        private static string Key(MethodReference m) =>
            m.ReturnType.FullName + " " + m.Name + "(" + string.Join(",", m.Parameters.Select(x => x.ParameterType.FullName)) + ")`" + m.GenericParameters.Count;

        private const string DelegateCache = "<>9__";

        private void CompareType(TypeDefinition ta, TypeDefinition tp, List<MethodDefinition> changed)
        {
            void CompareAttributes(ICustomAttributeProvider before, ICustomAttributeProvider now, string name)
            {
                if (Attributes(before.CustomAttributes) != Attributes(now.CustomAttributes)) result.Partial.Add($"EditAttributes: {name}");
            }

            if ((ta.BaseType?.FullName) != (tp.BaseType?.FullName))
                result.Unsupported.Add($"Changing the base type of {tp.FullName} is not supported");
            var ia = string.Join(",", ta.Interfaces.Select(i => i.InterfaceType.FullName).OrderBy(x => x));
            var ip = string.Join(",", tp.Interfaces.Select(i => i.InterfaceType.FullName).OrderBy(x => x));
            if (ia != ip) result.Unsupported.Add($"Changing the interfaces of {tp.FullName} is not supported");
            if (ta.GenericParameters.Count != tp.GenericParameters.Count)
                result.Unsupported.Add($"Changing the type parameters of {tp.FullName} is not supported");

            if (tp.IsEnum)
            {
                var fa = ta.Fields.Select(f => f.Name + "=" + f.Constant + ":" + f.FieldType.Name).ToHashSet();
                var fp = tp.Fields.Select(f => f.Name + "=" + f.Constant + ":" + f.FieldType.Name).ToHashSet();
                if (!fa.SetEquals(fp))
                {
                    result.Partial.Add($"AddEnumMember: {tp.FullName}");
                    if (slim && !tp.IsNestedPrivate && !fa.IsSubsetOf(fp)) Reach("enum " + tp.FullName, mention: tp.Name);
                }
                CompareAttributes(ta, tp, tp.FullName);
                foreach (var f in tp.Fields)
                    if (ta.Fields.FirstOrDefault(x => x.Name == f.Name) is { } was) CompareAttributes(was, f, $"{tp.FullName}::{f.Name}");
                return;
            }

            var fields = Match(tp.Fields, ta.Fields, f => f.Name, f => f.Name);
            var methods = MatchMethods(tp, ta);
            foreach (var f in tp.Fields.Where(f => f.Name.StartsWith(DelegateCache, StringComparison.Ordinal)))
            {
                fields.Remove(f);
                var lambda = tp.Methods.FirstOrDefault(m => m.Name.EndsWith(">b__" + f.Name.Substring(DelegateCache.Length), StringComparison.Ordinal));
                if (lambda == null || !methods.TryGetValue(lambda, out var was)) continue;
                var cache = ta.Fields.FirstOrDefault(x => x.Name == DelegateCache + was.Name.Substring(was.Name.IndexOf(">b__", StringComparison.Ordinal) + 4));
                if (cache != null) fields[f] = cache;
            }
            foreach (var pair in fields.Where(x => Normalize(x.Value.FieldType.FullName) != Normalize(x.Key.FieldType.FullName)).ToList())
            {
                fields.Remove(pair.Key);
                if (!pair.Key.IsStatic && !pair.Value.IsStatic) retypedFields.Add(pair.Key);
            }
            foreach (var pair in fields.Where(x => x.Value.IsStatic != x.Key.IsStatic).ToList())
                fields.Remove(pair.Key);
            var gone = ta.Fields.Where(f => !fields.ContainsValue(f) && !f.HasConstant && !f.Name.StartsWith(DelegateCache, StringComparison.Ordinal)).ToList();
            var added = tp.Fields.Where(f => !fields.ContainsKey(f) && !f.HasConstant && !f.Name.StartsWith(DelegateCache, StringComparison.Ordinal)).ToList();
            if (gone.Count == 1 && added.Count == 1 && gone[0].FieldType.FullName == added[0].FieldType.FullName && gone[0].IsStatic == added[0].IsStatic)
                fields[added[0]] = gone[0];
            foreach (var pair in fields.Where(x => x.Key.Name != x.Value.Name)) result.Renamed[tp.FullName + "::" + pair.Key.Name] = pair.Value.Name;
            foreach (var pair in fields) fieldMap[pair.Key] = pair.Value;
            foreach (var f in tp.Fields)
            {
                if (fields.TryGetValue(f, out var fa))
                {
                    if (fa.IsStatic != f.IsStatic)
                        result.Unsupported.Add($"Changing field {tp.FullName}.{f.Name} between static and instance is not supported");
                    continue;
                }
                if (f.HasConstant) continue;
                if (tp.IsValueType && !f.IsStatic)
                {
                    result.Unsupported.Add($"Adding instance field {f.Name} to struct {tp.FullName} is not supported");
                    continue;
                }
                newFields.Add(f);
                result.Members.Add($"new field {tp.FullName}.{f.Name}");
                if (f.CustomAttributes.Any(ca => ca.AttributeType.FullName == "System.ThreadStaticAttribute")) result.Partial.Add($"AddThreadStatic: {tp.FullName}::{f.Name}");
            }

            foreach (var pair in methods.Where(x => (x.Value.IsStatic != x.Key.IsStatic && !x.Key.IsVirtual && !x.Value.IsVirtual && !x.Key.IsConstructor) || x.Key.Parameters.Any(q => HoldsGrown(q.ParameterType))).ToList())
                methods.Remove(pair.Key);
            foreach (var pair in methods) methodMap[pair.Key] = pair.Value;
            FlagValuesCopiedIntoOtherCode(fields, methods);
            foreach (var m in tp.Methods)
            {
                if (!methods.TryGetValue(m, out var ma))
                {
                    if ((m.IsVirtual || m.IsAbstract) && !AddOverride(m, tp) && !AddSlot(m, tp))
                    {
                        if (!OverridesLoadedMethod(m))
                        {
                            result.Unsupported.Add($"Adding virtual method {m.FullName} is not supported");
                            continue;
                        }
                        result.Partial.Add($"AddOverride: {m.FullName}");
                    }
                    if (!m.HasBody && !(m.IsPInvokeImpl && !tp.HasGenericParameters && !m.Parameters.Any(x => x.MarshalInfo is CustomMarshalInfo)))
                    {
                        result.Unsupported.Add($"Adding {m.FullName} without a body is not supported");
                        continue;
                    }
                    if (m.IsConstructor && !m.IsStatic)
                    {
                        if (tp.HasGenericParameters || IsUnityObject(tp))
                        {
                            result.Unsupported.Add($"Adding a constructor to {tp.FullName} is not supported");
                            continue;
                        }
                        newConstructors.Add(m);
                    }
                    if (m.IsConstructor && m.IsStatic && tp.HasGenericParameters)
                    {
                        result.Partial.Add($"EditGenericStaticConstructor: {Normalize(tp.FullName)}");
                        continue;
                    }
                    newMethods.Add(m);
                    result.Members.Add("new " + m.FullName);
                    if (slim && !m.IsPrivate && (m.Name.StartsWith("op_", StringComparison.Ordinal) || ta.Methods.Any(x => x.Name == m.Name)))
                        Reach("overload " + m.FullName, mention: NameInCalls(m));
                    if (m.HasBody && ResolvesFromCallingAssembly(m)) result.Partial.Add($"CallingAssemblyLookup: {Normalize(m.FullName)}");
                    if (IsUnityMessage(m.Name) && IsUnityObject(tp) && !overrideBase.ContainsKey(m))
                    {
                        if (!m.IsStatic && m.Parameters.Count == 0 && !tp.HasGenericParameters && (m.Name == "Update" || m.Name == "LateUpdate" || m.Name == "OnValidate")) bridged.Add(m);
                        else result.Partial.Add($"AddUnityMessage: {m.FullName}");
                    }
                    else if (IsUnityObject(tp) && CalledNames.Contains(m.Name)) result.Partial.Add($"AddMethodCalledByName: {m.FullName}");
                    if (m.CustomAttributes.Any(ca => !ca.AttributeType.Namespace.StartsWith("System.Runtime.CompilerServices", StringComparison.Ordinal)
                                                     && ca.AttributeType.FullName != "System.Diagnostics.DebuggerHiddenAttribute"))
                        result.Partial.Add($"AddMethodWithAttributes: {m.FullName}");
                    continue;
                }
                if (ma.IsStatic != m.IsStatic)
                {
                    result.Unsupported.Add($"Changing {m.FullName} between static and instance is not supported");
                    continue;
                }
                if ((ma.IsVirtual && !ma.IsNewSlot) != (m.IsVirtual && !m.IsNewSlot))
                {
                    result.Unsupported.Add($"Changing whether {m.FullName} overrides the base method is not supported");
                    continue;
                }
                if (m.IsPInvokeImpl && ma.IsPInvokeImpl && Import(m) != Import(ma)) result.Partial.Add($"EditAttributes: {m.FullName}");
                if (!m.HasBody) continue;
                if (!ma.HasBody)
                {
                    result.Unsupported.Add($"Giving {m.FullName} a body is not supported");
                    continue;
                }
                if (!IsEdited(ma, m) && !(m.IsConstructor && m.IsStatic && !tp.HasGenericParameters && RunsEarlierInitializer(m))) continue;
                if (m.IsConstructor && m.IsStatic)
                {
                    if (tp.HasGenericParameters)
                    {
                        result.Partial.Add($"EditGenericStaticConstructor: {Normalize(tp.FullName)}");
                        continue;
                    }
                    FlagRemovedInitializers(ma, m, tp);
                    if (!KeepEditedInitializers(ma, m)) continue;
                    staticCtorsToRun.Add(m);
                    result.Members.Add(m.FullName);
                    continue;
                }
                if (m.IsConstructor && tp.HasGenericParameters && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld))
                    result.Partial.Add($"EditGenericFieldInitializer: {tp.FullName}");
                if (m.Name == "MoveNext" && tp.Interfaces.Any(i => i.InterfaceType.FullName == "System.Runtime.CompilerServices.IAsyncStateMachine"))
                    result.Partial.Add($"EditAsyncMethod: {tp.DeclaringType?.FullName ?? tp.FullName}");
                if (m.Name == "MoveNext" && tp.DeclaringType != null && IsUnityObject(tp.DeclaringType)
                    && tp.Interfaces.Any(i => i.InterfaceType.FullName == "System.Collections.IEnumerator"))
                    result.Partial.Add($"EditCoroutine: {tp.DeclaringType.FullName}");
                if (ResolvesFromCallingAssembly(m)) result.Partial.Add($"CallingAssemblyLookup: {Normalize(m.FullName)}");
                if (IsBurstCompiled(m) || Index.InBurstCode(ma.MetadataToken.ToInt32())) result.Partial.Add($"EditBurstCompiled: {Normalize(m.FullName)}");
                changed.Add(m);
                result.Members.Add(m.FullName);
            }

            var matchedBaseline = new HashSet<MethodDefinition>(methods.Values);
            foreach (var ma in ta.Methods.Where(x => !matchedBaseline.Contains(x)))
            {
                if (ma.IsConstructor && ma.IsStatic && ma.HasBody && !tp.HasGenericParameters) FlagRemovedInitializers(ma, null, tp);
                else if (ma.IsVirtual && !ma.IsNewSlot)
                {
                    var overridden = ma.HasThis && !ma.HasGenericParameters && !tp.HasGenericParameters && !tp.IsValueType ? OverriddenMethod(ma) : null;
                    if (overridden != null && overridden != ma && !overridden.IsAbstract) removedStubs.Add((ma, tp, overridden));
                    else result.Partial.Add($"RemoveOverride: {ta.FullName}::{ma.Name}");
                }
                else if (ma.IsVirtual && ma.IsFinal) result.Partial.Add($"RemoveOverride: {ta.FullName}::{ma.Name}");
                else if (IsUnityObject(tp) && IsUnityMessage(ma.Name))
                {
                    if (ma.HasThis && !ma.HasGenericParameters && !tp.HasGenericParameters && (ma.ReturnType.FullName == "System.Void" || !ma.ReturnType.IsValueType))
                        removedStubs.Add((ma, tp, null));
                    else result.Partial.Add($"RemoveUnityMessage: {ta.FullName}::{ma.Name}");
                }
                else if (ma.CustomAttributes.Any(IsUserAttribute)) result.Partial.Add($"RemoveMethodWithAttributes: {ta.FullName}::{ma.Name}");
            }
            if (SerializedFields(ta) != SerializedFields(tp)) result.Partial.Add($"EditSerializedFields: {tp.FullName}");
            CompareAttributes(ta, tp, tp.FullName);
            foreach (var pair in methods) CompareAttributes(pair.Value, pair.Key, pair.Key.FullName);
            foreach (var pair in fields) CompareAttributes(pair.Value, pair.Key, $"{tp.FullName}::{pair.Key.Name}");
            foreach (var prop in tp.Properties)
                if (ta.Properties.FirstOrDefault(x => x.FullName == prop.FullName) is { } was) CompareAttributes(was, prop, $"{tp.FullName}::{prop.Name}");
        }

        private static string Import(MethodDefinition m) => $"{m.PInvokeInfo.Module.Name}/{m.PInvokeInfo.EntryPoint}/{m.PInvokeInfo.Attributes}/{m.ImplAttributes}";

        private bool AddOverride(MethodDefinition m, TypeDefinition tp)
        {
            if (m.IsNewSlot || m.IsAbstract || !m.HasThis || m.HasGenericParameters || tp.HasGenericParameters || tp.IsValueType) return false;
            var bm = OverriddenMethod(m);
            if (bm == null || bm == m || bm.DeclaringType.HasGenericParameters) return false;
            if (bm.Module != p)
            {
                if (!slim || bm.Module != a || !bm.HasBody) return false;
                for (var t = tp.BaseType.Resolve(); t != null; t = t.BaseType?.Resolve())
                {
                    if (t.Module == a) Reach($"override of {bm.FullName} through {t.FullName}", type: SourceName(t));
                    if (t == bm.DeclaringType) break;
                }
                return true;
            }
            overrideBase[m] = bm;
            return true;
        }

        private bool OverridesLoadedMethod(MethodDefinition m)
        {
            if (m.IsNewSlot || m.IsAbstract || !(OverriddenMethod(m) is { } bm) || bm == m || bm.IsAbstract) return false;
            return bm.Module != p || a.GetType(bm.DeclaringType.FullName)?.Methods.Any(x => x.FullName == bm.FullName) == true;
        }

        private bool AddSlot(MethodDefinition m, TypeDefinition tp)
        {
            if (!m.IsNewSlot || !m.HasThis || m.HasGenericParameters || tp.HasGenericParameters || tp.IsValueType) return false;
            if ((m.IsAbstract || tp.IsInterface) && usedByOthers?.Invoke(tp.Name) == true) return false;
            newSlots.Add(m);
            if (!m.IsAbstract) return true;
            abstractSlots.Add(m);
            m.IsAbstract = false;
            m.Body = new MethodBody(m);
            m.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            m.Body.Instructions.Add(Instruction.Create(OpCodes.Throw));
            return true;
        }

        private void ListOverride(MethodDefinition slot, TypeDefinition type, MethodDefinition body)
        {
            if (!overridesOf.TryGetValue(slot, out var list)) overridesOf[slot] = list = new List<(TypeDefinition, MethodDefinition)>();
            list.Add((type, body));
        }

        private void ResolveNewSlots()
        {
            if (newSlots.Count == 0) return;
            if (slim)
            {
                var inImage = AllTypes(p.Types).Select(t => t.FullName).ToHashSet();
                foreach (var top in newSlots.Select(m => m.DeclaringType).Distinct())
                    foreach (var t in AllTypes(a.Types).Where(t => !inImage.Contains(t.FullName) && Inherits(t, top.FullName))) Reach($"new virtual method of {top.FullName} in {t.FullName}", type: SourceName(t));
                if (result.NeedsFull) return;
            }
            void Refuse(MethodDefinition m) => result.Unsupported.Add($"Adding virtual method {m.FullName} is not supported");
            static MethodDefinition Declared(TypeDefinition t, MethodDefinition slot) =>
                t.Methods.FirstOrDefault(m => m.Overrides.Any(o => o.Resolve() == slot)) ?? t.Methods.FirstOrDefault(m => m.IsPublic && m.IsVirtual && Key(m) == Key(slot));

            var types = AllTypes(p.Types).Where(t => !IsSpecial(t)).ToList();
            foreach (var slot in newSlots.Where(m => m.DeclaringType.IsInterface))
                foreach (var type in types.Where(t => !t.IsInterface && t.Interfaces.Any(i => i.InterfaceType == slot.DeclaringType)))
                {
                    MethodDefinition body = null;
                    var hidden = abstractSlots.Contains(slot);
                    for (var t = type; t != null && body == null; t = BaseOf(t))
                    {
                        body = Declared(t, slot);
                        hidden |= (t.BaseType != null && BaseOf(t) == null) || (t.HasGenericParameters && t.Methods.Any(m => m.Name == slot.Name && m.Parameters.Count == slot.Parameters.Count));
                    }
                    if (body != null && overrideBase.TryGetValue(body, out var top)) body = top;
                    if (type.IsValueType || type.HasGenericParameters || (body == null ? hidden : body.Module != p || body.DeclaringType.HasGenericParameters)) Refuse(slot);
                    else if (body != null) ListOverride(slot, type, body);
                }
            foreach (var m in newSlots.Where(m => !m.DeclaringType.IsInterface))
            {
                List<MethodDefinition> implemented;
                try { implemented = m.DeclaringType.Interfaces.SelectMany(i => i.InterfaceType.Resolve().Methods).Where(slot => slot.IsVirtual && Declared(m.DeclaringType, slot) == m).ToList(); }
                catch (AssemblyResolutionException) { implemented = null; }
                if (implemented == null || implemented.Any(slot => !newSlots.Contains(slot)) || (m.IsFinal && implemented.Count == 0)) Refuse(m);
            }
            foreach (var m in types.Where(t => !t.IsInterface).SelectMany(t => t.Methods).Where(m => m.IsVirtual && !m.IsNewSlot && !newMethods.Contains(m)))
            {
                var slot = OverriddenMethod(m);
                while (slot != null && overrideBase.TryGetValue(slot, out var above)) slot = above;
                if (slot == null || !newSlots.Contains(slot)) continue;
                if (m.DeclaringType.HasGenericParameters || typeMap.ContainsKey(m.DeclaringType)) Refuse(slot);
                else ListOverride(slot, m.DeclaringType, m);
            }
            foreach (var ins in types.SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions))
                if (ins.Operand is MethodReference called && (ins.OpCode == OpCodes.Ldvirtftn || (ins.OpCode == OpCodes.Callvirt && ins.Previous?.OpCode == OpCodes.Constrained))
                    && DefinitionOf(called) is { } md && (newSlots.Contains(md) || (overrideBase.TryGetValue(md, out var of) && newSlots.Contains(of)))) Refuse(md);
        }

        private void ResolveAddedOverrides(List<MethodDefinition> changed)
        {
            foreach (var m in overrideBase.Keys.ToList())
                while (overrideBase.TryGetValue(overrideBase[m], out var above)) overrideBase[m] = above;
            foreach (var pair in overrideBase.ToList())
            {
                var (m, bm) = (pair.Key, pair.Value);
                if (newSlots.Contains(bm))
                {
                    ListOverride(bm, m.DeclaringType, m);
                    continue;
                }
                if (!methodMap.ContainsKey(bm) || !bm.HasBody)
                {
                    result.Unsupported.Add($"Adding virtual method {m.FullName} is not supported");
                    continue;
                }
                if (!changed.Contains(bm))
                {
                    changed.Add(bm);
                    result.Members.Add(bm.FullName);
                }
                ListOverride(bm, m.DeclaringType, m);
            }
            ResolveNewSlots();
        }

        private bool Inherits(TypeDefinition type, string from)
        {
            if (type.Interfaces.Any(i => i.InterfaceType.FullName == from)) return true;
            for (var t = type.BaseType; t != null && t.Module == type.Module; t = (t as TypeDefinition)?.BaseType)
                if (t.FullName == from) return true;
            return false;
        }

        private void ResolveMessagesOfBaseClasses()
        {
            foreach (var m in bridged.Where(m => InheritedMessage(m.DeclaringType, m.Name) is { } found && !newMethods.Contains(found)).ToList())
            {
                bridged.Remove(m);
                result.Partial.Add($"AddUnityMessage: {m.FullName}");
            }
            foreach (var stub in removedStubs.Where(x => x.overridden == null).ToList())
            {
                var (removed, type, _) = stub;
                if (!(InheritedMessage(type, removed.Name) is { } inherited)) continue;
                removedStubs.Remove(stub);
                if (inherited.HasGenericParameters || inherited.DeclaringType.HasGenericParameters || inherited.IsAbstract || inherited.ReturnType.FullName != removed.ReturnType.FullName
                    || !inherited.Parameters.Select(x => x.ParameterType.FullName).SequenceEqual(removed.Parameters.Select(x => x.ParameterType.FullName)))
                    result.Partial.Add($"RemoveUnityMessage: {removed.DeclaringType.FullName}::{removed.Name}");
                else removedStubs.Add((removed, type, methodMap.TryGetValue(inherited, out var loaded) ? loaded : inherited));
            }
        }

        private MethodDefinition InheritedMessage(TypeDefinition type, string name)
        {
            for (var t = BaseOf(type); t != null; t = BaseOf(t))
                if (t.Methods.FirstOrDefault(m => m.Name == name && !m.IsStatic) is { } found) return found;
            return null;
        }

        private TypeDefinition BaseOf(TypeDefinition type)
        {
            var b = type.BaseType is GenericInstanceType generic ? generic.ElementType : type.BaseType;
            if (b == null || b is TypeDefinition) return (TypeDefinition)b;
            if (slim && aTypes.TryGetValue(b.FullName, out var known)) return known;
            try { return b.Resolve(); }
            catch (AssemblyResolutionException) { return null; }
        }

        private HashSet<string> calledNames;
        private HashSet<string> CalledNames => calledNames ??= new HashSet<string>(AllTypes(p.Types).SelectMany(t => t.Methods)
            .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "Invoke" or "InvokeRepeating" or "SendMessage" or "SendMessageUpwards" or "BroadcastMessage" or "StartCoroutine", HasParameters: true } called
                && called.Parameters[0].ParameterType.MetadataType == MetadataType.String))
            .SelectMany(m => m.Body.Instructions).Where(i => i.OpCode == OpCodes.Ldstr).Select(i => (string)i.Operand));

        private static string NameInCalls(MethodDefinition m) =>
            m.IsConstructor ? m.DeclaringType.Name.Split('`')[0] : m.IsSpecialName || m.Name is "Invoke" or "Add" ? null : m.Name;

        private void Reach(string what, string type = null, string mention = null)
        {
            if (type == null && covered.Contains(what)) return;
            result.NeedsFull = true;
            result.FullReason = what;
            result.Reaches[what] = (type, mention);
        }

        private static string SourceName(TypeDefinition type)
        {
            while (type.DeclaringType != null) type = type.DeclaringType;
            var name = type.Name.Split('`')[0];
            return type.Namespace.Length > 0 ? type.Namespace + "." + name : name;
        }

        private void FlagValuesCopiedIntoOtherCode(Dictionary<FieldDefinition, FieldDefinition> fields, Dictionary<MethodDefinition, MethodDefinition> methods)
        {
            foreach (var pair in fields)
                if (!(pair.Key.IsPrivate && pair.Value.IsPrivate) && (pair.Key.HasConstant || pair.Value.HasConstant)
                    && (!pair.Key.HasConstant || !pair.Value.HasConstant || !Equals(pair.Key.Constant, pair.Value.Constant)))
                {
                    if (slim) Reach("constant " + pair.Key.FullName, mention: pair.Key.Name);
                    if (!pair.Key.IsAssembly && usedByOthers?.Invoke(pair.Key.Name) == true) result.Partial.Add($"EditConstant: {pair.Key.DeclaringType.FullName}::{pair.Key.Name}");
                }
            foreach (var pair in methods)
            {
                if (pair.Key.IsPrivate && pair.Value.IsPrivate) continue;
                var now = pair.Key.Parameters;
                var before = pair.Value.Parameters;
                for (var i = 0; i < Math.Min(now.Count, before.Count); i++)
                    if (now[i].HasDefault != before[i].HasDefault || (now[i].HasDefault && !Equals(now[i].Constant, before[i].Constant)))
                    {
                        if (slim) Reach("default argument of " + pair.Key.FullName, mention: NameInCalls(pair.Key));
                        if (usedByOthers?.Invoke(UseKey(pair.Value)) == true) result.Partial.Add($"EditConstant: default argument of {pair.Key.FullName}");
                    }
            }
        }

        private static readonly HashSet<string> UnityMessages = new HashSet<string>(StringComparer.Ordinal)
        {
            "Awake", "Start", "Update", "FixedUpdate", "LateUpdate", "Reset", "OnEnable", "OnDisable", "OnDestroy", "OnValidate", "OnGUI",
            "OnApplicationFocus", "OnApplicationPause", "OnApplicationQuit", "OnBecameVisible", "OnBecameInvisible",
            "OnTriggerEnter", "OnTriggerExit", "OnTriggerStay", "OnTriggerEnter2D", "OnTriggerExit2D", "OnTriggerStay2D",
            "OnCollisionEnter", "OnCollisionExit", "OnCollisionStay", "OnCollisionEnter2D", "OnCollisionExit2D", "OnCollisionStay2D",
            "OnMouseDown", "OnMouseUp", "OnMouseUpAsButton", "OnMouseEnter", "OnMouseExit", "OnMouseOver", "OnMouseDrag",
            "OnDrawGizmos", "OnDrawGizmosSelected", "OnAnimatorMove", "OnAnimatorIK", "OnParticleCollision", "OnParticleTrigger",
            "OnRenderObject", "OnWillRenderObject", "OnPreRender", "OnPostRender", "OnRenderImage", "OnAudioFilterRead",
            "OnJointBreak", "OnControllerColliderHit", "OnTransformChildrenChanged", "OnTransformParentChanged",
            "OnBeforeTransformParentChanged", "OnRectTransformDimensionsChange", "OnCanvasGroupChanged", "OnDidApplyAnimationProperties",
        };

        private static bool IsUnityMessage(string name) => UnityMessages.Contains(name);

        private static string Attributes(Mono.Collections.Generic.Collection<CustomAttribute> list) =>
            string.Join("|", list.Where(IsUserAttribute).Select(AttributeKey).OrderBy(x => x, StringComparer.Ordinal));

        private static bool IsUserAttribute(CustomAttribute ca)
        {
            var type = ca.AttributeType;
            return !type.Namespace.StartsWith("System.Runtime.CompilerServices", StringComparison.Ordinal)
                && !type.Namespace.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                && type.FullName != "System.Diagnostics.DebuggerHiddenAttribute"
                && type.FullName != "System.Diagnostics.DebuggerBrowsableAttribute"
                && type.FullName != "System.Diagnostics.DebuggerStepThroughAttribute"
                && type.FullName != "System.Diagnostics.DebuggerNonUserCodeAttribute";
        }

        private static string AttributeKey(CustomAttribute ca)
        {
            var type = ca.AttributeType.FullName;
            try
            {
                return type + "(" + string.Join(",", ca.ConstructorArguments.Select(x => ArgumentText(x.Value)))
                    + ";" + string.Join(",", ca.Fields.Concat(ca.Properties).Select(n => n.Name + "=" + ArgumentText(n.Argument.Value))) + ")";
            }
            catch (Exception)
            {
                return type + ":" + Convert.ToBase64String(ca.GetBlob() ?? Array.Empty<byte>());
            }
        }

        private static string ArgumentText(object value) => value switch
        {
            CustomAttributeArgument[] items => "[" + string.Join(",", items.Select(i => ArgumentText(i.Value))) + "]",
            CustomAttributeArgument one => ArgumentText(one.Value),
            TypeReference t => "typeof(" + TypeKey(t) + ")",
            _ => value?.ToString(),
        };

        private void RecompileConstructorCallers(List<MethodDefinition> changed)
        {
            var targets = new HashSet<MethodDefinition>(changed.Where(m =>
                (m.IsConstructor && !m.IsStatic) || m.HasGenericParameters || m.DeclaringType.HasGenericParameters));
            var outside = targets.ToList();
            foreach (var m in changed.Where(m => m.DeclaringType.Name.Contains(">d__")))
                foreach (var ctor in m.DeclaringType.Methods.Where(x => x.IsConstructor && !x.IsStatic)) targets.Add(ctor);
            if (targets.Count == 0) return;
            bool Calls(Instruction i)
            {
                if (!(i.Operand is MethodReference mr) || (i.OpCode != OpCodes.Newobj && i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt)) return false;
                if (mr is MethodDefinition md) return targets.Contains(md);
                try { return mr.Resolve() is MethodDefinition r && targets.Contains(r); }
                catch (Exception) { return false; }
            }
            foreach (var t in existing.ToList())
            foreach (var m in t.Methods)
            {
                if (!m.HasBody || changed.Contains(m) || newMethods.Contains(m) || !methodMap.ContainsKey(m)) continue;
                if (m.HasGenericParameters || t.HasGenericParameters) continue;
                if (m.Body.Instructions.Any(Calls))
                {
                    changed.Add(m);
                    result.Members.Add(m.FullName);
                }
            }
            if (slim) AddBaselineCallers(outside);
        }

        private void ResolveSharedConflicts(List<MethodDefinition> changed)
        {
            foreach (var m in changed.Where(m => m.HasGenericParameters || m.DeclaringType.HasGenericParameters).ToList())
                if (methodMap.TryGetValue(m, out var original)) Instantiations(original, m);
            var editedOf = new Dictionary<MethodDefinition, MethodDefinition>();
            foreach (var pair in methodMap) editedOf[pair.Value] = pair.Key;
            foreach (var (original, versions) in sharedConflicts.ToList())
            {
                if (!editedOf.TryGetValue(original, out var edited) || !CallsAreDirect(original, edited, changed, editedOf))
                    sharedBodyConflicts.Add($"Changing {Normalize(original.FullName)} is not supported: Mono runs one copy of it for {string.Join(" and ", versions)}, which a patch cannot tell apart");
                else callSiteRetargeted.Add(edited);
                if (result.NeedsFull) return;
            }
        }

        private bool CallsAreDirect(MethodDefinition original, MethodDefinition edited, List<MethodDefinition> changed, Dictionary<MethodDefinition, MethodDefinition> editedOf)
        {
            if (original.IsVirtual || original.IsAbstract) return false;
            if (UsedElsewhere(original)) return false;
            foreach (var type in AllTypes(a.Types))
            foreach (var caller in type.Methods.Where(x => x.HasBody))
            foreach (var ins in caller.Body.Instructions)
            {
                if (!(ins.Operand is MethodReference mr)) continue;
                var element = mr is GenericInstanceMethod gim ? gim.ElementMethod : mr;
                MethodDefinition resolved;
                try { resolved = element.Resolve(); }
                catch (Exception) { continue; }
                if (resolved != original) continue;
                if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) return false;
                var typeArgs = element.DeclaringType is GenericInstanceType git ? git.GenericArguments : (IEnumerable<TypeReference>)Array.Empty<TypeReference>();
                var methodArgs = mr is GenericInstanceMethod g ? g.GenericArguments : (IEnumerable<TypeReference>)Array.Empty<TypeReference>();
                if (typeArgs.Concat(methodArgs).Any(x => x.ContainsGenericParameter)) return false;
                if (caller == original) continue;
                if (!editedOf.TryGetValue(caller, out var resent))
                {
                    if (slim) { result.NeedsFull = true; result.FullReason = $"the callers of {original.FullName} must be rewritten"; return true; }
                    return false;
                }
                if (!changed.Contains(resent)) return false;
            }
            return true;
        }

        internal static string UseKey(MemberReference m) => m.DeclaringType.GetElementType().FullName + "::" + m.Name;

        internal static bool IsBurstCompiled(MethodDefinition m) =>
            m.CustomAttributes.Concat(m.DeclaringType.CustomAttributes).Any(ca => ca.AttributeType.FullName == "Unity.Burst.BurstCompileAttribute");

        private BaselineModule index;
        private BaselineModule Index => index ??= baselineModule ?? new BaselineModule(baselineImage, null);

        private bool UsedElsewhere(IMemberDefinition original)
        {
            var key = UseKey((MemberReference)original);
            var isPrivate = original is MethodDefinition method ? method.IsPrivate : ((FieldDefinition)original).IsPrivate;
            if (usedByOthers != null && !isPrivate && usedByOthers(key)) return true;
            return earlierTypes.Count > 0 && AllTypes(p.Types.Where(t => earlierTypes.ContainsKey(t.FullName))).SelectMany(t => t.Methods)
                .Where(m => m.HasBody).SelectMany(m => m.Body.Instructions).Any(i => i.Operand is MemberReference { DeclaringType: not null } r && UseKey(r) == key);
        }

        private void AddBaselineCallers(List<MethodDefinition> targets)
        {
            var inImage = new HashSet<TypeDefinition>(typeMap.Values);
            foreach (var target in targets)
            {
                if (!methodMap.TryGetValue(target, out var original)) continue;
                foreach (var token in baselineModule.CallersOf(original.MetadataToken.ToInt32()))
                {
                    if (!(a.LookupToken(new MetadataToken((uint)token)) is MethodDefinition caller) || inImage.Contains(caller.DeclaringType) || rejit.Contains(caller)
                        || baselineModule.IsGenericCaller(token)) continue;
                    rejit.Add(caller);
                    result.Members.Add(caller.FullName);
                }
            }
        }

        private const int InlineLimit = 32;
        private const int MaxInlineCallers = 30;

        internal static bool IsInlineCandidate(MethodDefinition m) =>
            IsSmall(m) && !m.IsConstructor && !(m.IsVirtual && m.DeclaringType.IsValueType) && !m.HasGenericParameters && !m.DeclaringType.HasGenericParameters;

        internal static bool IsSmallConstructor(MethodDefinition m) => m.IsConstructor && IsSmall(m) && !m.DeclaringType.HasGenericParameters;

        private static bool IsSmall(MethodDefinition m) =>
            m.HasBody && !(m.IsConstructor && m.IsStatic)
            && (m.ImplAttributes & MethodImplAttributes.NoInlining) == 0 && !m.Body.HasExceptionHandlers
            && (m.Body.CodeSize <= InlineLimit || (m.ImplAttributes & MethodImplAttributes.AggressiveInlining) != 0);

        private HashSet<MethodDefinition> RejitInlineCallers(List<MethodDefinition> changed)
        {
            var covered = new HashSet<MethodDefinition>();
            var candidates = new List<(MethodDefinition edited, MethodDefinition original)>();
            foreach (var m in changed.ToList())
            {
                var edited = methodMap.TryGetValue(m, out var original) && IsEdited(original, m);
                if (m.IsConstructor && !(edited && IsSmallConstructor(original))) covered.Add(m);
                if (!edited || !(IsInlineCandidate(original) || IsSmallConstructor(original)) || UsedElsewhere(original)) continue;
                candidates.Add((m, original));
            }

            foreach (var (edited, original) in candidates)
            {
                var found = CodeHolding(original.MetadataToken, changed);
                if (found == null) continue;
                covered.Add(edited);
                inlineWalked.UnionWith(found);
                rejit.AddRange(found.Where(m => m != original && !InPatch(m, changed)));
            }
            return covered;
        }

        private void RejitReadonlyReaders(List<MethodDefinition> changed)
        {
            var set = staticCtorsToRun.Concat(newMethods.Where(m => m.IsConstructor && m.IsStatic)).SelectMany(m => m.Body.Instructions)
                .Where(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldDefinition).Select(i => fieldMap.TryGetValue((FieldDefinition)i.Operand, out var field) ? field : null)
                .Concat(removedInitializers).Where(f => f != null && f.IsInitOnly).Distinct();
            foreach (var field in set.ToList())
            {
                var name = $"{field.DeclaringType.FullName}::{field.Name}";
                if (Index.InBurstCode(field.MetadataToken.ToInt32())) result.Partial.Add($"EditBurstCompiled: {name}");
                var found = UsedElsewhere(field) ? null : CodeHolding(field.MetadataToken, changed);
                if (found == null) { result.Partial.Add($"EditReadonlyStatic: {name}"); continue; }
                inlineWalked.UnionWith(found);
                readonlyReaders.UnionWith(found);
                rejit.AddRange(found.Where(m => !InPatch(m, changed)));
            }
        }

        private Dictionary<MethodDefinition, MethodDefinition> editedOf;

        private bool InPatch(MethodDefinition original, List<MethodDefinition> changed)
        {
            editedOf ??= methodMap.ToDictionary(pair => pair.Value, pair => pair.Key);
            return (editedOf.TryGetValue(original, out var own) && changed.Contains(own)) || rejit.Contains(original);
        }

        private List<MethodDefinition> CodeHolding(MetadataToken member, List<MethodDefinition> changed)
        {
            var found = new List<MethodDefinition>();
            var seen = new HashSet<int> { member.ToInt32() };
            var queue = new Queue<int>(seen);
            var added = 0;
            while (queue.Count > 0)
            {
                foreach (var token in Index.CallersOf(queue.Dequeue()))
                {
                    if (!seen.Add(token)) continue;
                    if (!(a.LookupToken(new MetadataToken((uint)token)) is MethodDefinition caller) || (!InPatch(caller, changed) && ++added > MaxInlineCallers)) return null;
                    if (Index.IsGenericCaller(token) && Instantiations(caller, null).Count == 0) return null;
                    found.Add(caller);
                    if (!IsSmall(caller)) continue;
                    if (!(IsInlineCandidate(caller) || IsSmallConstructor(caller)) || UsedElsewhere(caller)) return null;
                    queue.Enqueue(token);
                }
            }
            return found;
        }

        private static string FieldKey(FieldDefinition f) => $"{f.DeclaringType.FullName}::{f.Name}:{f.FieldType.FullName}";

        private bool AddFieldDefault(FieldDefinition f)
        {
            foreach (var ctor in f.DeclaringType.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody))
            {
                var ins = ctor.Body.Instructions;
                for (var i = 2; i < ins.Count; i++)
                {
                    if (ins[i].OpCode != OpCodes.Stfld || ins[i].Operand != f) continue;
                    var at = ins[i - 1].OpCode.Code is Code.Conv_I8 or Code.Conv_R4 or Code.Conv_R8 ? i - 2 : i - 1;
                    if (at < 1 || ins[at - 1].OpCode != OpCodes.Ldarg_0) continue;
                    var value = ConstantText(ins[at]);
                    if (value != null) { result.FieldDefaults.Add(FieldKey(f) + "\t" + value); return true; }
                }
            }
            return false;
        }

        private static bool AssignedInConstructor(FieldDefinition f) =>
            f.DeclaringType.Methods.Any(m => m.IsConstructor && !m.IsStatic && m.HasBody && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand == f));

        private MethodDefinition SynthesizeInitializer(FieldDefinition f)
        {
            var type = f.DeclaringType;
            if (type.HasGenericParameters || type.IsValueType) return null;
            foreach (var ctor in type.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody))
            {
                var ins = ctor.Body.Instructions;
                for (var s = 1; s < ins.Count; s++)
                {
                    if (ins[s].OpCode != OpCodes.Stfld || ins[s].Operand != f) continue;
                    var start = s - 1;
                    while (start >= 0 && ins[start].OpCode != OpCodes.Ldarg_0) start--;
                    if (start < 0) continue;
                    var expression = WithoutDelegateCache(ins.Skip(start + 1).Take(s - start - 1).ToList(), ins[s]);
                    if (!IsSelfContained(expression, ins[s])) continue;

                    var init = new MethodDefinition("<kw>init_" + f.Name, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, f.FieldType);
                    type.Methods.Add(init);
                    init.Body.InitLocals = true;
                    foreach (var v in ctor.Body.Variables) init.Body.Variables.Add(new VariableDefinition(v.VariableType));
                    var copies = new Dictionary<Instruction, Instruction>();
                    foreach (var i in expression)
                    {
                        var copy = Instruction.Create(OpCodes.Nop);
                        copy.OpCode = i.OpCode;
                        copy.Operand = i.Operand;
                        copies[i] = copy;
                        init.Body.Instructions.Add(copy);
                    }
                    var ret = Instruction.Create(OpCodes.Ret);
                    init.Body.Instructions.Add(ret);
                    copies[ins[s]] = ret;
                    foreach (var c in init.Body.Instructions)
                    {
                        if (c.Operand is Instruction target) c.Operand = copies[target];
                        else if (c.Operand is VariableDefinition v) c.Operand = init.Body.Variables[v.Index];
                    }
                    return init;
                }
            }
            return null;
        }

        private static List<Instruction> WithoutDelegateCache(List<Instruction> expression, Instruction end)
        {
            var n = expression.Count;
            for (var i = 0; i + 5 < n; i++)
            {
                if (expression[i].OpCode != OpCodes.Ldsfld || expression[i].Operand is not FieldReference cache
                    || !cache.Name.StartsWith("<>9__", StringComparison.Ordinal)) continue;
                if (expression[i + 1].OpCode != OpCodes.Dup || expression[i + 2].OpCode.Code is not (Code.Brtrue or Code.Brtrue_S)
                    || expression[i + 2].Operand != end || expression[i + 3].OpCode != OpCodes.Pop) continue;
                if (expression[n - 2].OpCode != OpCodes.Dup || expression[n - 1].OpCode != OpCodes.Stsfld
                    || (expression[n - 1].Operand as FieldReference)?.FullName != cache.FullName) continue;
                return expression.Take(i).Concat(expression.Skip(i + 4).Take(n - 2 - (i + 4))).ToList();
            }
            return expression;
        }

        private static int? LocalIndex(Instruction i) => i.OpCode.Code switch
        {
            Code.Ldloc_0 or Code.Stloc_0 => 0,
            Code.Ldloc_1 or Code.Stloc_1 => 1,
            Code.Ldloc_2 or Code.Stloc_2 => 2,
            Code.Ldloc_3 or Code.Stloc_3 => 3,
            Code.Ldloc or Code.Ldloc_S or Code.Ldloca or Code.Ldloca_S or Code.Stloc or Code.Stloc_S => ((VariableDefinition)i.Operand).Index,
            _ => null,
        };

        private static bool IsSelfContained(List<Instruction> expression, Instruction end = null)
        {
            var depth = 0;
            var unreachable = false;
            var written = new HashSet<int>();
            var targets = new Dictionary<Instruction, int>();
            for (var n = 0; n < expression.Count; n++)
            {
                var i = expression[n];
                if (targets.TryGetValue(i, out var at))
                {
                    if (!unreachable && at != depth) return false;
                    depth = at;
                    unreachable = false;
                }
                else if (unreachable) return false;

                int pops, pushes;
                var code = i.OpCode.Code;
                var name = i.OpCode.Name;
                if (code == Code.Nop) continue;
                if (i.OpCode.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                {
                    if (end == null || i.Operand is not Instruction target) return false;
                    var conditional = i.OpCode.FlowControl == FlowControl.Cond_Branch;
                    var unary = code is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S;
                    depth -= !conditional ? 0 : unary ? 1 : 2;
                    if (depth < 0 || (target != end && expression.IndexOf(target) <= n)) return false;
                    if (targets.TryGetValue(target, out var seen) && seen != depth) return false;
                    targets[target] = depth;
                    if (!conditional) unreachable = true;
                    continue;
                }
                if (end != null && LocalIndex(i) is int local)
                {
                    if (code is Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3) { written.Add(local); pops = 1; pushes = 0; }
                    else if (written.Contains(local)) { pops = 0; pushes = 1; }
                    else return false;
                }
                else if (end != null && code is Code.Ceq or Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un) { pops = 2; pushes = 1; }
                else if (code is Code.Ldnull or Code.Ldstr or Code.Ldsfld or Code.Ldtoken or Code.Ldftn or (>= Code.Ldc_I4_M1 and <= Code.Ldc_R8)) { pops = 0; pushes = 1; }
                else if (name.StartsWith("conv", StringComparison.Ordinal) || code is Code.Box or Code.Unbox_Any or Code.Castclass or Code.Isinst or Code.Newarr or Code.Neg or Code.Not) { pops = 1; pushes = 1; }
                else if (code is Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Rem or Code.And or Code.Or or Code.Xor or Code.Shl or Code.Shr) { pops = 2; pushes = 1; }
                else if (code == Code.Dup) { pops = 1; pushes = 2; }
                else if (name.StartsWith("stelem", StringComparison.Ordinal)) { pops = 3; pushes = 0; }
                else if (code is Code.Call or Code.Callvirt or Code.Newobj && i.Operand is MethodReference m)
                {
                    pops = m.Parameters.Count + (m.HasThis && code != Code.Newobj ? 1 : 0);
                    pushes = code == Code.Newobj || m.ReturnType.MetadataType != MetadataType.Void ? 1 : 0;
                }
                else return false;
                depth -= pops;
                if (depth < 0) return false;
                depth += pushes;
            }
            if (end != null && targets.TryGetValue(end, out var atEnd))
            {
                if (!unreachable && atEnd != depth) return false;
                depth = atEnd;
            }
            return depth == 1;
        }

        private static string ConstantText(Instruction c) => c.OpCode.Code switch
        {
            Code.Ldc_I4_M1 => "-1",
            >= Code.Ldc_I4_0 and <= Code.Ldc_I4_8 => ((int)(c.OpCode.Code - Code.Ldc_I4_0)).ToString(),
            Code.Ldc_I4_S or Code.Ldc_I4 or Code.Ldc_I8 or Code.Ldc_R4 or Code.Ldc_R8 =>
                Convert.ToString(c.Operand, System.Globalization.CultureInfo.InvariantCulture),
            Code.Ldstr => (string)c.Operand,
            _ => null,
        };

        private string SerializedFields(TypeDefinition t) => !t.IsSerializable && !IsUnityObject(t) ? "" : string.Join(",", t.Fields
            .Where(f => !f.IsStatic && !f.IsInitOnly && !f.IsNotSerialized && IsSerialized(f.FieldType)
                && (f.IsPublic || f.CustomAttributes.Any(ca => ca.AttributeType.FullName is "UnityEngine.SerializeField" or "UnityEngine.SerializeReference")))
            .Select(f => f.Name + ":" + Normalize(f.FieldType.FullName)).OrderBy(x => x, StringComparer.Ordinal));

        private static bool IsSerialized(TypeReference type) => type switch
        {
            ArrayType array => IsSerialized(array.ElementType),
            GenericInstanceType list when list.ElementType.FullName == "System.Collections.Generic.List`1" => IsSerialized(list.GenericArguments[0]),
            _ => type.IsPrimitive || type.FullName == "System.String" || !type.FullName.StartsWith("System.", StringComparison.Ordinal),
        };

        // shortcut: a type the project itself finds by its own base class or interface reads as applied; matters once it scans for those.
        private static bool IsLookedUp(TypeDefinition t)
        {
            static bool Found(CustomAttribute ca) => IsUserAttribute(ca) && !ca.AttributeType.Namespace.StartsWith("System", StringComparison.Ordinal);
            static bool OfEditor(TypeReference x) => x != null && x.Namespace.StartsWith("UnityEditor", StringComparison.Ordinal);
            return t.CustomAttributes.Any(Found) || t.Methods.Any(m => m.CustomAttributes.Any(Found)) || OfEditor(t.BaseType) || t.Interfaces.Any(i => OfEditor(i.InterfaceType));
        }

        private bool IsUnityObject(TypeDefinition t)
        {
            while (t?.BaseType != null && t.BaseType.FullName != "System.Object")
            {
                var name = t.BaseType.FullName;
                if (name == "UnityEngine.MonoBehaviour" || name == "UnityEngine.ScriptableObject") return true;
                t = BaseOf(t);
                if (t == null) return name.StartsWith("UnityEngine.", StringComparison.Ordinal) || name.StartsWith("TMPro.", StringComparison.Ordinal);
            }
            return false;
        }

        private bool ResolvesFromCallingAssembly(MethodDefinition m)
        {
            var ins = m.Body.Instructions;
            for (var i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode.Code != Code.Call && ins[i].OpCode.Code != Code.Callvirt) continue;
                if (!(ins[i].Operand is MethodReference call)) continue;
                var owner = call.DeclaringType.FullName;
                if (owner == "System.Reflection.Assembly" && call.Name == "GetCallingAssembly") return true;
                if (owner == "System.Reflection.Assembly" && call.Name == "GetExecutingAssembly")
                {
                    if (OriginType(m) == null) return true;
                    continue;
                }
                if (owner != "System.Type" || call.Name != "GetType" || call.Parameters.Count == 0 || call.Parameters[0].ParameterType.FullName != "System.String") continue;
                if (IsQualifiedLiteral(ins, i)) continue;
                if (call.Parameters.Count != 1 || OriginType(m) == null) return true;
            }
            return false;
        }

        private static bool IsQualifiedLiteral(Mono.Collections.Generic.Collection<Instruction> ins, int call)
        {
            for (var back = call - 1; back >= 0 && back >= call - 4; back--)
                if (ins[back].OpCode.Code == Code.Ldstr && ((string)ins[back].Operand).Contains(',')) return true;
            return false;
        }

        private TypeDefinition OriginType(MethodDefinition m)
        {
            var top = m.DeclaringType;
            while (top.DeclaringType != null) top = top.DeclaringType;
            return top.HasGenericParameters || !existing.Contains(top) ? null : top;
        }

        private bool RewriteAssemblyLookup(MethodDefinition m, Instruction original, Instruction copy, MethodBody body, List<Instruction> il)
        {
            if (!(original.OpCode.Code == Code.Call || original.OpCode.Code == Code.Callvirt) || !(original.Operand is MethodReference call)) return false;
            var executing = call.DeclaringType.FullName == "System.Reflection.Assembly" && call.Name == "GetExecutingAssembly";
            var byName = call.DeclaringType.FullName == "System.Type" && call.Name == "GetType" && !call.HasThis && call.Parameters.Count == 1
                && call.Parameters[0].ParameterType.FullName == "System.String" && !IsQualifiedLiteral(m.Body.Instructions, m.Body.Instructions.IndexOf(original));
            if (!executing && !byName) return false;
            var origin = OriginType(m);
            if (origin == null) return false;
            body.MaxStackSize += 3;

            var core = p.TypeSystem.CoreLibrary;
            var type = new TypeReference("System", "Type", p, core);
            var assembly = new TypeReference("System.Reflection", "Assembly", p, core);
            var handle = new TypeReference("System", "RuntimeTypeHandle", p, core) { IsValueType = true };
            var fromHandle = new MethodReference("GetTypeFromHandle", type, type) { HasThis = false };
            fromHandle.Parameters.Add(new ParameterDefinition(handle));
            var getAssembly = new MethodReference("get_Assembly", assembly, type) { HasThis = true };

            IEnumerable<Instruction> OriginAssembly()
            {
                yield return Instruction.Create(OpCodes.Ldtoken, Retarget(origin));
                yield return Instruction.Create(OpCodes.Call, fromHandle);
                yield return Instruction.Create(OpCodes.Callvirt, getAssembly);
            }

            if (executing)
            {
                var first = true;
                foreach (var ins in OriginAssembly())
                {
                    if (first) { copy.OpCode = ins.OpCode; copy.Operand = ins.Operand; il.Add(copy); first = false; }
                    else il.Add(ins);
                }
                return true;
            }

            var name = new VariableDefinition(p.TypeSystem.String);
            body.Variables.Add(name);
            var typeGetType = new MethodReference("GetType", type, type) { HasThis = false };
            typeGetType.Parameters.Add(new ParameterDefinition(p.TypeSystem.String));
            var assemblyGetType = new MethodReference("GetType", type, assembly) { HasThis = true };
            assemblyGetType.Parameters.Add(new ParameterDefinition(p.TypeSystem.String));
            var done = Instruction.Create(OpCodes.Nop);

            copy.OpCode = OpCodes.Stloc;
            copy.Operand = name;
            il.Add(copy);
            il.Add(Instruction.Create(OpCodes.Ldloc, name));
            il.Add(Instruction.Create(OpCodes.Call, typeGetType));
            il.Add(Instruction.Create(OpCodes.Dup));
            il.Add(Instruction.Create(OpCodes.Brtrue, done));
            il.Add(Instruction.Create(OpCodes.Pop));
            il.AddRange(OriginAssembly());
            il.Add(Instruction.Create(OpCodes.Ldloc, name));
            il.Add(Instruction.Create(OpCodes.Callvirt, assemblyGetType));
            il.Add(done);
            return true;
        }

        private static MethodDefinition OverriddenMethod(MethodDefinition m)
        {
            try { return m.GetBaseMethod(); }
            catch (AssemblyResolutionException) { return null; }
        }

        private static readonly string DefaultInitializerHash =
            Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes("default")));

        private void FlagRemovedInitializers(MethodDefinition baseline, MethodDefinition edited, TypeDefinition tp)
        {
            var oldSegments = InitializerSegments(baseline);
            var newSegments = edited == null ? new List<(string key, List<Instruction> code)>() : InitializerSegments(edited);
            if (oldSegments == null || newSegments == null) return;
            string Target((string key, List<Instruction> code) s) => SlotName((FieldReference)s.code[s.code.Count - 1].Operand);
            var kept = new HashSet<string>(newSegments.Select(Target));
            foreach (var s in oldSegments.Where(s => !kept.Contains(Target(s)) && tp.Fields.Any(f => f.IsStatic && SlotName(f) == Target(s))))
            {
                var field = baseline.DeclaringType.Fields.FirstOrDefault(f => f.IsStatic && f.Name == Target(s));
                if (field == null) result.Partial.Add($"RemoveStaticInitializer: {tp.FullName}::{Target(s)}");
                else if (!removedInitializers.Contains(field)) removedInitializers.Add(field);
            }
        }

        private string SlotName(FieldReference f) => f is FieldDefinition own && fieldMap.TryGetValue(own, out var was) ? was.Name : f.Name;

        private bool KeepEditedInitializers(MethodDefinition baseline, MethodDefinition edited)
        {
            var oldSegments = InitializerSegments(baseline);
            var newSegments = InitializerSegments(edited);
            if (oldSegments == null || newSegments == null) return true;

            var oldKeys = new HashSet<string>(oldSegments.Select(s => s.key));
            var rerun = new HashSet<object>();
            var unchanged = newSegments.Where(s =>
            {
                if (oldKeys.Contains(s.key) && !RanEarlier(edited, s.code) && !s.code.Any(i => i.OpCode == OpCodes.Ldsfld && rerun.Contains(i.Operand))) return true;
                rerun.Add(s.code[s.code.Count - 1].Operand);
                return false;
            }).ToList();
            if (unchanged.Count == newSegments.Count) return false;
            foreach (var segment in unchanged)
                foreach (var ins in segment.code) edited.Body.Instructions.Remove(ins);
            edited.DebugInformation.SequencePoints.Clear();
            return true;
        }

        private bool RanEarlier(MethodDefinition cctor, List<Instruction> segment) =>
            RanWhole(cctor) || ranInits.Contains($"{cctor.DeclaringType.FullName}::{SlotName((FieldReference)segment[segment.Count - 1].Operand)}");

        private bool RanWhole(MethodDefinition cctor) => ranInits.Contains($"{cctor.DeclaringType.FullName}::.cctor");

        private bool RunsEarlierInitializer(MethodDefinition cctor) =>
            ranInits.Count > 0 && (RanWhole(cctor) || InitializerSegments(cctor)?.Any(s => RanEarlier(cctor, s.code)) == true);

        private void AddStaticInits(MethodDefinition cctor)
        {
            if (!SplitInitializers(cctor)) result.StaticInits.Add($"{cctor.DeclaringType.FullName}::.cctor\t{result.Digests[cctor.FullName]}\t{holders[cctor].Name}");
        }

        private bool SplitInitializers(MethodDefinition cctor)
        {
            if (cctor.DeclaringType.HasGenericParameters) return false;
            var segments = InitializerSegments(cctor);
            if (segments == null || segments.Count == 0) return false;
            var hashes = new Dictionary<object, string>();
            foreach (var (key, code) in segments)
            {
                var field = (FieldReference)code[code.Count - 1].Operand;
                var part = new MethodDefinition("cctor_init_" + field.Name, MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, cctor.ReturnType)
                {
                    DeclaringType = cctor.DeclaringType,
                };
                part.Body.MaxStackSize = cctor.Body.MaxStackSize;
                foreach (var ins in code)
                {
                    var copy = Instruction.Create(OpCodes.Nop);
                    copy.OpCode = ins.OpCode;
                    copy.Operand = ins.Operand;
                    part.Body.Instructions.Add(copy);
                }
                foreach (var copy in part.Body.Instructions)
                    if (copy.Operand is Instruction target) copy.Operand = part.Body.Instructions[code.IndexOf(target)];
                part.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                holders[part] = CreateHolderSignature(part);
                CopyBody(part, holders[part]);
                result.Digests[part.FullName] = Digest(part);
                var read = string.Concat(code.Where(i => i.OpCode == OpCodes.Ldsfld).Select(i => hashes.TryGetValue(i.Operand, out var other) ? other : ""));
                var hash = hashes[field] = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key + read)));
                result.StaticInits.Add($"{cctor.DeclaringType.FullName}::{SlotName(field)}\t{hash}\t{holders[part].Name}");
            }
            return true;
        }

        private List<(string key, List<Instruction> code)> InitializerSegments(MethodDefinition m)
        {
            if (m.Body.Variables.Count > 0 || m.Body.ExceptionHandlers.Count > 0) return null;
            var segments = new List<(string, List<Instruction>)>();
            var code = new List<Instruction>();
            string Operand(object operand) => operand switch
            {
                Instruction target => "@" + code.IndexOf(target),
                FieldDefinition f when fieldMap.TryGetValue(f, out var was) => OperandKey(was),
                MethodReference r when r.Module == p && LambdaNumber.IsMatch(r.Name) => LoadedLambda(r) is { } was ? OperandKey(was) : "new " + Digest(DefinitionOf(r)),
                _ => OperandKey(operand),
            };
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.OpCode.Code == Code.Ret) return code.Count == 0 ? segments : null;
                code.Add(ins);
                if (ins.OpCode.Code != Code.Stsfld) continue;
                if (!IsSelfContained(code.Take(code.Count - 1).ToList(), ins)) return null;
                segments.Add((string.Concat(code.Select(i => $"{i.OpCode.Code} {Operand(i.Operand)}\n")), code));
                code = new List<Instruction>();
            }
            return null;
        }

        private static string Digest(MethodDefinition m)
        {
            if (!m.HasBody) return "";
            var text = new System.Text.StringBuilder();
            foreach (var v in m.Body.Variables) text.Append(Normalize(TypeKey(v.VariableType))).Append(';');
            foreach (var ins in m.Body.Instructions) text.Append(ins.OpCode.Code).Append(' ').Append(OperandKey(ins.Operand)).Append('\n');
            return Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
        }

        private static readonly bool DebugDiff = Environment.GetEnvironmentVariable("KW_DEBUG_DIFF") == "1";

        private static bool Differs(MethodDefinition m, string why)
        {
            if (DebugDiff) Console.Error.WriteLine($"  body differs {m.FullName}: {why}");
            return false;
        }

        private static string FirstDifference(MethodBody x, MethodBody y)
        {
            if (!DebugDiff) return "";
            var i = 0;
            while (i < x.Instructions.Count && i < y.Instructions.Count && x.Instructions[i].OpCode == y.Instructions[i].OpCode) i++;
            string At(MethodBody body) => string.Join(", ", body.Instructions.Skip(Math.Max(0, i - 3)).Take(7).Select(c => c.OpCode + " " + OperandKey(c.Operand)));
            return $"; from {i}: {At(x)} / {At(y)}";
        }

        private static bool SameCode(MethodDefinition x, MethodDefinition y)
        {
            var bx = x.Body;
            var by = y.Body;
            if (bx.Instructions.Count != by.Instructions.Count || bx.Variables.Count != by.Variables.Count
                || bx.ExceptionHandlers.Count != by.ExceptionHandlers.Count || bx.InitLocals != by.InitLocals)
                return Differs(x, $"counts {bx.Instructions.Count}/{by.Instructions.Count} instructions, {bx.Variables.Count}/{by.Variables.Count} locals{FirstDifference(bx, by)}");
            for (var i = 0; i < bx.Variables.Count; i++)
                if (Normalize(bx.Variables[i].VariableType.FullName) != Normalize(by.Variables[i].VariableType.FullName))
                    return Differs(x, $"local {i}: {bx.Variables[i].VariableType.FullName} / {by.Variables[i].VariableType.FullName}");
            for (var i = 0; i < bx.Instructions.Count; i++)
            {
                var ix = bx.Instructions[i];
                var iy = by.Instructions[i];
                if (ix.OpCode != iy.OpCode || OperandKey(ix.Operand) != OperandKey(iy.Operand))
                    return Differs(x, $"instruction {i}: {ix.OpCode} {OperandKey(ix.Operand)} / {iy.OpCode} {OperandKey(iy.Operand)}");
            }
            for (var i = 0; i < bx.ExceptionHandlers.Count; i++)
            {
                var hx = bx.ExceptionHandlers[i];
                var hy = by.ExceptionHandlers[i];
                if (hx.HandlerType != hy.HandlerType || hx.TryStart?.Offset != hy.TryStart?.Offset || hx.HandlerStart?.Offset != hy.HandlerStart?.Offset
                    || hx.CatchType?.FullName != hy.CatchType?.FullName) return false;
            }
            return true;
        }

        private static bool BodyEquals(MethodDefinition x, MethodDefinition y)
        {
            if (!SameCode(x, y)) return false;
            if (x.IsConstructor && x.IsStatic) return true;
            var sx = x.DebugInformation.SequencePoints.Where(s => !s.IsHidden).ToList();
            var sy = y.DebugInformation.SequencePoints.Where(s => !s.IsHidden).ToList();
            if (sx.Count != sy.Count) return Differs(x, $"sequence points {sx.Count}/{sy.Count}");
            if (sx.Count == 0) return true;
            var byLine = !x.IsConstructor;
            int bx0 = sx[0].StartLine, by0 = sy[0].StartLine;
            for (var i = 0; i < sx.Count; i++)
                if (sx[i].Offset != sy[i].Offset || sx[i].StartColumn != sy[i].StartColumn
                    || (byLine && (sx[i].StartLine - bx0 != sy[i].StartLine - by0 || sx[i].EndLine - bx0 != sy[i].EndLine - by0 || sx[i].EndColumn != sy[i].EndColumn)))
                    return Differs(x, $"sequence point {i}: offset {sx[i].Offset}/{sy[i].Offset}, line {sx[i].StartLine - bx0}/{sy[i].StartLine - by0}, column {sx[i].StartColumn}/{sy[i].StartColumn}");
            return true;
        }

        private bool IsEdited(MethodDefinition ma, MethodDefinition m) => NamesOtherLambdas(ma, m) || !BodyEquals(ma, m) || UsesGrownStateMachine(m);

        private MethodDefinition LoadedLambda(MethodReference r) =>
            DefinitionOf(r) is { } m && typeMap.TryGetValue(m.DeclaringType, out var ta) && MatchMethods(m.DeclaringType, ta).TryGetValue(m, out var was) ? was : null;

        private bool NamesOtherLambdas(MethodDefinition ma, MethodDefinition m)
        {
            static List<(MethodReference Lambda, bool Delegate)> Lambdas(MethodDefinition x) =>
                x.Body.Instructions.Where(i => i.Operand is MethodReference r && LambdaNumber.IsMatch(r.Name)).Select(i => ((MethodReference)i.Operand, i.OpCode == OpCodes.Ldftn)).ToList();
            var was = Lambdas(ma);
            var makes = Lambdas(m);
            var now = makes.Select(x => LoadedLambda(x.Lambda)).ToList();
            if (was.Select(x => DefinitionOf(x.Lambda)).SequenceEqual(now)) return false;
            if ((makes.Any(x => LoadedLambda(x.Lambda) == null && !HoldsGrown(x.Lambda.DeclaringType)) && was.Any(x => x.Delegate && !now.Contains(DefinitionOf(x.Lambda))))
                || (was.Count == now.Count && !now.Contains(null)))
                rehomedLambdas.Add(Normalize(m.FullName));
            return true;
        }

        private static string OperandKey(object o) => o switch
        {
            null => "",
            Instruction i => "@" + i.Offset,
            Instruction[] arr => string.Join(",", arr.Select(i => "@" + i.Offset)),
            VariableDefinition v => "v" + v.Index,
            ParameterDefinition pd => "p" + pd.Index,
            TypeReference t => Normalize(TypeKey(t)),
            MemberReference m => Normalize(MemberKey(m)),
            CallSite cs => Normalize(cs.FullName),
            _ => o.ToString(),
        };

        private static string TypeKey(TypeReference t)
        {
            switch (t)
            {
                case null: return "";
                case GenericParameter gp: return (gp.Type == GenericParameterType.Type ? "!" : "!!") + gp.Position;
                case ArrayType at: return TypeKey(at.ElementType) + "[" + new string(',', at.Rank - 1) + "]";
                case ByReferenceType br: return TypeKey(br.ElementType) + "&";
                case PointerType pt: return TypeKey(pt.ElementType) + "*";
                case PinnedType pin: return TypeKey(pin.ElementType) + " pinned";
                case RequiredModifierType rm: return TypeKey(rm.ElementType) + " modreq(" + TypeKey(rm.ModifierType) + ")";
                case OptionalModifierType om: return TypeKey(om.ElementType) + " modopt(" + TypeKey(om.ModifierType) + ")";
                case GenericInstanceType git: return TypeKey(git.ElementType) + "<" + string.Join(",", git.GenericArguments.Select(TypeKey)) + ">";
                case TypeDefinition d when d.HasGenericParameters && d.Name.StartsWith("<>f__AnonymousType", StringComparison.Ordinal):
                    return d.FullName + "(" + string.Join(",", d.GenericParameters.Select(g => g.Name)) + ")";
                default: return t.FullName;
            }
        }

        private static string MemberKey(MemberReference m) => m switch
        {
            GenericInstanceMethod g => MemberKey(g.ElementMethod) + "<" + string.Join(",", g.GenericArguments.Select(TypeKey)) + ">",
            MethodReference mr => MethodKey(mr, TypeKey(mr.DeclaringType)),
            FieldReference fr => TypeKey(fr.FieldType) + " " + TypeKey(fr.DeclaringType) + "::" + fr.Name,
            _ => m.FullName,
        };

        private static string MethodKey(MethodReference m, string declaring) =>
            TypeKey(m.ReturnType) + " " + declaring + "::" + m.Name + "(" + string.Join(",", m.Parameters.Select(p => TypeKey(p.ParameterType))) + ")" + m.GenericParameters.Count;

        private static string OpenKey(MethodReference m) =>
            MethodKey(m is GenericInstanceMethod g ? g.ElementMethod : m, m.DeclaringType.GetElementType().FullName);

        private MethodDefinition CreateHolderSignature(MethodDefinition m)
        {
            var name = $"{m.DeclaringType.FullName.Replace('.', '_').Replace('/', '_')}__{m.Name.Replace('.', '_')}__{holder.Methods.Count}";
            var h = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, p.TypeSystem.Void)
            {
                NoInlining = true,
            };
            holder.Methods.Add(h);

            var generics = new Dictionary<GenericParameter, GenericParameter>();
            foreach (var gp in m.DeclaringType.GenericParameters.Concat(m.GenericParameters))
            {
                var hp = new GenericParameter(gp.Name, h) { Attributes = gp.Attributes };
                h.GenericParameters.Add(hp);
                generics[gp] = hp;
            }
            holderGenerics[m] = generics;
            currentGenerics = generics;

            h.ReturnType = Retarget(m.ReturnType);
            if (m.HasThis)
            {
                TypeReference self = External(m.DeclaringType);
                if (m.DeclaringType.HasGenericParameters)
                {
                    var git = new GenericInstanceType(self);
                    foreach (var gp in m.DeclaringType.GenericParameters) git.GenericArguments.Add(generics[gp]);
                    self = git;
                }
                h.Parameters.Add(new ParameterDefinition("this", ParameterAttributes.None, m.DeclaringType.IsValueType ? new ByReferenceType(self) : self));
            }
            foreach (var param in m.Parameters)
                h.Parameters.Add(CopyParameter(param, Retarget(param.ParameterType)));
            currentGenerics = null;
            if (m.IsPInvokeImpl)
            {
                h.Attributes |= MethodAttributes.PInvokeImpl;
                h.ImplAttributes = m.ImplAttributes;
                h.PInvokeInfo = m.PInvokeInfo;
                h.MethodReturnType.MarshalInfo = m.MethodReturnType.MarshalInfo;
                for (var i = 0; i < m.Parameters.Count; i++) h.Parameters[i].MarshalInfo = m.Parameters[i].MarshalInfo;
            }
            return h;
        }

        private static ParameterDefinition CopyParameter(ParameterDefinition source, TypeReference type)
        {
            var copy = new ParameterDefinition(source.Name, source.Attributes, type);
            if (source.HasConstant) copy.Constant = source.Constant;
            else copy.Attributes &= ~ParameterAttributes.HasDefault;
            return copy;
        }

        private MethodDefinition CreateFactory(MethodDefinition ctor)
        {
            var body = holders[ctor];
            var type = External(ctor.DeclaringType);
            var factory = new MethodDefinition(body.Name + "_new", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, type);
            holder.Methods.Add(factory);
            foreach (var param in body.Parameters.Skip(1)) factory.Parameters.Add(CopyParameter(param, param.ParameterType));
            var il = factory.Body.GetILProcessor();
            if (ctor.DeclaringType.IsValueType)
            {
                var local = new VariableDefinition(type);
                factory.Body.Variables.Add(local);
                factory.Body.InitLocals = true;
                il.Emit(OpCodes.Ldloca, local);
                il.Emit(OpCodes.Initobj, type);
                il.Emit(OpCodes.Ldloca, local);
                foreach (var param in factory.Parameters) il.Emit(OpCodes.Ldarg, param);
                il.Emit(OpCodes.Call, body);
                il.Emit(OpCodes.Ldloc, local);
                il.Emit(OpCodes.Ret);
                return factory;
            }
            var core = p.TypeSystem.CoreLibrary;
            var systemType = SystemType();
            var fromHandle = new MethodReference("GetTypeFromHandle", systemType, systemType) { HasThis = false };
            fromHandle.Parameters.Add(new ParameterDefinition(new TypeReference("System", "RuntimeTypeHandle", p, core) { IsValueType = true }));
            var bare = new MethodReference("GetUninitializedObject", p.TypeSystem.Object, new TypeReference("System.Runtime.Serialization", "FormatterServices", p, core)) { HasThis = false };
            bare.Parameters.Add(new ParameterDefinition(systemType));
            il.Emit(OpCodes.Ldtoken, type);
            il.Emit(OpCodes.Call, fromHandle);
            il.Emit(OpCodes.Call, bare);
            il.Emit(OpCodes.Castclass, type);
            il.Emit(OpCodes.Dup);
            foreach (var param in factory.Parameters) il.Emit(OpCodes.Ldarg, param);
            il.Emit(OpCodes.Call, body);
            il.Emit(OpCodes.Ret);
            return factory;
        }

        private MethodDefinition CodeOf(MethodDefinition m) => dispatchers.TryGetValue(m, out var dispatcher) ? dispatcher : holders[m];

        private MethodDefinition CreateDispatcher(MethodDefinition baseMethod, List<(TypeDefinition type, MethodDefinition body)> overrides)
        {
            var original = holders[baseMethod];
            var dispatcher = new MethodDefinition(original.Name + "_dispatch", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, original.ReturnType);
            holder.Methods.Add(dispatcher);
            foreach (var param in original.Parameters) dispatcher.Parameters.Add(CopyParameter(param, param.ParameterType));
            var il = dispatcher.Body.GetILProcessor();
            foreach (var (declaring, m) in overrides.OrderByDescending(x => InheritanceDepth(x.type)))
            {
                var next = Instruction.Create(OpCodes.Nop);
                var type = Retarget(declaring);
                il.Emit(OpCodes.Ldarg, dispatcher.Parameters[0]);
                il.Emit(OpCodes.Isinst, type);
                il.Emit(OpCodes.Brfalse, next);
                il.Emit(OpCodes.Ldarg, dispatcher.Parameters[0]);
                il.Emit(OpCodes.Castclass, type);
                for (var i = 1; i < dispatcher.Parameters.Count; i++) il.Emit(OpCodes.Ldarg, dispatcher.Parameters[i]);
                if (newMethods.Contains(m)) il.Emit(OpCodes.Call, baseMethod.DeclaringType.IsInterface ? CodeOf(m) : holders[m]);
                else il.Emit(OpCodes.Callvirt, RetargetMethod(m));
                il.Emit(OpCodes.Ret);
                il.Append(next);
            }
            foreach (var param in dispatcher.Parameters) il.Emit(OpCodes.Ldarg, param);
            il.Emit(OpCodes.Call, original);
            il.Emit(OpCodes.Ret);
            return dispatcher;
        }

        private static int InheritanceDepth(TypeDefinition t)
        {
            var depth = 0;
            try
            {
                for (var b = t.BaseType?.Resolve(); b != null; b = b.BaseType?.Resolve()) depth++;
            }
            catch (AssemblyResolutionException) { }
            return depth;
        }

        private MethodReference NewMemberCall(Instruction ins, MethodDefinition md, MethodReference call)
        {
            if (ins.OpCode == OpCodes.Newobj && factories.TryGetValue(md, out var factory))
            {
                ins.OpCode = OpCodes.Call;
                return factory;
            }
            if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Ldvirtftn) && overrideBase.TryGetValue(md, out var baseMethod) && !newSlots.Contains(baseMethod))
                return RetargetMethod(baseMethod);
            if (ins.OpCode == OpCodes.Callvirt && dispatchers.TryGetValue(overrideBase.TryGetValue(md, out var slot) ? slot : md, out var dispatcher) && newSlots.Contains(slot ?? md))
            {
                ins.OpCode = OpCodes.Call;
                return dispatcher;
            }
            if (ins.OpCode == OpCodes.Call && overridesOf.ContainsKey(md)) return CloseLike(call, holders[md]);
            return null;
        }

        private List<string> Instantiations(MethodDefinition ma, MethodDefinition updated)
        {
            if (!versionsOf.TryGetValue(ma, out var versions)) versionsOf[ma] = versions = OneVersionPerBody(ma, updated, VersionsOf(ma));
            return versions;
        }

        private readonly Dictionary<MethodDefinition, List<string>> versionsOf = new Dictionary<MethodDefinition, List<string>>();

        private const string AnyReference = "*";

        private const int MaxVersions = 20000, MaxVersionName = 4000;

        private ILookup<string, GenericInstanceType> closedTypes;
        private ILookup<string, (MethodDefinition by, GenericInstanceType type)> madeTypes;
        private ILookup<string, (MethodDefinition by, MethodReference method)> genericCalls;

        private void IndexGenericUses()
        {
            if (closedTypes != null) return;
            var closed = new List<GenericInstanceType>();
            var made = new List<(MethodDefinition by, GenericInstanceType type)>();
            var calls = new List<(MethodDefinition by, MethodReference method)>();
            void Mentioned(TypeReference t)
            {
                if (t is GenericInstanceType git)
                {
                    foreach (var arg in git.GenericArguments) Mentioned(arg);
                    if (!git.ContainsGenericParameter) closed.Add(git);
                }
                else if (t is TypeSpecification spec) Mentioned(spec.ElementType);
            }

            foreach (var type in AllTypes(a.Types).Concat(AllTypes(p.Types)))
            {
                Mentioned(type.BaseType);
                foreach (var i in type.Interfaces) Mentioned(i.InterfaceType);
                foreach (var f in type.Fields) Mentioned(f.FieldType);
                foreach (var method in type.Methods.Where(x => x.HasBody))
                {
                    var by = methodMap.TryGetValue(method, out var loaded) ? loaded : method;
                    void Made(TypeReference t) { if (t is GenericInstanceType { ContainsGenericParameter: true } git) made.Add((by, git)); }
                    if (method.IsConstructor && !method.IsStatic) Made(type.BaseType);
                    foreach (var v in method.Body.Variables) { Mentioned(v.VariableType); Made(v.VariableType); }
                    foreach (var ins in method.Body.Instructions)
                        switch (ins.Operand)
                        {
                            case TypeReference t: Mentioned(t); break;
                            case FieldReference f: Mentioned(f.DeclaringType); Mentioned(f.FieldType); break;
                            case MethodReference m:
                                Mentioned(m.DeclaringType);
                                if (ins.OpCode == OpCodes.Newobj) Made(m.DeclaringType);
                                if (m is GenericInstanceMethod || m.DeclaringType is GenericInstanceType) calls.Add((by, m));
                                break;
                        }
                }
            }
            closedTypes = closed.ToLookup(t => t.ElementType.FullName);
            madeTypes = made.ToLookup(x => x.type.ElementType.FullName);
            genericCalls = calls.ToLookup(x => UseKey(x.method));
        }

        private IEnumerable<(string[] names, string[] codes)> VersionsOf(MethodDefinition method)
        {
            IndexGenericUses();
            var versions = new Dictionary<MethodDefinition, Dictionary<string, (string[] names, string[] codes)>>();
            var handedOn = new List<(MethodDefinition by, MethodDefinition to, List<TypeReference> args)>();
            var open = new Queue<MethodDefinition>(new[] { method });
            while (open.Count > 0)
            {
                var m = open.Dequeue();
                if (versions.ContainsKey(m)) continue;
                versions[m] = NamedVersions(m, out var handed);
                foreach (var (by, args) in handed)
                {
                    handedOn.Add((by, m, args));
                    open.Enqueue(by);
                }
            }
            for (var more = true; more;)
            {
                more = false;
                foreach (var (by, to, args) in handedOn)
                    foreach (var (names, codes) in versions[by].Values.ToList())
                    {
                        int At(GenericParameter gp) => gp.Type == GenericParameterType.Type ? gp.Position : by.DeclaringType.GenericParameters.Count + gp.Position;
                        var named = args.Select(arg => ReflectionName(arg, gp => names[At(gp)])).ToArray();
                        if (named.Contains(null) || !versions[to].TryAdd(string.Join(";", named), (named, args.Select(arg => SharedName(arg, gp => codes[At(gp)])).ToArray()))) continue;
                        more = true;
                        if (versions[to].Count > MaxVersions || named.Any(n => n.Length > MaxVersionName))
                            throw new NotSupportedException($"{to.FullName} is called with type arguments that never end (`M<T>` calls `M<List<T>>`)");
                    }
            }
            return versions[method].Values;
        }

        private Dictionary<string, (string[] names, string[] codes)> NamedVersions(MethodDefinition m, out List<(MethodDefinition by, List<TypeReference> args)> handed)
        {
            var found = new Dictionary<string, (string[] names, string[] codes)>();
            var others = handed = new List<(MethodDefinition by, List<TypeReference> args)>();
            var seen = new HashSet<(MethodDefinition, string)>();
            void Add(IEnumerable<TypeReference> args)
            {
                var names = args.Select(x => ReflectionName(x)).ToArray();
                if (!names.Contains(null)) found.TryAdd(string.Join(";", names), (names, args.Select(x => SharedName(x)).ToArray()));
            }
            void Used(MethodDefinition by, List<TypeReference> args)
            {
                if (!args.Any(x => x.ContainsGenericParameter)) Add(args);
                else if (seen.Add((by, string.Join(";", args.Select(x => ReflectionName(x, gp => gp.Type + "" + gp.Position)))))) others.Add((by, args));
            }

            var type = m.DeclaringType;
            if (m.GenericParameters.Count == 0)
            {
                foreach (var t in closedTypes[type.FullName]) Add(t.GenericArguments);
                if (m.IsVirtual || m.IsConstructor) foreach (var (by, t) in madeTypes[type.FullName]) Used(by, t.GenericArguments.ToList());
            }
            foreach (var (by, called) in genericCalls[UseKey(m)])
            {
                MethodDefinition resolved;
                try { resolved = called.Resolve(); }
                catch (Exception) { continue; }
                if (resolved == null || (resolved != m && !(methodMap.TryGetValue(resolved, out var loaded) && loaded == m))) continue;
                Used(by, ((called.DeclaringType as GenericInstanceType)?.GenericArguments ?? Enumerable.Empty<TypeReference>()).Concat((called as GenericInstanceMethod)?.GenericArguments ?? Enumerable.Empty<TypeReference>()).ToList());
            }

            var all = type.GenericParameters.Concat(m.GenericParameters).ToList();
            foreach (var version in closedElsewhere?.Invoke(m.HasGenericParameters ? UseKey(m) : type.FullName) ?? Array.Empty<string>())
            {
                var parts = version.Split('\t');
                var names = parts[0].Split(';');
                if (names.Length == all.Count) found.TryAdd(parts[0], (names, parts[1].Split(';')));
            }
            if (all.All(gp => !gp.HasNotNullableValueTypeConstraint && !gp.HasConstraints))
            {
                var any = all.Select(_ => AnyReference).ToArray();
                found.TryAdd(string.Join(";", any), (any, any));
            }
            return found;
        }

        private List<string> OneVersionPerBody(MethodDefinition ma, MethodDefinition updated, IEnumerable<(string[] names, string[] codes)> versions)
        {
            var kept = new List<string>();
            foreach (var body in versions.GroupBy(v => string.Join(";", v.codes), v => v.names))
            {
                static bool Covers(string mine, string other) => mine == other || mine == AnyReference || (mine.Contains(AnyReference) && !other.Contains(AnyReference));
                var specific = body.Where(n => !body.Any(o => o != n && n.Zip(o, Covers).All(x => x)))
                    .Select(n => string.Join(";", n).Replace(AnyReference, "System.Object")).ToList();
                if (specific.Count > 1 && UsesTypeArguments(updated)) sharedConflicts[ma] = specific;
                kept.Add(specific[0]);
            }
            return kept;
        }

        private static bool UsesTypeArguments(MethodDefinition m)
        {
            if (m == null || !m.HasBody) return false;
            foreach (var ins in m.Body.Instructions)
            {
                var op = ins.OpCode;
                switch (ins.Operand)
                {
                    case GenericInstanceMethod g when g.GenericArguments.Any(a => a.ContainsGenericParameter && !a.GetElementType().Name.StartsWith("<", StringComparison.Ordinal)):
                        return true;
                    case MethodReference mr when mr.ContainsGenericParameter || mr.DeclaringType.ContainsGenericParameter:
                        if (op == OpCodes.Newobj || op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn || !mr.HasThis) return true;
                        break;
                    case FieldReference f when f.DeclaringType.ContainsGenericParameter:
                        if (op == OpCodes.Ldsfld || op == OpCodes.Stsfld || op == OpCodes.Ldsflda) return true;
                        break;
                    case TypeReference t when t.ContainsGenericParameter:
                        if (op != OpCodes.Box && op != OpCodes.Initobj && op != OpCodes.Constrained
                            && op != OpCodes.Ldelem_Any && op != OpCodes.Stelem_Any && op != OpCodes.Ldobj && op != OpCodes.Stobj) return true;
                        break;
                }
            }
            return false;
        }

        private TypeReference HolderGeneric(GenericParameter gp)
        {
            if (currentGenerics == null) return gp;
            if (currentGenerics.TryGetValue(gp, out var hp)) return hp;
            foreach (var pair in currentGenerics)
                if (pair.Key.Type == gp.Type && pair.Key.Position == gp.Position) return pair.Value;
            return gp;
        }

        internal static IEnumerable<string> ClosedGenerics(ModuleDefinition module)
        {
            static string Version(string of, IEnumerable<TypeReference> args) =>
                args.Any(x => ReflectionName(x) == null) ? null : of + "\t" + string.Join(";", args.Select(x => ReflectionName(x))) + "\t" + string.Join(";", args.Select(x => SharedName(x)));
            for (var row = 1u; module.LookupToken(new MetadataToken(TokenType.TypeSpec, row)) is TypeReference t; row++)
                if (t is GenericInstanceType git && Version(git.ElementType.FullName, git.GenericArguments) is { } version) yield return version;
            for (var row = 1u; module.LookupToken(new MetadataToken(TokenType.MethodSpec, row)) is MethodReference m; row++)
                if (m is GenericInstanceMethod gim && Version(UseKey(m), ((m.DeclaringType as GenericInstanceType)?.GenericArguments ?? Enumerable.Empty<TypeReference>()).Concat(gim.GenericArguments)) is { } version) yield return version;
        }

        private static string ReflectionName(TypeReference t, Func<GenericParameter, string> bound = null)
        {
            if (t is GenericParameter parameter) return bound?.Invoke(parameter);
            if (t is ByReferenceType || t is PointerType) return null;
            if (t is ArrayType array) return ReflectionName(array.ElementType, bound) is { } element ? element + "[" + new string(',', array.Rank - 1) + "]" : null;
            if (!(t is GenericInstanceType git)) return t.FullName.Replace('/', '+');
            var arguments = git.GenericArguments.Select(x => ReflectionName(x, bound)).ToList();
            return arguments.Contains(null) ? null : git.ElementType.FullName.Replace('/', '+') + "[" + string.Join(",", arguments) + "]";
        }

        private static string SharedName(TypeReference t, Func<GenericParameter, string> bound = null) =>
            t is GenericParameter parameter && bound != null ? bound(parameter)
            : !t.IsValueType ? "*" : t is GenericInstanceType git ? git.ElementType.FullName + "[" + string.Join(",", git.GenericArguments.Select(x => SharedName(x, bound))) + "]" : t.FullName;

        private void CopyBody(MethodDefinition m, MethodDefinition h)
        {
            if (m.IsPInvokeImpl) return;
            currentGenerics = holderGenerics[m];
            var src = m.Body;
            var body = h.Body;
            body.InitLocals = src.InitLocals;
            body.MaxStackSize = src.MaxStackSize;
            foreach (var v in src.Variables) body.Variables.Add(new VariableDefinition(Retarget(v.VariableType)));

            var offset = m.HasThis ? 1 : 0;
            var map = new Dictionary<Instruction, Instruction>();
            var created = new List<(Instruction src, Instruction dst)>();
            foreach (var ins in src.Instructions)
            {
                var copy = Instruction.Create(OpCodes.Nop);
                copy.OpCode = ins.OpCode;
                copy.Operand = ins.Operand;
                map[ins] = copy;
                created.Add((ins, copy));
            }

            var il = new List<Instruction>();
            foreach (var (s, d) in created)
            {
                if (RewriteAssemblyLookup(m, s, d, body, il)) continue;
                switch (s.Operand)
                {
                    case Instruction t: d.Operand = map[t]; break;
                    case Instruction[] ts: d.Operand = ts.Select(t => map[t]).ToArray(); break;
                    case VariableDefinition v: d.Operand = body.Variables[v.Index]; break;
                    case ParameterDefinition pd:
                        d.Operand = pd == src.ThisParameter ? h.Parameters[0] : h.Parameters[pd.Index + offset];
                        break;
                    case TypeReference tr: d.Operand = Retarget(tr); break;
                    case CallSite cs: d.Operand = RetargetCallSite(cs); break;
                }

                if (s.Operand is FieldReference fr)
                {
                    var fd = fr as FieldDefinition ?? (fr.DeclaringType is GenericInstanceType ? fr.Resolve() : null);
                    if ((fd != null && newFields.Contains(fd)) || IsDependencyField(fr))
                    {
                        DropVolatile(il.LastOrDefault());
                        il.AddRange(FieldStoreAccess(d, fd ?? fr, fr.DeclaringType as GenericInstanceType));
                        continue;
                    }
                    d.Operand = RetargetField(fr);
                }
                else if (s.Operand is MethodReference mr)
                {
                    var md = DefinitionOf(mr);
                    if (md != null && NewMemberCall(d, md, mr) is MethodReference special) d.Operand = special;
                    else if (md != null && holders.TryGetValue(md, out var target) && (newMethods.Contains(md) || callSiteRetargeted.Contains(md)
                        || (target.HasGenericParameters && !md.IsVirtual && !md.IsConstructor && d.OpCode.Code is Code.Call or Code.Callvirt)))
                    {
                        if (d.OpCode == OpCodes.Callvirt) d.OpCode = OpCodes.Call;
                        if (d.OpCode == OpCodes.Ldvirtftn) throw new NotSupportedException("ldvirtftn to a new method");
                        d.Operand = CloseLike(mr, target);
                    }
                    else if (DependencyHolder(mr, d.OpCode == OpCodes.Newobj) is MethodReference viaDependency)
                    {
                        if (d.OpCode == OpCodes.Callvirt || d.OpCode == OpCodes.Newobj) d.OpCode = OpCodes.Call;
                        d.Operand = viaDependency;
                    }
                    else d.Operand = RetargetMethod(mr);
                }
                il.Add(d);
            }

            currentGenerics = null;
            foreach (var ins in il) body.Instructions.Add(ins);
            foreach (var ins in il)
                if (ins.OpCode.OperandType == OperandType.ShortInlineBrTarget) ins.OpCode = LongBranch(ins.OpCode);
            foreach (var sp in m.DebugInformation.SequencePoints)
            {
                var at = src.Instructions.FirstOrDefault(i => i.Offset == sp.Offset);
                if (at == null) continue;
                h.DebugInformation.SequencePoints.Add(new SequencePoint(map[at], sp.Document)
                {
                    StartLine = sp.StartLine, StartColumn = sp.StartColumn, EndLine = sp.EndLine, EndColumn = sp.EndColumn,
                });
            }
            foreach (var eh in src.ExceptionHandlers)
            {
                body.ExceptionHandlers.Add(new ExceptionHandler(eh.HandlerType)
                {
                    TryStart = map[eh.TryStart], TryEnd = eh.TryEnd == null ? null : map[eh.TryEnd],
                    HandlerStart = map[eh.HandlerStart], HandlerEnd = eh.HandlerEnd == null ? null : map[eh.HandlerEnd],
                    FilterStart = eh.FilterStart == null ? null : map[eh.FilterStart],
                    CatchType = eh.CatchType == null ? null : Retarget(eh.CatchType),
                });
            }
        }

        private static OpCode LongBranch(OpCode op) => op.Code switch
        {
            Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue,
            Code.Beq_S => OpCodes.Beq, Code.Bge_S => OpCodes.Bge, Code.Bgt_S => OpCodes.Bgt, Code.Ble_S => OpCodes.Ble,
            Code.Blt_S => OpCodes.Blt, Code.Bne_Un_S => OpCodes.Bne_Un, Code.Bge_Un_S => OpCodes.Bge_Un, Code.Bgt_Un_S => OpCodes.Bgt_Un,
            Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_Un_S => OpCodes.Blt_Un, Code.Leave_S => OpCodes.Leave,
            _ => op,
        };

        private IEnumerable<Instruction> FieldStoreAccess(Instruction original, FieldReference f, TypeReference owner = null)
        {
            var key = $"{f.DeclaringType.FullName}::{f.Name}:{f.FieldType.FullName}";
            var perType = original.OpCode.Code is Code.Ldsfld or Code.Stsfld or Code.Ldsflda && f.DeclaringType.HasGenericParameters;
            if (perType && owner == null) throw new NotSupportedException("a static field added to a generic type, used outside that type");
            var method = original.OpCode.Code switch
            {
                Code.Ldfld => "Get", Code.Stfld => "Set", Code.Ldflda => "Ref",
                Code.Ldsfld => perType ? "GetStaticOf" : "GetStatic", Code.Stsfld => perType ? "SetStaticOf" : "SetStatic",
                Code.Ldsflda => perType ? "RefStaticOf" : "RefStatic",
                _ => throw new NotSupportedException(original.OpCode + " on an added field"),
            };
            var call = FieldStoreMethod(method, Retarget(f.FieldType));
            if (perType)
            {
                var core = p.TypeSystem.CoreLibrary;
                var type = new TypeReference("System", "Type", p, core);
                var fromHandle = new MethodReference("GetTypeFromHandle", type, type) { HasThis = false };
                fromHandle.Parameters.Add(new ParameterDefinition(new TypeReference("System", "RuntimeTypeHandle", p, core) { IsValueType = true }));
                original.OpCode = OpCodes.Ldtoken;
                original.Operand = Retarget(owner);
                yield return original;
                yield return Instruction.Create(OpCodes.Call, fromHandle);
                yield return Instruction.Create(OpCodes.Ldstr, key);
            }
            else
            {
                original.OpCode = OpCodes.Ldstr;
                original.Operand = key;
                yield return original;
            }
            yield return Instruction.Create(OpCodes.Call, call);
        }

        private static void DropVolatile(Instruction before)
        {
            if (before?.OpCode == OpCodes.Volatile) before.OpCode = OpCodes.Nop;
        }

        private TypeReference SystemType() => new TypeReference("System", "Type", p, p.TypeSystem.CoreLibrary);

        private MethodReference FieldStoreMethod(string name, TypeReference fieldType)
        {
            if (runtimeRef == null)
            {
                runtimeRef = new AssemblyNameReference(RuntimeAssembly, new Version(0, 0, 0, 0));
                p.AssemblyReferences.Add(runtimeRef);
            }
            var store = new TypeReference("KitWright.HotReload.Editor", "FieldStore", p, runtimeRef);
            var m = new MethodReference(name, p.TypeSystem.Void, store) { HasThis = false };
            var t = new GenericParameter("T", m);
            m.GenericParameters.Add(t);
            switch (name)
            {
                case "Get": m.ReturnType = t; m.Parameters.Add(new ParameterDefinition(p.TypeSystem.Object)); break;
                case "Ref": m.ReturnType = new ByReferenceType(t); m.Parameters.Add(new ParameterDefinition(p.TypeSystem.Object)); break;
                case "Set": m.Parameters.Add(new ParameterDefinition(p.TypeSystem.Object)); m.Parameters.Add(new ParameterDefinition(t)); break;
                case "GetStatic": m.ReturnType = t; break;
                case "RefStatic": m.ReturnType = new ByReferenceType(t); break;
                case "SetStatic": m.Parameters.Add(new ParameterDefinition(t)); break;
                case "GetStaticOf": m.ReturnType = t; m.Parameters.Add(new ParameterDefinition(SystemType())); break;
                case "RefStaticOf": m.ReturnType = new ByReferenceType(t); m.Parameters.Add(new ParameterDefinition(SystemType())); break;
                case "SetStaticOf": m.Parameters.Add(new ParameterDefinition(t)); m.Parameters.Add(new ParameterDefinition(SystemType())); break;
            }
            m.Parameters.Add(new ParameterDefinition(p.TypeSystem.String));
            var inst = new GenericInstanceMethod(m);
            inst.GenericArguments.Add(fieldType is RequiredModifierType ofVolatile ? ofVolatile.ElementType : fieldType);
            return inst;
        }

        private void RetargetAttributes(ICustomAttributeProvider provider)
        {
            if (!provider.HasCustomAttributes) return;
            foreach (var ca in provider.CustomAttributes) ca.Constructor = RetargetMethod(ca.Constructor);
        }

        private void RetargetNewType(TypeDefinition t)
        {
            RetargetAttributes(t);
            foreach (var gp in t.GenericParameters)
                foreach (var c in gp.Constraints) c.ConstraintType = Retarget(c.ConstraintType);
            foreach (var f in t.Fields) RetargetAttributes(f);
            foreach (var m in t.Methods) { RetargetAttributes(m); RetargetAttributes(m.MethodReturnType); foreach (var prm in m.Parameters) RetargetAttributes(prm); }
            foreach (var prop in t.Properties) RetargetAttributes(prop);
            if (t.BaseType != null) t.BaseType = Retarget(t.BaseType);
            foreach (var i in t.Interfaces) i.InterfaceType = Retarget(i.InterfaceType);
            foreach (var f in t.Fields) f.FieldType = Retarget(f.FieldType);
            foreach (var m in t.Methods)
            {
                m.ReturnType = Retarget(m.ReturnType);
                foreach (var param in m.Parameters) param.ParameterType = Retarget(param.ParameterType);
                foreach (var o in m.Overrides.ToList())
                {
                    m.Overrides.Remove(o);
                    if (!newSlots.Contains(o.Resolve())) m.Overrides.Add(RetargetMethod(o));
                }
                if (!m.HasBody) continue;
                foreach (var v in m.Body.Variables) v.VariableType = Retarget(v.VariableType);
                foreach (var eh in m.Body.ExceptionHandlers) if (eh.CatchType != null) eh.CatchType = Retarget(eh.CatchType);
                var il = m.Body.GetILProcessor();
                foreach (var ins in m.Body.Instructions.ToList())
                {
                    switch (ins.Operand)
                    {
                        case FieldDefinition fd when newFields.Contains(fd):
                            DropVolatile(ins.Previous);
                            var replacement = FieldStoreAccess(Instruction.Create(ins.OpCode, fd), fd).ToList();
                            ins.OpCode = replacement[0].OpCode;
                            ins.Operand = replacement[0].Operand;
                            il.InsertAfter(ins, replacement[1]);
                            break;
                        case FieldReference fr: ins.Operand = RetargetField(fr); break;
                        case MethodReference mr:
                            var md = DefinitionOf(mr);
                            if (md != null && NewMemberCall(ins, md, mr) is MethodReference special) ins.Operand = special;
                            else if (md != null && (newMethods.Contains(md) || callSiteRetargeted.Contains(md)))
                            {
                                if (ins.OpCode == OpCodes.Callvirt) ins.OpCode = OpCodes.Call;
                                ins.Operand = CloseLike(mr, holders[md]);
                            }
                            else ins.Operand = RetargetMethod(mr);
                            break;
                        case TypeReference tr: ins.Operand = Retarget(tr); break;
                        case CallSite cs: ins.Operand = RetargetCallSite(cs); break;
                    }
                }
                foreach (var ins in m.Body.Instructions)
                    if (ins.OpCode.OperandType == OperandType.ShortInlineBrTarget) ins.OpCode = LongBranch(ins.OpCode);
                RetargetScope(m.DebugInformation.Scope);
            }
            foreach (var prop in t.Properties) prop.PropertyType = Retarget(prop.PropertyType);
            foreach (var ev in t.Events) ev.EventType = Retarget(ev.EventType);
        }

        private void RetargetScope(ScopeDebugInformation scope)
        {
            if (scope == null) return;
            for (var import = scope.Import; import != null; import = import.Parent)
                foreach (var target in import.Targets) target.Type = Retarget(target.Type);
            foreach (var constant in scope.Constants) constant.ConstantType = Retarget(constant.ConstantType);
            foreach (var inner in scope.Scopes) RetargetScope(inner);
        }

        private void ChooseReusedTypes(List<TypeDefinition> newTypes)
        {
            var top = newTypes.Where(t => t.DeclaringType == null && !t.HasGenericParameters && !HasGenericNested(t)).ToList();
            var texts = top.ToDictionary(t => t, TypeText);
            foreach (var t in top)
            {
                var digest = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(texts[t])));
                if (earlierTypes.TryGetValue(t.FullName, out var earlier) && earlier.Digest == digest && !top.Any(u => u != t && texts[t].Contains(u.FullName)))
                {
                    reusedTypes[t] = earlier;
                    result.Requires[earlier.Assembly] = earlier.Path;
                }
                else result.NewTypes[t.FullName] = digest;
            }
        }

        private static bool HasGenericNested(TypeDefinition t) => t.NestedTypes.Any(n => n.HasGenericParameters || HasGenericNested(n));

        private static string TypeText(TypeDefinition t)
        {
            var text = new System.Text.StringBuilder();
            void Add(TypeDefinition type)
            {
                text.Append("t ").Append(type.FullName).Append('|').Append((int)type.Attributes).Append('|').Append(TypeKey(type.BaseType)).Append('|')
                    .Append(Attributes(type.CustomAttributes)).Append('|')
                    .Append(string.Join(",", type.Interfaces.Select(i => TypeKey(i.InterfaceType)).OrderBy(x => x, StringComparer.Ordinal))).Append('\n');
                foreach (var f in type.Fields.OrderBy(f => f.Name, StringComparer.Ordinal))
                    text.Append("f ").Append(f.Name).Append(':').Append(TypeKey(f.FieldType)).Append(':').Append((int)f.Attributes).Append(':').Append(Attributes(f.CustomAttributes)).Append('\n');
                foreach (var m in type.Methods.OrderBy(m => m.FullName, StringComparer.Ordinal))
                    text.Append("m ").Append(m.FullName).Append(':').Append((int)m.Attributes).Append(':').Append(Attributes(m.CustomAttributes)).Append(':').Append(Digest(m)).Append('\n');
                foreach (var n in type.NestedTypes.OrderBy(n => n.FullName, StringComparer.Ordinal)) Add(n);
            }
            Add(t);
            return text.ToString();
        }

        private bool IsReused(TypeDefinition t)
        {
            while (t.DeclaringType != null) t = t.DeclaringType;
            return reusedTypes.ContainsKey(t);
        }

        private TypeReference ReusedRef(TypeDefinition t)
        {
            if (reusedTypes.Count == 0) return null;
            var root = t;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (!reusedTypes.TryGetValue(root, out var earlier)) return null;
            if (reusedRefs.TryGetValue(t, out var r)) return r;
            var scope = p.AssemblyReferences.FirstOrDefault(a => a.Name == earlier.Assembly);
            if (scope == null) p.AssemblyReferences.Add(scope = new AssemblyNameReference(earlier.Assembly, earlier.Version));
            r = t.DeclaringType != null
                ? new TypeReference("", t.Name, p, scope) { DeclaringType = ReusedRef(t.DeclaringType) }
                : new TypeReference(t.Namespace, t.Name, p, scope);
            r.IsValueType = t.IsValueType;
            reusedRefs[t] = r;
            return r;
        }

        private TypeReference External(TypeDefinition pType) => ExternalOf(typeMap[pType]);

        private TypeReference ExternalOf(TypeDefinition t)
        {
            if (externalTypes.TryGetValue(t, out var r)) return r;
            r = t.DeclaringType != null
                ? new TypeReference("", t.Name, p, originalRef) { DeclaringType = ExternalOf(t.DeclaringType) }
                : new TypeReference(t.Namespace, t.Name, p, originalRef);
            r.IsValueType = t.IsValueType;
            foreach (var gp in t.GenericParameters) r.GenericParameters.Add(new GenericParameter(gp.Name, r));
            externalTypes[t] = r;
            return r;
        }

        private TypeReference Retarget(TypeReference t)
        {
            switch (t)
            {
                case null: return null;
                case GenericParameter gp: return HolderGeneric(gp);
                case ByReferenceType br: return new ByReferenceType(Retarget(br.ElementType));
                case PointerType pt: return new PointerType(Retarget(pt.ElementType));
                case PinnedType pin: return new PinnedType(Retarget(pin.ElementType));
                case ArrayType at:
                {
                    var r = new ArrayType(Retarget(at.ElementType), at.Rank);
                    if (at.Rank > 1) { r.Dimensions.Clear(); foreach (var d in at.Dimensions) r.Dimensions.Add(d); }
                    return r;
                }
                case RequiredModifierType rm: return new RequiredModifierType(Retarget(rm.ModifierType), Retarget(rm.ElementType));
                case OptionalModifierType om: return new OptionalModifierType(Retarget(om.ModifierType), Retarget(om.ElementType));
                case GenericInstanceType git:
                {
                    var r = new GenericInstanceType(Retarget(git.ElementType));
                    foreach (var arg in git.GenericArguments) r.GenericArguments.Add(Retarget(arg));
                    return r;
                }
                case TypeDefinition td: return existing.Contains(td) ? External(td) : ReusedRef(td) ?? td;
                default: return t;
            }
        }

        private FieldReference RetargetField(FieldReference f)
        {
            var declaring = Retarget(f.DeclaringType);
            if (ReferenceEquals(declaring, f.DeclaringType) && !(f is FieldDefinition fd && existing.Contains(fd.DeclaringType))) return f;
            var def = f as FieldDefinition ?? (f.DeclaringType is GenericInstanceType { ElementType: TypeDefinition _ } ? f.Resolve() : null);
            var name = def != null && fieldMap.TryGetValue(def, out var fa) ? fa.Name : f.Name;
            return new FieldReference(name, RetargetSignature(f.FieldType), declaring);
        }

        private MethodReference RetargetMethod(MethodReference m)
        {
            if (m is GenericInstanceMethod gim)
            {
                var r = new GenericInstanceMethod(RetargetMethod(gim.ElementMethod));
                foreach (var arg in gim.GenericArguments) r.GenericArguments.Add(Retarget(arg));
                return r;
            }
            var declaring = Retarget(m.DeclaringType);
            var def = DefinitionOf(m);
            if (ReferenceEquals(declaring, m.DeclaringType) && !(def != null && existing.Contains(def.DeclaringType))) return m;

            var name = def != null && methodMap.TryGetValue(def, out var ma) ? ma.Name : m.Name;
            var copy = new MethodReference(name, p.TypeSystem.Void, declaring)
            {
                HasThis = m.HasThis, ExplicitThis = m.ExplicitThis, CallingConvention = m.CallingConvention,
            };
            foreach (var gp in m.GenericParameters) copy.GenericParameters.Add(new GenericParameter(gp.Name, copy));
            TypeReference Sig(TypeReference t) => RetargetSignature(MapMethodGenerics(t, m, copy));
            copy.ReturnType = Sig(m.ReturnType);
            foreach (var param in m.Parameters) copy.Parameters.Add(new ParameterDefinition(param.Name, param.Attributes, Sig(param.ParameterType)));
            return copy;
        }

        private static TypeReference MapMethodGenerics(TypeReference t, MethodReference from, MethodReference to)
        {
            switch (t)
            {
                case GenericParameter gp when gp.Owner == from && gp.Position < to.GenericParameters.Count: return to.GenericParameters[gp.Position];
                case ByReferenceType br: return new ByReferenceType(MapMethodGenerics(br.ElementType, from, to));
                case ArrayType at when at.Rank == 1: return new ArrayType(MapMethodGenerics(at.ElementType, from, to));
                case GenericInstanceType git:
                {
                    var r = new GenericInstanceType(git.ElementType);
                    foreach (var arg in git.GenericArguments) r.GenericArguments.Add(MapMethodGenerics(arg, from, to));
                    return r;
                }
                default: return t;
            }
        }

        private TypeReference RetargetSignature(TypeReference t)
        {
            var saved = currentGenerics;
            currentGenerics = null;
            try { return Retarget(t); }
            finally { currentGenerics = saved; }
        }

        private static MethodDefinition DefinitionOf(MethodReference mr)
        {
            if (mr is MethodDefinition own) return own;
            var element = mr is GenericInstanceMethod g ? g.ElementMethod : mr;
            if (element is MethodDefinition definition) return definition;
            if (element.DeclaringType is GenericInstanceType owner && owner.ElementType is TypeDefinition)
            {
                try { return element.Resolve(); }
                catch (Exception) { }
            }
            return null;
        }

        private PatchResult DependencyOf(TypeReference t) =>
            dependencies != null && t.Scope is AssemblyNameReference scope && dependencies.TryGetValue(scope.Name, out var dependency) ? dependency : null;

        private bool IsDependencyField(FieldReference f) => DependencyOf(f.DeclaringType)?.Members.Contains($"new field {f.DeclaringType.FullName}.{f.Name}") == true;

        private void FlagUnreachableDependencies(List<TypeDefinition> newTypes)
        {
            if (dependencies == null) return;
            bool Gained(MemberReference m)
            {
                var owner = m.DeclaringType.GetElementType().FullName;
                return DependencyOf(m.DeclaringType)?.Members.Any(x => x == $"new field {owner}.{m.Name}" || (x.StartsWith("new ", StringComparison.Ordinal) && x.Contains($" {owner}::{m.Name}("))) == true;
            }
            var missing = p.GetTypeReferences().Where(t => DependencyOf(t)?.Members.Contains("new type " + t.FullName) == true).Cast<MemberReference>()
                .Concat(p.GetMemberReferences().Where(m => (m.DeclaringType is GenericInstanceType || m is MethodReference { HasGenericParameters: true }) && Gained(m)))
                .Concat(newTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<MemberReference>().Where(m => m.DeclaringType != null && Gained(m)));
            foreach (var name in missing.Select(m => m.FullName).Distinct()) result.Unsupported.Add($"{name} is new in another assembly, which Unity has not compiled yet");
        }

        private MethodReference DependencyHolder(MethodReference mr, bool creating = false)
        {
            if (mr.IsDefinition || mr is GenericInstanceMethod || mr.DeclaringType is GenericInstanceType || !(DependencyOf(mr.DeclaringType) is { } dependency)) return null;
            if (!dependency.NewMethodHolders.TryGetValue((creating ? "new:" : "") + mr.FullName, out var name)) return null;
            if (mr.HasGenericParameters || (mr.HasThis && !creating && mr.DeclaringType.IsValueType)) throw new NotSupportedException("a generic or struct method added to another assembly");

            var reference = p.AssemblyReferences.FirstOrDefault(r => r.Name == dependency.PatchAssembly);
            if (reference == null) p.AssemblyReferences.Add(reference = new AssemblyNameReference(dependency.PatchAssembly, dependency.PatchVersion));
            var split = dependency.HolderType.LastIndexOf('.');
            var holderType = new TypeReference(dependency.HolderType.Substring(0, split), dependency.HolderType.Substring(split + 1), p, reference);

            var call = new MethodReference(name, RetargetSignature(creating ? mr.DeclaringType : mr.ReturnType), holderType);
            if (mr.HasThis && !creating) call.Parameters.Add(new ParameterDefinition(mr.DeclaringType));
            foreach (var param in mr.Parameters) call.Parameters.Add(new ParameterDefinition(param.Name, param.Attributes, RetargetSignature(param.ParameterType)));
            return call;
        }

        private MethodReference CloseLike(MethodReference call, MethodReference holderMethod)
        {
            var arguments = new List<TypeReference>();
            if (call.DeclaringType is GenericInstanceType owner) arguments.AddRange(owner.GenericArguments);
            if (call is GenericInstanceMethod gim) arguments.AddRange(gim.GenericArguments);
            if (arguments.Count == 0) return holderMethod;
            var closed = new GenericInstanceMethod(holderMethod);
            foreach (var arg in arguments) closed.GenericArguments.Add(Retarget(arg));
            return closed;
        }

        private CallSite RetargetCallSite(CallSite cs)
        {
            var r = new CallSite(Retarget(cs.ReturnType)) { CallingConvention = cs.CallingConvention, HasThis = cs.HasThis, ExplicitThis = cs.ExplicitThis };
            foreach (var param in cs.Parameters) r.Parameters.Add(new ParameterDefinition(Retarget(param.ParameterType)));
            return r;
        }
    }
}
