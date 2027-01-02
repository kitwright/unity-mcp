// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace KitWright.HotReload.Editor
{
    public static class FieldStore
    {
        private sealed class Box<T>
        {
            public T Value;
        }

        private static readonly ConditionalWeakTable<object, Dictionary<string, object>> instances =
            new ConditionalWeakTable<object, Dictionary<string, object>>();
        private static readonly Dictionary<string, object> statics = new Dictionary<string, object>();

        private static readonly Dictionary<string, string> defaults = new Dictionary<string, string>();
        private static readonly Dictionary<string, MethodInfo> initializers = new Dictionary<string, MethodInfo>();
        private static readonly HashSet<string> carryOvers = new HashSet<string>();

        internal static void SetCarryOver(string key)
        {
            lock (defaults) carryOvers.Add(key);
        }

        internal static void SetDefault(string key, string value)
        {
            lock (defaults) defaults[key] = value;
        }

        internal static MethodInfo SetInitializer(string key, MethodInfo initializer)
        {
            lock (defaults)
            {
                initializers.TryGetValue(key, out var before);
                initializers[key] = initializer;
                return before;
            }
        }

        private static Box<T> InstanceBox<T>(object owner, string key, bool initialize = true)
        {
            var slots = instances.GetOrCreateValue(owner);
            lock (slots)
            {
                if (slots.TryGetValue(key, out var box) && box is Box<T> typed) return typed;
                var fresh = new Box<T>();
                string text;
                MethodInfo initializer;
                bool hasDefault, carries;
                lock (defaults)
                {
                    hasDefault = defaults.TryGetValue(key, out text);
                    initializers.TryGetValue(key, out initializer);
                    carries = carryOvers.Contains(key);
                }
                if (initialize && carries && OldSlot(owner, key) is T old)
                {
                    fresh.Value = old;
                }
                else if (hasDefault)
                {
                    try { fresh.Value = (T)Parse(text, typeof(T)); }
                    catch (System.Exception) { }
                }
                else if (initialize && initializer != null)
                {
                    try { fresh.Value = (T)initializer.Invoke(null, null); }
                    catch (System.Exception e) { UnityEngine.Debug.LogWarning($"[KitWright Hot Reload] The initializer of {key} threw; the field starts empty: {(e.InnerException ?? e).Message}"); }
                }
                slots[key] = fresh;
                return fresh;
            }
        }

        private static object OldSlot(object owner, string key)
        {
            var sep = key.IndexOf("::", System.StringComparison.Ordinal);
            if (sep <= 0) return null;
            var declaring = key.Substring(0, sep).Replace('/', '+');
            var colon = key.IndexOf(':', sep + 2);
            var name = colon < 0 ? key.Substring(sep + 2) : key.Substring(sep + 2, colon - sep - 2);
            for (var t = owner.GetType(); t != null; t = t.BaseType)
            {
                if (t.FullName != declaring) continue;
                var field = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                return field?.GetValue(owner);
            }
            return null;
        }

        private static object Parse(string text, System.Type type)
        {
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            if (type == typeof(string)) return text;
            if (type == typeof(bool)) return long.Parse(text, invariant) != 0;
            if (type == typeof(char)) return (char)int.Parse(text, invariant);
            if (type.IsEnum) return System.Enum.ToObject(type, long.Parse(text, invariant));
            if (type == typeof(uint)) return unchecked((uint)long.Parse(text, invariant));
            if (type == typeof(ulong)) return unchecked((ulong)long.Parse(text, invariant));
            return System.Convert.ChangeType(text, type, invariant);
        }

        private static Box<T> StaticBox<T>(string key)
        {
            lock (statics)
            {
                if (statics.TryGetValue(key, out var box) && box is Box<T> typed) return typed;
                var fresh = new Box<T>();
                statics[key] = fresh;
                return fresh;
            }
        }

        public static T Get<T>(object owner, string key) => InstanceBox<T>(owner, key).Value;
        public static void Set<T>(object owner, T value, string key) => InstanceBox<T>(owner, key, initialize: false).Value = value;
        public static ref T Ref<T>(object owner, string key) => ref InstanceBox<T>(owner, key).Value;
        public static T GetStatic<T>(string key) => StaticBox<T>(key).Value;
        public static void SetStatic<T>(T value, string key) => StaticBox<T>(key).Value = value;
        public static ref T RefStatic<T>(string key) => ref StaticBox<T>(key).Value;
        public static T GetStaticOf<T>(System.Type owner, string key) => StaticBox<T>(key + "|" + owner).Value;
        public static void SetStaticOf<T>(T value, System.Type owner, string key) => StaticBox<T>(key + "|" + owner).Value = value;
        public static ref T RefStaticOf<T>(System.Type owner, string key) => ref StaticBox<T>(key + "|" + owner).Value;
    }
}
