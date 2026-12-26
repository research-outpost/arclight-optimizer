using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // VRChat converts every Unity constraint on avatar load, and while a clip animates the Unity one copies the animated values across every frame,
    // before the constraints run. The SDK's own routine (AvatarDynamicsSetup.DoConvertUnityConstraints, substitutes made by
    // VRCConstraintManager.TryCreateSubstituteConstraint) gives the constraints players already get, without both costs. Curves move to the SDK's
    // substitute bindings.
    // Left alone (VRChat still converts them on load):
    // - constraints under an Arclight Exclude component or referenced by another component;
    // - objects where an animated property has no substitute binding or is an object reference, or that would get two VRChat constraints of one type
    //   (the SDK warns that animating those is unreliable);
    // - all, when the animation could not be read, the avatar has legacy Animation components (their clips are not rewritten here) or an animation
    //   preview is active (the SDK then converts nothing);
    // - constraints the SDK could not substitute (curves stay).
    // The SDK records an undo step per removed constraint; harmless on the build copy.
    internal static class ConstraintConverter
    {
        internal static Pass Step() => new Direct(nameof(ConstraintConverter), e =>
        {
            var done = Run(e);
            if (done.Converted == 0)
            {
                if (done.Kept.Count > 0)
                    e.Say("Left " + OptimizationLog.Plural(done.Kept.Count, "Unity constraint") + " for VRChat to convert when the avatar loads" +
                        (done.Reason != null ? ", because " + done.Reason : "") + ": " + OptimizationLog.FirstNames(done.Kept, 10) + ".");
                return false;
            }
            e.Say("Converted " + OptimizationLog.Plural(done.Converted, "Unity constraint") + " to VRChat constraints with the SDK's converter (" + OptimizationLog.Plural(done.Curves, "animation curve") +
                " moved), as VRChat does when the avatar loads, so it no longer converts them or copies their animation each frame." +
                (done.Kept.Count > 0 ? " Kept " + done.Kept.Count + " for VRChat to convert: " + string.Join(", ", done.Kept.Take(10)) + "." : ""));
            return true;
        });

        private static readonly Type Setup = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("VRC.SDK3.Avatars.AvatarDynamicsSetup", false)).FirstOrDefault(t => t != null);
        private static readonly MethodInfo Convert = Setup?.GetMethod("DoConvertUnityConstraints", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo Substitute = Setup?.GetMethod("TryGetSubstituteAnimationBinding", BindingFlags.Public | BindingFlags.Static);

        // Reason: what stopped every constraint, when not about any one of them.
        internal sealed class Result { public int Converted, Curves; public string Reason; public readonly List<string> Kept = new List<string>(); }

        private static Result Run(Edit edit)
        {
            var result = new Result();
            if (Convert == null || Substitute == null) return result;
            var analysis = edit.Avatar;
            var root = analysis.Root;
            var candidates = root.GetComponentsInChildren<IConstraint>(true).OfType<Component>().Where(c => c && !Exclusions.Excluded(c)).ToList();
            if (candidates.Count == 0) return result;
            string Name(Component c) => c.name + " (" + c.GetType().Name + ")";
            result.Reason = AnimationMode.InAnimationMode() ? "an animation preview is open in the editor" :
                root.GetComponentsInChildren<Animation>(true).Any() ? "the avatar has a legacy Animation component" : null;
            if (result.Reason != null) { result.Kept.AddRange(candidates.Select(Name)); return result; }

            // An object with an unmapped animated property, or with an animated object reference (World Up Object, a source's transform), stays.
            var curves = new List<(Component Constraint, AvatarAnalysis.Binding Curve, EditorCurveBinding To)>();
            var blocked = new HashSet<GameObject>();
            foreach (var constraint in candidates)
            {
                if (analysis.ReferencesTo(constraint).Any(c => c != constraint)) { blocked.Add(constraint.gameObject); continue; }
                foreach (var binding in analysis.BindingsOn(constraint))
                {
                    // A path naming several objects (same-named siblings) would move its curve for all or none.
                    var targets = AvatarAnalysis.Resolve(binding.Owner, binding.Curve.path).ToList();
                    if (targets.Count != 1) { blocked.Add(constraint.gameObject); foreach (var t in targets) blocked.Add(t.gameObject); continue; }
                    var args = new object[] { constraint.GetType(), binding.Curve.propertyName, null, null, null };
                    if (!binding.Curve.isPPtrCurve && !binding.Fixed && Substitute.Invoke(null, args) is bool ok && ok)
                        curves.Add((constraint, binding, EditorCurveBinding.FloatCurve(binding.Curve.path, (Type)args[2], (string)args[3])));
                    else blocked.Add(constraint.gameObject);
                }
            }
            // Two Unity constraints of one kind, or one beside its VRChat kind, become two VRChat constraints of one type.
            foreach (var group in candidates.GroupBy(c => c.gameObject))
                if (group.GroupBy(c => c.GetType()).Any(g => g.Count() > 1 ||
                        group.Key.GetComponents<Component>().Any(o => o && o.GetType().Name == "VRC" + g.Key.Name))) blocked.Add(group.Key);
            var convert = candidates.Where(c => !blocked.Contains(c.gameObject)).ToList();
            result.Kept.AddRange(candidates.Where(c => blocked.Contains(c.gameObject)).Select(Name));
            if (convert.Count == 0) return result;

            // The SDK converts nothing during an animation preview and skips what it cannot substitute: move curves only for constraints actually
            // replaced.
            var names = convert.Select(c => (Constraint: c, Name: Name(c))).ToList();
            Convert.Invoke(null, new object[] { convert.Cast<IConstraint>().ToArray(), null, false });
            result.Converted = convert.Count(c => !c);
            result.Kept.AddRange(names.Where(n => n.Constraint).Select(n => n.Name));
            var moved = curves.Where(c => !c.Constraint).ToList();
            foreach (var (_, curve, to) in moved) edit.MoveCurve(curve, to);
            result.Curves = moved.Select(c => (c.Curve.ClipKey, c.Curve.Curve)).Distinct().Count();
            return result;
        }
    }
}
