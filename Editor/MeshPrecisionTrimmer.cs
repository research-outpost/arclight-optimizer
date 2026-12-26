using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Trim Mesh Precision, PC only): rounds vertex data to steps far below what can be seen. A float's low bits are noise bundle compression
    // cannot shrink; as zeros they cost almost nothing. The vertex layout stays.
    // - Positions: at most 1/2^18 m (3.8 um) on the avatar, whatever scale the mesh is drawn at; blend shape deltas a quarter of that, because
    //   several shapes add up. One step per mesh, and for all meshes drawn at less than twice their stored size, so vertices at the same place stay
    //   together. A mesh kept as it is can lie that much beside them.
    // - Normals: 1/2^12, tangents 1/2^11 (0.02 degrees). Vectors shorter than 0.5 are kept: rounding would turn them further.
    // - Bone weights and computed vertex colours: 1/2^12 (see RoundWeights and RoundColours).
    // - UV0: 1/2^17, 1/64 of a texel at 2048. First two components only: the others, and UV1-UV7, can carry packed data. Unity stores some meshes'
    //   UVs as half floats (Vertex Compression), where a tiny change can tip a value to the next half, up to 2 texels away; a UV that would change
    //   its half stays exact.
    // Runs on the final meshes: after texture coverage was measured on the exact UVs, and after a later optimizer's merge.
    internal sealed class MeshPrecisionTrimmer : Pass
    {
        private const double PositionStep = 1.0 / (1 << 18), DirectionStep = 1.0 / (1 << 12), TangentStep = 1.0 / (1 << 11), UvStep = 1.0 / (1 << 17),
            ColourStep = 1.0 / (1 << 12), WeightStep = 1.0 / (1 << 12);
        private const float HiddenScale = .005f; // Below 1/100, the size a mesh stored in centimetres is drawn at.
        private const float Growth = 10; // How much larger than in the build a pose may draw a mesh.

        internal override Needs Needs => Needs.Animation | Needs.FinalMeshes;
        internal override bool On(Settings settings) => settings.TrimMeshPrecision && GeneratedTargetValidator.IsStandalone;

        internal override void Run(Edit edit)
        {
            int meshes = 0;
            // Meshes on a bone scaled to nearly nothing, or that an animation makes many times larger: size once shown is unknown, so no step is
            // known to be safe.
            var hidden = new List<string>();
            var drawn = new List<(IGrouping<Mesh, Renderer> Users, float Scale)>();
            foreach (var users in edit.Meshes(Tie.MeshSwap | Tie.PropertyBlock))
            {
                var places = users.SelectMany(renderer => Drawn(renderer, users.Key)).ToList();
                if (places.Count == 0) continue; // Every bone it follows is missing.
                if (places.Any(p => SizeUnknown(p, edit.Avatar))) hidden.Add(users.Key.name);
                else drawn.Add((users, places.Max(p => p.Scale)));
            }
            float shared = drawn.Select(d => d.Scale).Where(s => s < 2).DefaultIfEmpty(1).Max();
            foreach (var (users, scale) in drawn)
            {
                var copy = Trim(users.Key, scale < 2 ? shared : scale);
                if (!copy) continue;
                edit.Draw(users, copy);
                meshes++;
            }
            var said = new List<string>();
            if (meshes > 0) said.Add("Trimmed the precision of " + OptimizationLog.Plural(meshes, "mesh", "meshes") + "; no vertex moved more than about 0.003 mm (0.04 mm in a pose).");
            if (hidden.Count > 0) said.Add("Mesh precision kept on " + OptimizationLog.FirstNames(hidden, 20) + ": a scale hides it or an animation makes it many times larger, so no step is known to be too small to see.");
            if (said.Count > 0) edit.Say(string.Join(" ", said));
        }

        // Place: each bone that moves a vertex, or the renderer itself. Scale: how much its matrix enlarges the mesh.
        internal static IEnumerable<(Transform Place, float Scale)> Drawn(Renderer renderer, Mesh mesh)
        {
            var bones = (renderer as SkinnedMeshRenderer)?.bones;
            var poses = mesh.bindposes;
            if (bones == null || bones.Length == 0 || poses.Length == 0) { yield return (renderer.transform, Scale(renderer.localToWorldMatrix)); yield break; }
            foreach (int bone in mesh.GetAllBoneWeights().ToArray().Where(w => w.weight > 0).Select(w => w.boneIndex).Distinct())
                if (bone < bones.Length && bone < poses.Length && bones[bone]) yield return (bones[bone], Scale(bones[bone].localToWorldMatrix * poses[bone]));
        }

        // Whether it can be shown much larger than in the build: its size then says nothing about what can be seen.
        internal static bool SizeUnknown((Transform Place, float Scale) drawn, AvatarAnalysis analysis) => !(drawn.Scale >= HiddenScale) || Grows(drawn.Place, analysis);

        // Whether an animation can draw it many times larger than in the build: an outfit hidden by a small scale.
        private static bool Grows(Transform place, AvatarAnalysis analysis)
        {
            float growth = 1;
            for (var t = place; t; t = t == analysis.Root.transform ? null : t.parent)
                growth *= analysis.BindingsOn(t, p => p.StartsWith("m_LocalScale.", StringComparison.Ordinal)).Where(b => b.FloatCurve != null).SelectMany(b =>
                    b.FloatCurve.keys.Select(k => Math.Abs(k.value / t.localScale["xyz".IndexOf(b.Property[b.Property.Length - 1])]))).Append(1).Max();
            return growth > Growth;
        }

        private static float Scale(Matrix4x4 matrix) =>
            Mathf.Max(((Vector3)matrix.GetColumn(0)).magnitude, ((Vector3)matrix.GetColumn(1)).magnitude, ((Vector3)matrix.GetColumn(2)).magnitude);

        // Null: nothing changes, or the copy did not come out right. scale: largest factor the mesh is drawn at. Drawn smaller than stored gets no
        // coarser step.
        internal static Mesh Trim(Mesh mesh, float scale)
        {
            double step = Math.Pow(2, Math.Floor(Math.Log(PositionStep / Math.Max(1, scale), 2) + 1e-3)); // + 1e-3: a scale of 1.0000001 is 1.
            var stored = MeshCopy.StoredDeltas(mesh);
            if (stored == null) return null;
            var copy = Object.Instantiate(mesh);
            copy.name = mesh.name;
            bool changed = false;
            using (var array = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = array[0];
                // Mesh Compression has already rounded the vertices, to steps that depend on them all, but not the blend shapes.
                foreach (var stream in mesh.GetVertexAttributes().Where(d => Trimmed(d) && !MeshCopy.Compressed(mesh)).GroupBy(d => d.stream))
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
                                // Shaders can hide a whole UV tile: no vertex may cross into the next one.
                                if (d.attribute == VertexAttribute.TexCoord0 && (Mathf.FloatToHalf(rounded) != Mathf.FloatToHalf(values[i]) || Math.Floor(rounded) != Math.Floor(values[i]))) continue;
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
            MeshCopy.KeepUvDensity(copy, new[] { mesh });
            if (changed && MeshCopy.Shape(copy) == MeshCopy.Shape(mesh) && MeshCopy.SameFrames(mesh, copy)) return copy;
            Object.DestroyImmediate(copy);
            return null;
        }

        private static bool Trimmed(VertexAttributeDescriptor d) => d.format == VertexAttributeFormat.Float32 &&
            (d.attribute == VertexAttribute.TexCoord0 ? d.dimension >= 2 : d.attribute == VertexAttribute.Color || d.attribute == VertexAttribute.BlendWeight && d.dimension == 4 || d.dimension >= 3 &&
                (d.attribute == VertexAttribute.Position || d.attribute == VertexAttribute.Normal || d.attribute == VertexAttribute.Tangent));

        // + 0f turns negative zero into zero: all zeros share the same bytes. NaN and infinity stay.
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

        // The largest weight takes up what the others lost: the sum stays 1. The step is a quarter of the weight below which Unity's importer drops a
        // bone. Weights far too small to move anything tie the vertex to its bone, and stay: another optimizer hides a merged part by a bone whose
        // scale is not a number.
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
                    if (i == most || values[i] > 0 && values[i] < 1e-20f) continue;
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
                    var rounded = new Vector3(Round(d.x, size), Round(d.y, size), Round(d.z, size));
                    // Unity leaves out a delta no longer than 1e-5, far more than the step on a mesh stored small.
                    if (size < 1e-5 && rounded.sqrMagnitude <= 1.001e-10f && d.sqrMagnitude > 1e-10f) continue;
                    deltas[i] = rounded;
                    changed |= deltas[i].x != d.x || deltas[i].y != d.y || deltas[i].z != d.z;
                }
            }
            int at = 0;
            copy.ClearBlendShapes();
            foreach (var (shape, frame, dv, dn, dt) in MeshCopy.Frames(mesh))
            {
                var (normals, tangents) = stored[at++];
                RoundAll(dv, step);
                if (normals) RoundAll(dn, DirectionStep);
                if (tangents) RoundAll(dt, DirectionStep);
                MeshCopy.AddFrame(copy, mesh, shape, frame, dv, normals ? dn : null, tangents ? dt : null);
            }
            return changed;
        }
    }
}
