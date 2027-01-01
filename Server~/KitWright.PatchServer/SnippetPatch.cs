// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace KitWright.PatchServer
{
    // An assembly that runs ahead of its dll: the source to compile a snippet against, and the patch that runs it.
    internal sealed class EditedAssembly
    {
        public readonly MetadataReference Source;
        // Null when the edit changed no code: a constant, say.
        public readonly PatchResult Patch;
        private readonly Dictionary<string, EarlierType> earlierTypes;
        // Only read under the lock that one snippet is compiled in at a time.
        private ModuleDefinition module;

        public EditedAssembly(Compilation source, PatchResult patch, IReadOnlyDictionary<string, EarlierType> earlierTypes)
        {
            Source = source.ToMetadataReference();
            Patch = patch;
            this.earlierTypes = new Dictionary<string, EarlierType>(earlierTypes);
        }

        private ModuleDefinition Module => module ??= ModuleDefinition.ReadModule(new MemoryStream(Patch.Dll));

        public MethodDefinition Holder(string name) => Module.GetType(Patch.HolderType).Methods.First(m => m.Name == name);

        // A type an earlier patch declared and this one left alone is still that patch's.
        public AssemblyNameReference DeclarerOf(string type) =>
            Module.GetType(type) == null && earlierTypes.TryGetValue(type, out var earlier)
                ? new AssemblyNameReference(earlier.Assembly, earlier.Version)
                : new AssemblyNameReference(Patch.PatchAssembly, Patch.PatchVersion);
    }

    internal sealed partial class PatchBuilder
    {
        private PatchBuilder(ModuleDefinition snippet, IReadOnlyDictionary<string, PatchResult> dependencies)
        {
            p = snippet;
            this.dependencies = dependencies;
        }

        // A snippet compiled against the edited source names members the loaded assemblies lack: each of those uses is
        // pointed at the place the patch put the member. Throws when there is no such place.
        public static byte[] Reach(byte[] image, IReadOnlyDictionary<string, EditedAssembly> edited)
        {
            var patches = edited.Where(e => e.Value.Patch != null).ToDictionary(e => e.Key, e => e.Value.Patch);
            if (patches.Count == 0) return image;
            var snippet = ModuleDefinition.ReadModule(new MemoryStream(image), new ReaderParameters
            {
                ReadSymbols = true, SymbolReaderProvider = new EmbeddedPortablePdbReaderProvider(),
            });
            if (!new PatchBuilder(snippet, patches).ReachPatches(edited)) return image;
            var output = new MemoryStream();
            snippet.Write(output, new WriterParameters { WriteSymbols = true, SymbolWriterProvider = new EmbeddedPdb() });
            return output.ToArray();
        }

        // Cecil asks for a file name, which a module in memory has none of.
        private sealed class EmbeddedPdb : ISymbolWriterProvider
        {
            public ISymbolWriter GetSymbolWriter(ModuleDefinition module, string fileName) =>
                new EmbeddedPortablePdbWriterProvider().GetSymbolWriter(module, "snippet.pdb");

            public ISymbolWriter GetSymbolWriter(ModuleDefinition module, Stream symbolStream) => GetSymbolWriter(module, "");
        }

        // By its whole signature: a snippet's own Execute(ExecutionContext) has nothing to do with a new Execute(). Type parameters
        // are written one way in the base and another in the override, so there the name decides.
        private static bool MayOverride(MethodDefinition m, string holderKey)
        {
            if (!holderKey.StartsWith("base:", StringComparison.Ordinal)) return false;
            var at = holderKey.IndexOf("::", StringComparison.Ordinal);
            return holderKey.Substring(at) == m.FullName.Substring(m.FullName.IndexOf("::", StringComparison.Ordinal))
                || ((m.HasGenericParameters || holderKey.LastIndexOf('`', at) >= 0) && holderKey.Substring(at).StartsWith("::" + m.Name + "(", StringComparison.Ordinal));
        }

        private bool ReachPatches(IReadOnlyDictionary<string, EditedAssembly> edited)
        {
            EditedAssembly Of(TypeReference t) => edited[((AssemblyNameReference)t.Scope).Name];
            var any = false;
            foreach (var m in AllTypes(p.Types).SelectMany(t => t.Methods))
            {
                // The dispatcher of a new virtual method knows the classes of its own assembly only.
                if (m.IsVirtual && dependencies.Values.Any(d => d.NewMethodHolders.Keys.Any(k => MayOverride(m, k))))
                    throw new NotSupportedException($"{m.FullName} may override a new method");
                if (!m.HasBody) continue;
                var rewritten = false;
                foreach (var ins in m.Body.Instructions.ToList())
                {
                    if (ins.Operand is FieldReference f && DependencyOf(f.DeclaringType) is { } owner)
                    {
                        var type = f.DeclaringType.GetElementType().FullName;
                        if (owner.Renamed.TryGetValue(type + "::" + f.Name, out var was))
                        {
                            f.Name = was;
                            rewritten = true;
                        }
                        else if (owner.Members.Contains($"new field {type}.{f.Name}"))
                        {
                            if (f.DeclaringType is GenericInstanceType) throw new NotSupportedException($"{f.FullName} is a new field of a generic type");
                            DropVolatile(ins.Previous);
                            var at = ins;
                            foreach (var next in FieldStoreAccess(ins, f).Skip(1).ToList())
                            {
                                m.Body.GetILProcessor().InsertAfter(at, next);
                                at = next;
                            }
                            rewritten = true;
                        }
                    }
                    else if (ins.Operand is MethodReference mr && DependencyOf(mr.DeclaringType) is { } patch
                        && patch.OpenHolders.TryGetValue((ins.OpCode == OpCodes.Newobj ? "new:" : "") + OpenKey(mr), out var name))
                    {
                        var holder = Of(mr.DeclaringType).Holder(name);
                        // A delegate to a struct's method holds a box, where the patch's method takes a reference.
                        var bound = ins.OpCode == OpCodes.Ldftn && !(mr.HasThis && holder.Parameters[0].ParameterType.IsByReference);
                        var called = ins.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj && ins.Previous?.OpCode != OpCodes.Constrained;
                        if (!bound && !called) throw new NotSupportedException($"{ins.OpCode} of {mr.FullName}, which only the patch has");
                        if (called) ins.OpCode = OpCodes.Call;
                        ins.Operand = CloseLike(mr, p.ImportReference(holder));
                        rewritten = true;
                    }
                }
                if (!rewritten) continue;
                any = true;
                foreach (var ins in m.Body.Instructions)
                    if (ins.OpCode.OperandType == OperandType.ShortInlineBrTarget) ins.OpCode = LongBranch(ins.OpCode);
            }

            // Last, and all at once: the keys above and the names of nested types are the source's. Cecil has one object for a
            // type reference, so every use of it follows.
            var moves = new List<(TypeReference Type, TypeReference Outer, AssemblyNameReference To)>();
            bool IsNew(TypeReference t) => t != null && DependencyOf(t)?.Members.Contains("new type " + t.FullName) == true;
            foreach (var t in p.GetTypeReferences().Where(t => IsNew(t) && !IsNew(t.DeclaringType)).ToList())
            {
                // A patch has a type nested in one that is loaded beside that one.
                var name = t.DeclaringType == null ? t.FullName
                    : (t.DeclaringType.Namespace.Length > 0 ? t.DeclaringType.Namespace + "." : "") + t.DeclaringType.Name + "$" + t.Name;
                var declarer = Of(t).DeclarerOf(name);
                var known = p.AssemblyReferences.FirstOrDefault(r => r.Name == declarer.Name);
                if (known == null) p.AssemblyReferences.Add(known = declarer);
                moves.Add((t, t.DeclaringType, known));
            }
            foreach (var (t, outer, to) in moves)
            {
                if (outer != null) (t.DeclaringType, t.Namespace, t.Name) = (null, outer.Namespace, outer.Name + "$" + t.Name);
                t.Scope = to;
            }
            return any || moves.Count > 0;
        }
    }
}
