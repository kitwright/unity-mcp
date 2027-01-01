// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace KitWright.HotReload.Editor
{
    [Serializable]
    internal sealed class DetourInfo
    {
        public int token;
        public string original;
        public string holder;
        public string[] instantiations = new string[0];
        // The server detoured every caller the JIT may have inlined this method into, so none keeps its old code.
        public bool callers;
        // Its code holds the value of a `static readonly` field the patch sets.
        public bool reads;
    }

    [Serializable]
    internal sealed class Outcome
    {
        public int seq;
        public string verdict;
        public string message;
        public string assembly;
        public string baseline;
        public string created_at;
        // slim, full, verified or corrected: how the server built the patch.
        public string mode;
        // Written here, not by the server: how long the outcome waited for the Editor, and how long applying it took.
        public long delay_ms;
        // Written here too: whether the running code still differs from the file once the patch is in.
        public bool needs_recompile;
        public long apply_ms;
        public string patch;
        public string holder;
        public string[] files = new string[0];
        // "write time\tlength\tfile" of each of this assembly's files, as the server read it.
        public string[] read = new string[0];
        public string[] members = new string[0];
        public string[] partial = new string[0];
        public string[] details = new string[0];
        public string[] static_inits = new string[0];
        public string[] field_defaults = new string[0];
        public string[] field_initializers = new string[0];
        public string[] field_carry_overs = new string[0];
        public string[] unity_messages = new string[0];
        // "method\tholder" of each method the patch adds to an existing type.
        public string[] new_methods = new string[0];
        // "assembly\tfile" of each earlier patch whose new types this one's code uses.
        public string[] requires = new string[0];
        public DetourInfo[] detours = new DetourInfo[0];
    }

    /// <summary>
    /// Loads a patch assembly and points each edited method of the loaded assembly at its new body. A newer patch of
    /// the same assembly replaces the older one as a whole: every patch is relative to the baseline, not to the
    /// previous patch.
    /// </summary>
    internal static class PatchApplier
    {
        private const string HarmonyId = "kitwright.hotreload";
        private static readonly Harmony harmony = new Harmony(HarmonyId);
        private static readonly Dictionary<MethodBase, MethodInfo> targets = new Dictionary<MethodBase, MethodInfo>();
        // The detour Harmony itself makes, without the copy of the method it builds first: that copy only forwarded, and
        // cost 5 ms a method with a few hundred patched, 30 ms with thousands. Null when Harmony's insides have changed.
        private static readonly Type detourFactory = typeof(Harmony).Assembly.GetType("MonoMod.Core.DetourFactory");
        private static readonly object factory = detourFactory?.GetProperty("Current")?.GetValue(null);
        private static readonly MethodInfo createDetour = detourFactory?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "CreateDetour" && m.GetParameters().Length == 4);
        private static readonly Dictionary<MethodBase, IDisposable> detours = new Dictionary<MethodBase, IDisposable>();
        // Kept for good: a thread that is inside an older patch still returns through its stub.
        private static readonly List<DynamicMethod> stubs = new List<DynamicMethod>();
        // A Harmony of the project's own that patches one of these methods later builds it from the compiled code, unless our
        // patch is one Harmony knows of: the edit would be gone without a word.
        private static bool onlyHarmony = !AppDomain.CurrentDomain.GetAssemblies()
            .Any(a => a != typeof(Harmony).Assembly && a.GetName().Name.EndsWith("Harmony", StringComparison.OrdinalIgnoreCase));
        private static readonly Dictionary<string, HashSet<MethodBase>> patchedByAssembly = new Dictionary<string, HashSet<MethodBase>>();
        private static readonly HashSet<MethodBase> everPatched = new HashSet<MethodBase>();
        private static readonly HashSet<MethodBase> inlinedOnce = new HashSet<MethodBase>();
        // Static initializers this domain has run, by assembly and field, with the hash of the code that ran.
        private static readonly Dictionary<string, string> initsRun = new Dictionary<string, string>();
        // Every copy the patches of an assembly made of a new method, by method: a delegate made from one keeps calling it.
        private static readonly Dictionary<string, Dictionary<string, List<MethodInfo>>> newMethodCopies = new Dictionary<string, Dictionary<string, List<MethodInfo>>>();

        // The first Harmony patch JITs its whole stack, seconds the first real edit would otherwise wait for.
        public static void Warm()
        {
            var id = HarmonyId + ".warm";
            var scratch = new Harmony(id);
            scratch.Patch(typeof(PatchApplier).GetMethod(nameof(WarmTarget), BindingFlags.Static | BindingFlags.NonPublic),
                transpiler: new HarmonyMethod(typeof(PatchApplier).GetMethod(nameof(WarmForward), BindingFlags.Static | BindingFlags.NonPublic)));
            scratch.UnpatchAll(id);
            Detour(typeof(PatchApplier).GetMethod(nameof(WarmTarget), BindingFlags.Static | BindingFlags.NonPublic),
                typeof(PatchApplier).GetMethod(nameof(WarmTo), BindingFlags.Static | BindingFlags.NonPublic))?.Dispose();
        }

        private static void WarmTo() { }

        // Through a stub that only calls the new body: a detour compiles its target at once, and compiling the new body
        // runs the static initializers of the types it touches, which must wait until somebody calls it.
        private static IDisposable Detour(MethodBase from, MethodInfo to)
        {
            if (factory == null || createDetour == null) return null;
            var parameters = Array.ConvertAll(to.GetParameters(), p => p.ParameterType);
            var stub = new DynamicMethod(from.DeclaringType.FullName + "." + from.Name, to.ReturnType, parameters, to.Module, true);
            var il = stub.GetILGenerator();
            for (var i = 0; i < parameters.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, to);
            il.Emit(OpCodes.Ret);
            lock (stubs) stubs.Add(stub);
            return (IDisposable)createDetour.Invoke(null, new[] { factory, from, stub, (object)true });
        }

        private static void WarmTarget() { }

        private static IEnumerable<CodeInstruction> WarmForward(IEnumerable<CodeInstruction> instructions)
        {
            yield return new CodeInstruction(OpCodes.Ret);
        }

        /// <summary>Returns the originals the JIT had already inlined somewhere: their callers keep the old code.</summary>
        public static List<string> Apply(Outcome outcome)
        {
            // Flushed to the system and not to the disk: that survives the Editor dying. Opening the file for every
            // line took 1 to 2 ms a method.
            using (trace = TraceFile == null ? null : new StreamWriter(new FileStream(TraceFile, FileMode.Append, FileAccess.Write, FileShare.Read)))
                return ApplyTraced(outcome);
        }

        private static List<string> ApplyTraced(Outcome outcome)
        {
            Step("load");
            var original = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == outcome.assembly);
            if (original == null) throw new InvalidOperationException($"{outcome.assembly} is not loaded");

            foreach (var entry in outcome.field_defaults)
            {
                var tab = entry.IndexOf('\t');
                if (tab > 0) FieldStore.SetDefault(entry.Substring(0, tab), entry.Substring(tab + 1));
            }
            foreach (var key in outcome.field_carry_overs) FieldStore.SetCarryOver(key);
            // After a domain reload only the newest patch comes back, and it may use types an earlier one declared.
            foreach (var entry in outcome.requires)
            {
                var tab = entry.IndexOf('\t');
                var name = entry.Substring(0, tab);
                if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == name)) continue;
                var file = entry.Substring(tab + 1);
                if (!File.Exists(file)) throw new FileNotFoundException($"{name} holds types this patch uses, and its file is gone", file);
                MonoMethodFlags.SkipVisibility(Load(file));
            }
            var patch = Load(outcome.patch);
            MonoMethodFlags.SkipVisibility(patch);
            var holder = patch.GetType(outcome.holder, true);
            var copies = holder.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).ToDictionary(m => m.Name);
            var oldInitializers = new List<(string key, MethodInfo method)>();
            foreach (var entry in outcome.field_initializers)
            {
                var tab = entry.IndexOf('\t');
                var init = tab > 0 ? holder.GetMethod(entry.Substring(tab + 1), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null;
                if (init != null) oldInitializers.Add((entry.Substring(0, tab), FieldStore.SetInitializer(entry.Substring(0, tab), init)));
            }

            var inlined = new List<string>();
            var now = new HashSet<MethodBase>();
            patchedByAssembly.TryGetValue(outcome.assembly, out var before);
            var last = before?.ToDictionary(m => m, m => targets[m]);
            try
            {
                foreach (var (older, current) in EarlierCopiesOfNewMethods(outcome, holder))
                {
                    now.Add(older);
                    Point(older, current);
                }
                foreach (var d in outcome.detours)
                {
                    var from = original.ManifestModule.ResolveMethod(d.token);
                    var at = d.original.IndexOf("::", StringComparison.Ordinal) + 2;
                    if (at < 2 || d.original.Substring(at, d.original.IndexOf('(', at) - at) != from.Name)
                        throw new InvalidOperationException($"Token {d.token} is {from.Name} in the loaded {outcome.assembly}, not {d.original}");
                    // No holder: the method's own code stands, it only has to be compiled again so it stops inlining the original it calls.
                    var recompileOnly = string.IsNullOrEmpty(d.holder);
                    MethodInfo to = null;
                    if (!recompileOnly && !copies.TryGetValue(d.holder, out to)) throw new MissingMethodException(outcome.holder, d.holder);
                    foreach (var (closedFrom, closedTo) in Versions(from, to, d.instantiations))
                    {
                        Step("detour " + d.original);
                        // Once patched the method is NoInlining, so the bit only speaks of the JIT before the first patch.
                        if (!d.callers)
                        {
                            // The callers that inlined the original keep it for good, so every later patch of it says so too.
                            if (inlinedOnce.Contains(closedFrom)) inlined.Add(d.original);
                            else if (!targets.ContainsKey(closedFrom) && !everPatched.Contains(closedFrom) && MonoMethodFlags.WasInlined(closedFrom))
                            {
                                inlined.Add(d.original);
                                inlinedOnce.Add(closedFrom);
                            }
                        }
                        everPatched.Add(closedFrom);
                        MonoMethodFlags.DisableInlining(closedFrom);
                        now.Add(closedFrom);
                        Point(closedFrom, closedTo);
                    }
                }
                if (before != null)
                    foreach (var stale in before.Where(m => !now.Contains(m)))
                    {
                        Unpoint(stale);
                        targets.Remove(stale);
                    }
                patchedByAssembly[outcome.assembly] = now;

                Step("initializers");
                var anyRan = false;
                foreach (var entry in outcome.static_inits)
                {
                    var parts = entry.Split('\t');
                    if (parts.Length != 3) continue;
                    var key = outcome.assembly + ":" + parts[0];
                    if (initsRun.TryGetValue(key, out var ran) && ran == parts[1]) continue;
                    var type = parts[0].Substring(0, parts[0].IndexOf("::", StringComparison.Ordinal));
                    var owner = original.GetType(type.Replace('/', '+'));
                    // First access would run the loaded static constructor in the middle of the new one, or after it.
                    RuntimeHelpers.RunClassConstructor(owner.TypeHandle);
                    KeepReadonlyObjects(owner);
                    holder.GetMethod(parts[2], BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null);
                    // The whole static constructor and one of its initializers undo each other, so running either makes the other new again.
                    foreach (var other in initsRun.Keys.Where(k => k.StartsWith($"{outcome.assembly}:{type}::", StringComparison.Ordinal) && IsWhole(k) != IsWhole(key)).ToList())
                        initsRun.Remove(other);
                    initsRun[key] = parts[1];
                    anyRan = true;
                }
                if (anyRan)
                    foreach (var d in outcome.detours.Where(d => d.reads))
                        foreach (var (reader, _) in Versions(original.ManifestModule.ResolveMethod(d.token), null, d.instantiations))
                            harmony.Patch(reader);
            }
            catch
            {
                foreach (var (key, method) in oldInitializers)
                    if (method != null) FieldStore.SetInitializer(key, method);
                GoBack(outcome.assembly, now, last);
                throw;
            }

            // Every patch is relative to the baseline, so the newest one brings the whole list of messages to call.
            UnityMessageBridge.Clear(outcome.assembly);
            foreach (var entry in outcome.unity_messages)
            {
                var parts = entry.Split('\t');
                if (parts.Length != 3) continue;
                var component = original.GetType(parts[0].Replace('/', '+'));
                var method = component == null ? null : holder.GetMethod(parts[2], BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (method != null) UnityMessageBridge.Register(outcome.assembly, component, parts[1], method);
            }
            return inlined;
        }

        // No target: the method keeps its own code and is only compiled again.
        private static void Point(MethodBase from, MethodInfo to)
        {
            if (targets.ContainsKey(from)) Unpoint(from);
            targets[from] = to;
            // Harmony for what a plain detour cannot do: compile the method again, handle generics and `ref` returns (no
            // DynamicMethod has one), and keep the patches someone else has on the method.
            var detour = to == null || !onlyHarmony || to.ReturnType.IsByRef || from.IsGenericMethod || from.DeclaringType.IsGenericType || Harmony.GetPatchInfo(from)?.Owners.Count > 0
                ? null
                : Detour(from, to);
            if (detour != null) detours[from] = detour;
            else harmony.Patch(from, transpiler: new HarmonyMethod(typeof(PatchApplier).GetMethod(to == null ? nameof(Unchanged) : nameof(Forward), BindingFlags.Static | BindingFlags.NonPublic)));
        }

        private static void Unpoint(MethodBase from)
        {
            if (detours.TryGetValue(from, out var detour))
            {
                detour.Dispose();
                detours.Remove(from);
            }
            else harmony.Unpatch(from, HarmonyPatchType.Transpiler, HarmonyId);
        }

        // Half of a patch mixes two versions of the code, so a patch that failed goes out as a whole. The one before it comes back, not
        // the compiled code: it made the objects alive now, and the slot of a field whose type it changed is empty in them.
        private static void GoBack(string assembly, HashSet<MethodBase> now, Dictionary<MethodBase, MethodInfo> last)
        {
            foreach (var m in now.Where(m => last == null || !last.ContainsKey(m))) Restore(m);
            if (last != null)
            {
                patchedByAssembly[assembly] = new HashSet<MethodBase>(last.Keys);
                try
                {
                    foreach (var pair in last)
                        if (!targets.TryGetValue(pair.Key, out var to) || to != pair.Value) Point(pair.Key, pair.Value);
                    return;
                }
                catch (Exception e) { UnityEngine.Debug.LogWarning($"[KitWright] hot reload could not go back to the patch before: {e.Message}"); }
            }
            Revert(assembly);
        }

        private static bool IsWhole(string initializer) => initializer.EndsWith("::.cctor", StringComparison.Ordinal);

        // Mono compiles the object of a `static readonly` field into the code that reads it, where the garbage collector does
        // not look: code that is running, or that no patch reaches, would go on with freed memory once the field has a new one.
        private static readonly List<object> replacedObjects = new List<object>();

        private static void KeepReadonlyObjects(Type type)
        {
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (field.IsInitOnly && !field.FieldType.IsValueType && !field.FieldType.IsPointer) replacedObjects.Add(field.GetValue(null));
        }

        // Set by the engine to its applying flag: the last line left there names the step an Editor that died inside Apply was on.
        internal static string TraceFile;
        private static StreamWriter trace;

        private static void Step(string step)
        {
            if (trace == null) return;
            trace.Write("\n" + step);
            trace.Flush();
        }

        private static Assembly Load(string dll)
        {
            var pdb = Path.ChangeExtension(dll, ".pdb");
            return File.Exists(pdb) ? Assembly.Load(File.ReadAllBytes(dll), File.ReadAllBytes(pdb)) : Assembly.Load(File.ReadAllBytes(dll));
        }

        // A delegate made from a new method before this patch still points at the copy an earlier patch made of it, so
        // every earlier copy hands over to this patch's.
        private static List<(MethodInfo older, MethodInfo current)> EarlierCopiesOfNewMethods(Outcome outcome, Type holder)
        {
            var pairs = new List<(MethodInfo, MethodInfo)>();
            if (!newMethodCopies.TryGetValue(outcome.assembly, out var byMethod))
                newMethodCopies[outcome.assembly] = byMethod = new Dictionary<string, List<MethodInfo>>();
            foreach (var entry in outcome.new_methods)
            {
                var tab = entry.IndexOf('\t');
                var current = tab > 0 ? holder.GetMethod(entry.Substring(tab + 1), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null;
                if (current == null || current.IsGenericMethodDefinition) continue;
                var key = entry.Substring(0, tab);
                if (!byMethod.TryGetValue(key, out var copies)) byMethod[key] = copies = new List<MethodInfo>();
                // A method that stopped or started being static has the same name and one argument more or less: its copy keeps its own code.
                foreach (var older in copies.Where(c => c.GetParameters().Length == current.GetParameters().Length)) pairs.Add((older, current));
                copies.Add(current);
            }
            return pairs;
        }

        // A generic method has no code of its own: each closed version (and Mono's shared reference-type code,
        // reached through the System.Object one) is detoured to the holder closed over the same arguments.
        private static IEnumerable<(MethodBase from, MethodInfo to)> Versions(MethodBase from, MethodInfo to, string[] instantiations)
        {
            var typeArity = from.DeclaringType.IsGenericTypeDefinition ? from.DeclaringType.GetGenericArguments().Length : 0;
            var methodArity = from.IsGenericMethodDefinition ? from.GetGenericArguments().Length : 0;
            if (typeArity + methodArity == 0)
            {
                yield return (from, to);
                yield break;
            }
            foreach (var entry in instantiations)
            {
                var args = entry.Split(';').Select(FindType).ToArray();
                if (args.Length != typeArity + methodArity || args.Any(a => a == null)) continue;
                var closed = from;
                if (typeArity > 0)
                {
                    var type = from.DeclaringType.MakeGenericType(args.Take(typeArity).ToArray());
                    closed = MethodBase.GetMethodFromHandle(from.MethodHandle, type.TypeHandle);
                }
                if (methodArity > 0) closed = ((MethodInfo)closed).MakeGenericMethod(args.Skip(typeArity).ToArray());
                yield return (closed, to?.MakeGenericMethod(args));
            }
        }

        private static Type FindType(string name) => name.IndexOf('[') < 0 ? FindLoaded(name) : Type.GetType(name, null, (_, part, _) => FindLoaded(part), false);

        private static Type FindLoaded(string name)
        {
            var type = Type.GetType(name);
            if (type != null) return type;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                type = assembly.GetType(name);
                if (type != null) return type;
            }
            return null;
        }

        // The files are back to what the loaded assembly was compiled from: the original bodies are current again.
        public static void Revert(string assembly)
        {
            UnityMessageBridge.Clear(assembly);
            // Once the original is back, a callers' inlined copy of it is the original too: nothing is stale any more.
            inlinedOnce.RemoveWhere(m => m.Module.Assembly.GetName().Name == assembly);
            // An edit made again after the files went back to the baseline is a new edit: its initializer runs again.
            foreach (var key in initsRun.Keys.Where(k => k.StartsWith(assembly + ":", StringComparison.Ordinal)).ToList()) initsRun.Remove(key);
            if (!patchedByAssembly.TryGetValue(assembly, out var patched)) return;
            foreach (var m in patched) Restore(m);
            patchedByAssembly.Remove(assembly);
        }

        // Harmony rebuilds a method to unpatch it, so the one it could not patch throws here again: that must not
        // leave the rest of the patch standing, nor hide the error that started the revert.
        private static void Restore(MethodBase method)
        {
            try { Unpoint(method); }
            catch (Exception e) { UnityEngine.Debug.LogWarning($"[KitWright] hot reload could not restore {method}: {e.Message}"); }
            targets.Remove(method);
        }

        private static IEnumerable<CodeInstruction> Unchanged(IEnumerable<CodeInstruction> instructions) => instructions;

        // The new body takes `this` first, so forwarding the arguments in order is the whole method.
        private static IEnumerable<CodeInstruction> Forward(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var to = targets[original];
            var count = to.GetParameters().Length;
            for (var i = 0; i < count; i++) yield return CodeInstruction.LoadArgument(i);
            yield return new CodeInstruction(OpCodes.Call, to);
            yield return new CodeInstruction(OpCodes.Ret);
        }
    }

    /// <summary>
    /// Bits of Mono's _MonoMethod (class-internals.h): the word after flags, iflags, token, klass, signature and
    /// name holds inline_info (bit 0) and skip_visibility (bit 13). Mono only, which is all the Editor runs.
    /// </summary>
    internal static unsafe class MonoMethodFlags
    {
        private const ushort InlineInfo = 1 << 0;
        private const ushort SkipVisibilityBit = 1 << 13;
        private static readonly int Offset = 8 + IntPtr.Size * 3;

        private static ushort* Bits(MethodBase m) => (ushort*)((byte*)m.MethodHandle.Value + Offset);

        // Writing at a wrong offset corrupts the runtime, so the fields that sit before the bits are read back first;
        // the name pointer is only followed once the two plain fields in front of it have matched.
        public static string SelfTest()
        {
            var probe = typeof(MonoMethodFlags).GetMethod(nameof(SelfTestProbe), BindingFlags.Static | BindingFlags.NonPublic);
            var p = (byte*)probe.MethodHandle.Value;
            if (*(ushort*)(p + 2) != (ushort)probe.GetMethodImplementationFlags()) return "implementation flags";
            if (*(int*)(p + 4) != probe.MetadataToken) return "metadata token";
            if (Marshal.PtrToStringUTF8(*(IntPtr*)(p + 8 + IntPtr.Size * 2)) != probe.Name) return "method name";
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SelfTestProbe() { }

        // Patch code reaches private members of the original assembly; Mono checks access when it JITs a method.
        public static void SkipVisibility(Assembly assembly)
        {
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var type in assembly.GetTypes())
            {
                foreach (var m in type.GetMethods(all)) *Bits(m) |= SkipVisibilityBit;
                foreach (var c in type.GetConstructors(all)) *Bits(c) |= SkipVisibilityBit;
            }
        }

        public static bool WasInlined(MethodBase m) => (*Bits(m) & InlineInfo) != 0;

        // iflags (offset 2) NoInlining: callers JIT-compiled from now on call the method instead of copying its old IL.
        public static void DisableInlining(MethodBase m) => *(ushort*)((byte*)m.MethodHandle.Value + 2) |= (ushort)MethodImplAttributes.NoInlining;
    }
}
