using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Trim Mesh Precision, PC only): rounds vertex data to steps far below what can be seen. The low bits of a float
    // are noise that bundle compression cannot shrink; as zeros they cost almost nothing. The vertex layout stays the same.
    //  - Positions: at most 1/2^18 m (3.8 um) on the avatar, whatever scale the mesh is drawn at; blend shape deltas a quarter
    //    of that, because several shapes add up. One step for the whole mesh, so vertices at the same place stay together.
    //  - Normals: 1/2^12, tangents 1/2^11 (0.02 degrees). Vectors shorter than 0.5 are kept, since rounding would turn them further.
    //  - Bone weights and computed vertex colours: 1/2^12 (see RoundWeights and RoundColours).
    //  - UV0: 1/2^17, 1/64 of a texel at 2048. Only the first two components: the others, and UV1-UV7, can carry packed data.
    //    Unity stores some meshes' UVs as half floats (Vertex Compression), where a tiny change can tip a value over to the
    //    next half, up to 2 texels away; a UV that would change its half keeps its exact value.
    // Runs on the final meshes: after texture coverage was measured on the exact UVs, and after a later optimizer's merge.
    internal static class MeshPrecisionRequests
    {
        private static readonly LateBuildRequests Requested = new LateBuildRequests("mesh-precision");
        internal static void BeginBuild() => Requested.BeginBuild();
        internal static void Add(GameObject avatar) => Requested.Add(avatar);
        internal static bool Take(GameObject avatar) => Requested.Take(avatar);
    }

    internal static class MeshPrecisionTrimmer
    {
        internal sealed class Result
        {
            public int Meshes;
            // Meshes on a bone scaled to nearly nothing: their size once shown is unknown, so no step is known to be safe.
            public readonly List<string> Hidden = new List<string>();
        }

        private const double PositionStep = 1.0 / (1 << 18), DirectionStep = 1.0 / (1 << 12), TangentStep = 1.0 / (1 << 11), UvStep = 1.0 / (1 << 17),
            ColourStep = 1.0 / (1 << 12), WeightStep = 1.0 / (1 << 12);
        private const float HiddenScale = .01f;

        internal static Result Run(AvatarAnalysis analysis, Action<Object, Object> register, bool afterD4rk = false, Func<Mesh, bool> eligible = null)
        {
            var result = new Result();
            if (!GeneratedTargetValidator.IsStandalone || !analysis.Complete || !afterD4rk && RivalState.Of(analysis.Root).StructureChanges) return result;
            foreach (var group in MeshUsers.Rebuildable(analysis, eligible).ToList())
            {
                var mesh = group.Key;
                var scales = group.SelectMany(renderer => DrawnScales(renderer, mesh)).ToList();
                if (scales.Any(s => !(s >= HiddenScale))) { result.Hidden.Add(mesh.name); continue; }
                var copy = Trim(mesh, scales.Max());
                if (!copy) continue;
                register(mesh, copy);
                MeshUsers.Assign(group, copy);
                result.Meshes++;
            }
            return result;
        }

        internal static string Summary(Result result) =>
            (result.Meshes > 0 ? "Trimmed the precision of " + OptimizationLog.Plural(result.Meshes, "mesh", "meshes") + "; no vertex moved more than about 0.003 mm (0.03 mm in a pose)." : "") +
            (result.Meshes > 0 && result.Hidden.Count > 0 ? " " : "") +
            (result.Hidden.Count > 0 ? "Mesh precision kept on " + OptimizationLog.FirstNames(result.Hidden, 20) + ": hidden by scale, so the size it shows at is unknown." : "");

        // How much each matrix that places the mesh enlarges it: per bone that moves a vertex, or the renderer's own.
        private static IEnumerable<float> DrawnScales(Renderer renderer, Mesh mesh)
        {
            var bones = (renderer as SkinnedMeshRenderer)?.bones;
            var poses = mesh.bindposes;
            if (bones == null || bones.Length == 0 || poses.Length == 0) { yield return Scale(renderer.localToWorldMatrix); yield break; }
            foreach (int bone in mesh.GetAllBoneWeights().ToArray().Where(w => w.weight > 0).Select(w => w.boneIndex).Distinct())
                if (bone < bones.Length && bone < poses.Length && bones[bone]) yield return Scale(bones[bone].localToWorldMatrix * poses[bone]);
        }

        private static float Scale(Matrix4x4 matrix) =>
            Mathf.Max(((Vector3)matrix.GetColumn(0)).magnitude, ((Vector3)matrix.GetColumn(1)).magnitude, ((Vector3)matrix.GetColumn(2)).magnitude);

        // A copy with rounded vertex data, or null when nothing changes or the copy did not come out right.
        // scale: the largest factor the mesh is enlarged by when drawn. A mesh drawn smaller than stored gets no coarser step.
        internal static Mesh Trim(Mesh mesh, float scale)
        {
            double step = Math.Pow(2, Math.Floor(Math.Log(PositionStep / Math.Max(1, scale), 2)));
            var stored = BlendShapeDeltaStripper.StoredDeltas(mesh);
            if (stored == null) return null;
            var copy = Object.Instantiate(mesh);
            copy.name = mesh.name;
            bool changed = false;
            using (var array = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = array[0];
                foreach (var stream in mesh.GetVertexAttributes().Where(Trimmed).GroupBy(d => d.stream))
                {
                    var values = data.GetVertexData<float>(stream.Key).ToArray();
                    int stride = data.GetVertexBufferStride(stream.Key) / 4;
                    foreach (var d in stream)
                    {
                        if (d.attribute == VertexAttribute.Color) { changed |= RoundColours(values, data.GetVertexAttributeOffset(d.attribute) / 4, stride, d.dimension); continue; }
                        if (d.attribute == VertexAttribute.BlendWeight) { changed |= RoundWeights(values, data.GetVertexAttributeOffset(d.attribute) / 4, stride); continue; }
                        bool direction = d.attribute == VertexAttribute.Normal || d.attribute == VertexAttribute.Tangent;
                        double size = d.attribute == VertexAttribute.Position ? step : d.attribute == VertexAttribute.Tangent ? TangentStep : direction ? DirectionStep : UvStep;
                        int count = Math.Min(d.dimension, d.attribute == VertexAttribute.TexCoord0 ? 2 : 3); // A tangent's w is only a sign.
                        for (int at = data.GetVertexAttributeOffset(d.attribute) / 4; at < values.Length; at += stride)
                        {
                            if (direction && new Vector3(values[at], values[at + 1], values[at + 2]).sqrMagnitude < .25f) continue;
                            for (int i = at; i < at + count; i++)
                            {
                                float rounded = Round(values[i], size);
                                if (d.attribute == VertexAttribute.TexCoord0 && Mathf.FloatToHalf(rounded) != Mathf.FloatToHalf(values[i])) continue;
                                changed |= rounded != values[i];
                                values[i] = rounded;
                            }
                        }
                    }
                    copy.SetVertexBufferData(values, 0, 0, values.Length, stream.Key, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                }
            }
            changed |= TrimShapes(mesh, copy, stored, step / 4);
            copy.bounds = mesh.bounds;
            MeshAndAudioOptimizer.KeepUvDensity(copy, new[] { mesh });
            if (changed && MeshAndAudioOptimizer.MeshShape(copy) == MeshAndAudioOptimizer.MeshShape(mesh) && SameFrames(mesh, copy)) return copy;
            Object.DestroyImmediate(copy);
            return null;
        }

        private static bool Trimmed(VertexAttributeDescriptor d) => d.format == VertexAttributeFormat.Float32 &&
            (d.attribute == VertexAttribute.TexCoord0 ? d.dimension >= 2 : d.attribute == VertexAttribute.Color || d.attribute == VertexAttribute.BlendWeight && d.dimension == 4 || d.dimension >= 3 &&
                (d.attribute == VertexAttribute.Position || d.attribute == VertexAttribute.Normal || d.attribute == VertexAttribute.Tangent));

        // + 0f turns a negative zero into zero, so all zeros share the same bytes. NaN and infinity stay as they are.
        private static float Round(float value, double step) => (float)(Math.Round(value / step) * step) + 0f;

        // Colours a tool computed (smoothed outline normals). One on a step of 1/255 can be a number a shader counts with, and stays.
        private static bool RoundColours(float[] values, int offset, int stride, int count)
        {
            bool changed = false;
            for (int at = offset; at < values.Length; at += stride)
                for (int i = at; i < at + count; i++)
                {
                    double steps = values[i] * 255.0;
                    if (!(values[i] > 0 && values[i] < 1) || Math.Abs(steps - Math.Round(steps)) < 1e-4) continue;
                    float rounded = Round(values[i], ColourStep);
                    changed |= rounded != values[i];
                    values[i] = rounded;
                }
            return changed;
        }

        // The largest weight takes up what the others lost, so they still add up to 1. The step is a quarter of the weight below
        // which Unity's importer drops a bone.
        private static bool RoundWeights(float[] values, int offset, int stride)
        {
            bool changed = false;
            for (int at = offset; at < values.Length; at += stride)
            {
                int most = at;
                float sum = 0;
                for (int i = at; i < at + 4; i++) { sum += values[i]; if (values[i] > values[most]) most = i; }
                if (!(Math.Abs(sum - 1) < 1e-4f)) continue;
                float rest = 1;
                for (int i = at; i < at + 4; i++)
                {
                    if (i == most) continue;
                    float rounded = Round(values[i], WeightStep);
                    changed |= rounded != values[i];
                    values[i] = rounded;
                    rest -= rounded;
                }
                changed |= values[most] != rest;
                values[most] = rest;
            }
            return changed;
        }

        private static bool TrimShapes(Mesh mesh, Mesh copy, (bool Normals, bool Tangents)[] stored, double step)
        {
            if (mesh.blendShapeCount == 0) return false;
            bool changed = false;
            void RoundAll(Vector3[] deltas, double size)
            {
                for (int i = 0; i < deltas.Length; i++)
                {
                    var d = deltas[i];
                    if (d.x == 0 && d.y == 0 && d.z == 0) continue; // Most of a frame.
                    deltas[i] = new Vector3(Round(d.x, size), Round(d.y, size), Round(d.z, size));
                    changed |= deltas[i].x != d.x || deltas[i].y != d.y || deltas[i].z != d.z;
                }
            }
            int count = mesh.vertexCount, frame = 0;
            Vector3[] dv = new Vector3[count], dn = new Vector3[count], dt = new Vector3[count];
            copy.ClearBlendShapes();
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
                for (int f = 0; f < mesh.GetBlendShapeFrameCount(shape); f++, frame++)
                {
                    mesh.GetBlendShapeFrameVertices(shape, f, dv, dn, dt);
                    RoundAll(dv, step);
                    if (stored[frame].Normals) RoundAll(dn, DirectionStep);
                    if (stored[frame].Tangents) RoundAll(dt, DirectionStep);
                    copy.AddBlendShapeFrame(mesh.GetBlendShapeName(shape), mesh.GetBlendShapeFrameWeight(shape, f), dv,
                        stored[frame].Normals ? dn : null, stored[frame].Tangents ? dt : null);
                }
            return changed;
        }

        private static bool SameFrames(Mesh a, Mesh b) => Enumerable.Range(0, a.blendShapeCount).All(s =>
            a.GetBlendShapeName(s) == b.GetBlendShapeName(s) && a.GetBlendShapeFrameCount(s) == b.GetBlendShapeFrameCount(s) &&
            Enumerable.Range(0, a.GetBlendShapeFrameCount(s)).All(f => a.GetBlendShapeFrameWeight(s, f) == b.GetBlendShapeFrameWeight(s, f)));
    }
}
