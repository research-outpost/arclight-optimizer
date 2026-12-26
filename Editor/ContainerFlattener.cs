using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Removes empty containers: only a Transform, local position 0, rotation identity, scale 1 (compared exactly), always active. Children move to
    // its parent with the same local values and world matrices (one transform fewer to update).
    // Only when nothing can tell the difference:
    // - nothing animates or references it; not a humanoid bone of any Animator, an ancestor of one, or inside a PhysBone chain (which simulates every
    //   transform below its root);
    // - not above an object a VRC Animator Play Audio behaviour names by path;
    // - nothing at or below it is under Arclight Exclude (its children would move);
    // - every animation path still names exactly what it did: paths through it are rewritten, no other path starts to match (a dead path finding an
    //   object) or becomes ambiguous; a moved child never shares a name with its new siblings, and an object named Body stays in its container: dance
    //   worlds animate the path "Body" of every avatar;
    // - not below a legacy Animation component (its clips are not rewritten here) or an Animator with a generic Avatar asset.
    // Children take the container's place in sibling order.
    internal sealed class ContainerFlattener : Pass
    {
        internal override void Run(Edit edit)
        {
            var analysis = edit.Avatar;
            if (analysis.PlayAudioTargets == null) return;
            var root = analysis.Root;
            // A generic Avatar binds by path, a humanoid one by its bones.
            var animators = root.GetComponentsInChildren<Animator>(true);
            var fixedPaths = root.GetComponentsInChildren<Animation>(true).Select(a => a.transform)
                .Concat(animators.Where(a => a.avatar && !a.avatar.isHuman).Select(a => a.transform)).ToList();
            // Also curves for a component the object lacks: a sweep can have taken an Animator with its curves.
            var curvePaths = analysis.CurvePaths.Where(c => c.Owner).ToList();
            var named = new HashSet<Transform>(curvePaths.SelectMany(c => analysis.Resolved(c.Owner, c.Path)));
            var humanoid = analysis.Humanoid;
            var audio = analysis.PlayAudioTargets;

            bool Qualifies(Transform t) => t != root.transform && t.childCount > 0 && t.GetComponents<Component>().Length == 1 &&
                t.gameObject.activeSelf && Exact(t.localPosition, Vector3.zero) && Exact(t.localScale, Vector3.one) &&
                t.localRotation.x == 0 && t.localRotation.y == 0 && t.localRotation.z == 0 && t.localRotation.w == 1 &&
                !t.GetComponentsInChildren<Transform>(true).Any(c => Exclusions.Excluded(c.gameObject)) && !named.Contains(t) && !fixedPaths.Any(t.IsChildOf) &&
                analysis.ReferencesTo(t).Count == 0 && analysis.ReferencesTo(t.gameObject).Count == 0 &&
                !humanoid.Any(h => h.IsChildOf(t)) && !analysis.PhysBones.InChain(t) && !audio.Any(a => a.IsChildOf(t));

            // Deepest first, on the resulting hierarchy.
            var flattened = new HashSet<Transform>();
            IEnumerable<Transform> Children(Transform t) => t.Cast<Transform>().SelectMany(c => flattened.Contains(c) ? Children(c) : new[] { c });
            foreach (var container in root.GetComponentsInChildren<Transform>(true).Where(Qualifies).OrderByDescending(Depth))
            {
                var moved = Children(container).Select(c => c.name).ToList();
                var siblings = Children(container.parent).Where(c => c != container).Select(c => c.name).ToList();
                if (moved.Distinct().Count() != moved.Count || moved.Any(siblings.Contains) || moved.Contains("Body")) continue;
                flattened.Add(container);
            }
            if (flattened.Count == 0) return;

            // Every curve must name the same objects afterwards.
            IEnumerable<Transform> After(Transform owner, string path) => AvatarAnalysis.Resolve(owner, path, Children);
            string NewPath(Transform owner, Transform target)
            {
                var names = new List<string>();
                for (var t = target; t && t != owner; t = t.parent) if (!flattened.Contains(t)) names.Add(t.name);
                names.Reverse();
                return string.Join("/", names);
            }
            // Avatar Masks name transforms by path too: same rules, but an entry for a container itself is dropped (nothing animates it).
            var moves = new Dictionary<(Transform, string), string>();
            foreach (var (owner, path) in curvePaths.Concat(analysis.MaskPaths.Select(m => (m.Owner, m.Path))))
            {
                if (flattened.Contains(owner)) return;
                var before = AvatarAnalysis.Resolve(owner, path).ToList();
                if (before.Count == 1 && flattened.Contains(before[0])) { moves[(owner, path)] = null; continue; }
                if (before.Any(flattened.Contains)) return;
                string next = path;
                if (before.Count == 1 && flattened.Any(f => before[0].IsChildOf(f) && f.IsChildOf(owner))) moves[(owner, path)] = next = NewPath(owner, before[0]);
                if (!After(owner, next).OrderBy(t => t.GetInstanceID()).SequenceEqual(before.OrderBy(t => t.GetInstanceID()))) return;
            }
            if (analysis.Bindings.Any(b => b.Fixed && moves.ContainsKey((b.Owner, b.Curve.path)))) return;
            if (analysis.MaskPaths.Any(m => m.Mask is AvatarMask && moves.TryGetValue((m.Owner, m.Path), out string to) && to != null)) return; // One of OtherControllers.
            // A mask several objects use has one path for all.
            if (analysis.MaskPaths.GroupBy(m => (m.Mask, m.Path)).Any(m => m.Select(u => moves.TryGetValue((u.Owner, u.Path), out string to) ? to : u.Path).Distinct().Skip(1).Any())) return;
            if (moves.Count > 0) edit.MovePaths((owner, path) => moves.TryGetValue((owner, path), out string next) ? next : path);
            foreach (var container in flattened.OrderByDescending(Depth))
            {
                var children = new List<Transform>();
                edit.Do(container, () =>
                {
                    int index = container.GetSiblingIndex();
                    foreach (var child in container.Cast<Transform>().ToList())
                    {
                        children.Add(child);
                        child.SetParent(container.parent, false);
                        child.SetSiblingIndex(index++);
                    }
                }, () =>
                {
                    for (int i = 0; i < children.Count; i++) { children[i].SetParent(container, false); children[i].SetSiblingIndex(i); }
                });
                edit.Remove(container.gameObject);
            }
            edit.Say("Removed " + OptimizationLog.Plural(flattened.Count, "empty container object") + " with an identity transform; their children sit on the parent with the same world transforms.");
        }

        private static int Depth(Transform t) { int d = 0; for (var p = t.parent; p; p = p.parent) d++; return d; }
        // Unity's == on vectors and quaternions allows a small error.
        private static bool Exact(Vector3 a, Vector3 b) => a.x == b.x && a.y == b.y && a.z == b.z;
    }
}
