using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Merges skinned bones that never move relative to their parent into the parent: fewer bones and transforms. The slot names the parent, its bind
    // pose becomes (the bone's fixed local matrix) x (the old bind pose): the same skinning matrix, multiplied in another order. One more float
    // rounding: accepted as for static mesh merging, at most 1/255 per colour channel (agreed by the project owner).
    // A bone qualifies when:
    // - no children (leaves first; a parent whose children all went is tried again), no component but its Transform (active or not: a bone drives
    //   skinning either way), not a humanoid bone or the first of several objects sharing an animated path, not under an Arclight Exclude component;
    // - nothing moves it locally or changes its scale (animation, constraints, physics, PhysBones, Head Chop), nothing animates its activeness, no
    //   animation curve takes it or its object as a value;
    // - only skinned renderers refer to it, through their bone lists (not as root bone or probe anchor); each has no Cloth, no animation swaps its
    //   mesh, and all users of the mesh have the very same bone list (edited once, the mesh stays shared; a mesh copy per bone list costs more than
    //   the bone saves);
    // - no such renderer has Update When Offscreen on while Unity sorts it by the centre of its box: Unity then measures the box along the axes of
    //   the bones, so a bone turned another way moves the centre.
    internal sealed class BoneMerger : Pass
    {
        // One mesh and its renderers, all with the same bones in the same slots.
        private sealed class Skin { public Mesh Mesh; public List<SkinnedMeshRenderer> Users; public Transform[] Bones; public Matrix4x4[] Poses; public bool Changed; }

        internal override void Run(Edit edit)
        {
            var avatar = edit.Avatar;
            var kept = avatar.Humanoid;
            kept.UnionWith(avatar.FirstNamesakes());
            // Only bind poses change: no matter to what builds on the vertices.
            var skins = edit.Meshes(Tie.Particles | Tie.PropertyBlock | Tie.ReadWriteOff).Where(u => u.All(r => r is SkinnedMeshRenderer))
                .Select(u => new Skin { Mesh = u.Key, Users = u.Cast<SkinnedMeshRenderer>().ToList(), Bones = ((SkinnedMeshRenderer)u.First()).bones, Poses = u.Key.bindposes })
                .Where(s => s.Poses.Length == s.Bones.Length && s.Users.All(r => r.bones.SequenceEqual(s.Bones))).ToList();
            var skinned = new HashSet<Component>(skins.SelectMany(s => s.Users));
            skinned.ExceptWith(BoundsUnifier.SortedByBox(avatar).Where(r => r is SkinnedMeshRenderer skin && skin.updateWhenOffscreen));
            var gone = new HashSet<Transform>();
            bool Mergeable(Transform bone) => bone != avatar.Root.transform && bone.IsChildOf(avatar.Root.transform) && bone.Cast<Transform>().All(gone.Contains) && !kept.Contains(bone) &&
                bone.GetComponents<Component>().Length == 1 && !Exclusions.Excluded(bone) && !avatar.MovesLocally(bone) && !avatar.ScaleChanges(bone) && !avatar.IsAnimated(bone.gameObject) &&
                !avatar.AnimatedObjectValues.Contains(bone) && !avatar.AnimatedObjectValues.Contains(bone.gameObject) &&
                avatar.ReferencesTo(bone).All(c => skinned.Contains(c) && ((SkinnedMeshRenderer)c).rootBone != bone && ((SkinnedMeshRenderer)c).probeAnchor != bone) &&
                !avatar.ReferencesTo(bone.gameObject).Any(c => c.gameObject != bone.gameObject);
            // A removed bone can leave its parent childless, which can then go too.
            for (int before = -1; before != gone.Count;)
            {
                before = gone.Count;
                foreach (var bone in skins.SelectMany(s => s.Bones).Where(b => b).Distinct().ToList())
                {
                    if (!Mergeable(bone)) continue;
                    var local = Matrix4x4.TRS(bone.localPosition, bone.localRotation, bone.localScale);
                    foreach (var skin in skins)
                        for (int i = 0; i < skin.Bones.Length; i++)
                            if (skin.Bones[i] == bone) { skin.Poses[i] = local * skin.Poses[i]; skin.Bones[i] = bone.parent; skin.Changed = true; }
                    gone.Add(bone);
                }
            }
            foreach (var skin in skins.Where(s => s.Changed))
            {
                var copy = MeshCopy.Edited(skin.Mesh, edited => edited.bindposes = skin.Poses);
                foreach (var renderer in skin.Users) edit.Draw(renderer, copy, skin.Bones);
            }
            foreach (var bone in gone.Where(b => !gone.Contains(b.parent))) edit.Remove(bone.gameObject);
            if (gone.Count > 0) edit.Say("Merged " + OptimizationLog.Plural(gone.Count, "bone that never moves relative to its parent", "bones that never move relative to their parent") + " into it (colours may differ by at most 1/255).");
        }
    }
}
