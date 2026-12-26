using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal static class MeshCopy
    {
        // Keeps the original's name and bounds, whatever the edit made Unity recalculate.
        internal static Mesh Edited(Mesh mesh, Action<Mesh> edit)
        {
            var copy = Object.Instantiate(mesh);
            copy.name = mesh.name;
            edit(copy);
            copy.bounds = mesh.bounds;
            return copy;
        }

        // For a copy built with new Mesh(). Texture streaming picks mips from the mesh's UV distribution metric, which Unity computes only on mesh
        // import. The copy gets, per UV channel, the largest metric of its sources (each keeps its own vertex positions and UVs, or moves only
        // rigidly), so no texture is streamed at less detail than before; with the same triangles it gets exactly its source's.
        internal static void KeepUvDensity(Mesh built, IEnumerable<Mesh> sources)
        {
            var list = sources.Where(m => m).ToList();
            using (var serialized = new SerializedObject(built))
            {
                for (int channel = 0; channel < 2; channel++)
                {
                    var metric = serialized.FindProperty("m_MeshMetrics[" + channel + "]");
                    if (metric != null && list.Count > 0) metric.floatValue = list.Max(m => m.GetUVDistributionMetric(channel));
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        // Mesh Compression rounds a mesh as the build stores it.
        internal static bool Compressed(Mesh mesh) => MeshUtility.GetMeshCompression(mesh) != ModelImporterMeshCompression.Off;

        // Whether Mesh Compression rounds both alike. Unity spreads a fixed number of steps over the range of all positions, and over that of all
        // UVs; normals, tangents and colours have steps of their own. An imported mesh is rounded already, and only the same steps leave it as it is.
        internal static bool SameSteps(Mesh mesh, Mesh copy)
        {
            (float, float) Range(IEnumerable<float> numbers) => numbers.Aggregate((float.PositiveInfinity, float.NegativeInfinity), (r, x) => (Mathf.Min(r.Item1, x), Mathf.Max(r.Item2, x)));
            IEnumerable<float> Uvs(Mesh of)
            {
                var uvs = new List<Vector4>();
                for (int i = 0; i < 8; i++)
                {
                    int size = of.GetVertexAttributeDimension(VertexAttribute.TexCoord0 + i);
                    of.GetUVs(i, uvs);
                    foreach (var uv in uvs) for (int c = 0; c < size; c++) yield return uv[c];
                }
            }
            Vector4[] Of(Mesh of, VertexAttribute attribute) => attribute == VertexAttribute.Normal ? of.normals.Select(n => (Vector4)n).ToArray() :
                attribute == VertexAttribute.Tangent ? of.tangents : of.colors.Select(c => (Vector4)c).ToArray();
            bool Same(VertexAttribute attribute) => !copy.HasVertexAttribute(attribute) ||
                Enumerable.Range(0, 4).All(c => Range(Of(mesh, attribute).Select(v => v[c])) == Range(Of(copy, attribute).Select(v => v[c])));
            return !Compressed(mesh) || new[] { VertexAttribute.Normal, VertexAttribute.Tangent, VertexAttribute.Color }.All(Same) && Range(mesh.vertices.SelectMany(v => new[] { v.x, v.y, v.z })) == Range(copy.vertices.SelectMany(v => new[] { v.x, v.y, v.z })) && Range(Uvs(mesh)) == Range(Uvs(copy));
        }

        // Uncompressed vertex and index data without blend shapes, so what a pass saves is a lower bound.
        internal static long Bytes(Mesh mesh)
        {
            long bytes = 0;
            for (int stream = 0; stream < mesh.vertexBufferCount; stream++) bytes += (long)mesh.GetVertexBufferStride(stream) * mesh.vertexCount;
            return bytes + Indices(mesh) * (mesh.indexFormat == IndexFormat.UInt16 ? 2 : 4);
        }

        internal static long Indices(Mesh mesh) => Enumerable.Range(0, mesh.subMeshCount).Sum(s => (long)mesh.GetIndexCount(s));

        // Counts and vertex layout: equal for meshes with the same data. Readable without the vertices.
        internal static string Shape(Mesh mesh) =>
            mesh.vertexCount + "|" + (int)mesh.indexFormat + "|" + mesh.subMeshCount + "|" + Indices(mesh) + "|" + mesh.blendShapeCount + "|" +
                string.Join(",", mesh.GetVertexAttributes().Select(a => (int)a.attribute + ":" + (int)a.format + ":" + a.dimension + ":" + a.stream));

        // Shape by shape (only those named, when given). The three arrays are refilled per frame: copy what you keep.
        internal static IEnumerable<(int Shape, int Frame, Vector3[] Positions, Vector3[] Normals, Vector3[] Tangents)> Frames(Mesh mesh, Func<int, bool> of = null)
        {
            int count = mesh.vertexCount;
            Vector3[] positions = new Vector3[count], normals = new Vector3[count], tangents = new Vector3[count];
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
                for (int frame = 0; (of == null || of(shape)) && frame < mesh.GetBlendShapeFrameCount(shape); frame++)
                {
                    mesh.GetBlendShapeFrameVertices(shape, frame, positions, normals, tangents);
                    yield return (shape, frame, positions, normals, tangents);
                }
        }

        // Keeps the shape's own name and weight.
        internal static void AddFrame(Mesh copy, Mesh mesh, int shape, int frame, Vector3[] positions, Vector3[] normals, Vector3[] tangents) =>
            copy.AddBlendShapeFrame(mesh.GetBlendShapeName(shape), mesh.GetBlendShapeFrameWeight(shape, frame), positions, normals, tangents);

        // Per frame (in shape, then frame order): stores normal and tangent deltas? Null when unreadable.
        internal static (bool Normals, bool Tangents)[] StoredDeltas(Mesh mesh)
        {
            using (var serialized = new SerializedObject(mesh))
            {
                var shapes = serialized.FindProperty("m_Shapes.shapes");
                if (shapes == null) return null;
                var frames = Enumerable.Range(0, shapes.arraySize).Select(i => shapes.GetArrayElementAtIndex(i))
                    .Select(s => (s.FindPropertyRelative("hasNormals")?.boolValue ?? true, s.FindPropertyRelative("hasTangents")?.boolValue ?? true)).ToArray();
                int total = Enumerable.Range(0, mesh.blendShapeCount).Sum(mesh.GetBlendShapeFrameCount);
                return frames.Length == total ? frames : null;
            }
        }

        internal static bool SameFrames(Mesh a, Mesh b) => a.blendShapeCount == b.blendShapeCount && Enumerable.Range(0, a.blendShapeCount).All(s =>
            a.GetBlendShapeName(s) == b.GetBlendShapeName(s) && a.GetBlendShapeFrameCount(s) == b.GetBlendShapeFrameCount(s) &&
            Enumerable.Range(0, a.GetBlendShapeFrameCount(s)).All(f => a.GetBlendShapeFrameWeight(s, f) == b.GetBlendShapeFrameWeight(s, f)));

        // SameFrames plus exactly the same deltas. vertices: a's vertex for each of b's (null: the same); tangents: compare those too.
        internal static bool SameShapes(Mesh a, Mesh b, int[] vertices = null, bool tangents = true) => SameFrames(a, b) && Frames(a).Zip(Frames(b), (x, y) =>
            Same(x.Positions, y.Positions, vertices) && Same(x.Normals, y.Normals, vertices) && (!tangents || Same(x.Tangents, y.Tangents, vertices))).All(same => same);

        // Exact, unlike Unity's == on vectors.
        internal static bool Same<T>(T[] a, T[] b, int[] vertices = null)
        {
            if (b.Length != (vertices == null || a.Length == 0 ? a.Length : vertices.Length)) return false;
            var equal = EqualityComparer<T>.Default;
            for (int v = 0; v < b.Length; v++) if (!equal.Equals(a[vertices == null ? v : vertices[v]], b[v])) return false;
            return true;
        }
    }

    // Unity draws stored weights as they are, except 16- and 8-bit ones whose sum is off only by rounding, which it makes add up to 1.
    // GetAllBoneWeights drops those of 0 and always makes the rest add up to 1. A script can store weights that do not, and a 0 before others, which
    // counts where fewer bones per vertex are allowed: Unity then takes the first ones.
    internal static class StoredWeights
    {
        private const float Rounding = 1e-6f; // Dividing by a sum of 1 that was itself rounded changes the last bit, at most two.

        // Whether GetAllBoneWeights returns what this mesh stores. Only then may a pass write its answer into a mesh, take it for what is drawn, or
        // draw the mesh in another bone's frame, which moves a vertex whose weights do not add up to 1.
        internal static bool Plain(Mesh mesh)
        {
            var stored = mesh.boneWeights;
            var counts = mesh.GetBonesPerVertex().ToArray();
            var weights = mesh.GetAllBoneWeights().ToArray();
            if (counts.Length != stored.Length) return false;
            for (int v = 0, first = 0; v < counts.Length; first += counts[v++])
            {
                if (counts[v] > 4) continue; // In a list of their own, which Unity itself makes add up.
                BoneWeight1 At(int i) => i < counts[v] ? weights[first + i] : default;
                if (!Same(stored[v], new BoneWeight { weight0 = At(0).weight, boneIndex0 = At(0).boneIndex, weight1 = At(1).weight, boneIndex1 = At(1).boneIndex,
                    weight2 = At(2).weight, boneIndex2 = At(2).boneIndex, weight3 = At(3).weight, boneIndex3 = At(3).boneIndex })) return false;
            }
            return true;
        }

        internal static bool Same(BoneWeight a, BoneWeight b) => Same(a.weight0, a.boneIndex0, b.weight0, b.boneIndex0) && Same(a.weight1, a.boneIndex1, b.weight1, b.boneIndex1) &&
            Same(a.weight2, a.boneIndex2, b.weight2, b.boneIndex2) && Same(a.weight3, a.boneIndex3, b.weight3, b.boneIndex3);

        private static bool Same(float a, int boneA, float b, int boneB) => Mathf.Abs(a - b) <= Rounding && (boneA == boneB || a == 0 && b == 0);
    }
}
