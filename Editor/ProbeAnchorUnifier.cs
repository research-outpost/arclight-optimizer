using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Gives every mesh renderer one anchor override: the Chest bone, else Spine, else Hips. Unity samples light and reflection probes at the anchor,
    // or at the bounds centre without one, so meshes can be lit differently where they meet (a seam between face and body). Meshes that differed only
    // by anchor can then merge. Changes lighting wherever an anchor moves (an accepted difference). Excluded objects, such as world-dropped props,
    // keep theirs.
    internal sealed class ProbeAnchorUnifier : Pass
    {
        internal override void Run(Edit edit)
        {
            var animator = edit.Avatar.Root.GetComponent<Animator>();
            if (!animator || !animator.isHuman) return;
            var anchor = new[] { HumanBodyBones.Chest, HumanBodyBones.Spine, HumanBodyBones.Hips }.Select(animator.GetBoneTransform).FirstOrDefault(t => t);
            if (!anchor) return;
            int changed = 0;
            foreach (var renderer in edit.Avatar.Root.GetComponentsInChildren<Renderer>(true))
            {
                if (!(renderer is SkinnedMeshRenderer || renderer is MeshRenderer) || renderer.probeAnchor == anchor || Exclusions.Excluded(renderer)) continue;
                edit.Change(renderer, () => renderer.probeAnchor = anchor);
                changed++;
            }
            if (changed > 0) edit.Say("Gave " + OptimizationLog.Plural(changed, "mesh", "meshes") + " the same lighting point (" + anchor.name + "), so they're lit alike and can merge.");
        }
    }
}
