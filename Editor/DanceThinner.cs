using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in: drops keys of long humanoid clips (dances keyed on every frame) that the curve through their neighbours already passes, within a tenth
    // of a degree per joint. Kept keys keep time, value and tangents.
    internal static class DanceThinner
    {
        private const float JointDegrees = .1f, RootStep = .0005f; // The root is measured in hip heights, about a metre each.
        private const float Worthwhile = .05f;
        private const int Dance = 1000; // Keys: about 20 KB. Nothing to win below that.
        // HumanTrait's numbers: spine to head, then legs and arms. Eyes and jaw (between) and fingers (after) stay.
        private static readonly int[] BodyMuscles = Enumerable.Range(0, 15).Concat(Enumerable.Range(21, 34)).ToArray();
        // Bones a rig may lack: Unity gives their muscles to a neighbour, which turns by the sum.
        private static readonly string[][] Folded = { new[] { "Spine", "Chest", "UpperChest" }, new[] { "Neck", "Head" }, new[] { "LeftShoulder", "LeftUpperArm" }, new[] { "RightShoulder", "RightUpperArm" } };
        // Samples between two keys while fitting; twice as many when checking the result, which also stops a curve with weighted keys.
        private const int Steps = 4;

        internal static int Thin(IEnumerable<AnimationClip> clips, Avatar rig)
        {
            var limits = Limits(rig);
            int removed = 0;
            foreach (var clip in clips.Where(c => c && !c.legacy && c.humanMotion && AnimationKeyReducer.PlaysAsDrawn(c)).Distinct())
            {
                var curves = AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(Animator) && b.path.Length == 0 && limits.ContainsKey(b.propertyName))
                    .Select(b => (Binding: b, Curve: AnimationUtility.GetEditorCurve(clip, b))).ToList();
                int all = curves.Sum(c => c.Curve.length);
                if (all < Dance) continue;
                var thinned = curves.Select(c => (c.Binding, c.Curve, Kept: Thin(c.Curve.keys, limits[c.Binding.propertyName]))).ToList();
                // Clips shrink about as much as their share of removed keys, but some grew with 0.5 % or less removed.
                if (all - thinned.Sum(c => c.Kept.Length) < all * Worthwhile) continue;
                foreach (var (binding, curve, kept) in thinned)
                {
                    float limit = limits[binding.propertyName];
                    if (kept.Length == curve.length) continue;
                    AnimationUtility.SetEditorCurve(clip, binding, new AnimationCurve(kept) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode });
                    if (Near(curve, AnimationUtility.GetEditorCurve(clip, binding), limit * 1.01f)) removed += curve.length - kept.Length;
                    else AnimationUtility.SetEditorCurve(clip, binding, curve);
                }
            }
            return removed;
        }

        // A muscle runs from -1 to 1 over its joint's range, and three of them turn one joint.
        internal static Dictionary<string, float> Limits(Avatar rig)
        {
            var limits = new[] { "x", "y", "z" }.ToDictionary(axis => "RootT." + axis, axis => RootStep, StringComparer.Ordinal);
            var bones = (rig && rig.isHuman ? rig.humanDescription.human : new HumanBone[0]).ToDictionary(b => b.humanName, b => b.limit);
            foreach (int muscle in BodyMuscles)
            {
                float range = Mathf.Max(Mathf.Abs(HumanTrait.GetMuscleDefaultMin(muscle)), Mathf.Abs(HumanTrait.GetMuscleDefaultMax(muscle)));
                string bone = HumanTrait.BoneName[HumanTrait.BoneFromMuscle(muscle)];
                if (bones.TryGetValue(bone, out var limit) && !limit.useDefaultValues)
                    for (int axis = 0; axis < 3; axis++) range = Mathf.Max(range, Mathf.Abs(limit.min[axis]), Mathf.Abs(limit.max[axis]));
                int turning = 1 + (Folded.FirstOrDefault(joint => joint.Contains(bone))?.Count(b => !bones.ContainsKey(b)) ?? 0);
                limits[HumanTrait.MuscleName[muscle]] = JointDegrees / Mathf.Sqrt(3) / Mathf.Max(range, 1) / turning;
            }
            return limits;
        }

        // From each kept key, the farthest key one cubic piece reaches within the limit: double the distance until it fails, then halve the gap.
        // First and last keys stay, so length and loop seam do too.
        internal static Keyframe[] Thin(Keyframe[] keys, float limit)
        {
            // The original curve, where every candidate is looked at.
            var was = new float[(keys.Length - 1) * Steps];
            for (int i = 0; i < was.Length; i++) was[i] = At(keys[i / Steps], keys[i / Steps + 1], Time(i));
            float Time(int i) => Mathf.Lerp(keys[i / Steps].time, keys[i / Steps + 1].time, i % Steps / (float)Steps);
            bool Fits(int from, int to)
            {
                for (int i = from * Steps; i < to * Steps; i++)
                    if (!(Mathf.Abs(At(keys[from], keys[to], Time(i)) - was[i]) <= limit)) return false;
                return true;
            }
            var kept = new List<Keyframe> { keys[0] };
            for (int at = 0; at < keys.Length - 1;)
            {
                int good = at + 1, bad = keys.Length;
                for (int step = 2; at + step < keys.Length; step *= 2)
                    if (Fits(at, at + step)) good = at + step;
                    else { bad = at + step; break; }
                while (bad - good > 1)
                {
                    int middle = (good + bad) / 2;
                    if (Fits(at, middle)) good = middle; else bad = middle;
                }
                kept.Add(keys[good]);
                at = good;
            }
            return kept.ToArray();
        }

        private static float At(Keyframe a, Keyframe b, float time)
        {
            if (float.IsInfinity(a.outTangent) || float.IsInfinity(b.inTangent)) return a.value; // Stepped.
            float length = b.time - a.time, t = (time - a.time) / length, t2 = t * t, t3 = t2 * t;
            return (2 * t3 - 3 * t2 + 1) * a.value + (t3 - 2 * t2 + t) * length * a.outTangent + (3 * t2 - 2 * t3) * b.value + (t3 - t2) * length * b.inTangent;
        }

        private static bool Near(AnimationCurve original, AnimationCurve thinned, float limit)
        {
            if (thinned == null) return false;
            var keys = original.keys;
            for (int i = 0; i < (keys.Length - 1) * Steps * 2; i++)
            {
                float time = Mathf.Lerp(keys[i / Steps / 2].time, keys[i / Steps / 2 + 1].time, i % (Steps * 2) / (Steps * 2f));
                if (!(Mathf.Abs(original.Evaluate(time) - thinned.Evaluate(time)) <= limit)) return false;
            }
            return true;
        }
    }
}
