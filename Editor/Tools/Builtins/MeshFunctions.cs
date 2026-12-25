// Copyright (C) KitWright. Licensed under MIT.
using System.Collections.Generic;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using KitWright.Editor.Tools.Helpers;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace KitWright.Editor.Tools.Builtins
{
    [ToolProvider("Rendering")]
    internal static class MeshFunctions
    {
        [Description("Inspect a Mesh. Resolves the mesh from EITHER an asset path (e.g. 'Assets/Models/foo.fbx' — " +
                     "for a model/fbx every embedded Mesh sub-asset is reported; a bare .mesh/.asset reports that one) " +
                     "OR a scene GameObject identifier (instance id, name, or path — reads MeshFilter.sharedMesh, " +
                     "falling back to SkinnedMeshRenderer.sharedMesh). Reports per mesh: name, vertexCount, triangleCount, " +
                     "subMeshCount, bounds, populated UV channels, hasNormals/Tangents/Colors, isReadable, blendShapeCount.")]
        [ReadOnlyTool]
        public static object GetMeshInfo(
            [ToolParam("Asset path to a mesh/model, or a scene GameObject identifier (instance id, name, or path)")] string target)
        {
            if (string.IsNullOrEmpty(target))
                return Response.Error("MESH_NOT_FOUND",
                    new { target, hint = "Provide an asset path (e.g. 'Assets/Models/foo.fbx') or a scene GameObject identifier." });

            var meshes = new List<Mesh>();
            string resolvedVia = null;

            // 1) Try to resolve as an asset first. LoadAllAssetsAtPath surfaces every embedded Mesh
            //    sub-asset of a model/fbx; for a bare .mesh/.asset it returns that single mesh.
            //    On a non-asset string it simply returns an empty array, so this is safe to always try.
            var atPath = AssetDatabase.LoadAllAssetsAtPath(target);
            if (atPath != null)
            {
                foreach (var obj in atPath)
                {
                    if (obj is Mesh m && m != null)
                        meshes.Add(m);
                }
            }
            if (meshes.Count == 0)
            {
                var single = AssetDatabase.LoadAssetAtPath<Mesh>(target);
                if (single != null)
                    meshes.Add(single);
            }
            if (meshes.Count > 0)
                resolvedVia = "asset";

            // 2) Otherwise a prefab asset or scene GameObject: its own mesh, else the meshes of its children.
            var childPaths = new Dictionary<Mesh, string>();
            if (meshes.Count == 0)
            {
                var go = AssetDatabase.LoadAssetAtPath<GameObject>(target);
                if (go == null) go = ObjectsHelper.FindTarget(target);
                if (go != null)
                {
                    var mf = go.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null)
                    {
                        meshes.Add(mf.sharedMesh);
                        resolvedVia = "gameObject:MeshFilter";
                    }
                    else
                    {
                        var smr = go.GetComponent<SkinnedMeshRenderer>();
                        if (smr != null && smr.sharedMesh != null)
                        {
                            meshes.Add(smr.sharedMesh);
                            resolvedVia = "gameObject:SkinnedMeshRenderer";
                        }
                    }

                    if (meshes.Count == 0)
                    {
                        foreach (var child in go.GetComponentsInChildren<Transform>(true))
                        {
                            var mesh = child.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh
                                : child.TryGetComponent<SkinnedMeshRenderer>(out var skinned) ? skinned.sharedMesh : null;
                            if (mesh == null || childPaths.ContainsKey(mesh)) continue;
                            childPaths[mesh] = ObjectsHelper.GetGameObjectPath(child.gameObject);
                            meshes.Add(mesh);
                        }
                        if (meshes.Count > 0)
                            resolvedVia = "gameObject:children";
                    }
                }
            }

            if (meshes.Count == 0)
                return Response.Error("MESH_NOT_FOUND", new
                {
                    target,
                    hint = "No mesh at that asset path (or its sub-assets), and no prefab or scene GameObject with a " +
                           "MeshFilter.sharedMesh / SkinnedMeshRenderer.sharedMesh (on it or its children) matched. Check the path/name."
                });

            var described = new List<object>();
            foreach (var mesh in meshes)
            {
                if (described.Count == MaxDescribedMeshes) break;
                described.Add(Describe(mesh, childPaths.TryGetValue(mesh, out var childPath) ? childPath : null));
            }

            return Response.Success(
                $"Resolved {meshes.Count} mesh(es) from '{target}' (via {resolvedVia}).",
                new { target, resolvedVia, meshCount = meshes.Count, meshes = described });
        }

        // -------- Helpers --------

        private const int MaxDescribedMeshes = 50;

        private static object Describe(Mesh mesh, string childPath)
        {
            // Count indices per submesh instead of reading mesh.triangles. The latter allocates a
            // full index-array copy and throws for non-readable meshes, which is costly for the
            // very large production meshes this diagnostic is meant to inspect.
            long triangleCount = 0;
            string triangleNote = null;
            for (var subMesh = 0; subMesh < mesh.subMeshCount; subMesh++)
            {
                if (mesh.GetTopology(subMesh) == MeshTopology.Triangles)
                    triangleCount += (long)mesh.GetIndexCount(subMesh) / 3L;
                else
                    triangleNote = "triangleCount excludes non-triangle submeshes.";
            }

            // HasVertexAttribute reads the vertex layout and works even when the mesh is not readable,
            // so it is preferred over inspecting uv/uv2/uv3/uv4 array lengths (which require readable).
            var uvChannels = new Dictionary<string, bool>
            {
                { "uv0", mesh.HasVertexAttribute(VertexAttribute.TexCoord0) },
                { "uv1", mesh.HasVertexAttribute(VertexAttribute.TexCoord1) },
                { "uv2", mesh.HasVertexAttribute(VertexAttribute.TexCoord2) },
                { "uv3", mesh.HasVertexAttribute(VertexAttribute.TexCoord3) },
            };
            var populatedUVChannels = new List<string>();
            foreach (var kv in uvChannels)
            {
                if (kv.Value)
                    populatedUVChannels.Add(kv.Key);
            }

            var b = mesh.bounds;

            return new
            {
                name = mesh.name,
                childPath,
                instanceId = ObjectIdCodec.GetSerializableId(mesh),
                vertexCount = mesh.vertexCount,
                triangleCount,
                triangleNote,
                subMeshCount = mesh.subMeshCount,
                bounds = new
                {
                    center = new { x = b.center.x, y = b.center.y, z = b.center.z },
                    size = new { x = b.size.x, y = b.size.y, z = b.size.z }
                },
                uvChannels,
                populatedUVChannels,
                hasNormals = mesh.HasVertexAttribute(VertexAttribute.Normal),
                hasTangents = mesh.HasVertexAttribute(VertexAttribute.Tangent),
                hasColors = mesh.HasVertexAttribute(VertexAttribute.Color),
                isReadable = mesh.isReadable,
                blendShapeCount = mesh.blendShapeCount
            };
        }
    }
}
