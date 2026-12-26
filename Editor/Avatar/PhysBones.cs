using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // What each PhysBone reads, moves and ignores, by serialized field name (no SDK reference). Roots are remembered: every read opens a
    // SerializedObject, and the ignore lists compare every PhysBone with every other. Good until a pass adds a PhysBone or changes a Root Transform;
    // ones that are gone are left out.
    internal sealed class PhysBones
    {
        private readonly List<Component> found;
        private readonly Dictionary<Component, Transform> roots = new Dictionary<Component, Transform>();

        internal PhysBones(IEnumerable<Component> components) { found = components.Where(Is).ToList(); }

        internal static bool Is(Component component) => component && component.GetType().Name == "VRCPhysBone";

        internal IEnumerable<Component> All => found.Where(p => p);

        // Its own object when none is set or that one is gone.
        internal Transform Root(Component physBone)
        {
            if (!roots.TryGetValue(physBone, out var root) || !root)
                using (var serialized = new SerializedObject(physBone))
                    roots[physBone] = root = serialized.FindProperty("rootTransform")?.objectReferenceValue is Transform set && set ? set : physBone.transform;
            return root;
        }

        // Roots a clip can give it instead (see AvatarAnalysis.Swapped).
        internal Func<Component, IEnumerable<Transform>> OtherRoots = physBone => Enumerable.Empty<Transform>();

        internal IEnumerable<Transform> Roots(Component physBone) => OtherRoots(physBone).Prepend(Root(physBone)).Distinct();

        // Roots and everything below: a chain simulates every transform there, end bones included.
        internal Transform[] Chain(Component physBone) => Roots(physBone).SelectMany(r => r.GetComponentsInChildren<Transform>(true)).Distinct().ToArray();

        internal bool InChain(Transform transform) => All.Any(p => Roots(p).Any(transform.IsChildOf));

        // Ignored transforms move with their parents, so: the whole chain, minus the root when that stays still.
        internal IEnumerable<Transform> Moved(Component physBone)
        {
            var root = Root(physBone);
            return Roots(physBone).Skip(1).Any() || RootMoves(physBone) ? Chain(physBone) : Chain(physBone).Where(t => t != root);
        }

        internal IEnumerable<Transform> Simulated(Component physBone)
        {
            var ignored = Ignored(physBone);
            IEnumerable<Transform> From(Transform t) => t.Cast<Transform>().Where(c => !ignored.Contains(c)).SelectMany(From).Prepend(t);
            return From(Root(physBone));
        }

        // Its ignored transforms and, with Ignore Other Phys Bones, the roots of other PhysBones, enabled or not (SDK 3.8 and later).
        private HashSet<Transform> Ignored(Component physBone)
        {
            using (var serialized = new SerializedObject(physBone))
            {
                var list = serialized.FindProperty("ignoreTransforms");
                var ignored = new HashSet<Transform>();
                for (int i = 0; list != null && i < list.arraySize; i++)
                    if (list.GetArrayElementAtIndex(i).objectReferenceValue is Transform t && t) ignored.Add(t);
                if (serialized.FindProperty("ignoreOtherPhysBones")?.boolValue == true) ignored.UnionWith(All.Where(o => o != physBone).Select(Root));
                return ignored;
            }
        }

        // It rotates its root unless Multi-Child Type is Ignore and the root has more than one simulated child. A single child, or an endpoint alone,
        // swings the root.
        private bool RootMoves(Component physBone)
        {
            using (var serialized = new SerializedObject(physBone))
            {
                var type = serialized.FindProperty("multiChildType");
                if (type == null || type.enumValueIndex != 0) return true;
            }
            var ignored = Ignored(physBone);
            return Root(physBone).Cast<Transform>().Count(child => !ignored.Contains(child)) <= 1;
        }

        // With Ignore Other Phys Bones a PhysBone stops at the root of every other one in its chain. Removing such an inner one would hand its bones
        // to the outer one, so its root is first written into the outer one's ignore list, as the SDK already did.
        internal void KeepIgnoredByOthers(Component removed, Edit edit)
        {
            var root = Root(removed);
            foreach (var other in IgnoringOuters(removed))
                edit.Write(other, now =>
                {
                    var ignored = now.FindProperty("ignoreTransforms");
                    if (Lists(ignored, root)) return; // Another removed one had the same root.
                    ignored.arraySize++;
                    ignored.GetArrayElementAtIndex(ignored.arraySize - 1).objectReferenceValue = root;
                });
        }

        // Whether removing it would write into an excluded PhysBone's ignore list. Then it stays: Arclight Exclude leaves components untouched, and
        // skipping the write would hand its bones to the outer chain.
        internal bool NeedsExcludedWrite(Component physBone) => IgnoringOuters(physBone).Any(Exclusions.Excluded);

        // PhysBones whose ignore list must gain this one's root if it goes.
        private IEnumerable<Component> IgnoringOuters(Component removed)
        {
            var removedRoot = Root(removed);
            foreach (var other in All.Where(c => c != removed))
            {
                var otherRoot = Root(other);
                if (removedRoot == otherRoot || !removedRoot.IsChildOf(otherRoot)) continue;
                using (var serialized = new SerializedObject(other))
                {
                    var ignored = serialized.FindProperty("ignoreTransforms");
                    if (serialized.FindProperty("ignoreOtherPhysBones")?.boolValue != true || ignored == null || !ignored.isArray) continue;
                    if (!Lists(ignored, removedRoot)) yield return other;
                }
            }
        }

        private static bool Lists(SerializedProperty list, Transform transform) =>
            Enumerable.Range(0, list.arraySize).Any(i => list.GetArrayElementAtIndex(i).objectReferenceValue == transform);
    }
}
