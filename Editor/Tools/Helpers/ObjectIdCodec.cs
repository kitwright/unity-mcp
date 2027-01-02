// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityObject = UnityEngine.Object;

namespace KitWright.Editor.Tools.Helpers
{
    internal static class ObjectIdCodec
    {
#if UNITY_6000_3_OR_NEWER
        private const int CacheCompactThreshold = 1024;

        private static readonly Dictionary<string, WeakReference<UnityObject>> EntityIdCache =
            new Dictionary<string, WeakReference<UnityObject>>();

        private static readonly MethodInfo EntityIdParseMethod = ResolveEntityIdParseMethod();

        private static MethodInfo ResolveEntityIdParseMethod()
        {
            var publicParse = typeof(EntityId).GetMethod(
                "Parse",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string) },
                null);
            if (publicParse != null) return publicParse;

            return typeof(EntityId).GetMethod(
                "Parse",
                BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(string) },
                null);
        }
#endif

        private static readonly Regex EntityIdText = new Regex(@"^\d+:\d+$");

        public static bool LooksLikeId(string value) =>
            !string.IsNullOrEmpty(value) && (long.TryParse(value, out _) || EntityIdText.IsMatch(value));

        public static string GetSerializableId(UnityObject obj)
        {
            if (obj == null)
                return "0";

#if UNITY_6000_3_OR_NEWER
            var id = obj.GetEntityId().ToString();
            CacheEntityId(id, obj);
            return id;
#else
            return obj.GetInstanceID().ToString(CultureInfo.InvariantCulture);
#endif
        }

        public static bool HasSerializedObjectReferenceId(SerializedProperty property)
        {
            if (property == null)
                return false;

#if UNITY_6000_5_OR_NEWER
            return property.objectReferenceEntityIdValue.IsValid();
#else
            return property.objectReferenceInstanceIDValue != 0;
#endif
        }

        public static UnityObject ToObject(string objectId)
        {
            if (string.IsNullOrWhiteSpace(objectId) || objectId == "0")
                return null;

            objectId = objectId.Trim();

#if UNITY_6000_3_OR_NEWER
            if (EntityIdCache.TryGetValue(objectId, out var cached) &&
                cached.TryGetTarget(out var cachedObject) &&
                cachedObject != null)
            {
                return cachedObject;
            }

            if (EntityIdParseMethod != null && TryParseEntityId(objectId, out var entityId))
            {
                var resolved = EditorUtility.EntityIdToObject(entityId);
                if (resolved != null)
                    CacheEntityId(objectId, resolved);
                return resolved;
            }

            return null;
#else
            return long.TryParse(objectId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                   && id >= int.MinValue && id <= int.MaxValue
                ? EditorUtility.InstanceIDToObject((int)id)
                : null;
#endif
        }

#if UNITY_6000_3_OR_NEWER
        private static int s_compactAt = CacheCompactThreshold;

        internal static int CompactionCount { get; private set; }

        private static void CacheEntityId(string id, UnityObject obj)
        {
            if (EntityIdCache.TryGetValue(id, out var existing))
            {
                existing.SetTarget(obj);
                return;
            }

            EntityIdCache[id] = new WeakReference<UnityObject>(obj);
            if (EntityIdCache.Count > s_compactAt)
            {
                CompactCache();
                s_compactAt = Math.Max(CacheCompactThreshold, EntityIdCache.Count * 2);
            }
        }

        private static void CompactCache()
        {
            CompactionCount++;
            List<string> dead = null;
            foreach (var kv in EntityIdCache)
            {
                if (!kv.Value.TryGetTarget(out var target) || target == null)
                {
                    dead ??= new List<string>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return;
            foreach (var k in dead)
                EntityIdCache.Remove(k);
        }

        private static bool TryParseEntityId(string objectId, out EntityId entityId)
        {
            entityId = EntityId.None;
            if (EntityIdParseMethod == null)
                return false;

            try
            {
                entityId = (EntityId)EntityIdParseMethod.Invoke(null, new object[] { objectId });
                return entityId.IsValid();
            }
            catch (Exception)
            {
                entityId = EntityId.None;
                return false;
            }
        }
#endif
    }
}
