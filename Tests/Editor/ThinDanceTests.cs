using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class ThinDanceTests : AvatarTests
    {
        private static int Keys(AnimationClip clip, string property) => AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), property)).length;

        private TestAvatar Dancer(out AnimationClip dance, int keysPerSecond = 60)
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            avatar.Humanoid();
            dance = Dances.Dance(avatar, "Dance", keysPerSecond: keysPerSecond);
            foreach (string finger in HumanTrait.MuscleName.Skip(55).Take(2))
                AnimationUtility.SetEditorCurve(dance, EditorCurveBinding.FloatCurve("", typeof(Animator), finger), AnimationUtility.GetEditorCurve(dance, EditorCurveBinding.FloatCurve("", typeof(Animator), HumanTrait.MuscleName[0])));
            Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.Action, Dances.Controller(avatar, "Action", dance));
            return avatar;
        }

        private static void Late(TestAvatar avatar, bool thinDances = false) => LateStage.Run(avatar.Root, animations: true, thinDances: thinDances);

        [Test]
        public void ARecordedDanceKeepsFewKeysAndItsMoves()
        {
            var avatar = Dancer(out var dance);
            string muscle = HumanTrait.MuscleName[0], finger = HumanTrait.MuscleName[55]; // The spine and a thumb.
            int body = Keys(dance, muscle), fingers = Keys(dance, finger), turn = Keys(dance, "RootQ.x");
            float length = dance.length;
            var before = Dances.Moves(avatar);

            Late(avatar, thinDances: true);

            Assert.Less(Keys(dance, muscle), body / 2);
            Assert.AreEqual(fingers, Keys(dance, finger));
            Assert.AreEqual(turn, Keys(dance, "RootQ.x"));
            Assert.AreEqual(length, dance.length);
            CollectionAssert.IsEmpty(UnreadGoalTests.GoalsOf(dance), "Both steps ran on it.");
            // Errors add up along a limb: hips, spine, shoulder, elbow and hand.
            var (metres, degrees) = Dances.Apart(before, Dances.Moves(avatar));
            Assert.Less(metres, .003f);
            Assert.Less(degrees, .4);
        }

        [Test]
        public void WithoutTheOptionEveryKeyStays()
        {
            var avatar = Dancer(out var dance);
            int keys = Keys(dance, HumanTrait.MuscleName[0]);
            Late(avatar);
            Assert.AreEqual(keys, Keys(dance, HumanTrait.MuscleName[0]));
        }

        [Test]
        public void TheOptionIsOffUntilChosen()
        {
            var chosen = NewAvatar().Settings;
            Assert.IsFalse(Settings.Of(chosen, false).ThinDances);
            chosen.thinDances = true;
            Assert.IsTrue(Settings.Of(chosen, false).ThinDances);
            chosen.enabled = false;
            Assert.IsFalse(Settings.Of(chosen, false).ThinDances);
        }

        // Over 16 seconds of only the head: its curves have far more keys than they need, and too few to matter.
        [TestCase(999, false)]
        [TestCase(1000, true)]
        public void AClipOfFewKeysIsLeftAlone(int keys, bool thinned)
        {
            var clip = new AnimationClip { frameRate = 60 };
            Set(clip, "Head Nod Down-Up", Smooth(keys, t => .4f * Mathf.Sin(t)));
            Assert.AreEqual(thinned, DanceThinner.Thin(new[] { clip }, null) > 0);
        }

        private static void Set(AnimationClip clip, string property, AnimationCurve curve) => AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), property), curve);

        private static AnimationCurve Smooth(int keys, Func<float, float> value)
        {
            var curve = new AnimationCurve(Enumerable.Range(0, keys).Select(i => new Keyframe(i / 60f, value(i / 60f))).ToArray());
            for (int i = 0; i < keys; i++) curve.SmoothTangents(i, 0);
            return curve;
        }

        // What each clip here has must stay, down to the last key. Smooth curves of the same length are thinned.
        [TestCase("resampled by Unity")]
        [TestCase("eyes and jaw")]
        [TestCase("weighted keys")]
        [TestCase("no humanoid clip")]
        [TestCase("hardly a key to spare")]
        [TestCase("a bump between the places looked at")]
        public void ItIsLeftAlone(string why)
        {
            var clip = new AnimationClip { frameRate = 60 };
            var names = new[] { "Head Nod Down-Up" };
            var curve = Smooth(1500, t => .4f * Mathf.Sin(t));
            switch (why)
            {
                case "eyes and jaw": names = HumanTrait.MuscleName.Skip(15).Take(6).ToArray(); break;
                case "weighted keys":
                    var keys = curve.keys;
                    for (int i = 0; i < keys.Length; i++) { keys[i].weightedMode = WeightedMode.Both; keys[i].inWeight = keys[i].outWeight = .9f; }
                    curve = new AnimationCurve(keys);
                    break;
                case "no humanoid clip": names = new[] { "RootT.x" }; break;
                case "hardly a key to spare": curve = Smooth(1500, t => t < .5f || Mathf.RoundToInt(t * 60) % 2 == 0 ? 0 : .1f); break;
                case "a bump between the places looked at":
                    // Every other key is a flat zero. Between them the curve rises to 1.05 times the limit an eighth of a step from
                    // the middle key, and is under the limit at every quarter of a step.
                    float top = 1.05f * DanceThinner.Limits(null)[names[0]], at = 8 / 7f, slope = top * 6 * at * (1 - at) / .875f * 60;
                    curve = new AnimationCurve(Enumerable.Range(0, 1501).Select(i => i % 2 == 0 ? new Keyframe(i / 60f, 0, 0, 0) : new Keyframe(i / 60f, top * (3 * at * at - 2 * at * at * at), slope, -slope)).ToArray());
                    break;
            }
            foreach (string name in names) Set(clip, name, curve);
            Assert.AreEqual(why != "no humanoid clip", clip.humanMotion);
            if (why == "resampled by Unity")
                using (var data = new SerializedObject(clip)) { data.FindProperty("m_UseHighQualityCurve").boolValue = false; data.ApplyModifiedPropertiesWithoutUndo(); }
            string before = EditorJsonUtility.ToJson(clip);

            Assert.AreEqual(0, DanceThinner.Thin(new[] { clip }, null));

            Assert.AreEqual(before, EditorJsonUtility.ToJson(clip));
        }

        // Another rig plays the clip too, and can have wider joints.
        [Test]
        public void AClipAnotherAnimatorPlaysIsLeftAlone()
        {
            var avatar = Dancer(out var dance);
            int keys = Keys(dance, HumanTrait.MuscleName[0]);
            avatar.Bone("Friend", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<Animator>().runtimeAnimatorController = Dances.Controller(avatar, "Friend", dance);
            Late(avatar, thinDances: true);
            Assert.AreEqual(keys, Keys(dance, HumanTrait.MuscleName[0]));
        }

        // The test rig has a spine, a head and upper arms, and no chest, upper chest, neck or shoulders. Its limits are Unity's own.
        [Test]
        public void ABoneThatTurnsForOthersGetsLessEach()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var rig = avatar.Root.GetComponent<Animator>().avatar;
            var limits = DanceThinner.Limits(rig);
            float Limit(string muscle, int turning)
            {
                int at = Array.IndexOf(HumanTrait.MuscleName, muscle);
                return .1f / Mathf.Sqrt(3) / Mathf.Max(-HumanTrait.GetMuscleDefaultMin(at), HumanTrait.GetMuscleDefaultMax(at)) / turning;
            }
            foreach (var (muscle, turning) in new[] { ("Spine Front-Back", 3), ("Chest Front-Back", 3), ("UpperChest Front-Back", 3), ("Neck Nod Down-Up", 2), ("Head Nod Down-Up", 2), ("Left Shoulder Down-Up", 2), ("Right Arm Down-Up", 2), ("Left Upper Leg Front-Back", 1), ("Right Forearm Stretch", 1) })
                Assert.AreEqual(Limit(muscle, turning), limits[muscle], 1e-9f, muscle);
        }

        // An avatar can let a joint turn farther than Unity's default; the same muscle value then turns it farther.
        [Test]
        public void AJointWithARangeOfItsOwnGetsALimitOfItsOwn()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var animator = avatar.Root.GetComponent<Animator>();
            var description = animator.avatar.humanDescription;
            for (int i = 0; i < description.human.Length; i++)
                if (description.human[i].humanName == "LeftUpperLeg") description.human[i].limit = new HumanLimit { useDefaultValues = false, min = new Vector3(-60, -60, -170), max = new Vector3(60, 60, 50), center = Vector3.zero };
            foreach (var bone in avatar.Root.GetComponentsInChildren<Transform>()) bone.localRotation = Quaternion.identity;
            var wide = AvatarBuilder.BuildHumanAvatar(avatar.Root, description);
            Assert.IsTrue(wide.isValid && wide.isHuman);

            Assert.AreEqual(.1f / Mathf.Sqrt(3) / 170, DanceThinner.Limits(wide)["Left Upper Leg Front-Back"], 1e-9f);
        }

        private static IEnumerable<TestCaseData> Curves()
        {
            Keyframe[] Recorded(Func<float, float> value) => Enumerable.Range(0, 301).Select(i => new Keyframe(i / 60f, value(i / 60f))).ToArray();
            var random = new System.Random(5);
            var smooth = new AnimationCurve(Recorded(Mathf.Sin));
            for (int i = 0; i < smooth.length; i++) smooth.SmoothTangents(i, 0);
            var step = Recorded(t => t < 2 ? 0 : 1);
            for (int i = 0; i < step.Length; i++) step[i].inTangent = step[i].outTangent = i % 2 == 0 ? 0 : float.PositiveInfinity;
            yield return new TestCaseData(smooth.keys, 30).SetName("Thinned(smooth)");
            yield return new TestCaseData(Recorded(t => Mathf.Sin(t) + (float)random.NextDouble() * .1f), 301).SetName("Thinned(noisy)");
            yield return new TestCaseData(Recorded(t => t % 1 < .5f ? 0 : 1), 60).SetName("Thinned(jumps)");
            yield return new TestCaseData(step, 12).SetName("Thinned(stepped)");
        }

        [TestCaseSource(nameof(Curves))]
        public void ACurveStaysWithinTheLimitAndKeepsItsEnds(Keyframe[] keys, int most)
        {
            const float limit = .0005f;
            var thinned = DanceThinner.Thin(keys, limit);
            Assert.LessOrEqual(thinned.Length, most);
            Assert.AreEqual(keys[0], thinned[0]);
            Assert.AreEqual(keys[keys.Length - 1], thinned[thinned.Length - 1]);
            AnimationCurve before = new AnimationCurve(keys), after = new AnimationCurve(thinned);
            for (int i = 0; i <= 3000; i++) Assert.AreEqual(before.Evaluate(i / 600f), after.Evaluate(i / 600f), limit * 1.05f, "at " + i / 600f + " s");
        }
    }
}
