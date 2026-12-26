using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Objects every pass leaves alone: listed in the component's Exclude Objects, under an Arclight Exclude component (kept for avatars set up before
    // the list existed), and everything under either. Also recorded in the Resolving phase, before Modular Avatar and VRCFury move an outfit's bones
    // into the armature; excluded means it or a parent was recorded then, or is listed.
    internal static class Exclusions
    {
        private static readonly HashSet<Transform> Recorded = new HashSet<Transform>();
        private static readonly HashSet<Transform> Listed = new HashSet<Transform>();

        // One avatar builds at a time: each build replaces the previous set.
        internal static void Record(GameObject root)
        {
            Recorded.Clear();
            Listed.Clear();
            var config = root.GetComponent<AvatarTextureOptimizer>();
            if (config && config.exclude != null) Listed.UnionWith(config.exclude.Where(t => t));
            foreach (var t in Listed.ToList()) Recorded.UnionWith(t.GetComponentsInChildren<Transform>(true));
            foreach (var exclude in root.GetComponentsInChildren<ArclightExclude>(true))
                Recorded.UnionWith(exclude.GetComponentsInChildren<Transform>(true));
            // A domain reload empties the static sets, which mid-build would silently un-exclude everything: mirrored per avatar in SessionState
            // (keyed by scene path, which survives a reload and no later avatar can inherit).
            SessionState.SetString(Key(root), Recorded.Count > 0 || Listed.Count > 0 ? "1" : "");
        }

        // Mirrored, so a late pass whose sets a reload emptied stands down rather than touching excluded objects.
        internal static bool Any(GameObject root) =>
            Recorded.Count > 0 || Listed.Count > 0 || SessionState.GetString(Key(root), "") == "1";

        private static string Key(GameObject root) => "Arclight.Optimizer.Excluded." + Settings.ScenePath(root);

        internal static bool Excluded(Component component) => component && Excluded(component.transform);
        internal static bool Excluded(GameObject gameObject) => gameObject && Excluded(gameObject.transform);

        private static bool Excluded(Transform transform)
        {
            if (transform.GetComponentInParent<ArclightExclude>(true)) return true;
            for (var t = transform; t; t = t.parent)
                if (Recorded.Contains(t) || Listed.Contains(t)) return true;
            return false;
        }
    }
}
