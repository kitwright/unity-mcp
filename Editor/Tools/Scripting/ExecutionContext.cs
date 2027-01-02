// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;
using UnityObject = UnityEngine.Object;

namespace KitWright.Editor.Tools.Scripting
{
    public sealed class ExecutionContext
    {
        public sealed class LogEntry
        {
            public string Level;
            public string Message;
        }

        private readonly List<LogEntry> _logs = new List<LogEntry>();
        private readonly List<object> _created = new List<object>();
        private readonly List<object> _modified = new List<object>();
        private readonly List<object> _destroyed = new List<object>();

        public IReadOnlyList<LogEntry> Logs => _logs;
        public IReadOnlyList<object> CreatedInstanceIds => _created;
        public IReadOnlyList<object> ModifiedInstanceIds => _modified;
        public IReadOnlyList<object> DestroyedInstanceIds => _destroyed;

        public object ReturnValue { get; set; }

        public void RegisterObjectCreation(UnityObject obj)
        {
            if (obj == null) return;
            Undo.RegisterCreatedObjectUndo(obj, "execute_code: create");
            _created.Add(ObjectIdCodec.GetSerializableId(obj));
        }

        public void RegisterObjectModification(UnityObject obj)
        {
            if (obj == null) return;
            Undo.RecordObject(obj, "execute_code: modify");
            EditorUtility.SetDirty(obj);
            _modified.Add(ObjectIdCodec.GetSerializableId(obj));
        }

        public void DestroyObject(UnityObject obj)
        {
            if (obj == null) return;
            _destroyed.Add(ObjectIdCodec.GetSerializableId(obj));
            Undo.DestroyObjectImmediate(obj);
        }

        public void Log(string format, params object[] args)
            => _logs.Add(new LogEntry { Level = "info", Message = Format(format, args) });

        public void LogWarning(string format, params object[] args)
            => _logs.Add(new LogEntry { Level = "warning", Message = Format(format, args) });

        public void LogError(string format, params object[] args)
            => _logs.Add(new LogEntry { Level = "error", Message = Format(format, args) });

        private static string Format(string format, object[] args)
        {
            if (args == null || args.Length == 0) return format ?? string.Empty;
            try { return string.Format(format ?? string.Empty, args); }
            catch { return (format ?? string.Empty) + " " + string.Join(", ", args); }
        }
    }
}
