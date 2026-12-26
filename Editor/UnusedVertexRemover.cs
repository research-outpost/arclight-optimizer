using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Smaller vertex data with the same pixels:
    // - Vertices identical in every vertex shader input (every stream byte, bone weights, blend shape deltas): indices use the first, the rest go.
    // - Vertices no index uses are never drawn; they go, with their weights and deltas.
    // Copied byte for byte in the original formats, except bone weights, which Unity stores anew in its smallest layout for them. The copy is checked
    // against the original, and dropped when larger. Vertices are renumbered, so skipped when any material (including animation swaps) can read
    // vertex numbering or Cloth simulates them. Skinned renderers whose bounds come from the vertices every frame (Update When Offscreen) could get
    // smaller bounds, so they only lose exact duplicates.
    internal sealed class UnusedVertexRemover : Pass
    {
        internal sealed class Result { public int Meshes, Vertices; }

        internal Action<Edit, Result> Tell = (edit, done) => edit.Say("Removed " + OptimizationLog.Plural(done.Vertices, "vertex", "vertices") +
            " that no triangle uses or that exactly repeat another from " + OptimizationLog.Plural(done.Meshes, "mesh", "meshes") + ".");
        // Without the streams and deltas, vertices that differed only in one of them are exact repeats.
        internal static void TellAgain(Edit edit, Result done) => edit.Say("Merged " + OptimizationLog.Plural(done.Vertices, "more duplicate vertex", "more duplicate vertices") +
            " once unread data was removed, in " + OptimizationLog.Plural(done.Meshes, "mesh", "meshes") + ".");

        internal override void Run(Edit edit)
        {
            var done = new Result();
            foreach (var users in edit.Meshes(Tie.MeshSwap | Tie.PropertyBlock))
            {
                var mesh = users.Key;
                // Update When Offscreen bounds come from the vertices: only welding exact duplicates is safe.
                bool weldOnly = users.Any(r => r is SkinnedMeshRenderer s && s.updateWhenOffscreen);
                if (users.Any(r => SkinnedMeshMerger.ReadsVertexId(r, edit.Avatar))) continue;
                var copy = Compact(mesh, WeldMap(mesh), out int vertices, weldOnly);
                if (!copy) continue;
                edit.Draw(users, copy);
                done.Meshes++;
                done.Vertices += vertices;
            }
            if (done.Meshes > 0) Tell(edit, done);
        }

        // Null when no vertex is unused or the copy differs. weld (or null) maps each vertex to an identical one indices use instead.
        internal static Mesh Compact(Mesh mesh, int[] weld, out int removedVertices, bool weldOnly = false)
        {
            removedVertices = 0;
            int count = mesh.vertexCount;
            var used = new bool[count];
            var indices = Enumerable.Range(0, mesh.subMeshCount).Select(s => mesh.GetIndices(s, true)).ToArray();
            if (weld != null) foreach (var list in indices) for (int i = 0; i < list.Length; i++) list[i] = weld[list[i]];
            foreach (var list in indices) foreach (int i in list) used[i] = true;
            // weldOnly: keep every vertex but the welded duplicates, even ones no index uses.
            if (weldOnly) for (int v = 0; v < count; v++) used[v] |= weld == null || weld[v] == v;
            var map = new int[count];
            int next = 0;
            for (int v = 0; v < count; v++) map[v] = used[v] ? next++ : -1;
            var kept = Enumerable.Range(0, count).Where(v => used[v]).ToArray();

            var perVertex = mesh.GetBonesPerVertex().ToArray();
            var weights = mesh.GetAllBoneWeights().ToArray();
            var newPerVertex = new List<byte>(kept.Length);
            var newWeights = new List<BoneWeight1>(weights.Length);
            if (perVertex.Length == count)
            {
                var start = new int[count];
                for (int v = 1; v < count; v++) start[v] = start[v - 1] + perVertex[v - 1];
                foreach (int v in kept)
                {
                    newPerVertex.Add(perVertex[v]);
                    for (int i = start[v]; i < start[v] + perVertex[v]; i++) newWeights.Add(weights[i]);
                }
            }
            removedVertices = count - kept.Length;
            if (removedVertices == 0) return null;

            var copy = Rebuild(mesh, kept, map, indices);
            copy.name = mesh.name;
            if (perVertex.Length == count)
                using (var a = new NativeArray<byte>(newPerVertex.ToArray(), Allocator.Temp))
                using (var b = new NativeArray<BoneWeight1>(newWeights.ToArray(), Allocator.Temp))
                    copy.SetBoneWeights(a, b);
            copy.bounds = mesh.bounds;
            MeshCopy.KeepUvDensity(copy, new[] { mesh });
            // Weights stored in one or two bytes take four in the copy, which can cost more than the vertices save.
            if (MeshCopy.Bytes(copy) <= MeshCopy.Bytes(mesh) && Same(mesh, copy, kept, weld, newPerVertex, newWeights) && MeshCopy.SameSteps(mesh, copy))
            {
                MeshUtility.SetMeshCompression(copy, MeshUtility.GetMeshCompression(mesh)); // A new mesh has none.
                return copy;
            }
            Object.DestroyImmediate(copy);
            removedVertices = 0;
            return null;
        }

        private static Mesh Rebuild(Mesh mesh, int[] kept, int[] map, int[][] indices)
        {
            var attributes = mesh.GetVertexAttributes().Where(d => d.attribute != VertexAttribute.BlendWeight && d.attribute != VertexAttribute.BlendIndices).ToArray();
            var copy = new Mesh { indexFormat = mesh.indexFormat };
            copy.SetVertexBufferParams(kept.Length, attributes);
            using (var array = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = array[0];
                var source = Enumerable.Range(0, data.vertexBufferCount).Select(s => data.GetVertexData<byte>(s)).ToArray();
                foreach (int stream in attributes.Select(d => d.stream).Distinct())
                {
                    int stride = copy.GetVertexBufferStride(stream);
                    var bytes = new byte[stride * kept.Length];
                    foreach (var d in attributes.Where(d => d.stream == stream))
                    {
                        int size = Size(d.format) * d.dimension;
                        int from = data.GetVertexAttributeOffset(d.attribute), fromStride = data.GetVertexBufferStride(data.GetVertexAttributeStream(d.attribute));
                        var src = source[data.GetVertexAttributeStream(d.attribute)];
                        int to = copy.GetVertexAttributeOffset(d.attribute);
                        for (int v = 0; v < kept.Length; v++)
                            NativeArray<byte>.Copy(src, kept[v] * fromStride + from, bytes, v * stride + to, size);
                    }
                    copy.SetVertexBufferData(bytes, 0, 0, bytes.Length, stream, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                }
            }
            copy.subMeshCount = mesh.subMeshCount;
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                var remapped = new int[indices[s].Length];
                for (int i = 0; i < remapped.Length; i++) remapped[i] = map[indices[s][i]];
                copy.SetIndices(remapped, mesh.GetTopology(s), s, false, 0);
            }
            copy.bindposes = mesh.bindposes;
            // AddBlendShapeFrame copies the deltas, so one set of buffers serves every frame.
            var kv = new Vector3[kept.Length]; var kn = new Vector3[kept.Length]; var kt = new Vector3[kept.Length];
            foreach (var (shape, f, dv, dn, dt) in MeshCopy.Frames(mesh))
            {
                for (int v = 0; v < kept.Length; v++) { kv[v] = dv[kept[v]]; kn[v] = dn[kept[v]]; kt[v] = dt[kept[v]]; }
                MeshCopy.AddFrame(copy, mesh, shape, f, kv, kn, kt);
            }
            return copy;
        }

        // Each vertex's first identical one in every stream byte, bone weight and blend shape delta (itself when none); null when no two are
        // identical.
        internal static int[] WeldMap(Mesh mesh)
        {
            int count = mesh.vertexCount;
            var map = Enumerable.Range(0, count).ToArray();
            var perVertex = mesh.GetBonesPerVertex().ToArray();
            var weights = mesh.GetAllBoneWeights().ToArray();
            var start = new int[perVertex.Length];
            for (int v = 1; v < perVertex.Length; v++) start[v] = start[v - 1] + perVertex[v - 1];
            using (var array = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = array[0];
                var streams = Enumerable.Range(0, data.vertexBufferCount).Select(s => (Bytes: data.GetVertexData<byte>(s), Stride: data.GetVertexBufferStride(s)))
                    .Where(s => s.Stride > 0).ToArray();
                bool Same(int a, int b)
                {
                    foreach (var (bytes, stride) in streams)
                        for (int i = 0; i < stride; i++)
                            if (bytes[a * stride + i] != bytes[b * stride + i]) return false;
                    if (perVertex.Length == 0) return true;
                    if (perVertex[a] != perVertex[b]) return false;
                    for (int i = 0; i < perVertex[a]; i++)
                        if (!weights[start[a] + i].Equals(weights[start[b] + i])) return false;
                    return true;
                }
                ulong Hash(int v)
                {
                    ulong h = 14695981039346656037;
                    foreach (var (bytes, stride) in streams)
                        for (int i = 0; i < stride; i++) h = (h ^ bytes[v * stride + i]) * 1099511628211;
                    return h;
                }
                var firsts = new Dictionary<ulong, List<int>>();
                for (int v = 0; v < count; v++)
                {
                    ulong h = Hash(v);
                    if (!firsts.TryGetValue(h, out var candidates)) { firsts[h] = new List<int> { v }; continue; }
                    int match = candidates.FindIndex(c => Same(c, v));
                    if (match >= 0) map[v] = candidates[match];
                    else candidates.Add(v);
                }
            }
            if (Enumerable.Range(0, count).All(v => map[v] == v)) return null;
            // A vertex whose blend shape deltas differ from its match in any frame keeps its own data.
            foreach (var (_, _, dv, dn, dt) in MeshCopy.Frames(mesh))
                for (int v = 0; v < count; v++)
                {
                    int m = map[v];
                    if (m != v && !(dv[v].Equals(dv[m]) && dn[v].Equals(dn[m]) && dt[v].Equals(dt[m]))) map[v] = v;
                }
            return Enumerable.Range(0, count).All(v => map[v] == v) ? null : map;
        }

        private static int Size(VertexAttributeFormat format)
        {
            switch (format)
            {
                case VertexAttributeFormat.Float32: case VertexAttributeFormat.UInt32: case VertexAttributeFormat.SInt32: return 4;
                case VertexAttributeFormat.Float16: case VertexAttributeFormat.UNorm16: case VertexAttributeFormat.SNorm16:
                case VertexAttributeFormat.UInt16: case VertexAttributeFormat.SInt16: return 2;
                default: return 1;
            }
        }

        // Every vertex input equals the original's at the kept vertices, and every index points at the same one.
        private static bool Same(Mesh a, Mesh b, int[] kept, int[] weld, List<byte> perVertex, List<BoneWeight1> weights)
        {
            if (b.vertexCount != kept.Length || a.subMeshCount != b.subMeshCount) return false;
            // Without the bone channels: Unity gives the copy room for only the weights its vertices have, none when each has one bone. The weights
            // are compared below.
            var layout = new Func<Mesh, HashSet<(VertexAttribute, VertexAttributeFormat, int)>>(m =>
                new HashSet<(VertexAttribute, VertexAttributeFormat, int)>(m.GetVertexAttributes().Where(d => d.attribute != VertexAttribute.BlendWeight &&
                    d.attribute != VertexAttribute.BlendIndices).Select(d => (d.attribute, d.format, d.dimension))));
            if (!layout(a).SetEquals(layout(b))) return false;
            bool Channel<T>(T[] x, T[] y) => MeshCopy.Same(x, y, kept);
            if (!Channel(a.vertices, b.vertices) || !Channel(a.normals, b.normals) || !Channel(a.tangents, b.tangents) || !Channel(a.colors, b.colors)) return false;
            for (int i = 0; i < 8; i++)
            {
                List<Vector4> x = new List<Vector4>(), y = new List<Vector4>();
                a.GetUVs(i, x); b.GetUVs(i, y);
                if (!Channel(x.ToArray(), y.ToArray())) return false;
            }
            if (!a.bindposes.SequenceEqual(b.bindposes)) return false;
            if (a.GetBonesPerVertex().Length > 0 && (!b.GetBonesPerVertex().SequenceEqual(perVertex) || !b.GetAllBoneWeights().SequenceEqual(weights))) return false;
            BoneWeight[] stored = a.boneWeights, copied = b.boneWeights;
            if (stored.Length > 0 && (copied.Length != kept.Length || Enumerable.Range(0, kept.Length).Any(v => !StoredWeights.Same(stored[kept[v]], copied[v])))) return false;
            for (int s = 0; s < a.subMeshCount; s++)
            {
                if (a.GetTopology(s) != b.GetTopology(s)) return false;
                var x = a.GetIndices(s, true); var y = b.GetIndices(s, true);
                if (x.Length != y.Length) return false;
                for (int i = 0; i < x.Length; i++) if (kept[y[i]] != (weld == null ? x[i] : weld[x[i]])) return false;
            }
            return MeshCopy.SameShapes(a, b, kept);
        }
    }
}
