using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A humanoid clip stores IK goals (where hands and feet were meant to be) beside the muscle curves that pose them. Unity reads a goal only to
    // correct a foot (Foot IK, Stabilize Feet), for an IK pass, to base a clip's height on the feet, or with Apply Root Motion to place the avatar
    // while clips are mixed. Without a reader the muscles alone make the pose, and the goals are a quarter of a dance's size.
    // Unity mixes goals between the clips of all layers and controllers, then corrects the feet of the result; a missing goal counts as zero, which
    // throws a leg most of a metre off. So one reader anywhere on the avatar keeps them in every clip.
    internal static class UnreadGoalRemover
    {
        private static readonly string[] Parts = { "T.x", "T.y", "T.z", "Q.x", "Q.y", "Q.z", "Q.w" };
        private static readonly HashSet<string> Feet = Names("LeftFoot", "RightFoot"), Hands = Names("LeftHand", "RightHand");
        private static HashSet<string> Names(params string[] limbs) => new HashSet<string>(limbs.SelectMany(limb => Parts.Select(part => limb + part)), StringComparer.Ordinal);

        // clips: the build-owned clips of the controllers in played, which are all the avatar has, source assets too. elsewhere: clips another
        // Animator on the avatar plays, on a rig of its own. Returns the number of curves removed.
        internal static int Remove(IEnumerable<AnimationClip> clips, GameObject avatar, IReadOnlyCollection<RuntimeAnimatorController> played, ISet<AnimationClip> elsewhere)
        {
            var animator = avatar.GetComponent<Animator>();
            // A station plays its controller on whoever sits down, the wearer too.
            var others = EditorUtility.CollectDependencies(new UnityEngine.Object[] { avatar }).OfType<RuntimeAnimatorController>().Where(c => !played.Contains(c)).ToList();
            var controllers = played.Concat(others).OfType<AnimatorController>().ToList();
            if (!animator || controllers.Count != played.Count + others.Count) return 0; // An override controller hides what it plays.
            if (animator.applyRootMotion || controllers.Any(c => c.layers.Any(l => l.iKPass))) return 0;
            // A curve with the name of a parameter sets that parameter.
            if (controllers.Any(c => c.parameters.Any(p => Feet.Contains(p.name) || Hands.Contains(p.name)))) return 0;
            var unread = new HashSet<string>(Hands, StringComparer.Ordinal);
            if (!animator.stabilizeFeet && !controllers.Any(FootIk)) unread.UnionWith(Feet);

            // On another avatar that sits down, these can meet a reader.
            var seated = new HashSet<AnimationClip>(others.SelectMany(c => c.animationClips));
            int removed = 0;
            foreach (var clip in clips.Where(c => c && !c.legacy && !elsewhere.Contains(c) && !seated.Contains(c)).Distinct())
            {
                var before = Timing(clip);
                bool heightFromFeet = AnimationUtility.GetAnimationClipSettings(clip).heightFromFeet;
                var goals = AnimationUtility.GetCurveBindings(clip)
                    .Where(b => b.type == typeof(Animator) && b.path.Length == 0 && unread.Contains(b.propertyName) && !(heightFromFeet && Feet.Contains(b.propertyName))).ToArray();
                if (goals.Length == 0) continue;
                var curves = goals.Select(b => AnimationUtility.GetEditorCurve(clip, b)).ToArray();
                AnimationUtility.SetEditorCurves(clip, goals, new AnimationCurve[goals.Length]); // At once: Unity rebuilds the clip after every call.
                // Not every Unity version deletes in that call.
                foreach (var left in AnimationUtility.GetCurveBindings(clip).Intersect(goals).ToList()) AnimationUtility.SetEditorCurve(clip, left, null);
                // The goals set the clip's length, or were all that made it a humanoid clip.
                if (!Timing(clip).Equals(before)) AnimationUtility.SetEditorCurves(clip, goals, curves);
                else removed += goals.Length;
            }
            return removed;
        }

        private static (float, float, float, bool) Timing(AnimationClip clip)
        {
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            return (clip.length, settings.startTime, settings.stopTime, clip.humanMotion);
        }

        private static bool FootIk(AnimatorController controller) => controller.layers.SelectMany(l => ControllerWalk.States(l.stateMachine)).Any(s => s.Item2.iKOnFeet);
    }
}
