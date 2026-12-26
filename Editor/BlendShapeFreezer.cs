using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Bakes shapes nothing can change into the mesh, and drops shapes that move nothing.
    // - Frozen: no clip animates it (or only to the weight it has), VRChat does not drive it (visemes, eyelids), and all renderers of the mesh have
    //   it at one weight. Its delta is added to positions, normals and tangents, as Unity's skinning does. Multi-frame shapes follow Unity's
    //   piecewise interpolation; a weight outside the frame range keeps the shape.
    // - Removed: every frame is zero, unless VRChat drives it (a clip animating it then animates nothing, as before).
    // - Kept: shapes MMD worlds animate by name on the root "Body" mesh; everything on meshes with Cloth, meshes an animation swaps in or another
    //   component uses, and renderers referenced by a component other than the avatar descriptor or a particle system.
    // The descriptor's eyelid indices are renumbered. Nothing changes when the avatar's animation cannot be read.
    internal sealed class BlendShapeFreezer : Pass
    {
        internal sealed class Result { public int Frozen, Removed; public long Bytes; }

        internal Action<Edit, Result> Tell = (edit, done) => { };

        // MMD dance worlds animate these on a mesh named "Body" at the avatar root (Avatar Optimizer's list of the Yi MMD World and Xoriu sheets).
        internal static readonly HashSet<string> MmdShapes = new HashSet<string>(StringComparer.Ordinal)
        {
            "a", "Ah", "あ", "i", "Ch", "い", "u", "U", "う", "e", "E", "え", "o", "Oh", "お", "Niyari", "Grin", "にやり",
            "Mouse_2", "∧", "Wa", "ワ", "Omega", "ω", "Mouse_1", "▲", "MouseUP", "Mouth Horn Raise", "口角上げ", "MouseDW",
            "Mouth Horn Lower", "口角下げ", "MouseWD", "Mouth Side Widen", "口横広げ", "n", "ん", "Niyari2", "にやり２",
            "a 2", "あ２", "□", "ω□", "Smile", "にっこり", "Pero", "ぺろっ", "Bero-tehe", "てへぺろ", "Bero-tehe2", "てへぺろ２",
            "Blink", "まばたき", "Blink Happy", "笑い", "> <", "Close><", "はぅ", "EyeSmall", "Pupil", "瞳小", "Wink-c",
            "Wink 2 Right", "ｳｨﾝｸ２右", "Wink-b", "Wink 2", "ウィンク２", "Wink", "ウィンク", "Wink-a", "Wink Right", "ウィンク右",
            "Howawa", "Calm", "なごみ", "Jito-eye", "Stare", "じと目", "Ha!!!", "Surprised", "びっくり", "Kiri-eye", "Slant",
            "ｷﾘｯ", "EyeHeart", "Heart", "はぁと", "EyeStar", "Star Eye", "星目", "EyeFunky", "恐ろしい子！", "O O", "はちゅ目",
            "EyeSmall-v", "瞳縦潰れ", "EyeUnderli", "光下", "EyHi-Off", "ハイライト消", "EyeRef-off", "映り込み消", "Smily",
            "Cheerful", "にこり", "Up", "Upper", "上", "Down", "Lower", "下", "Serious", "真面目", "Trouble", "Sadness", "困る",
            "Get angry", "Anger", "怒り", "Front", "前", "Joy", "喜び", "Wao!?", "わぉ!?", "Howawa ω", "なごみω", "Wail",
            "悲しむ", "Hostility", "敵意", "Blush", "照れ", "ToothAnon", "歯無し下", "ToothBnon", "歯無し上", "涙"
        };

        private static bool AnimatedOnlyTo(AvatarAnalysis analysis, SkinnedMeshRenderer renderer, string shape, float weight)
        {
            if (analysis.BlendShapeDrivenByPlatform(renderer, shape)) return false;
            var bindings = analysis.BindingsOn(renderer, p => p == "blendShape." + shape).ToList();
            // Summed curves (additive, or a non-normalized Direct tree) add their value: only 0 leaves the weight unchanged.
            return bindings.Count > 0 && bindings.All(b => b.FloatCurve != null && b.FloatCurve.keys.Length > 0 && (!b.Summed || weight == 0) && !analysis.Doubles(b, renderer) &&
                b.FloatCurve.keys.All(k => k.value == weight && CurveFacts.Flat(k.inTangent) && CurveFacts.Flat(k.outTangent)));
        }

        // keepMmdShapes: the component's MMD Support setting.
        internal override void Run(Edit edit)
        {
            var result = new Result();
            var analysis = edit.Avatar;
            var root = analysis.Root;
            var plans = new Dictionary<Mesh, (List<SkinnedMeshRenderer> Renderers, Dictionary<int, float> Freeze, HashSet<int> Remove)>();
            foreach (var users in edit.Meshes(Tie.Particles | Tie.PropertyBlock))
            {
                var mesh = users.Key;
                if (mesh.blendShapeCount == 0 || !users.All(r => r is SkinnedMeshRenderer && analysis.ReferencesTo(r).All(c => Descriptor.Is(c) || c is ParticleSystem))) continue;
                var renderers = users.Cast<SkinnedMeshRenderer>().ToList();
                bool mmdBody = edit.Settings.KeepMmdShapes && renderers.Any(r => r.name == "Body" && r.transform.parent == root.transform);
                bool faceTracking = renderers.Any(analysis.IsNativeFaceTrackingMesh);
                bool emits = renderers.Any(r => analysis.ReferencesTo(r).Any(c => c is ParticleSystem));
                var freeze = new Dictionary<int, float>();
                var remove = new HashSet<int>();
                for (int shape = 0; shape < mesh.blendShapeCount; shape++)
                {
                    string name = mesh.GetBlendShapeName(shape);
                    bool driven = renderers.Any(r => analysis.BlendShapeDrivenByPlatform(r, name)) || mmdBody && MmdShapes.Contains(name);
                    if (driven) continue;
                    // On a native face tracking mesh a stack like FermataFT fails the build when a shape a clip names is gone, even one that moves
                    // nothing. Shapes that clips only hold in place go together with their curves. Shapes VRChat writes itself were kept above.
                    if (faceTracking && renderers.Any(r => analysis.BlendShapeAnimated(r, name) && !(AnimatedOnlyTo(analysis, r, name, r.GetBlendShapeWeight(shape)) &&
                        analysis.BindingsOn(r, p => p == "blendShape." + name).All(b => !b.Fixed && AvatarAnalysis.ResolveSingle(b.Owner, b.Curve.path) != null)))) continue;
                    if (IsZero(mesh, shape)) { remove.Add(shape); continue; }
                    float weight = renderers[0].GetBlendShapeWeight(shape);
                    if (renderers.Any(r => r.GetBlendShapeWeight(shape) != weight)) continue;
                    if (emits && weight != 0) continue; // Baking a shape at 0 moves no point a particle can start from.
                    if (weight != 0 && MeshCopy.Compressed(mesh)) continue; // Rounds vertices, but not what a shape adds to them.
                    // Animated only to its own weight: the animator can write nothing else (interpolation of equal values, or the Write Defaults
                    // value; curves that add must be 0). Its curves then animate a missing shape, which changes nothing.
                    if (renderers.Any(r => analysis.BlendShapeAnimated(r, name) && !AnimatedOnlyTo(analysis, r, name, weight))) continue;
                    if (Frames(mesh, shape, weight) == null) continue;
                    freeze[shape] = weight;
                }
                if (freeze.Count + remove.Count > 0) plans.Add(mesh, (renderers, freeze, remove));
            }

            // An optimizer that joins meshes later renames shapes of one name, but only those it still finds. A curve whose shape is gone would then
            // drive another mesh's shape of that name, so such a shape stays.
            if (!edit.MeshesFinal)
            {
                bool Goes(Mesh mesh, int shape) => plans.TryGetValue(mesh, out var plan) && (plan.Freeze.ContainsKey(shape) || plan.Remove.Contains(shape));
                var staying = new HashSet<string>(MeshUsers.All(root).Where(u => u.Any(r => r is SkinnedMeshRenderer)).Select(u => u.Key).SelectMany(m => Enumerable.Range(0, m.blendShapeCount).Where(s => !Goes(m, s)).Select(m.GetBlendShapeName)), StringComparer.Ordinal);
                foreach (var pair in plans)
                    foreach (int shape in pair.Value.Freeze.Keys.Concat(pair.Value.Remove).ToList())
                    {
                        string name = pair.Key.GetBlendShapeName(shape);
                        if (!staying.Contains(name) || !pair.Value.Renderers.Any(r => analysis.BindingsOn(r, p => p == "blendShape." + name)
                            .Any(b => b.FloatCurve == null || b.FloatCurve.keys.Any(k => k.value != 0)))) continue;
                        pair.Value.Freeze.Remove(shape);
                        pair.Value.Remove.Remove(shape);
                    }
            }

            // Where curves go too, a clip must keep its length: the shape whose curve ends last stays unless something else ends as late.
            float End(AvatarAnalysis.Binding b) => b.FloatCurve != null && b.FloatCurve.length > 0 ? b.FloatCurve[b.FloatCurve.length - 1].time : 0;
            var dropped = new Dictionary<AvatarAnalysis.Binding, (Mesh Mesh, int Shape)>();
            foreach (var pair in plans.Where(p => p.Value.Renderers.Any(analysis.IsNativeFaceTrackingMesh)))
                foreach (int shape in pair.Value.Freeze.Keys.Concat(pair.Value.Remove))
                    foreach (var curve in pair.Value.Renderers.SelectMany(r => analysis.BindingsOn(r, p => p == "blendShape." + pair.Key.GetBlendShapeName(shape))))
                        dropped[curve] = (pair.Key, shape);
            foreach (var clip in analysis.Bindings.GroupBy(b => b.ClipKey))
            {
                var last = clip.Where(dropped.ContainsKey).OrderByDescending(End).FirstOrDefault();
                if (last == null || clip.Any(b => !dropped.ContainsKey(b) && End(b) >= End(last))) continue;
                var (mesh, shape) = dropped[last];
                plans[mesh].Freeze.Remove(shape);
                plans[mesh].Remove.Remove(shape);
                foreach (var stays in dropped.Where(d => d.Value == (mesh, shape)).Select(d => d.Key).ToList()) dropped.Remove(stays);
            }

            foreach (var pair in plans)
            {
                var mesh = pair.Key;
                var (renderers, freeze, remove) = pair.Value;
                // Unity may not draw a skinned mesh with neither bones nor blend shapes in the player.
                if (freeze.Count + remove.Count == mesh.blendShapeCount && (mesh.bindposes.Length == 0 || mesh.GetBonesPerVertex().Length == 0))
                {
                    if (remove.Count > 0) remove.Remove(remove.First()); else freeze.Remove(freeze.Keys.First());
                }
                if (freeze.Count + remove.Count == 0) continue;

                var copy = Build(mesh, freeze, remove);
                var kept = Enumerable.Range(0, mesh.blendShapeCount).Where(s => !freeze.ContainsKey(s) && !remove.Contains(s)).ToArray();
                foreach (var renderer in renderers)
                {
                    edit.Draw(renderer, copy, weights: kept.Select(renderer.GetBlendShapeWeight).ToArray());
                    Descriptor.MoveEyelids(edit, renderer, n => Array.IndexOf(kept, n));
                }
                result.Frozen += freeze.Count;
                result.Removed += remove.Count;
                result.Bytes += Size(mesh) - Size(copy);
                foreach (var curve in dropped.Where(d => d.Value.Mesh == mesh && !kept.Contains(d.Value.Shape))) edit.DropCurve(curve.Key);
            }
            if (result.Frozen + result.Removed > 0) Tell(edit, result);
        }

        private static bool IsZero(Mesh mesh, int shape)
        {
            bool Zero(Vector3[] deltas) => deltas.All(d => d.Equals(Vector3.zero));
            return MeshCopy.Frames(mesh, s => s == shape).All(f => Zero(f.Positions) && Zero(f.Normals) && Zero(f.Tangents));
        }

        // Null: the weight is outside what can be reproduced.
        internal static (int Frame, float Factor)[] Frames(Mesh mesh, int shape, float weight)
        {
            var frameWeights = new float[mesh.GetBlendShapeFrameCount(shape)];
            for (int f = 0; f < frameWeights.Length; f++) frameWeights[f] = mesh.GetBlendShapeFrameWeight(shape, f);
            return Frames(frameWeights, weight);
        }

        // On weights alone, to test malformed ones: Mesh.AddBlendShapeFrame refuses a weight that does not exceed the one before it.
        internal static (int Frame, float Factor)[] Frames(float[] frameWeights, float weight)
        {
            int count = frameWeights.Length;
            if (weight == 0) return Array.Empty<(int, float)>();
            if (count == 0) return null;
            if (count == 1)
            {
                float only = frameWeights[0];
                if (only <= 0) return null; // Unity assumes 100 for a lone frame; zero is malformed, not reproducible.
                if (weight < 0 || weight > only) return null; // VRChat clamps the weight there, this would not.
                return new[] { (0, weight / only) };
            }
            // Unity requires increasing frame weights; equal or decreasing ones cannot be interpolated, so the whole shape is refused, whichever
            // segment the weight falls in.
            for (int i = 1; i < count; i++)
                if (frameWeights[i] <= frameWeights[i - 1]) return null;
            float first = frameWeights[0], last = frameWeights[count - 1];
            if (first > 0 && weight >= 0 && weight < first) return new[] { (0, weight / first) };
            if (weight < first || weight > last) return null; // Extrapolation: not reproduced.
            for (int i = 1; i < count; i++)
            {
                float a = frameWeights[i - 1], b = frameWeights[i];
                if (weight <= b)
                {
                    float ratio = (weight - a) / (b - a);
                    return new[] { (i - 1, 1 - ratio), (i, ratio) };
                }
            }
            return null;
        }

        private static Mesh Build(Mesh mesh, Dictionary<int, float> freeze, HashSet<int> remove) => MeshCopy.Edited(mesh, copy =>
        {
            var vertices = mesh.vertices; var normals = mesh.normals; var tangents = mesh.tangents;
            bool hasNormals = normals.Length == vertices.Length, hasTangents = tangents.Length == vertices.Length;
            var dv = new Vector3[vertices.Length]; var dn = new Vector3[vertices.Length]; var dt = new Vector3[vertices.Length];
            foreach (var pair in freeze.OrderBy(p => p.Key))
                foreach (var (frame, factor) in Frames(mesh, pair.Key, pair.Value))
                {
                    mesh.GetBlendShapeFrameVertices(pair.Key, frame, dv, dn, dt);
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        vertices[i] += dv[i] * factor;
                        if (hasNormals) normals[i] += dn[i] * factor;
                        if (hasTangents) tangents[i] += (Vector4)(dt[i] * factor);
                    }
                }
            copy.ClearBlendShapes();
            copy.vertices = vertices;
            if (hasNormals) copy.normals = normals;
            if (hasTangents) copy.tangents = tangents;
            foreach (var (shape, frame, positions, normalDeltas, tangentDeltas) in MeshCopy.Frames(mesh, s => !freeze.ContainsKey(s) && !remove.Contains(s)))
                MeshCopy.AddFrame(copy, mesh, shape, frame, positions, normalDeltas, tangentDeltas);
        });

        // Approximate stored size: base vertex data plus, per frame, an index and three deltas per moved vertex (Unity stores shapes sparsely).
        private static long Size(Mesh mesh)
        {
            long entries = 0;
            foreach (var (_, _, v, n, t) in MeshCopy.Frames(mesh))
                for (int i = 0; i < v.Length; i++)
                    if (!v[i].Equals(Vector3.zero) || !n[i].Equals(Vector3.zero) || !t[i].Equals(Vector3.zero)) entries++;
            return MeshCopy.Bytes(mesh) + entries * 40;
        }
    }
}
