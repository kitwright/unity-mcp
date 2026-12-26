// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace KitWright.Editor.Tools.Helpers
{
    /// <summary>
    /// Read and write component properties through Unity's SerializedObject API.
    ///
    /// This is the path agents should take instead of raw reflection — it picks up
    /// <c>[SerializeField] private</c> fields, supports Object references (Material,
    /// Texture, GameObject, ScriptableObject…) via <c>{ "fileID": &lt;instanceId&gt; }</c>,
    /// and surfaces per-field success/failure so an LLM can recover from partial writes.
    /// </summary>
    public static class ComponentSerializer
    {
        // ---------- Reading ----------

        public sealed class PropertySnapshot
        {
            public string Name;
            public string Type;
            public object Value;
        }

        /// <summary>
        /// Returns every visible serialized property on the component. Skips Unity's "m_Script"
        /// field by default since it's noise for AI consumers. <paramref name="totalCount"/> reports
        /// how many the component really has, so a read capped by <paramref name="maxProperties"/>
        /// can say what it left out. <paramref name="includeHidden"/> also walks properties Unity
        /// hides from the inspector — writable through FindProperty, but invisible to this read
        /// without it.
        /// </summary>
        public static List<PropertySnapshot> ReadProperties(UnityEngine.Object component, out int totalCount, bool includeScriptField = false, bool descend = false, int maxProperties = int.MaxValue, bool includeHidden = false)
            => ReadProperties(component, out totalCount, out _, null, includeScriptField, descend, maxProperties, includeHidden);

        /// <summary>
        /// <paramref name="keep"/> decides by name what fills the window and what <paramref name="keptCount"/>
        /// counts; <paramref name="totalCount"/> is still every property. Filtering after the window hid
        /// every match past the first maxProperties properties.
        /// </summary>
        public static List<PropertySnapshot> ReadProperties(UnityEngine.Object component, out int totalCount, out int keptCount, Func<string, bool> keep, bool includeScriptField = false, bool descend = false, int maxProperties = int.MaxValue, bool includeHidden = false)
        {
            totalCount = 0;
            keptCount = 0;
            var list = new List<PropertySnapshot>();
            if (component == null) return list;

            var so = new SerializedObject(component);
            var prop = so.GetIterator();
            // First call returns the root; pass true to descend into children
            if (Advance(prop, true, includeHidden))
            {
                do
                {
                    if (!includeScriptField && prop.name == "m_Script")
                        continue;

                    totalCount++;
                    var name = descend ? prop.propertyPath : prop.name;
                    if (keep != null && !keep(name))
                        continue;

                    keptCount++;
                    // Past the cap keep counting but stop building: reading the values is what makes
                    // a descended read of a few thousand array elements expensive.
                    if (list.Count >= maxProperties)
                        continue;

                    list.Add(new PropertySnapshot
                    {
                        Name = name,
                        Type = prop.propertyType.ToString(),
                        Value = ReadPropertyValue(prop, descend)
                    });
                }
                while (Advance(prop, descend && !ReadsWhole(prop.propertyType), includeHidden));
            }
            return list;
        }

        /// <summary>One property by its path, or null. Reaches the members a listing returns inside their parent.</summary>
        internal static PropertySnapshot ReadProperty(UnityEngine.Object target, string path)
        {
            var property = new SerializedObject(target).FindProperty(path);
            return property == null
                ? null
                : new PropertySnapshot { Name = path, Type = property.propertyType.ToString(), Value = ReadPropertyValue(property, false) };
        }

        // Types whose value already carries their members, which descending would list a second time.
        private static bool ReadsWhole(SerializedPropertyType type)
        {
            switch (type)
            {
                case SerializedPropertyType.String:
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Vector2Int:
                case SerializedPropertyType.Vector3Int:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Rect:
                case SerializedPropertyType.RectInt:
                case SerializedPropertyType.Bounds:
                case SerializedPropertyType.BoundsInt:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.ObjectReference:
                    return true;
                default:
                    return false;
            }
        }

        // NextVisible skips whatever Unity hides from the inspector, which on a settings singleton
        // includes real, writable fields — PhysicsManager's m_LayerCollisionMatrix among them.
        private static bool Advance(SerializedProperty property, bool enterChildren, bool includeHidden) =>
            includeHidden ? property.Next(enterChildren) : property.NextVisible(enterChildren);

        // intValue truncates a 64-bit field to 32 bits, which WriteInteger would then write back as the
        // truncated value. UInt32 stays on intValue on purpose: a high-bit mask reads as a negative,
        // and WriteInteger accepts that form, so it round-trips.
        private static object ReadInteger(SerializedProperty p)
        {
            switch (p.numericType)
            {
                case SerializedPropertyNumericType.Int64: return p.longValue;
                case SerializedPropertyNumericType.UInt64: return p.ulongValue;
                default: return p.intValue;
            }
        }

        private static object ReadPropertyValue(SerializedProperty p, bool descend)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return ReadInteger(p);
                case SerializedPropertyType.Boolean: return p.boolValue;
                // Reading a double through floatValue loses the precision the field actually holds,
                // so the value handed back is not the value stored.
                case SerializedPropertyType.Float:
                    return p.numericType == SerializedPropertyNumericType.Double
                        ? (object)p.doubleValue
                        : p.floatValue;
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.Color:
                    var c = p.colorValue;
                    return new { r = c.r, g = c.g, b = c.b, a = c.a };
                case SerializedPropertyType.Vector2:
                    var v2 = p.vector2Value; return new { x = v2.x, y = v2.y };
                case SerializedPropertyType.Vector3:
                    var v3 = p.vector3Value; return new { x = v3.x, y = v3.y, z = v3.z };
                case SerializedPropertyType.Vector4:
                    var v4 = p.vector4Value; return new { x = v4.x, y = v4.y, z = v4.z, w = v4.w };
                case SerializedPropertyType.Quaternion:
                    var q = p.quaternionValue; return new { x = q.x, y = q.y, z = q.z, w = q.w };
                case SerializedPropertyType.Rect:
                    var r = p.rectValue; return new { x = r.x, y = r.y, width = r.width, height = r.height };
                case SerializedPropertyType.Bounds:
                    var b = p.boundsValue;
                    return new { center = new { x = b.center.x, y = b.center.y, z = b.center.z },
                                 extents = new { x = b.extents.x, y = b.extents.y, z = b.extents.z } };
                case SerializedPropertyType.RectInt:
                    var ri = p.rectIntValue; return new { x = ri.x, y = ri.y, width = ri.width, height = ri.height };
                case SerializedPropertyType.BoundsInt:
                    var bi = p.boundsIntValue;
                    return new { position = new { x = bi.x, y = bi.y, z = bi.z },
                                 size = new { x = bi.size.x, y = bi.size.y, z = bi.size.z } };
                case SerializedPropertyType.ArraySize: return p.intValue;
                case SerializedPropertyType.Vector2Int:
                    var v2i = p.vector2IntValue; return new { x = v2i.x, y = v2i.y };
                case SerializedPropertyType.Vector3Int:
                    var v3i = p.vector3IntValue; return new { x = v3i.x, y = v3i.y, z = v3i.z };
                case SerializedPropertyType.Enum:
                    // enumValueIndex is an index into the display list, so it only names single-valued
                    // enums; intValue is the underlying value and the only readable form of a [Flags] mask.
                    var enumNames = p.enumDisplayNames;
                    return new
                    {
                        name = p.enumValueIndex >= 0 && p.enumValueIndex < enumNames.Length
                            ? enumNames[p.enumValueIndex]
                            : null,
                        // A uint enum's high-bit member cannot be written by name, so its number has to show.
                        value = p.numericType == SerializedPropertyNumericType.UInt32 ? (long)p.uintValue : p.intValue
                    };
                case SerializedPropertyType.ObjectReference:
                    var o = p.objectReferenceValue;
                    if (o == null)
                        // The id outlives the object, which tells a broken reference from a field never assigned.
                        return ObjectIdCodec.HasSerializedObjectReferenceId(p)
                            ? new { missing = true, type = ExtractPPtrTypeName(p.type) }
                            : null;
                    var assetPath = AssetDatabase.GetAssetPath(o);
                    return new
                    {
                        fileID = ObjectIdCodec.GetSerializableId(o),
                        name = o.name,
                        type = o.GetType().Name,
                        assetPath = string.IsNullOrEmpty(assetPath) ? null : assetPath
                    };
                case SerializedPropertyType.LayerMask:
                    return p.intValue;
                case SerializedPropertyType.AnimationCurve:
                    return "<AnimationCurve>";
                default:
                    if (p.isArray)
                        return $"<Array length={p.arraySize}>";
                    if (!p.hasVisibleChildren)
                        return $"<unreadable {p.propertyType}>";
                    // Under descend the members follow as rows of their own.
                    return descend ? "<nested>" : $"<unreadable {p.propertyType}; descend=true reads inside>";
            }
        }

        // ---------- Writing ----------

        public sealed class FieldResult
        {
            public string Field;
            public bool Success;
            public string Error;
            [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
            public string Warning;
        }

        /// <summary>
        /// Apply a JObject of property→value pairs to a component. Returns a per-field
        /// success report so the caller can surface "set 4 of 5 fields, X failed because Y".
        /// </summary>
        public static List<FieldResult> WriteProperties(UnityEngine.Object component, JObject properties, string undoLabel = null)
        {
            var results = new List<FieldResult>();
            if (component == null || properties == null) return results;

            Undo.RecordObject(component, undoLabel ?? $"Set properties on {component.GetType().Name}");

            var so = new SerializedObject(component);
            so.Update();

            foreach (var prop in properties.Properties())
            {
                var fr = new FieldResult { Field = prop.Name };
                try
                {
                    var serializedProperty = so.FindProperty(prop.Name);
                    if (serializedProperty == null)
                    {
                        // Reflection fallback for non-serialized public properties (e.g. Renderer.material, Time.timeScale-style)
                        var reflected = TryWriteViaReflection(component, prop.Name, prop.Value, out var fieldName, out var reflectionError);
                        // The write bypassed the SerializedObject, whose stale copy the next
                        // ApplyModifiedProperties would otherwise write back over it.
                        so.Update();
                        if (reflected)
                        {
                            fr.Success = true;
                            if (fieldName != null && so.FindProperty(fieldName) == null)
                                fr.Warning = $"'{fieldName}' is not serialized: the value is set in memory only and is lost on reload.";
                        }
                        else
                        {
                            fr.Error = reflectionError ?? $"Property '{prop.Name}' not found.";
                        }
                    }
                    else if (TryWriteSerializedProperty(serializedProperty, prop.Value, out var writeError))
                    {
                        // Committed per field, so the rollback below can throw away a half-written
                        // one without taking the fields that already succeeded with it.
                        so.ApplyModifiedProperties();
                        fr.Success = true;
                    }
                    else
                    {
                        // A failed write is not always a write that did nothing: an array is resized
                        // and filled element by element, so [99,"bad"] over [10,20,30] left [99,20]
                        // behind and still reported failure. Update() re-reads the object, dropping
                        // whatever this field managed to change.
                        so.Update();
                        fr.Error = writeError;
                    }
                }
                catch (Exception ex)
                {
                    // Same reason as the failure branch: a throw mid-write leaves the property part
                    // way through the change it was asked for.
                    so.Update();
                    fr.Error = ex.Message;
                }
                results.Add(fr);
            }

            so.ApplyModifiedProperties();
            if (results.Exists(r => r.Success))
            {
                // The reflection write bypasses the SerializedObject: unrecorded, redo drops an instance's new reference.
                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                EditorUtility.SetDirty(component);
            }
            return results;
        }

        // intValue clamps on an unsigned field, so -1 lands as 0: a bitmask write meant to set every
        // bit silently clears the field instead, and reports success. PhysicsManager's
        // m_LayerCollisionMatrix is uint32, so "everything collides" wrote as "nothing collides".
        // The read side already reinterprets, so -1 and 4294967295 both round-trip from here.
        private static void WriteInteger(SerializedProperty p, JToken value)
        {
            switch (p.numericType)
            {
                // intValue clamps a narrow field and reports nothing. UInt32 also takes a negative, the mask form.
                case SerializedPropertyNumericType.Int8:
                    p.intValue = (int)InRange(value, sbyte.MinValue, sbyte.MaxValue);
                    break;
                case SerializedPropertyNumericType.UInt8:
                    p.intValue = (int)InRange(value, byte.MinValue, byte.MaxValue);
                    break;
                case SerializedPropertyNumericType.Int16:
                    p.intValue = (int)InRange(value, short.MinValue, short.MaxValue);
                    break;
                case SerializedPropertyNumericType.UInt16:
                    p.intValue = (int)InRange(value, ushort.MinValue, ushort.MaxValue);
                    break;
                case SerializedPropertyNumericType.UInt32:
                    p.uintValue = unchecked((uint)InRange(value, int.MinValue, uint.MaxValue));
                    break;
                case SerializedPropertyNumericType.UInt64:
                    p.ulongValue = ToUnsigned64(Whole(value));
                    break;
                case SerializedPropertyNumericType.Int64:
                    p.longValue = Whole(value).ToObject<long>();
                    break;
                default:
                    p.intValue = Whole(value).ToObject<int>();
                    break;
            }
        }

        private static long InRange(JToken value, long min, long max)
        {
            var number = Whole(value).ToObject<long>();
            return number >= min && number <= max
                ? number
                : throw new ArgumentException($"{number} does not fit this field ({min}..{max}).");
        }

        // Anything above long.MaxValue only exists as a ulong, and going through long threw on it -
        // so ulong.MaxValue could be read out of a field and not written back. A mask written as -1
        // still has to mean "every bit", which is what the signed fallback preserves.
        private static ulong ToUnsigned64(JToken value)
        {
            try
            {
                return value.ToObject<ulong>();
            }
            catch (Exception)
            {
                return unchecked((ulong)value.ToObject<long>());
            }
        }

        private static bool TryWriteSerializedProperty(SerializedProperty p, JToken value, out string error)
        {
            error = null;
            try
            {
                switch (p.propertyType)
                {
                    case SerializedPropertyType.Integer:
                        WriteInteger(p, value); return true;
                    case SerializedPropertyType.Boolean:
                        p.boolValue = ToBool(value); return true;
                    case SerializedPropertyType.Float:
                        // A double field is also SerializedPropertyType.Float, and floatValue rounds
                        // it on the way in: 16777217 was stored as 16777216 and reported as written.
                        var infinity = AllowedInfinity(p, value);
                        if (p.numericType == SerializedPropertyNumericType.Double)
                            p.doubleValue = infinity ?? ToFiniteDouble(value);
                        else
                            p.floatValue = (float?)infinity ?? ToFiniteFloat(value);
                        return true;
                    case SerializedPropertyType.String:
                        p.stringValue = value.ToObject<string>() ?? string.Empty; return true;
                    case SerializedPropertyType.LayerMask:
                        p.intValue = ToLayerMask(value); return true;
                    case SerializedPropertyType.Vector2:
                        if (TryParseVector(value, 2, out var v2arr))
                        { p.vector2Value = new Vector2(v2arr[0], v2arr[1]); return true; }
                        break;
                    case SerializedPropertyType.Vector3:
                        if (TryParseVector(value, 3, out var v3arr))
                        { p.vector3Value = new Vector3(v3arr[0], v3arr[1], v3arr[2]); return true; }
                        break;
                    case SerializedPropertyType.Vector4:
                        if (TryParseVector(value, 4, out var v4arr))
                        { p.vector4Value = new Vector4(v4arr[0], v4arr[1], v4arr[2], v4arr[3]); return true; }
                        break;
                    case SerializedPropertyType.Quaternion:
                        if (value is JObject qo) { p.quaternionValue = ToQuaternion(qo); return true; }
                        break;
                    case SerializedPropertyType.Color:
                        if (value is JObject co) { p.colorValue = ToColor(co); return true; }
                        if (ColorText(value) is string colorText)
                        {
                            if (!ValueConverter.TryParseColor(colorText, default, out var parsed, out error)) return false;
                            p.colorValue = parsed;
                            return true;
                        }
                        break;
                    case SerializedPropertyType.Rect:
                        if (value is JObject ro) { p.rectValue = ToRect(ro); return true; }
                        break;
                    case SerializedPropertyType.RectInt:
                        if (value is JObject rio)
                        {
                            p.rectIntValue = new RectInt(ToWholeInt(Member(rio, "x")), ToWholeInt(Member(rio, "y")),
                                ToWholeInt(Member(rio, "width")), ToWholeInt(Member(rio, "height")));
                            return true;
                        }
                        break;
                    case SerializedPropertyType.Bounds:
                        if (value is JObject bo)
                        {
                            p.boundsValue = new Bounds { center = MemberVector(bo, "center"), extents = MemberVector(bo, "extents") };
                            return true;
                        }
                        break;
                    case SerializedPropertyType.BoundsInt:
                        if (value is JObject bio)
                        {
                            p.boundsIntValue = new BoundsInt(MemberVectorInt(bio, "position"), MemberVectorInt(bio, "size"));
                            return true;
                        }
                        break;
                    case SerializedPropertyType.Vector2Int:
                        if (TryParseVector(value, 2, ToWholeInt, out var v2int))
                        { p.vector2IntValue = new Vector2Int(v2int[0], v2int[1]); return true; }
                        break;
                    case SerializedPropertyType.Vector3Int:
                        if (TryParseVector(value, 3, ToWholeInt, out var v3int))
                        { p.vector3IntValue = new Vector3Int(v3int[0], v3int[1], v3int[2]); return true; }
                        break;
                    case SerializedPropertyType.Enum:
                        // The read side answers {name, value}; handing that straight back was refused
                        // as "Could not parse value for Enum: Object", so reading a component and
                        // writing it back could not round-trip. The underlying value wins over the
                        // display name, which only names single-valued enums.
                        if (value is JObject enumObject)
                            value = enumObject["value"] ?? enumObject["name"] ?? value;

                        if (value.Type == JTokenType.Integer)
                        {
                            // A number is the enum's underlying value (a [Flags] mask included), not a
                            // position in the display list.
                            WriteInteger(p, value);
                            return true;
                        }
                        if (value.Type == JTokenType.String)
                        {
                            var name = value.ToObject<string>();
                            for (int i = 0; i < p.enumDisplayNames.Length; i++)
                            {
                                if (string.Equals(p.enumDisplayNames[i], name, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(p.enumNames[i], name, StringComparison.OrdinalIgnoreCase))
                                {
                                    p.enumValueIndex = i;
                                    // Unity stores 0 for a uint enum's high-bit member and says nothing.
                                    if (p.numericType != SerializedPropertyNumericType.UInt32 || p.enumValueIndex == i || p.uintValue != 0)
                                        return true;
                                    error = $"Unity cannot set '{name}' by name on this enum: pass its number.";
                                    return false;
                                }
                            }
                            error = $"Enum value '{name}' not found in {string.Join(", ", p.enumDisplayNames)}";
                            return false;
                        }
                        break;
                    case SerializedPropertyType.ObjectReference:
                        return TryWriteObjectReference(p, value, out error);
                    case SerializedPropertyType.ArraySize:
                        p.arraySize = (int)InRange(value, 0, int.MaxValue); return true;
                    default:
                        if (p.isArray && value is JArray arr)
                            return TryWriteArray(p, arr, out error);
                        if (p.propertyType == SerializedPropertyType.Generic)
                        {
                            if (!p.isArray && value is JObject members)
                                return TryWriteMembers(p, members, out error);
                            error = p.isArray ? "Expected a JSON array."
                                : p.type == "MinMaxCurve" ? "'MinMaxCurve' takes a JSON object; a constant is {\"minMaxState\":0,\"scalar\":2}."
                                : $"'{p.type}' takes a JSON object of its fields.";
                            return false;
                        }
                        error = $"Unsupported property type {p.propertyType}";
                        return false;
                }
                error = $"Could not parse value for {p.propertyType}: {value.Type}; expected {Expected(p.propertyType)}.";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool TryWriteObjectReference(SerializedProperty p, JToken value, out string error)
        {
            error = null;
            if (value.Type == JTokenType.Null)
            {
                p.objectReferenceValue = null;
                return true;
            }

            string instanceId = null;
            string assetPath = null;
            string subAsset = null;

            if (value.Type == JTokenType.Integer)
            {
                instanceId = value.ToString();
            }
            else if (value is JObject obj)
            {
                if (obj.TryGetValue("missing", out _))
                {
                    error = "This is a missing reference as it was read: pass an existing object, or null to clear it.";
                    return false;
                }
                if (obj.TryGetValue("fileID", out var fid)) instanceId = fid.ToString();
                else if (obj.TryGetValue("instanceId", out var iid)) instanceId = iid.ToString();
                if (obj.TryGetValue("assetPath", out var ap)) assetPath = ap.ToObject<string>();
                if (obj.TryGetValue("subAsset", out var sub)) subAsset = sub.ToObject<string>();
            }
            else if (value.Type == JTokenType.String)
            {
                assetPath = value.ToObject<string>();
            }

            // p.type looks like "PPtr<$Rigidbody>".
            var wanted = ExtractPPtrTypeName(p.type);
            UnityEngine.Object resolved = null;
            if (!string.IsNullOrWhiteSpace(instanceId))
                resolved = ObjectIdCodec.ToObject(instanceId);
            if (resolved == null && !string.IsNullOrEmpty(assetPath))
            {
                if (string.IsNullOrEmpty(subAsset))
                    resolved = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(assetPath);
                else if (!TryPickSubAsset(assetPath, subAsset, a => string.IsNullOrEmpty(wanted) || IsA(a.GetType(), wanted), false, out resolved, out error))
                    return false;
            }

            if (resolved == null)
            {
                error = !string.IsNullOrWhiteSpace(instanceId)
                    ? $"No object with instanceId={instanceId}"
                    : $"Could not load asset at '{assetPath}'. A string is read as an asset path; " +
                      "for a scene object pass {\"fileID\": instanceId}.";
                return false;
            }

            // Editor drag-drop auto-extracts a component when a GameObject is dropped on a
            // component-typed field.
            if (resolved is GameObject droppedGo)
            {
                if (!string.IsNullOrEmpty(wanted) && wanted != "GameObject")
                {
                    var comp = droppedGo.GetComponent(wanted);
                    if (comp != null)
                        resolved = comp;
                    else if (!string.IsNullOrEmpty(assetPath) && !IsA(typeof(GameObject), wanted))
                    {
                        // A model file's main asset is a GameObject: its mesh, clip or avatar sits under it.
                        // Components are left out, or a child's would be taken for the field.
                        if (!TryPickSubAsset(assetPath, subAsset,
                                a => !(a is Component) && !(a is GameObject) && IsA(a.GetType(), wanted), true, out var part, out error))
                            return false;
                        resolved = part ?? resolved;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(assetPath) && !string.IsNullOrEmpty(wanted) && !IsA(resolved.GetType(), wanted))
            {
                // A .png's main asset is its Texture2D; a Sprite field takes the Sprite under it.
                if (!TryPickSubAsset(assetPath, subAsset, a => IsA(a.GetType(), wanted), true, out var picked, out error))
                    return false;
                resolved = picked ?? resolved;
            }

            // Unity writes a reference of the wrong type as null without a word.
            p.objectReferenceValue = resolved;
            if (p.objectReferenceValue == null)
            {
                error = $"'{resolved.name}' is a {resolved.GetType().Name}; the field takes a {wanted}.";
                return false;
            }
            return true;
        }

        private static bool IsA(Type type, string name)
        {
            for (; type != null; type = type.BaseType)
                if (type.Name == name) return true;
            return false;
        }

        // A sliced sprite sheet holds many Sprites under one path (a model many meshes); taking the first wrote an arbitrary
        // frame and reported success. picked stays null when nothing matches and no name was asked for.
        internal static bool TryPickSubAsset(string assetPath, string subAsset, Func<UnityEngine.Object, bool> matches,
            bool refuseAmbiguous, out UnityEngine.Object picked, out string error)
        {
            picked = null;
            error = null;
            // "__preview__" clips are the importer's own copies, which would make every one-clip model ambiguous.
            var candidates = AssetDatabase.LoadAllAssetsAtPath(assetPath)
                .Where(a => a != null && !a.name.StartsWith("__preview__", StringComparison.Ordinal) && matches(a)).ToArray();
            var names = string.Join(", ", candidates.Select(a => a.name).Take(30));

            if (!string.IsNullOrEmpty(subAsset))
            {
                picked = candidates.FirstOrDefault(a => a.name == subAsset);
                if (picked == null)
                    error = $"'{assetPath}' has no matching sub-asset named '{subAsset}'. Available: {names}.";
                return picked != null;
            }

            if (refuseAmbiguous && candidates.Length > 1)
            {
                error = $"'{assetPath}' holds {candidates.Length} matching sub-assets ({names}); " +
                        "name one with {\"assetPath\": \"...\", \"subAsset\": \"<name>\"}.";
                return false;
            }

            picked = candidates.FirstOrDefault();
            return true;
        }

        internal static string ExtractPPtrTypeName(string propType)
        {
            if (string.IsNullOrEmpty(propType)) return null;
            int lt = propType.IndexOf('<');
            int gt = propType.IndexOf('>');
            if (lt < 0 || gt <= lt) return null;

            // Unity marks a component/GameObject PPtr's inner type with a leading $
            // ("PPtr<$Rigidbody>") but not an asset PPtr's ("PPtr<Sprite>"); strip it when present
            // instead of requiring it, or every asset-typed field below fell through as unrecognized.
            var inner = propType.Substring(lt + 1, gt - lt - 1);
            return inner.Length > 0 && inner[0] == '$' ? inner.Substring(1) : inner;
        }

        private static bool TryWriteArray(SerializedProperty arrayProp, JArray array, out string error)
        {
            error = null;
            arrayProp.arraySize = array.Count;
            for (int i = 0; i < array.Count; i++)
            {
                var element = arrayProp.GetArrayElementAtIndex(i);
                if (!TryWriteSerializedProperty(element, array[i], out var elemErr))
                {
                    error = $"element[{i}]: {elemErr}";
                    return false;
                }
            }
            return true;
        }

        private static int ToLayerMask(JToken value)
        {
            if (value.Type != JTokenType.Array &&
                (value.Type != JTokenType.String || ValueConverter.TryParseInt(value.ToString(), out _)))
                return Whole(value).ToObject<int>();

            var mask = 0;
            foreach (var name in value is JArray names ? names : new JArray(value))
            {
                var text = name.ToString();
                // NameToLayer("") answers the first unnamed layer.
                var layer = string.IsNullOrWhiteSpace(text) ? -1 : LayerMask.NameToLayer(text);
                if (layer < 0)
                    throw new ArgumentException(
                        $"No layer named '{name}'. Layers: {string.Join(", ", UnityEditorInternal.InternalEditorUtility.layers)}.");
                mask |= 1 << layer;
            }
            return mask;
        }

        private static bool TryWriteMembers(SerializedProperty p, JObject members, out string error)
        {
            foreach (var member in members.Properties())
            {
                var child = p.FindPropertyRelative(member.Name);
                if (child == null)
                {
                    error = $"'{p.type}' has no field '{member.Name}'. Fields: {string.Join(", ", ChildNames(p))}.";
                    return false;
                }
                if (!TryWriteSerializedProperty(child, member.Value, out var memberError))
                {
                    error = $"{member.Name}: {memberError}";
                    return false;
                }
            }
            error = null;
            return true;
        }

        private static IEnumerable<string> ChildNames(SerializedProperty p)
        {
            var child = p.Copy();
            var end = p.GetEndProperty();
            for (var enter = true; child.Next(enter) && !SerializedProperty.EqualContents(child, end); enter = false)
                yield return child.name;
        }

        private static Vector3 MemberVector(JObject obj, string key) =>
            obj.TryGetValue(key, out var member) && TryParseVector(member, 3, out var v)
                ? new Vector3(v[0], v[1], v[2])
                : throw new ArgumentException($"'{key}' must be {Expected(SerializedPropertyType.Vector3)}.");

        private static Vector3Int MemberVectorInt(JObject obj, string key) =>
            obj.TryGetValue(key, out var member) && TryParseVector(member, 3, ToWholeInt, out var v)
                ? new Vector3Int(v[0], v[1], v[2])
                : throw new ArgumentException($"'{key}' must be {Expected(SerializedPropertyType.Vector3Int)}.");

        private static bool TryParseVector(JToken value, int dims, out float[] components) =>
            TryParseVector(value, dims, ToFiniteFloat, out components);

        private static bool TryParseVector<T>(JToken value, int dims, Func<JToken, T> read, out T[] components)
        {
            components = null;
            if (value.Type == JTokenType.String)
                value = new JArray(ValueConverter.VectorText(value.ToString()).Split(','));
            // Extra members were dropped and the write still reported success.
            if (value is JArray arr && arr.Count == dims)
            {
                components = new T[dims];
                for (int i = 0; i < dims; i++)
                    components[i] = read(arr[i]);
                return true;
            }
            if (value is JObject obj && obj.Count == dims)
            {
                components = new T[dims];
                string[] keys = { "x", "y", "z", "w" };
                for (int i = 0; i < dims; i++)
                {
                    if (!obj.ContainsKey(keys[i]))
                        return false;
                    components[i] = read(obj[keys[i]]);
                }
                return true;
            }
            return false;
        }

        // Null for blank text too: TryParseColor answers its fallback for that, which would be written.
        private static string ColorText(JToken value)
        {
            var text = value is JArray ? value.ToString(Newtonsoft.Json.Formatting.None).Trim('[', ']')
                : value.Type == JTokenType.String ? value.ToString() : null;
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static string Expected(SerializedPropertyType type)
        {
            switch (type)
            {
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector2Int: return "{x,y} or [x,y]";
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector3Int: return "{x,y,z} or [x,y,z]";
                case SerializedPropertyType.Vector4: return "{x,y,z,w} or [x,y,z,w]";
                case SerializedPropertyType.Quaternion: return "{x,y,z} Euler angles or {x,y,z,w}";
                case SerializedPropertyType.Color: return "{r,g,b,a}, [r,g,b,a], '#RRGGBB' or a color name";
                case SerializedPropertyType.Rect:
                case SerializedPropertyType.RectInt: return "{x,y,width,height}";
                case SerializedPropertyType.Bounds: return "{center,extents}";
                case SerializedPropertyType.BoundsInt: return "{position,size}";
                case SerializedPropertyType.Enum: return "a name or a number";
                default: return "another JSON type";
            }
        }

        // ToObject<int> rounds 1.7 to 2 and ToObject<bool> takes any non-zero number: a value nobody sent
        // was stored and reported as written.
        private static JToken Whole(JToken token) =>
            token.Type == JTokenType.Float && token.Value<double>() % 1 != 0
                ? throw new ArgumentException($"'{token}' is not a whole number.")
                : token;

        // Through double, which holds every int; a float rounds past 2^24.
        private static int ToWholeInt(JToken token)
        {
            var number = token.ToObject<double>();
            return number % 1 == 0
                ? checked((int)number)
                : throw new ArgumentException($"'{token}' is not a whole number.");
        }

        private static bool ToBool(JToken token) =>
            token.Type == JTokenType.Float ||
            token.Type == JTokenType.Integer && token.ToString() != "0" && token.ToString() != "1"
                ? throw new ArgumentException($"'{token}' is not a boolean: pass true or false.")
                : token.ToObject<bool>();

        // NaN and Infinity arrive as JSON literals or as the strings "NaN"/"Infinity", and ToObject<float>
        // takes all of them. Unity stores them without complaint and a transform or light is then
        // poisoned, so every float/double read in the write paths goes through here.
        private static float ToFiniteFloat(JToken token)
        {
            var value = token.ToObject<float>();
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw NonFinite(token);
            return value;
        }

        private static double ToFiniteDouble(JToken token)
        {
            var value = token.ToObject<double>();
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw NonFinite(token);
            return value;
        }

        // A missing or misspelt member was written as 0, so {"a":0.5} turned a white color black.
        private static float FiniteMember(JObject obj, string key) => ToFiniteFloat(Member(obj, key));

        private static JToken Member(JObject obj, string key) =>
            obj.TryGetValue(key, out var member)
                ? member
                : throw new ArgumentException($"'{key}' is missing; pass every member (only a color's 'a' may be left out). Keys are lower case.");

        private static Color ToColor(JObject o) =>
            new Color(FiniteMember(o, "r"), FiniteMember(o, "g"), FiniteMember(o, "b"), o.ContainsKey("a") ? FiniteMember(o, "a") : 1f);

        // Without w the three members are Euler angles.
        private static Quaternion ToQuaternion(JObject o) => o.ContainsKey("w")
            ? new Quaternion(FiniteMember(o, "x"), FiniteMember(o, "y"), FiniteMember(o, "z"), FiniteMember(o, "w"))
            : Quaternion.Euler(FiniteMember(o, "x"), FiniteMember(o, "y"), FiniteMember(o, "z"));

        private static Rect ToRect(JObject o) =>
            new Rect(FiniteMember(o, "x"), FiniteMember(o, "y"), FiniteMember(o, "width"), FiniteMember(o, "height"));

        // Joints start with an infinite break force; any other field only takes back the infinity it holds.
        private static double? AllowedInfinity(SerializedProperty p, JToken value)
        {
            var text = value.ToString();
            if (text != "Infinity" && text != "-Infinity") return null;
            var infinity = text == "Infinity" ? double.PositiveInfinity : double.NegativeInfinity;
            return p.doubleValue == infinity || infinity > 0 && (p.name == "m_BreakForce" || p.name == "m_BreakTorque")
                ? infinity
                : (double?)null;
        }

        private static ArgumentException NonFinite(JToken token) =>
            new ArgumentException($"'{token}' is not a finite number: NaN, Infinity and values beyond the field's range are refused.");

        // ---------- Reflection fallback ----------

        private static bool TryWriteViaReflection(UnityEngine.Object component, string name, JToken value,
            out string fieldName, out string error)
        {
            error = null;
            fieldName = null;
            var type = component.GetType();
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop != null && prop.CanWrite)
            {
                try
                {
                    var converted = ConvertJTokenToType(value, prop.PropertyType);
                    prop.SetValue(component, converted);
                    if (component is Transform transform && prop.Name == "parent" && transform.parent != converted as Transform)
                    {
                        error = "Unity refused the change and left the hierarchy as it was (for example a non-root object of a prefab instance cannot change parent); use set_parent.";
                        return false;
                    }
                    return true;
                }
                catch (Exception ex) { error = ex.Message; return false; }
            }

            var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (field != null)
            {
                try
                {
                    var converted = ConvertJTokenToType(value, field.FieldType);
                    field.SetValue(component, converted);
                    fieldName = field.Name;
                    return true;
                }
                catch (Exception ex) { error = ex.Message; return false; }
            }
            return false;
        }

        private static object ConvertJTokenToType(JToken token, Type targetType)
        {
            if (targetType == typeof(string)) return token.ToObject<string>();
            if (targetType == typeof(int)) return Whole(token).ToObject<int>();
            if (targetType == typeof(long)) return Whole(token).ToObject<long>();
            if (targetType == typeof(float)) return ToFiniteFloat(token);
            if (targetType == typeof(double)) return ToFiniteDouble(token);
            if (targetType == typeof(bool)) return ToBool(token);
            if (targetType.IsEnum) return Enum.Parse(targetType, token.ToObject<string>(), ignoreCase: true);
            // Refused here: ToObject below would zero a missing member and drop an extra one.
            if (targetType == typeof(Vector2))
                return TryParseVector(token, 2, out var v2) ? new Vector2(v2[0], v2[1])
                    : throw new ArgumentException($"Expected {Expected(SerializedPropertyType.Vector2)}.");
            if (targetType == typeof(Vector3))
                return TryParseVector(token, 3, out var v3) ? new Vector3(v3[0], v3[1], v3[2])
                    : throw new ArgumentException($"Expected {Expected(SerializedPropertyType.Vector3)}.");
            if (targetType == typeof(Vector4))
                return TryParseVector(token, 4, out var v4) ? new Vector4(v4[0], v4[1], v4[2], v4[3])
                    : throw new ArgumentException($"Expected {Expected(SerializedPropertyType.Vector4)}.");
            if (typeof(UnityEngine.Object).IsAssignableFrom(targetType))
            {
                string id = null;
                if (token.Type == JTokenType.Integer) id = token.ToString();
                else if (token is JObject jo && jo.TryGetValue("fileID", out var f)) id = f.ToString();
                if (!string.IsNullOrWhiteSpace(id)) return ObjectIdCodec.ToObject(id);
                var path = token.Type == JTokenType.String ? token.ToObject<string>() : (token as JObject)?["assetPath"]?.ToObject<string>();
                if (!string.IsNullOrEmpty(path))
                {
                    // Same reasoning as the SerializedProperty path above: a .png's main asset is its
                    // Texture2D, so a Sprite-typed field needs the sub-asset search, not a typed load.
                    var subAsset = (token as JObject)?["subAsset"]?.ToObject<string>();
                    UnityEngine.Object loaded;
                    var main = AssetDatabase.LoadMainAssetAtPath(path);
                    if (!string.IsNullOrEmpty(subAsset) ||
                        !typeof(Component).IsAssignableFrom(targetType) && main != null && !targetType.IsInstanceOfType(main))
                    {
                        if (!TryPickSubAsset(path, subAsset, a => targetType.IsInstanceOfType(a), true, out loaded, out var pickError))
                            throw new ArgumentException(pickError);
                    }
                    else
                    {
                        loaded = AssetDatabase.LoadAssetAtPath(path, targetType)
                            ?? AssetDatabase.LoadAllAssetsAtPath(path).FirstOrDefault(a => a != null && targetType.IsInstanceOfType(a));
                    }
                    return loaded ?? throw new ArgumentException($"No {targetType.Name} at '{path}'. A string is read as an asset path; " +
                        "for a scene object pass {\"fileID\": instanceId}.");
                }
            }
            if ((targetType == typeof(Color) || targetType == typeof(Color32)) && ColorText(token) is string colorText)
            {
                if (!ValueConverter.TryParseColor(colorText, default, out var color, out var colorError))
                    throw new ArgumentException(colorError);
                return targetType == typeof(Color32) ? (object)(Color32)color : color;
            }
            if (token is JObject members)
            {
                if (targetType == typeof(Color)) return ToColor(members);
                if (targetType == typeof(Quaternion)) return ToQuaternion(members);
                if (targetType == typeof(Rect)) return ToRect(members);
            }
            return token.To(targetType);
        }
    }
}
