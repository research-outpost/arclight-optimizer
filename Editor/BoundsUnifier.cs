using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Every skinned mesh gets the Hips as root bone and one shared box, Update When Offscreen off. Unity skips a skinned mesh whose box is entirely
    // off screen: too small a box (the common 1x1x1) makes meshes vanish in close framings; different boxes or root bones prevent merging.
    // Box: cube around the Hips, half-size = proven reach. A vertex skinned to bone b is never farther than: chain from the nearest joint at or above
    // b that can move to the Hips + vertex distance from that joint + its largest blend shape offsets, whatever joints rotate to (each part stretched
    // by the uneven scales of what it hangs on; see Stretch). Holds for every vertex of every qualifying mesh, also switched-off ones, so nothing
    // visible is culled.
    // A mesh keeps its own bounds when:
    // - a bone between it and the Hips is constrained, moved by physics, animated in position or scale, or in a PhysBone that can stretch (reach not
    //   fixed);
    // - it has no bones;
    // - Cloth simulates it or a particle system emits from it (both work in root bone space);
    // - it samples probes without an anchor (bounds centre is then its lighting point);
    // - its root bone is not the Hips and a material reads object-space positions or is not audited free of them (the root bone defines that space;
    //   see MaterialReason), or only one of the two bones is mirrored;
    // - it and another renderer of the avatar draw above queue 2500, where Unity sorts by box centre.
    // A setting because it changes culling (meshes can draw when just off screen).
    internal sealed class BoundsUnifier : Pass
    {
        internal override bool On(Settings settings) => settings.Meshes && settings.UnifiedBounds;

        private const float Margin = 1.1f;

        internal override void Run(Edit edit)
        {
            int changed = 0;
            var kept = new List<string>();
            var analysis = edit.Avatar;
            var root = analysis.Root;
            var hips = Human(root, HumanBodyBones.Hips);
            var scale = hips ? hips.lossyScale : Vector3.zero;
            // Keeps every mesh as it is.
            string none = !hips ? "the avatar has no humanoid Hips"
                : Mathf.Min(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z)) < 1e-6f ? "the Hips are scaled flat" : null;
            var distances = Distances(analysis);
            var sorted = SortedByBox(analysis);
            var picked = new List<SkinnedMeshRenderer>();
            float radius = 0;
            foreach (var renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!renderer.sharedMesh || Exclusions.Excluded(renderer)) continue;
                bool probes = RendererSettings.SamplesProbes(renderer);
                string why = none ?? MeshUsers.WhyRootKept(renderer, analysis) ?? (probes && !renderer.probeAnchor ? "no probe anchor"
                    : sorted.Contains(renderer) ? "see-through, and drawn in order of distance with another renderer"
                    : !SameSide(renderer.rootBone ? renderer.rootBone : renderer.transform, hips, analysis) ? "only one of its root bone and the Hips is mirrored or can become so, or its root bone is scaled flat"
                    : MaterialReason(renderer, hips, analysis.ShownMaterials(renderer), AnimatedRange(analysis, renderer)));
                float reach = why == null ? Reach(renderer, hips, analysis, distances, out why) : 0;
                if (why != null) { kept.Add(renderer.name + " (" + why + ")"); continue; }
                picked.Add(renderer);
                radius = Mathf.Max(radius, reach);
            }
            var bounds = radius > 0 ? Around(hips, radius) : default;
            foreach (var renderer in picked.Where(r => radius > 0))
            {
                if (renderer.rootBone == hips && !renderer.updateWhenOffscreen && renderer.localBounds == bounds) continue;
                edit.Change(renderer, () => { renderer.rootBone = hips; renderer.updateWhenOffscreen = false; renderer.localBounds = bounds; });
                changed++;
            }
            if (changed > 0)
                edit.Say("Gave " + OptimizationLog.Plural(changed, "skinned mesh", "skinned meshes") + " one " + (radius * Margin * 2).ToString("0.00") +
                    " m box covering every pose, so nothing vanishes up close and meshes can merge; meshes may draw when just off screen." +
                    (kept.Count > 0 ? " Kept their own bounds: " + OptimizationLog.FirstNames(kept, 20) + "." : ""));
            else if (kept.Count > 0) // Setting on and nothing moved: say why, or it looks as if it did not run.
                edit.Say("Unified Bounds changed nothing: " + OptimizationLog.Plural(kept.Count, "skinned mesh keeps", "skinned meshes keep") + " their own bounds: " +
                    OptimizationLog.FirstNames(kept, 20) + ".");
        }

        // Renderers Unity draws in order of distance to their box centres; none when there is only one.
        internal static HashSet<Component> SortedByBox(AvatarAnalysis analysis)
        {
            var sorted = new HashSet<Component>(analysis.Root.GetComponentsInChildren<Renderer>(true).Where(r => analysis.ShownMaterials(r).Any(m => m && m.renderQueue > 2500)));
            return sorted.Count > 1 ? sorted : new HashSet<Component>();
        }

        internal static Transform Human(GameObject root, HumanBodyBones bone)
        {
            var animator = root.GetComponent<Animator>();
            return animator && animator.isHuman ? animator.GetBoneTransform(bone) : null;
        }

        // Upper bound in metres on the distance between two transforms, whatever the joints between and above turn to: path length through the
        // hierarchy, each step stretched by what it hangs on. Null when a step is not fixed.
        internal static Func<Transform, Transform, float?> Distances(AvatarAnalysis analysis)
        {
            var free = FreeTransforms(analysis);
            var hips = Human(analysis.Root, HumanBodyBones.Hips);
            if (hips) free.Add(hips); // Sitting, crouching and tracking move them.
            var steps = new Dictionary<Transform, float?>();
            float? Step(Transform t)
            {
                if (steps.TryGetValue(t, out var known)) return known;
                // VRC Head Chop is no matter: factors clamped to 0..1, so it only brings things closer.
                bool still = t.parent && !free.Contains(t) &&
                    !analysis.IsAnimated(t, p => p.StartsWith("m_LocalPosition", StringComparison.Ordinal) || p.StartsWith("m_LocalScale", StringComparison.Ordinal));
                return steps[t] = still ? Vector3.Distance(t.position, t.parent.position) * Stretch(t.parent) : (float?)null;
            }
            return (a, b) =>
            {
                float length = 0;
                foreach (var (from, to) in new[] { (a, b), (b, a) })
                    for (var t = from; !to.IsChildOf(t); t = t.parent) // Up to where the two meet.
                    {
                        if (!(Step(t) is float step)) return null;
                        length += step;
                    }
                return length;
            };
        }

        // Holds everything within radius metres of centre, however it turns. Uneven scales above can squash the box; the radius must allow for that
        // (Reach does).
        internal static Bounds Around(Transform centre, float radius)
        {
            var scale = centre.lossyScale;
            return new Bounds(Vector3.zero, new Vector3(1 / Mathf.Abs(scale.x), 1 / Mathf.Abs(scale.y), 1 / Mathf.Abs(scale.z)) * (radius * Margin * 2));
        }

        // Both frames mirrored or neither, whatever plays: Unity turns a mesh's faces inside out in a mirrored frame. Also false for a frame scaled
        // flat.
        internal static bool SameSide(Transform a, Transform b, AvatarAnalysis analysis) =>
            Math.Sign(a.localToWorldMatrix.determinant) * Math.Sign(b.localToWorldMatrix.determinant) > 0 && !analysis.MirrorsRelative(a, b);

        // Why the materials this mesh can draw (slots and animation-swapped) tie it to its root bone, or null. Vertices render in the root bone's
        // space (the renderer's own transform when none), so repointing it moves object-space effects (dissolve position modes, AudioLink mode 5):
        // only materials audited free of those may switch frames. A mesh already in the Hips' frame only gets new bounds, which no material sees.
        // animated: what animation can write into the material properties (see AnimatedRange); a switch a clip can turn on counts as on.
        internal static string MaterialReason(SkinnedMeshRenderer renderer, Transform hips, IEnumerable<Material> materials,
            Func<string, (float Min, float Max)?> animated = null)
        {
            if ((renderer.rootBone ? renderer.rootBone : renderer.transform) == hips) return null;
            string why = null;
            foreach (var material in materials)
            {
                if (!material || RigidAccessoryConverter.ObjectSpaceSafe(material, animated)) continue;
                // Audited lilToon fails only for a position effect that is on or that an animation can turn on. Other shaders are not known to read
                // object space, only not known to be free of it: say which it is.
                if (VertexStreamStripper.IsAuditedLilToonShader(material.shader, out _))
                    return RigidAccessoryConverter.ObjectSpaceSafe(material) ? "an animation can switch on an object-space effect" : "a material reads object-space positions";
                why = "a shader not audited for object-space effects, and a root bone other than the Hips";
            }
            return why;
        }

        // What animation can write into a material property, named without "material." ("_AudioLinkUVMode", "_DissolveParams.x"); a material curve
        // reaches every material the renderer draws. Null: no curve binds it. Span of the values when every curve holds one value; everything when a
        // curve moves or adds to others.
        internal static Func<string, (float Min, float Max)?> AnimatedRange(AvatarAnalysis analysis, Renderer renderer) => property =>
        {
            (float Min, float Max)? range = null;
            foreach (var binding in analysis.BindingsOn(renderer, p => p == "material." + property))
            {
                var keys = binding.FloatCurve?.keys;
                if (keys == null || keys.Length == 0 || binding.Summed ||
                    keys.Any(k => k.value != keys[0].value || !CurveFacts.Flat(k.inTangent) || !CurveFacts.Flat(k.outTangent)))
                    return (float.NegativeInfinity, float.PositiveInfinity);
                float value = keys[0].value;
                range = range == null ? (value, value) : (Mathf.Min(range.Value.Min, value), Mathf.Max(range.Value.Max, value));
            }
            return range;
        };

        // Farthest any vertex can get from centre, or why that is unknown.
        internal static float Reach(SkinnedMeshRenderer renderer, Transform centre, AvatarAnalysis analysis, Func<Transform, Transform, float?> distances, out string why)
        {
            why = null;
            var mesh = renderer.sharedMesh;
            if (!mesh.isReadable) { why = "mesh not readable"; return 0; }
            var bones = renderer.bones;
            var bindposes = mesh.bindposes;
            if (bones.Length == 0 || bindposes.Length < bones.Length) { why = "no bones"; return 0; }
            if (!StoredWeights.Plain(mesh)) { why = "bone weights that do not add up to 1 or are out of order"; return 0; }

            // Per vertex, sum of every blend shape's largest offset (mesh space): no weights between 0 and 1 reach farther.
            var vertices = mesh.vertices;
            var shapes = new float[vertices.Length];
            var deltas = new Vector3[vertices.Length];
            for (int s = 0; s < mesh.blendShapeCount; s++)
            {
                var largest = new float[vertices.Length];
                for (int f = 0; f < mesh.GetBlendShapeFrameCount(s); f++)
                {
                    mesh.GetBlendShapeFrameVertices(s, f, deltas, null, null);
                    for (int i = 0; i < deltas.Length; i++) largest[i] = Mathf.Max(largest[i], deltas[i].magnitude);
                }
                for (int i = 0; i < shapes.Length; i++) shapes[i] += largest[i];
            }

            var matrices = new Matrix4x4[bones.Length];
            var scales = new float[bones.Length];
            var reaches = new float?[bones.Length];
            var joints = new Vector3[bones.Length];
            var stretch = new float[bones.Length];
            for (int b = 0; b < bones.Length; b++)
            {
                if (!bones[b]) continue;
                matrices[b] = bones[b].localToWorldMatrix * bindposes[b];
                scales[b] = Mathf.Max(matrices[b].GetColumn(0).magnitude, matrices[b].GetColumn(1).magnitude, matrices[b].GetColumn(2).magnitude);
                // What never moves against its parent stays as far from the parent's joint as now, whatever its own pivot's rotation.
                var joint = bones[b];
                while (joint.parent && !centre.IsChildOf(joint) && !analysis.MovesLocally(joint)) joint = joint.parent;
                joints[b] = joint.position;
                // Uneven scales above the centre, up to where the joint's way joins, can squash the box but not what hangs on the joint.
                float squash = Stretch(centre.parent, joint);
                reaches[b] = distances(joint, centre) * squash;
                stretch[b] = Stretch(bones[b]) * squash;
            }

            float reach = 0;
            var perVertex = mesh.GetBonesPerVertex();
            var weights = mesh.GetAllBoneWeights();
            for (int i = 0, w = 0; i < vertices.Length; i++)
            {
                int count = perVertex.Length > i ? perVertex[i] : 0;
                for (int k = 0; k < count; k++, w++)
                {
                    var weight = weights[w];
                    if (weight.weight <= 0) continue;
                    int b = weight.boneIndex;
                    if (b >= bones.Length || !bones[b]) { why = "a missing bone"; return 0; }
                    if (!reaches[b].HasValue) { why = bones[b].name + " can move freely or is outside " + centre.name; return 0; }
                    if (float.IsInfinity(stretch[b])) { why = bones[b].name + " is scaled flat"; return 0; }
                    float distance = reaches[b].Value + Vector3.Distance(matrices[b].MultiplyPoint3x4(vertices[i]), joints[b]) * stretch[b] + scales[b] * shapes[i] * stretch[b];
                    reach = Mathf.Max(reach, distance);
                }
            }
            return reach;
        }

        // How much longer an offset below this transform can get when joints above turn: 1 when all scales up to the root are uniform (rotation keeps
        // lengths). beside: only up to where the way from there joins.
        internal static float Stretch(Transform transform, Transform beside = null)
        {
            float factor = 1;
            for (; transform && !(beside && beside.IsChildOf(transform)); transform = transform.parent)
            {
                var s = transform.localScale;
                float max = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z)), min = Mathf.Min(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
                if (max > min) factor *= max / min;
            }
            return factor;
        }

        // Movable by more than joint rotation: constraint, raycast and IK targets, physics bodies and joints, PhysBone chains that can stretch.
        private static HashSet<Transform> FreeTransforms(AvatarAnalysis analysis)
        {
            var free = new HashSet<Transform>();
            foreach (var component in analysis.Root.GetComponentsInChildren<Component>(true))
            {
                if (!component) continue;
                if (component is Rigidbody || component is Joint) { free.Add(component.transform); continue; }
                free.UnionWith(analysis.Moved(component));
            }
            foreach (var physBone in analysis.PhysBones.All)
                using (var serialized = new SerializedObject(physBone))
                    if ((serialized.FindProperty("maxStretch")?.floatValue ?? 1f) > 0) free.UnionWith(analysis.PhysBones.Chain(physBone));
            return free;
        }
    }
}
