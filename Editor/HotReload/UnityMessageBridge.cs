// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
#if UNITY_6000_5_OR_NEWER
using ObjectId = UnityEngine.EntityId;
#else
using ObjectId = System.Int32;
#endif

namespace KitWright.HotReload.Editor
{
    /// <summary>
    /// Unity looks up its message methods by name when it loads a script, so a method a patch adds is never called by it.
    /// While Play Mode runs, the Editor calls a new Update or LateUpdate on every enabled instance of the component itself.
    /// A new OnValidate is called once on the instances that exist when the patch lands, as Unity would when the script
    /// loads, and again whenever the Editor reports a change to a component of the type.
    /// </summary>
    [InitializeOnLoad]
    internal static class UnityMessageBridge
    {
        private sealed class Entry
        {
            public Type Type;
            public string Message;
            public MethodInfo Holder;
            public int Failures;
            // OnValidate only: it has not run on the instances that exist yet.
            public bool Pending;
        }

        private const string ValidateMessage = "OnValidate";
        private const double RefreshSeconds = 0.5;
        private const double ValidateCooldownSeconds = 0.3;
        private const int MaxFailures = 3;
        private static readonly Dictionary<string, List<Entry>> byAssembly = new Dictionary<string, List<Entry>>();
        private static readonly Dictionary<Entry, Object[]> instances = new Dictionary<Entry, Object[]>();
        // The types whose OnValidate already ran on the instances of this domain: a later patch brings the entry again.
        private static readonly HashSet<Type> validated = new HashSet<Type>();
        // An OnValidate that marks its object changed would report a change again, one call per event for ever.
        private static readonly Dictionary<ObjectId, double> lastValidated = new Dictionary<ObjectId, double>();
        private static double nextRefresh;

        // A patch can be applied from the background thread while the main thread ticks.
        private static readonly object gate = new object();

        public static void Register(string assembly, Type type, string message, MethodInfo holder)
        {
            lock (gate)
            {
                if (!byAssembly.TryGetValue(assembly, out var list)) byAssembly[assembly] = list = new List<Entry>();
                list.Add(new Entry { Type = type, Message = message, Holder = holder, Pending = message == ValidateMessage && !validated.Contains(type) });
            }
        }

        // Subscribed once per domain, on the main thread, whether or not a message is registered yet.
        static UnityMessageBridge()
        {
            EditorApplication.update += Tick;
            ObjectChangeEvents.changesPublished += OnChangesPublished;
        }

        // Every patch is relative to the baseline, so the newest one brings the whole list.
        public static void Clear(string assembly)
        {
            lock (gate) byAssembly.Remove(assembly);
        }

        private static void Tick()
        {
            if (EditorApplication.isCompiling) return;
            Entry[] all;
            lock (gate) all = byAssembly.Values.SelectMany(l => l).ToArray();
            if (all.Length == 0) return;
            foreach (var entry in all.Where(e => e.Pending)) ValidateExisting(entry, all);

            if (!EditorApplication.isPlaying || EditorApplication.isPaused) return;
            var entries = all.Where(e => e.Message != ValidateMessage).ToArray();
            if (entries.Length == 0) return;
            var refresh = EditorApplication.timeSinceStartup >= nextRefresh;
            if (refresh)
            {
                nextRefresh = EditorApplication.timeSinceStartup + RefreshSeconds;
                foreach (var gone in instances.Keys.Where(k => !entries.Contains(k)).ToList()) instances.Remove(gone);
            }

            foreach (var entry in entries)
            {
                if (entry.Failures >= MaxFailures) continue;
                if (refresh || !instances.ContainsKey(entry))
                {
                    try { instances[entry] = Object.FindObjectsByType(entry.Type, FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(o => !IsHidden(entry, o.GetType(), all)).ToArray(); }
                    catch (Exception e)
                    {
                        // An open generic type or the like: it would throw again every frame.
                        entry.Failures = MaxFailures;
                        Debug.LogWarning($"[KitWright Hot Reload] Cannot find the instances of {entry.Type.Name} to call {entry.Message}: {e.Message}");
                        continue;
                    }
                }
                foreach (var instance in instances[entry])
                {
                    if (!(instance is Behaviour behaviour) || behaviour == null || !behaviour.isActiveAndEnabled) continue;
                    Call(entry, behaviour);
                }
            }
        }

        // Unity calls the method of the most derived class that declares it, and no other.
        private static bool IsHidden(Entry entry, Type type, Entry[] all)
        {
            for (; type != null && type != entry.Type; type = type.BaseType)
                if (type.GetMethod(entry.Message, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null) != null
                    || all.Any(e => e.Type == type && e.Message == entry.Message)) return true;
            return false;
        }

        private static void ValidateExisting(Entry entry, Entry[] all)
        {
            entry.Pending = false;
            lock (gate) validated.Add(entry.Type);
            Object[] found;
            try { found = Resources.FindObjectsOfTypeAll(entry.Type); }
            catch (Exception e)
            {
                entry.Failures = MaxFailures;
                Debug.LogWarning($"[KitWright Hot Reload] Cannot find the instances of {entry.Type.Name} to call {entry.Message}: {e.Message}");
                return;
            }
            foreach (var instance in found)
            {
                // The components of a prefab asset are not instances in a scene; a loaded ScriptableObject is one, asset or not.
                if (instance == null || (EditorUtility.IsPersistent(instance) && !(instance is ScriptableObject)) || IsHidden(entry, instance.GetType(), all)) continue;
                Call(entry, instance);
            }
        }

        private static void OnChangesPublished(ref ObjectChangeEventStream stream)
        {
            Entry[] entries;
            lock (gate) entries = byAssembly.Values.SelectMany(l => l).Where(e => e.Message == ValidateMessage && e.Failures < MaxFailures).ToArray();
            if (entries.Length == 0) return;
            for (var i = 0; i < stream.length; i++)
            {
                ObjectId id;
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var component);
#if UNITY_6000_5_OR_NEWER
                        id = component.entityId;
#else
                        id = component.instanceId;
#endif
                        break;
                    case ObjectChangeKind.ChangeAssetObjectProperties:
                        stream.GetChangeAssetObjectPropertiesEvent(i, out var asset);
#if UNITY_6000_5_OR_NEWER
                        id = asset.entityId;
#else
                        id = asset.instanceId;
#endif
                        break;
                    default: continue;
                }
#if UNITY_6000_5_OR_NEWER
                var target = EditorUtility.EntityIdToObject(id);
#else
                var target = EditorUtility.InstanceIDToObject(id);
#endif
                if (target == null) continue;
                var now = EditorApplication.timeSinceStartup;
                if (lastValidated.TryGetValue(id, out var last) && now - last < ValidateCooldownSeconds) continue;
                foreach (var entry in entries)
                    if (entry.Type.IsInstanceOfType(target) && !IsHidden(entry, target.GetType(), entries))
                    {
                        lastValidated[id] = now;
                        Call(entry, target);
                    }
            }
        }

        private static void Call(Entry entry, Object target)
        {
            if (entry.Failures >= MaxFailures) return;
            try { entry.Holder.Invoke(null, new object[] { target }); }
            catch (TargetInvocationException e)
            {
                entry.Failures++;
                Debug.LogException(e.InnerException ?? e, target);
                if (entry.Failures >= MaxFailures)
                    Debug.LogWarning($"[KitWright Hot Reload] {entry.Type.Name}.{entry.Message} threw {MaxFailures} times and is not called any more until it is edited again.");
            }
        }
    }
}
