using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Blend shapes that move together become one: the partner's deltas are added to the host's, scaled by the constant ratio between their weights,
    // and the partner goes (Unity blends one shape instead of two). Typical after merging skinned meshes whose "Shrink" or toggle shapes the same
    // clips animate, and on outfits whose narrow/wide shapes are driven together at different magnitudes. Two shapes of one renderer merge when:
    // - same frames (count and weights); vertices may overlap: Unity adds each delta at its weight, so dHost + k*dOther deforms identically, up to
    //   the float rounding the merged-mesh accepted difference already covers (at most 1/255 per colour channel);
    // - the same clips animate both, one curve exactly k times the other (key times, values, tangents and key weights), and rest weights in that same
    //   ratio k, so their weights never diverge;
    // - for k other than 1, both deform in proportion to their weight everywhere it can go: a single frame, and no weight outside 0 to that frame's
    //   weight, where VRChat clamps each shape on its own (see Linear);
    // - VRChat drives neither (visemes, eyelids) and neither is an MMD world shape on the root "Body" mesh.
    // The partner's curve is dropped (the host's drives the sum). Only meshes one renderer uses, no animation swaps and nothing else references,
    // without Cloth. Nothing changes when the avatar's animation cannot be read.
    internal sealed class BlendShapeMerger : Pass
    {
        internal override void Run(Edit edit)
        {
            int meshes = 0, shapesMerged = 0;
            // Report only: why a renderer's animated shapes were not looked at, and why a shape sharing its animation stayed apart. Reason, then
            // "renderer" or "renderer: shape".
            var rendererWhyNot = new Dictionary<string, List<string>>();
            var shapeWhyNot = new Dictionary<string, List<string>>();
            var analysis = edit.Avatar;
            var root = analysis.Root;
            var swaps = analysis.SwappedMeshes;
            var renderers = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh).ToList();
            void Why(Dictionary<string, List<string>> into, string reason, string what)
            {
                into.At(reason).Add(what);
            }
            foreach (var renderer in renderers)
            {
                var mesh = renderer.sharedMesh;
                if (mesh.blendShapeCount < 2) continue;
                var bindings = analysis.BindingsOn(renderer, p => p.StartsWith("blendShape.", StringComparison.Ordinal)).ToList();
                // Fewer than two animated shapes could merge nothing, so no reason either.
                if (bindings.Select(b => b.Property).Distinct().Count() < 2) continue;
                string refused = RendererRefusal(renderer, mesh, renderers, swaps, analysis, bindings);
                if (refused != null)
                {
                    var other = refused == MaterialContacts.Other ? analysis.ReferencesTo(renderer).First(c => !Descriptor.Is(c)) : null;
                    Why(rendererWhyNot, refused, other ? renderer.name + ": " + other.GetType().Name + " on " + other.name : renderer.name);
                    continue;
                }
                bool mmdBody = edit.Settings.KeepMmdShapes && renderer.name == "Body" && renderer.transform.parent == root.transform;

                // A shape merges into an earlier one with the same frames, the same clips, and curves and rest weights in one constant ratio (k);
                // dHost + k*dOther at the host's weight then deforms exactly as both did. byClipSet groups by clips alone, so a shape that shares its
                // clips but not its frames, weight ratio or curve shape can say so.
                var shapes = new List<(int Shape, float RestWeight, string Frames, List<AvatarAnalysis.Binding> Curves)>();
                var byClipSet = new Dictionary<string, List<int>>();
                for (int shape = 0; shape < mesh.blendShapeCount; shape++)
                {
                    string name = mesh.GetBlendShapeName(shape);
                    if (analysis.BlendShapeDrivenByPlatform(renderer, name) || mmdBody && BlendShapeFreezer.MmdShapes.Contains(name)) continue;
                    var curves = bindings.Where(b => b.Property == "blendShape." + name).ToList();
                    if (curves.Count == 0) continue; // The freezer handles shapes nothing animates.
                    string frames = mesh.GetBlendShapeFrameCount(shape) + ":" + string.Join(",", Enumerable.Range(0, mesh.GetBlendShapeFrameCount(shape)).Select(f => mesh.GetBlendShapeFrameWeight(shape, f).ToString("R", CultureInfo.InvariantCulture)));
                    shapes.Add((shape, renderer.GetBlendShapeWeight(shape), frames, curves));
                    string clips = string.Join(";", curves.Select(b => b.ClipKey).OrderBy(x => x, StringComparer.Ordinal));
                    byClipSet.At(clips).Add(shape);
                }

                var into = new Dictionary<int, int>();
                var scales = new Dictionary<int, float>();
                var tooSmall = new HashSet<int>();
                foreach (var host in shapes)
                {
                    if (into.ContainsKey(host.Shape)) continue;
                    float hostMax = MaxAbs(host.Curves);
                    if (hostMax <= 1e-6f) continue;
                    foreach (var other in shapes)
                    {
                        if (other.Shape <= host.Shape || into.ContainsKey(other.Shape)) continue;
                        if (other.Frames != host.Frames || other.Curves.Count != host.Curves.Count) continue;
                        var otherCurves = other.Curves.ToDictionary(b => b.ClipKey, b => b.FloatCurve);
                        if (otherCurves.Count != host.Curves.Count) continue;
                        float k = MaxAbs(other.Curves) / hostMax;
                        if (k <= 0f) continue;
                        if (Math.Abs(other.RestWeight - k * host.RestWeight) > 1e-3f + 1e-5f * Math.Abs(other.RestWeight)) continue;
                        if (!SameWeight(k) && LeavesRatio(analysis, renderer, host, other) != null) continue;
                        bool all = true;
                        foreach (var binding in host.Curves)
                            if (binding.FloatCurve == null || !otherCurves.TryGetValue(binding.ClipKey, out var curve) || !Proportional(binding.FloatCurve, curve, k)) { all = false; break; }
                        if (!all) continue;
                        if (k < 1 && LosesDeltas(mesh, host.Shape, other.Shape, k) &&
                            MeshPrecisionTrimmer.Drawn(renderer, mesh).Any(d => d.Scale > 10 || MeshPrecisionTrimmer.SizeUnknown(d, analysis)))
                        { tooSmall.Add(host.Shape); tooSmall.Add(other.Shape); continue; }
                        into[other.Shape] = host.Shape;
                        scales[other.Shape] = k;
                    }
                }

                // Shapes sharing their clips yet without a partner: the first thing that differs.
                var partnered = new HashSet<int>(into.Keys.Concat(into.Values));
                foreach (var same in byClipSet.Values.Where(g => g.Count > 1))
                    foreach (int shape in same.Where(x => !partnered.Contains(x)))
                        Why(shapeWhyNot, tooSmall.Contains(shape) ? "some of its movement is too small to store at its partner's strength" : WhyNotMerged(analysis, renderer, shape, same, shapes), renderer.name + ": " + mesh.GetBlendShapeName(shape));
                if (into.Count == 0) continue;

                var copy = Build(mesh, into, scales);
                var kept = Enumerable.Range(0, mesh.blendShapeCount).Where(s => !into.ContainsKey(s)).ToArray();
                edit.Draw(renderer, copy, weights: kept.Select(renderer.GetBlendShapeWeight).ToArray());
                Descriptor.MoveEyelids(edit, renderer, n => Array.IndexOf(kept, n));
                // The host's curves drive the sum.
                var gone = new HashSet<string>(into.Keys.Select(s => "blendShape." + mesh.GetBlendShapeName(s)));
                foreach (var curve in bindings.Where(b => gone.Contains(b.Property))) edit.DropCurve(curve);
                meshes++;
                shapesMerged += into.Count;
            }
            if (shapesMerged > 0)
                edit.Say("Merged " + OptimizationLog.Plural(shapesMerged, "blend shape") + " into others that always move together (the same weight, or a fixed ratio of it), on " +
                    OptimizationLog.Plural(meshes, "mesh", "meshes") + ".");
            edit.WhyNot("renderer whose animated blend shapes were not considered for merging", "renderers whose animated blend shapes were not considered for merging", rendererWhyNot);
            edit.WhyNot("blend shape animated like another but not merged into it", "blend shapes animated like another but not merged into it", shapeWhyNot);
        }

        // Why none of the renderer's shapes may merge, or null.
        private static string RendererRefusal(SkinnedMeshRenderer renderer, Mesh mesh, List<SkinnedMeshRenderer> renderers, HashSet<Mesh> swaps,
            AvatarAnalysis analysis, List<AvatarAnalysis.Binding> bindings)
        {
            if (Exclusions.Excluded(renderer)) return "excluded from Arclight";
            if (!mesh.isReadable) return "its mesh has Read/Write off";
            if (swaps.Contains(mesh)) return "an animation swaps its mesh";
            if (renderers.Count(r => r.sharedMesh == mesh) != 1) return "another renderer shares its mesh";
            // A mesh swap whose idle state writes nothing leaves the current mesh out of the swapped values.
            if (analysis.IsAnimated(renderer, p => p == "m_Mesh")) return "an animation swaps its mesh";
            if (analysis.ReferencesTo(mesh).Any(c => c != renderer)) return "another component uses its mesh";
            if (renderer.GetComponent<Cloth>()) return "Cloth simulates it";
            if (analysis.ReferencesTo(renderer).Any(c => !Descriptor.Is(c))) return MaterialContacts.Other;
            // Native face tracking binds these shapes by name, and a stack like FermataFT fails the build when any shape its outputs bind is missing
            // (see BlendShapeFreezer): no animated shape may go.
            if (analysis.IsNativeFaceTrackingMesh(renderer)) return "it is a native face tracking mesh, whose animated shapes are all kept";
            if (bindings.Any(b => b.Fixed || b.FloatCurve == null || AvatarAnalysis.ResolveSingle(b.Owner, b.Curve.path) == null))
                return "a blend shape animation on it is legacy, not a float curve, or names more than one object";
            return null;
        }

        // Largest |value| of the shape's curves; ratios come from these, so a pair driven at 100 against 50 still takes one k.
        private static float MaxAbs(IEnumerable<AvatarAnalysis.Binding> bindings)
        {
            float max = 0f;
            foreach (var binding in bindings)
                if (binding.FloatCurve != null)
                    foreach (var key in binding.FloatCurve.keys) max = Math.Max(max, Math.Abs(key.value));
            return max;
        }

        private static bool SameWeight(float k) => Math.Abs(k - 1f) <= 1e-4f;

        // Whether deformation is weight times one set of deltas for every weight it can take: one frame, never below 0 or above its weight. Values
        // that add up across clips have no known range.
        private static bool Linear(Mesh mesh, int shape, float restWeight, List<AvatarAnalysis.Binding> curves)
        {
            if (mesh.GetBlendShapeFrameCount(shape) != 1) return false;
            float top = mesh.GetBlendShapeFrameWeight(shape, 0), slack = 2e-4f * Math.Max(1f, top);
            bool Inside(float weight) => weight >= -slack && weight <= top + slack;
            return Inside(restWeight) && curves.All(b => !b.Summed && b.FloatCurve != null &&
                ParticleUpperBound.Range(b.FloatCurve, out float low, out float high) && Inside(low) && Inside(high));
        }

        // Why two shapes at different strengths leave their ratio at some weight they can take, or null.
        private static string LeavesRatio(AvatarAnalysis analysis, SkinnedMeshRenderer renderer, params (int Shape, float RestWeight, string Frames, List<AvatarAnalysis.Binding> Curves)[] pair)
        {
            bool Keeps(float seen) => pair.All(s => Linear(renderer.sharedMesh, s.Shape, seen * s.RestWeight, s.Curves));
            if (!Keeps(1)) return "it moves at another strength than its partner, and one of them has several frames or can leave its weight range";
            // A starting value VRChat shows doubled stops at the last frame, which breaks the ratio.
            return pair.SelectMany(s => s.Curves).Any(b => analysis.Doubles(b, renderer)) && !Keeps(2) ? AnimatorLayerMerger.DoublingLost : null;
        }

        // Exactly k times the other for the whole timeline: same key times and wrap modes, values and tangents scaled by k (so the blended result
        // never leaves the other's shape).
        private static bool Proportional(AnimationCurve curve, AnimationCurve other, float k)
        {
            if (curve == null || other == null || curve.length != other.length ||
                curve.preWrapMode != other.preWrapMode || curve.postWrapMode != other.postWrapMode) return false;
            Keyframe[] ours = curve.keys, theirs = other.keys;
            // A stepped key's infinite tangent matches no other: it holds its value where they move on.
            bool SameSlope(float a, float b) => float.IsInfinity(a) || float.IsInfinity(b) ? float.IsInfinity(a) && float.IsInfinity(b)
                : Math.Abs(b - k * a) <= 1e-2f + 1e-3f * Math.Abs(b);
            // Value unchanged from one key to the next, stepped or flat.
            bool Holds(Keyframe from, Keyframe to) => from.value == to.value && CurveFacts.Flat(from.outTangent) && CurveFacts.Flat(to.inTangent);
            for (int i = 0; i < ours.Length; i++)
            {
                Keyframe a = ours[i], b = theirs[i];
                if (Math.Abs(a.time - b.time) > 1e-4f) return false;
                if (Math.Abs(b.value - k * a.value) > 1e-3f + 1e-5f * Math.Abs(b.value)) return false;
                // Weights scale the effective tangent where the mode uses them, and one curve drives the sum.
                if (a.weightedMode != b.weightedMode) return false;
                if (Math.Abs(a.inWeight - b.inWeight) > 1e-4f || Math.Abs(a.outWeight - b.outWeight) > 1e-4f) return false;
                if (i == 0 || Holds(ours[i - 1], a) && Holds(theirs[i - 1], b)) continue; // No curve moves before its first key.
                if (!SameSlope(ours[i - 1].outTangent, theirs[i - 1].outTangent) || !SameSlope(a.inTangent, b.inTangent)) return false;
            }
            return true;
        }

        // Unity leaves a vertex out of a frame when none of its deltas is longer than 1e-5: invisible on a mesh in metres, but on one stored at 1/100
        // and drawn at 100 a scaled-down partner loses up to a millimetre.
        private static bool LosesDeltas(Mesh mesh, int host, int other, float k)
        {
            int count = mesh.vertexCount;
            Vector3[] dv = new Vector3[count], dn = new Vector3[count], dt = new Vector3[count];
            Vector3[] mv = new Vector3[count], mn = new Vector3[count], mt = new Vector3[count];
            mesh.GetBlendShapeFrameVertices(host, 0, dv, dn, dt); // Shapes at a ratio have one frame (see Linear).
            mesh.GetBlendShapeFrameVertices(other, 0, mv, mn, mt);
            bool Kept(Vector3 v, Vector3 n, Vector3 t) => v.sqrMagnitude > 1e-10f || n.sqrMagnitude > 1e-10f || t.sqrMagnitude > 1e-10f;
            return Enumerable.Range(0, count).Any(v => Kept(mv[v], mn[v], mt[v]) && !Kept(dv[v] + k * mv[v], dn[v] + k * mn[v], dt[v] + k * mt[v]));
        }

        // First thing that kept a shape from merging into one it shares its clips with.
        private static string WhyNotMerged(AvatarAnalysis analysis, SkinnedMeshRenderer renderer, int shape, List<int> same,
            List<(int Shape, float RestWeight, string Frames, List<AvatarAnalysis.Binding> Curves)> shapes)
        {
            var mine = shapes.First(x => x.Shape == shape);
            var partner = shapes.FirstOrDefault(x => x.Shape != shape && same.Contains(x.Shape));
            if (partner.Frames == null) return "no partner shape";
            if (partner.Frames != mine.Frames) return "its frames (count or weights) differ from its partner's";
            float mineMax = MaxAbs(mine.Curves), partnerMax = MaxAbs(partner.Curves);
            if (mineMax <= 1e-6f || partnerMax <= 1e-6f) return "a shape holds no weight to take a ratio from";
            float k = mineMax / partnerMax;
            if (Math.Abs(mine.RestWeight - k * partner.RestWeight) > 1e-3f + 1e-5f * Math.Abs(mine.RestWeight))
                return "its rest weight is not in ratio with its partner's";
            return (SameWeight(k) ? null : LeavesRatio(analysis, renderer, mine, partner)) ?? "its curve is not a constant multiple of its partner's";
        }

        private static Mesh Build(Mesh mesh, Dictionary<int, int> into, Dictionary<int, float> scales) => MeshCopy.Edited(mesh, copy =>
        {
            int count = mesh.vertexCount;
            copy.ClearBlendShapes();
            Vector3[] mv = new Vector3[count], mn = new Vector3[count], mt = new Vector3[count];
            // In the order `into` enumerates them (the order their deltas are summed).
            var partners = into.ToLookup(p => p.Value, p => p.Key);
            foreach (var (shape, f, dv, dn, dt) in MeshCopy.Frames(mesh, s => !into.ContainsKey(s)))
            {
                foreach (int merged in partners[shape])
                {
                    mesh.GetBlendShapeFrameVertices(merged, f, mv, mn, mt); // Same frame weights: frame f matches frame f.
                    // The host's curve drives the result, so a partner's deltas enter scaled by its ratio k (1 when it always held the same weight).
                    float k = scales.TryGetValue(merged, out var scale) ? scale : 1f;
                    for (int v = 0; v < count; v++) { dv[v] += k * mv[v]; dn[v] += k * mn[v]; dt[v] += k * mt[v]; }
                }
                MeshCopy.AddFrame(copy, mesh, shape, f, dv, dn, dt);
            }
        });
    }
}
