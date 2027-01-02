// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KitWright.Editor.Tools.Helpers
{
    public static class GameObjectSerializer
    {
        public static object Describe(GameObject go, bool includeComponents = true, bool includeChildren = false)
        {
            if (go == null) return null;
            return new
            {
                instanceId = ObjectIdCodec.GetSerializableId(go),
                name = go.name,
                path = ObjectsHelper.GetGameObjectPath(go),
                activeSelf = go.activeSelf,
                activeInHierarchy = go.activeInHierarchy,
                tag = go.tag,
                layer = LayerMask.LayerToName(go.layer),
                isStatic = go.isStatic,
                scene = go.scene.IsValid() ? go.scene.name : null,
                transform = new
                {
                    position = ToObj(go.transform.position),
                    localPosition = ToObj(go.transform.localPosition),
                    eulerAngles = ToObj(go.transform.eulerAngles),
                    localScale = ToObj(go.transform.localScale)
                },
                components = includeComponents ? DescribeComponents(go) : null,
                childCount = go.transform.childCount,
                children = includeChildren ? DescribeChildren(go) : null
            };
        }

        public static object DescribeCreated(GameObject go, bool includeComponents = false)
        {
            if (go == null) return null;
            return new
            {
                instanceId = ObjectIdCodec.GetSerializableId(go),
                name = go.name,
                path = ObjectsHelper.GetGameObjectPath(go),
                components = includeComponents ? DescribeComponents(go, brief: true) : null
            };
        }

        public static List<object> DescribeMany(IEnumerable<GameObject> gos)
        {
            var list = new List<object>();
            foreach (var go in gos)
            {
                if (go == null)
                    continue;

                var t = go.transform;
                var row = new Dictionary<string, object>
                {
                    ["instanceId"] = ObjectIdCodec.GetSerializableId(go),
                    ["name"] = go.name,
                    ["path"] = ObjectsHelper.GetGameObjectPath(go),
                    ["position"] = ToObj(t.position)
                };
                if (!go.activeSelf) row["activeSelf"] = false;
                if (!go.activeInHierarchy) row["activeInHierarchy"] = false;
                if (!go.CompareTag("Untagged")) row["tag"] = go.tag;
                if (go.layer != 0) row["layer"] = LayerMask.LayerToName(go.layer);
                if (go.isStatic) row["isStatic"] = true;
                if (go.scene != SceneManager.GetActiveScene()) row["scene"] = go.scene.IsValid() ? go.scene.name : null;
                if (t.localPosition != t.position) row["localPosition"] = ToObj(t.localPosition);
                if (t.eulerAngles != Vector3.zero) row["eulerAngles"] = ToObj(t.eulerAngles);
                if (t.localScale != Vector3.one) row["localScale"] = ToObj(t.localScale);
                if (t.childCount > 0) row["childCount"] = t.childCount;
                list.Add(row);
            }
            return list;
        }

        private static List<object> DescribeComponents(GameObject go, bool brief = false)
        {
            var list = new List<object>();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null)
                {
                    list.Add(new { type = "<missing>", instanceId = 0 });
                    continue;
                }
                var id = ObjectIdCodec.GetSerializableId(c);
                list.Add(brief
                    ? (object)new { instanceId = id, type = c.GetType().Name }
                    : new { instanceId = id, type = c.GetType().Name, fullType = c.GetType().FullName });
            }
            return list;
        }

        private static List<object> DescribeChildren(GameObject go)
        {
            var list = new List<object>();
            for (int i = 0; i < go.transform.childCount; i++)
            {
                var child = go.transform.GetChild(i).gameObject;
                list.Add(new
                {
                    instanceId = ObjectIdCodec.GetSerializableId(child),
                    name = child.name,
                    activeSelf = child.activeSelf,
                    childCount = child.transform.childCount
                });
            }
            return list;
        }

        private static object ToObj(Vector3 v) => new { x = v.x, y = v.y, z = v.z };
    }
}
