using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Keys that change nothing go; what the clip plays stays the same at any moment, also between its frames.
    internal sealed class KeyReducerTests : AvatarTests
    {
        // Still for most of a second, then up in one frame. With a key on every frame and no high quality curves Unity joins frames by straight
        // lines; with fewer keys it plays the curve itself.
        [TestCase(true)]
        [TestCase(false)]
        public void AClipPlaysTheSameBetweenItsFrames(bool highQuality)
        {
            var clip = new AnimationClip { frameRate = 60 };
            var slide = EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.x");
            AnimationUtility.SetEditorCurve(clip, slide, new AnimationCurve(Enumerable.Range(0, 61).Select(i => new Keyframe(i / 60f, i < 48 ? 0 : 1, 0, 0)).ToArray()));
            using (var data = new SerializedObject(clip)) { data.FindProperty("m_UseHighQualityCurve").boolValue = highQuality; data.ApplyModifiedPropertiesWithoutUndo(); }
            float[] before = Played(clip);
            Assert.AreEqual(1, before.Max(), 1e-3f, "Nothing moved, so this proves nothing.");

            int removed = AnimationKeyReducer.Reduce(new[] { clip });

            Assert.AreEqual(highQuality, removed > 0);
            float[] after = Played(clip);
            Assert.AreEqual(0, before.Zip(after, (a, b) => Mathf.Abs(a - b)).Max(), 1e-6f);
        }

        // Ten looks a frame, none of them on one.
        private static float[] Played(AnimationClip clip)
        {
            var thing = new GameObject("Thing");
            try
            {
                var animator = thing.AddComponent<Animator>();
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                var controller = new AnimatorController();
                controller.AddLayer("Layer");
                controller.layers[0].stateMachine.AddState("State").motion = clip;
                animator.runtimeAnimatorController = controller;
                return Enumerable.Range(0, 599).Select(i =>
                {
                    animator.Play("State", 0, (i + .5f) / 600);
                    animator.Update(0);
                    return thing.transform.localPosition.x;
                }).ToArray();
            }
            finally { Object.DestroyImmediate(thing); }
        }

        // An Animator has several methods named Play.
        [TestCase("Play", 0)]
        [TestCase("NoSuchMethod", 1)]
        public void AnEventNamedLikeAnOverloadedMethodStays(string method, int removed)
        {
            var clip = new AnimationClip();
            AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { functionName = method } });
            Assert.AreEqual(removed, AnimationKeyReducer.RemoveEvents(new[] { clip }, NewAvatar().Root));
            Assert.AreEqual(1 - removed, AnimationUtility.GetAnimationEvents(clip).Length);
        }
    }
}
