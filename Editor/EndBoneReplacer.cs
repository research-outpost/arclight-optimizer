using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Replaces a PhysBone chain's end bones with its Endpoint Position: fewer transforms, fewer real bones for the solver. An end bone only gives its
    // parent a point to aim at; the endpoint is that point, as a virtual bone at the same local position. VRC.Dynamics evaluates curves at i /
    // (deepest index + e - 1) and the radius at i / (deepest index + e), e = 1 with an endpoint (VRCPhysBoneBase.CalcBoneRatio, CalcTransformRatio):
    // a level less plus the endpoint leaves both unchanged. A play mode test compares both chains.
    // A PhysBone qualifies when:
    // - no Endpoint Position yet, not under an Arclight Exclude component;
    // - every leaf of its chain (without ignored branches) is an end bone: its parent's only child, not the chain root, active, only a Transform,
    //   unit scale, identity rotation, no children, nothing referencing, animating or skinning to it, not a humanoid bone or the first of several
    //   objects sharing an animated path;
    // - it has only one end, or nobody can ever grab or pose it. A grab names the bone by its place in the chain's list, which goes branch by branch:
    //   without the first branch's end, the next branch's bones are numbered unlike on a version that keeps it (Quest), and players there could see
    //   another branch pulled. A single end is last in the list;
    // - all those end bones sit at exactly the same non-zero local position: the endpoint.
    // Model: Avatar Optimizer's ReplaceEndBoneWithEndpointPosition. It also skips overlapping chains, a set endpoint and a root outside the avatar,
    // and notes that with stretch or squish the end bone's transform can move, which matters only when something uses it. It averages positions
    // within 0.00001 and allows end bones at forks under rules per Multi-Child Type; Arclight needs equal positions and only children.
    internal sealed class EndBoneReplacer : Pass
    {
        internal override void Run(Edit edit)
        {
            var analysis = edit.Avatar;
            int count = 0, bones = 0;
            var kept = new HashSet<Transform>(analysis.Root.GetComponentsInChildren<SkinnedMeshRenderer>(true).SelectMany(r => r.bones).Where(b => b));
            kept.UnionWith(analysis.Humanoid);
            kept.UnionWith(analysis.FirstNamesakes());
            var physBones = analysis.PhysBones;
            // Chains that share a transform (nested or overlapping PhysBones) are left alone: removing one's end bones changes the other's chain.
            var owners = new Dictionary<Transform, int>();
            foreach (var t in physBones.All.SelectMany(physBones.Chain))
                owners[t] = owners.TryGetValue(t, out int n) ? n + 1 : 1;
            foreach (var physBone in physBones.All)
            {
                if (Exclusions.Excluded(physBone)) continue;
                var root = physBones.Root(physBone);
                if (!root.IsChildOf(analysis.Root.transform) || physBones.Chain(physBone).Any(t => owners[t] > 1)) continue;
                // An animation that writes these before the chain starts would see a different chain.
                if (analysis.IsAnimated(physBone, p => p.StartsWith("endpointPosition", StringComparison.Ordinal) ||
                    p.StartsWith("ignoreTransforms", StringComparison.Ordinal) || p.StartsWith("rootTransform", StringComparison.Ordinal))) continue;
                using (var serialized = new SerializedObject(physBone))
                {
                    var endpoint = serialized.FindProperty("endpointPosition");
                    if (endpoint == null || !Same(endpoint.vector3Value, Vector3.zero)) continue;
                    var chain = new HashSet<Transform>(physBones.Simulated(physBone));
                    var leaves = chain.Where(t => !t.Cast<Transform>().Any(chain.Contains)).ToList();
                    if (leaves.Count > 1 && new[] { "allowGrabbing", "allowPosing" }.Any(p => serialized.FindProperty(p)?.enumValueIndex != 0 || analysis.IsAnimated(physBone, q => q == p))) continue;
                    if (!leaves.All(leaf => EndBone(leaf, root, kept, analysis))) continue;
                    var position = leaves[0].localPosition;
                    if (Same(position, Vector3.zero) || leaves.Any(l => !Same(l.localPosition, position))) continue;
                    edit.Write(physBone, now => now.FindProperty("endpointPosition").vector3Value = position);
                    foreach (var leaf in leaves) edit.Remove(leaf.gameObject);
                    count++;
                    bones += leaves.Count;
                }
            }
            if (bones > 0) edit.Say("Replaced " + OptimizationLog.Plural(bones, "PhysBone end bone") + " on " + OptimizationLog.Plural(count, "PhysBone") + " with their Endpoint Position (the same virtual end point).");
        }

        private static bool Same(Vector3 a, Vector3 b) => a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z);

        private static bool EndBone(Transform leaf, Transform root, HashSet<Transform> kept, AvatarAnalysis analysis) =>
            leaf != root && leaf.parent && leaf.parent.childCount == 1 && leaf.childCount == 0 && leaf.gameObject.activeSelf &&
            leaf.GetComponents<Component>().Length == 1 && Same(leaf.localScale, Vector3.one) && leaf.localRotation.x == 0 && leaf.localRotation.y == 0 && leaf.localRotation.z == 0 && leaf.localRotation.w == 1 &&
            !Exclusions.Excluded(leaf) && !kept.Contains(leaf) &&
            !analysis.ReferencesTo(leaf).Any() && !analysis.ReferencesTo(leaf.gameObject).Any() &&
            !analysis.IsAnimated(leaf) && !analysis.IsAnimated(leaf.gameObject) &&
            !analysis.AnimatedObjectValues.Contains(leaf) && !analysis.AnimatedObjectValues.Contains(leaf.gameObject);
    }
}
