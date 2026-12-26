using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // PhysBones and constraints whose motion nobody can see.
    // - A PhysBone only moves the transforms below its root. It goes when none of them carries a component (renderer, collider, contact, constraint,
    //   another PhysBone...) or is referenced by anything but the PhysBone (a skinned renderer only references bones it weights, after BoneCleaner),
    //   and it reports no parameter to the animator. Not before another optimizer's merge: that changes which bones it merges, and so its rounding
    //   (one pixel at 96/255 on an avatar measured).
    // - Same for what a constraint moves (its target and everything below), plus: no humanoid bone, nothing inside a PhysBone chain, nothing
    //   referencing the constraint, at least one weighted source (without one, what it does is not proven).
    internal sealed class UnseenPhysBones : Pass
    {
        internal sealed class Result { public int PhysBones, Constraints; }

        internal Action<Edit, Result> Tell = (edit, done) => { };

        internal override void Run(Edit edit)
        {
            var avatar = edit.Avatar;
            var unseen = new HashSet<Component>(avatar.Root.GetComponentsInChildren<Component>(true).Where(c => c && !Exclusions.Excluded(c) && (PhysBones.Is(c)
                ? edit.MeshesFinal && ParameterCleaner.WrittenPrefix(c) == null && !avatar.PhysBones.NeedsExcludedWrite(c)
                : Constraints.Is(c) && !avatar.Targets(c).Contains(avatar.Root.transform) && Constraints.Weighted(c))));
            var moved = unseen.ToDictionary(c => c, c => (PhysBones.Is(c) ? avatar.PhysBones.Moved(c) : avatar.Targets(c).SelectMany(t => t.GetComponentsInChildren<Transform>(true))).ToList());
            var humanoid = avatar.Humanoid;
            bool Sees(Component c) => c && !unseen.Contains(c);
            bool Seen(Component mover) => moved[mover].Any(t => t.GetComponents<Component>().Any(c => !(c is Transform) && Sees(c)) ||
                    avatar.ReferencesTo(t).Any(Sees) || avatar.ReferencesTo(t.gameObject).Any(c => Sees(c) && c.gameObject != t.gameObject)) ||
                !PhysBones.Is(mover) && (avatar.ReferencesTo(mover).Any(Sees) || moved[mover].Any(humanoid.Contains) ||
                    avatar.PhysBones.All.Any(p => Sees(p) && avatar.PhysBones.Roots(p).Any(root => avatar.Targets(mover).Any(t => t.IsChildOf(root))))); // A chain reads its transforms.
            // Those that only see each other go together: what anything else sees stays, and may in turn see another.
            while (unseen.RemoveWhere(Seen) > 0) { }
            foreach (var physBone in unseen.Where(PhysBones.Is)) avatar.PhysBones.KeepIgnoredByOthers(physBone, edit);
            foreach (var mover in unseen) edit.Remove(mover);
            if (unseen.Count > 0) Tell(edit, new Result { PhysBones = unseen.Count(PhysBones.Is), Constraints = unseen.Count(c => !PhysBones.Is(c)) });
        }
    }
}
