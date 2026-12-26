using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Removes triangles that can never cover a pixel, in any pose or blend shape state: two corners share a vertex index, or use vertices identical
    // in every vertex shader input (position, normal, tangent, colour, every UV, bone weights, every blend shape frame delta), so they land on the
    // same point whatever the deformation.
    // Triangles only flat in the bind pose stay. Vertices are never touched: numbering stays. Every material (animation swaps included) must have no
    // tessellation or geometry stage (could turn a flat triangle visible) and must not read SV_PrimitiveID (removal renumbers).
    internal sealed class DegenerateTriangleRemover : Pass
    {
        internal sealed class Result { public int Meshes, Triangles; }

        internal Action<Edit, Result> Tell = (edit, done) => edit.Say("Removed " + OptimizationLog.Plural(done.Triangles, "triangle") + " that can never cover a pixel from " +
            OptimizationLog.Plural(done.Meshes, "mesh", "meshes") + ".");

        internal override void Run(Edit edit)
        {
            var done = new Result();
            foreach (var users in edit.Meshes(Tie.MeshSwap | Tie.PropertyBlock))
            {
                var mesh = users.Key;
                var keep = Survivors(mesh);
                int removed = Enumerable.Range(0, mesh.subMeshCount).Sum(s => keep[s] == null ? 0 : (int)(mesh.GetIndexCount(s) - keep[s].Length) / 3);
                if (removed == 0) continue;
                // The shader proofs compile variants: run them only for meshes with a triangle to remove.
                if (users.Any(r => edit.Avatar.ShownMaterials(r).Any(m => !TriangleCountInvisible(m)) || SkinnedMeshMerger.ReadsVertexId(r, edit.Avatar))) continue;
                edit.Draw(users, MeshCopy.Edited(mesh, copy =>
                {
                    for (int s = 0; s < mesh.subMeshCount; s++)
                        if (keep[s] != null) copy.SetIndices(keep[s], MeshTopology.Triangles, s, false, (int)mesh.GetBaseVertex(s));
                }));
                done.Meshes++;
                done.Triangles += removed;
            }
            if (done.Meshes > 0) Tell(edit, done);
        }

        // Per submesh the indices (relative to its base vertex) without never-visible triangles; null when not triangles. Blend shape frames are read
        // one at a time and compared only for vertex pairs identical in all else: memory stays one frame.
        internal static int[][] Survivors(Mesh mesh)
        {
            int submeshes = mesh.subMeshCount;
            var indices = new int[submeshes][];
            var flat = new bool[submeshes][];
            Vertices identical = null;
            // Corner pairs identical in everything but blend shapes: the triangle is flat if any of them also has equal deltas.
            var pairs = new List<(int Submesh, int Triangle, int A, int B)>();
            for (int s = 0; s < submeshes; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                var index = indices[s] = mesh.GetIndices(s, false);
                int baseVertex = (int)mesh.GetBaseVertex(s);
                var triangles = flat[s] = new bool[index.Length / 3];
                for (int t = 0; t + 2 < index.Length; t += 3)
                {
                    int a = index[t], b = index[t + 1], c = index[t + 2];
                    if (a == b || b == c || a == c) { triangles[t / 3] = true; continue; }
                    identical = identical ?? new Vertices(mesh);
                    a += baseVertex; b += baseVertex; c += baseVertex;
                    if (identical.SameExceptShapes(a, b)) pairs.Add((s, t / 3, a, b));
                    if (identical.SameExceptShapes(b, c)) pairs.Add((s, t / 3, b, c));
                    if (identical.SameExceptShapes(a, c)) pairs.Add((s, t / 3, a, c));
                }
            }
            if (pairs.Count > 0)
            {
                var equal = new bool[pairs.Count];
                for (int i = 0; i < equal.Length; i++) equal[i] = true;
                foreach (var (_, _, dv, dn, dt) in MeshCopy.Frames(mesh))
                    for (int i = 0; i < equal.Length; i++)
                    {
                        if (!equal[i]) continue;
                        int a = pairs[i].A, b = pairs[i].B;
                        equal[i] = dv[a].Equals(dv[b]) && dn[a].Equals(dn[b]) && dt[a].Equals(dt[b]);
                    }
                for (int i = 0; i < equal.Length; i++)
                    if (equal[i]) flat[pairs[i].Submesh][pairs[i].Triangle] = true;
            }
            var result = new int[submeshes][];
            for (int s = 0; s < submeshes; s++)
            {
                var index = indices[s];
                if (index == null) continue;
                var kept = new List<int>(index.Length);
                for (int t = 0; t + 2 < index.Length; t += 3)
                    if (!flat[s][t / 3]) { kept.Add(index[t]); kept.Add(index[t + 1]); kept.Add(index[t + 2]); }
                result[s] = kept.ToArray();
            }
            return result;
        }

        // Exact comparison (Equals, not Unity's approximate ==) of all vertex shader inputs except blend shape deltas, which Survivors compares a
        // frame at a time.
        private sealed class Vertices
        {
            private readonly Mesh mesh;
            private readonly Vector3[] positions;
            private List<Func<int, int, bool>> rest;

            internal Vertices(Mesh mesh) { this.mesh = mesh; positions = mesh.vertices; }

            internal bool SameExceptShapes(int a, int b) => positions[a].Equals(positions[b]) && (rest ?? (rest = Channels())).All(same => same(a, b));

            private List<Func<int, int, bool>> Channels()
            {
                var channels = new List<Func<int, int, bool>>();
                if (mesh.HasVertexAttribute(VertexAttribute.Normal)) { var n = mesh.normals; channels.Add((a, b) => n[a].Equals(n[b])); }
                if (mesh.HasVertexAttribute(VertexAttribute.Tangent)) { var t = mesh.tangents; channels.Add((a, b) => t[a].Equals(t[b])); }
                if (mesh.HasVertexAttribute(VertexAttribute.Color)) { var c = mesh.colors; channels.Add((a, b) => c[a].Equals(c[b])); }
                for (int i = 0; i < 8; i++)
                {
                    if (!mesh.HasVertexAttribute(VertexAttribute.TexCoord0 + i)) continue;
                    var uv = new List<Vector4>();
                    mesh.GetUVs(i, uv);
                    channels.Add((a, b) => uv[a].Equals(uv[b]));
                }
                var perVertex = mesh.GetBonesPerVertex();
                if (perVertex.Length > 0)
                {
                    var counts = perVertex.ToArray();
                    var weights = mesh.GetAllBoneWeights().ToArray();
                    var stored = mesh.boneWeights;
                    var start = new int[counts.Length];
                    for (int v = 1; v < counts.Length; v++) start[v] = start[v - 1] + counts[v - 1];
                    channels.Add((a, b) => counts[a] == counts[b] && StoredWeights.Same(stored[a], stored[b]) && Enumerable.Range(0, counts[a]).All(i =>
                        weights[start[a] + i].boneIndex == weights[start[b] + i].boneIndex && weights[start[a] + i].weight.Equals(weights[start[b] + i].weight)));
                }
                return channels;
            }
        }

        internal static readonly Dictionary<string, bool> Safe = new Dictionary<string, bool>();
        private static readonly ShaderType[] TriangleStages = { ShaderType.Vertex, ShaderType.Fragment };
        private static readonly VRChatMobileAdapter MobileShaders = new VRChatMobileAdapter();

        // Whether removing never-visible triangles cannot change what this material draws: no hull, domain or geometry stage, no stage reading
        // SV_PrimitiveID.
        internal static bool TriangleCountInvisible(Material material)
        {
            if (!material) return true;
            if (!material.shader || SkinnedMeshMerger.Broken(material.shader)) return false;
            // Audited lilToon entries have only vertex and fragment stages, and nothing in lilToon reads SV_PrimitiveID. Compiling them to ask would
            // always fail: some variants made here are none that Unity builds.
            if (VertexStreamStripper.IsAuditedLilToonShader(material.shader, out _)) return true;
            // As in SkinnedMeshMerger.ReadsVertexId: on Android only VRChat's pinned mobile shaders are trusted to the Direct3D answer.
            if (VertexStreamStripper.Android && !MobileShaders.Matches(material)) return false;
            string key = VertexStreamStripper.CacheKey(material);
            if (Safe.TryGetValue(key, out bool cached)) return cached;
            if (VertexStreamStripper.BorrowsShadow(material.shader)) return Safe[key] = false;
            string fact = ShaderFacts.Key(material, "d3d", "no-hull-domain-geometry|" + string.Join(",", TriangleStages) + "|SV_PrimitiveID|" + VertexStreamStripper.CompileTables);
            if (ShaderFacts.TryGet("triangles", fact, out string known)) return Safe[key] = known == "1";
            bool safe = !CompiledShader.Reads(material, TriangleStages, pass => true,
                pass => pass.HasShaderStage(ShaderType.Hull) || pass.HasShaderStage(ShaderType.Domain) || pass.HasShaderStage(ShaderType.Geometry), out bool clean, "SV_PrimitiveID");
            if (clean) ShaderFacts.Put("triangles", fact, safe ? "1" : "0");
            return Safe[key] = safe;
        }
    }
}
