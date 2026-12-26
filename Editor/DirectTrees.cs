using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A Direct blend tree adds each child's values times its weight, so a value can end up anywhere, unless it is what most avatars use it for: a
    // stack of toggles, every child at weight 1 for good. A value only one such child sets is then exactly what that child would set alone.
    internal sealed class DirectTrees
    {
        private readonly GameObject root;
        private readonly List<VirtualAnimatorController> controllers;
        private Func<string, bool> unwritten;
        private HashSet<string> written;

        internal DirectTrees(GameObject root, IEnumerable<VirtualAnimatorController> controllers)
        {
            this.root = root;
            this.controllers = controllers.Where(c => c != null).Distinct().ToList();
        }

        internal static bool IsSum(VirtualBlendTree tree) => tree.BlendType == BlendTreeType.Direct && !tree.NormalizedBlendValues;

        // Curves of clips under this tree whose values add to others.
        internal IEnumerable<(VirtualClip Clip, EditorCurveBinding Curve)> Adding(VirtualBlendTree tree)
        {
            var children = tree.Children.Where(c => c.Motion != null).Select(c => (Fixed: AlwaysOne(c.DirectBlendParameter),
                Curves: c.Motion.AllReachableNodes().OfType<VirtualClip>().Distinct()
                    .SelectMany(clip => clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings()).Select(curve => (Clip: clip, Curve: curve))).ToList())).ToList();
            var setters = children.SelectMany(c => c.Curves.Select(x => Property(x.Curve)).Distinct()).GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
            return children.SelectMany(c => c.Curves.Where(x => !c.Fixed || setters[Property(x.Curve)] > 1));
        }

        private static (string, Type, string) Property(EditorCurveBinding curve) => (curve.path, curve.type, curve.propertyName);

        // Always 1: a Float that starts at 1 in every controller that has it, and that no menu, VRChat feature, component, behaviour or clip can
        // change.
        internal bool AlwaysOne(string parameter)
        {
            if (string.IsNullOrEmpty(parameter)) return false;
            if (parameter == AnimatorLayerMerger.AlwaysOne) return true;
            var declared = controllers.Where(c => c.Parameters.ContainsKey(parameter)).Select(c => c.Parameters[parameter]).ToList();
            if (declared.Count == 0 || declared.Any(p => p.type != AnimatorControllerParameterType.Float || p.defaultFloat != 1)) return false;
            if (written == null) ReadWriters();
            return unwritten != null && unwritten(parameter) && !written.Contains(parameter);
        }

        private void ReadWriters()
        {
            written = new HashSet<string>(StringComparer.Ordinal);
            unwritten = AnimatorLayerMerger.Unwritten(root);
            foreach (var behaviour in controllers.SelectMany(AnimatorLayerMerger.AllBehaviours)) ParameterCleaner.Strings(behaviour, written);
            foreach (var clip in controllers.SelectMany(c => c.AllReachableNodes()).OfType<VirtualClip>().Distinct())
                written.UnionWith(clip.GetFloatCurveBindings().Where(b => b.type == typeof(Animator)).Select(b => b.propertyName));
        }
    }
}
