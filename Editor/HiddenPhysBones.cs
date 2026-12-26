using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Stops PhysBones that only move bones drawn by renderers inside one toggled object while that object is hidden: its m_IsActive curves are copied
    // onto the PhysBone's m_Enabled in the same clips, and the PhysBone starts in the object's starting state, so both always hold the same value
    // (Write Defaults on or off, any layer). Shown again, the chain restarts from its rest pose instead of the pose it would have reached (an
    // accepted difference). A PhysBone qualifies only when:
    // - Gravity and Gravity Falloff do not work together on it. Falloff compares with the down direction when the chain was first enabled, stored
    //   once per load: first shown while the wearer leans, it could learn a wrong one. A precaution from reading the SDK, not seen in the client;
    // - it reports no parameter, is enabled, is the only PhysBone on its GameObject, is not animated itself, and is not inside the object (hiding
    //   that already stops it);
    // - no particle system that can run while the object is hidden emits from one of those renderers (Unity emits from a hidden mesh too);
    // - every transform it moves (below its root) carries no component but it and is referenced only by renderers inside the object and by the
    //   PhysBone. A transform animation on a bone is allowed: while the object is hidden it cannot show anything;
    // - the object (the lowest toggled ancestor of all those renderers) is toggled only by controller clips played from an object above the PhysBone,
    //   by keys of 0 or 1 with flat or stepped tangents; both paths must name exactly one object.
    // With no such object, a chain drawn by one renderer whose own enabled flag is animated the same way follows that flag. Needed because outfit
    // bones are usually merged into the main armature, so hiding the outfit does not stop their PhysBones.
    internal sealed class HiddenPhysBones : Pass
    {
        internal override void Run(Edit edit)
        {
            var avatar = edit.Avatar;
            // Fail closed with the parameter passes: an Udon gadget toggling a PhysBone with SetBehaviourEnabled is invisible to the curve analysis,
            // and m_Enabled curves would override it.
            if (ParameterCleaner.HasInvisibleReaders(avatar.Root)) return;
            int count = 0;
            var toggles = new HashSet<Object>();
            foreach (var physBone in avatar.PhysBones.All.Where(c => !Exclusions.Excluded(c)))
            {
                var toggle = Toggle(physBone, avatar);
                if (toggle == null) continue;
                foreach (var curve in avatar.BindingsOn(toggle, p => p == (toggle is GameObject ? "m_IsActive" : "m_Enabled")))
                    edit.CopyCurve(curve, EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(physBone.transform, curve.Owner), physBone.GetType(), "m_Enabled"));
                edit.Change(physBone, () => ((Behaviour)physBone).enabled = toggle is GameObject g ? g.activeSelf : ((Renderer)toggle).enabled);
                toggles.Add(toggle);
                count++;
            }
            if (count > 0)
                edit.Say("Turned off " + OptimizationLog.Plural(count, "PhysBone") + " while the " + OptimizationLog.Plural(toggles.Count, "object they move is", "objects they move are") +
                    " hidden; a chain restarts from its rest pose when shown again.");
        }

        // The object whose activeness, or the one renderer whose enabled flag, the PhysBone can follow; or null.
        private static Object Toggle(Component physBone, AvatarAnalysis analysis)
        {
            if (!(physBone is Behaviour behaviour) || !behaviour.enabled || analysis.IsAnimated(physBone)) return null;
            if (physBone.GetComponents(physBone.GetType()).Length != 1) return null;
            if (ParameterCleaner.WrittenPrefix(physBone) != null) return null;
            using (var serialized = new SerializedObject(physBone)) // A clip that changes either field, or any other, is refused above.
                if (serialized.FindProperty("gravity")?.floatValue != 0 && serialized.FindProperty("gravityFalloff")?.floatValue > 0) return null;

            var renderers = new HashSet<Renderer>();
            foreach (var t in analysis.PhysBones.Moved(physBone))
            {
                if (t.GetComponents<Component>().Any(c => c && !(c is Transform) && c != physBone)) return null;
                // A bone's own active toggle (outfit bones merged into the armature keep the outfit's) moves and draws nothing, so only its observers
                // matter. A transform animation is harmless too: the chain restarts from rest when shown again (the accepted difference). An object
                // curve is not: a mesh or material swap would change what is drawn without the toggle reaching it.
                if (analysis.IsAnimated(t.gameObject, p => p != "m_IsActive")) return null;
                foreach (var c in analysis.ReferencesTo(t).Concat(analysis.ReferencesTo(t.gameObject)))
                {
                    if (c == physBone) continue;
                    if (!(c is Renderer renderer)) return null;
                    renderers.Add(renderer);
                }
            }
            if (renderers.Count == 0) return null; // Nothing drawn: the bone cleaner's case.

            var emitters = renderers.SelectMany(analysis.ReferencesTo).Where(c => c is ParticleSystem).ToList();
            var root = analysis.Root.transform;
            for (var t = renderers.First().transform; t && t != root; t = t.parent)
            {
                if (!renderers.All(r => r.transform.IsChildOf(t)) || !analysis.IsAnimated(t.gameObject, p => p == "m_IsActive")) continue;
                if (physBone.transform.IsChildOf(t) || !emitters.All(e => e.transform.IsChildOf(t))) return null;
                if (!Copyable(analysis.BindingsOn(t.gameObject, p => p == "m_IsActive"), physBone)) return null;
                return t.gameObject;
            }
            // No toggled object, but the one renderer drawing the chain is itself switched (common in hand-made toggles): while it is off nothing the
            // chain moves is drawn. Several renderers count as one when their enabled flags always agree: same starting state and the same curves in
            // the same clips (the skinned merge's toggle signature).
            var first = renderers.First();
            if (emitters.Count > 0 || !renderers.All(r => analysis.IsAnimated(r, p => p == "m_Enabled"))) return null;
            if (renderers.Count > 1)
            {
                string signature = SkinnedMeshMerger.EnabledSignature(first, analysis);
                if (signature.StartsWith("object:", StringComparison.Ordinal) || renderers.Any(r => SkinnedMeshMerger.EnabledSignature(r, analysis) != signature)) return null;
            }
            return Copyable(analysis.BindingsOn(first, p => p == "m_Enabled"), physBone) ? first : null;
        }

        // Every toggle curve must reach the copy unchanged: a unique path for the object (the copy skips ambiguous ones) and the PhysBone (avatar
        // masks filter neither curve; see MaskFilteringTests), and keys of 0 or 1 with flat or stepped tangents, so the value stays in 0 to 1 (a
        // finite slope can overshoot; values in between switch both at the same point, as a test checks).
        private static bool Copyable(IEnumerable<AvatarAnalysis.Binding> bindings, Component physBone) =>
            !bindings.Any(b => b.Fixed || b.FloatCurve == null || !physBone.transform.IsChildOf(b.Owner) ||
                AvatarAnalysis.ResolveSingle(b.Owner, b.Curve.path) == null ||
                AvatarAnalysis.ResolveSingle(b.Owner, AnimationUtility.CalculateTransformPath(physBone.transform, b.Owner)) == null ||
                b.FloatCurve.keys.Length == 0 || b.FloatCurve.keys.Any(k => k.value != 0 && k.value != 1 ||
                    !CurveFacts.Flat(k.inTangent) || !CurveFacts.Flat(k.outTangent)));
    }
}
