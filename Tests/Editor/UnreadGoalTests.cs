using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Hand and foot goals leave a dance only when nothing reads them; the avatar moves the same either way.
    internal sealed class UnreadGoalTests : AvatarTests
    {
        internal static string[] GoalsOf(AnimationClip clip) => AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(Animator))
            .Select(b => b.propertyName.Split('.')[0]).Where(p => Dances.Limbs.Any(l => p == l + "T" || p == l + "Q")).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray();
        private static readonly string[] All = Dances.Limbs.SelectMany(l => new[] { l + "Q", l + "T" }).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        private static readonly string[] Feet = All.Where(p => p.Contains("Foot")).ToArray();

        private TestAvatar Dancer(out AnimationClip dance)
        {
            LateStage.BeginBuild(); // What follows counts as made by the build.
            var avatar = NewAvatar();
            avatar.Humanoid();
            dance = Dances.Dance(avatar, "Dance");
            Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.Action, Dances.Controller(avatar, "Action", dance));
            return avatar;
        }

        // The last step of an upload; fails if the avatar moves by more than two looks at the same avatar differ.
        private static void Late(TestAvatar avatar)
        {
            AssetDatabase.SaveAssets();
            var before = Dances.Moves(avatar);
            var noise = Dances.Apart(before, Dances.Moves(avatar));
            Assert.Greater(Dances.Apart(before, before.Select(f => before[0]).ToList()).Metres, .02f, "Nothing danced, so this proves nothing.");
            LateStage.Run(avatar.Root, animations: true);
            var after = Dances.Apart(before, Dances.Moves(avatar));
            Assert.LessOrEqual(after.Metres, noise.Metres + 1e-6f, "The avatar moves differently.");
            Assert.LessOrEqual(after.Degrees, noise.Degrees + 1e-3, "The avatar moves differently.");
        }

        [Test]
        public void ADanceLosesTheGoalsNothingReads()
        {
            var avatar = Dancer(out var dance);
            int others = AnimationUtility.GetCurveBindings(dance).Length - 28;
            string settings = JsonUtility.ToJson(AnimationUtility.GetAnimationClipSettings(dance));

            Late(avatar);

            CollectionAssert.IsEmpty(GoalsOf(dance));
            Assert.AreEqual(others, AnimationUtility.GetCurveBindings(dance).Length);
            Assert.AreEqual(2, dance.length);
            Assert.AreEqual(settings, JsonUtility.ToJson(AnimationUtility.GetAnimationClipSettings(dance)));
        }

        // Mirrored, mixed in a blend tree, faded into, on a second layer: still no reader.
        [Test]
        public void EveryWayToPlayADanceMovesTheSame()
        {
            var avatar = Dancer(out var dance);
            var second = Dances.Dance(avatar, "Second", 2);
            var tree = new BlendTree { name = "Mix", blendType = BlendTreeType.Simple1D, blendParameter = "Mix", useAutomaticThresholds = false };
            tree.AddChild(dance, -1);
            tree.AddChild(second, 1);
            var controller = Dances.Controller(avatar, "Many", dance, second, tree);
            AssetDatabase.AddObjectToAsset(tree, controller);
            controller.AddParameter("Mix", AnimatorControllerParameterType.Float);
            var states = controller.layers[0].stateMachine.states;
            states[1].state.mirror = true;
            var fade = states[0].state.AddTransition(states[1].state);
            fade.hasExitTime = true; fade.exitTime = .2f; fade.duration = .5f;
            controller.AddLayer(new AnimatorControllerLayer { name = "Over", defaultWeight = .5f, stateMachine = new AnimatorStateMachine { name = "Over" } });
            AssetDatabase.AddObjectToAsset(controller.layers[1].stateMachine, controller);
            controller.layers[1].stateMachine.AddState("Second").motion = second;
            Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.Action, controller);

            Late(avatar);

            CollectionAssert.IsEmpty(GoalsOf(dance).Concat(GoalsOf(second)));
        }

        // One reader each, and what it keeps. Take a guard away and the poses or the kept goals differ.
        [TestCase("Foot IK", true)]
        [TestCase("Foot IK in another controller", true)]
        [TestCase("Foot IK in a nested state machine", true)]
        [TestCase("Stabilize Feet", true)]
        [TestCase("height based upon feet", true)]
        [TestCase("Apply Root Motion", false)]
        [TestCase("IK pass", false)]
        [TestCase("IK pass in another controller", false)]
        [TestCase("IK pass on a synced layer", false)]
        [TestCase("a parameter", false)]
        [TestCase("an override controller", false)]
        [TestCase("a station", false)]
        [TestCase("Foot IK in a station", true)]
        [TestCase("IK pass in a station", false)]
        [TestCase("an override controller in a station", false)]
        [TestCase("another Animator", false)]
        public void AReaderKeepsTheGoalsItReads(string reader, bool onlyFeet)
        {
            var avatar = Dancer(out var dance);
            var action = (AnimatorController)avatar.Descriptor.baseAnimationLayers.Single(l => l.type == VRCAvatarDescriptor.AnimLayerType.Action).animatorController;
            var other = Dances.Controller(avatar, "Other", Dances.Dance(avatar, "Other", 2, goals: false));
            void IkPass(AnimatorController controller) { var layers = controller.layers; layers[layers.Length - 1].iKPass = true; controller.layers = layers; }
            void Seat(RuntimeAnimatorController controller) => avatar.Bone("Seat", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<VRCStation>().animatorController = controller;
            switch (reader)
            {
                case "Foot IK": action.layers[0].stateMachine.states[0].state.iKOnFeet = true; break;
                case "Foot IK in another controller":
                    other.layers[0].stateMachine.states[0].state.iKOnFeet = true;
                    Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.FX, other);
                    break;
                case "Foot IK in a nested state machine": action.layers[0].stateMachine.AddStateMachine("Inner").AddState("Deep").iKOnFeet = true; break;
                case "Stabilize Feet": avatar.Root.GetComponent<Animator>().stabilizeFeet = true; break;
                case "height based upon feet":
                    var settings = AnimationUtility.GetAnimationClipSettings(dance);
                    settings.heightFromFeet = true;
                    settings.keepOriginalPositionY = false;
                    AnimationUtility.SetAnimationClipSettings(dance, settings);
                    break;
                case "Apply Root Motion": avatar.Root.GetComponent<Animator>().applyRootMotion = true; Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.FX, other); break;
                case "IK pass": IkPass(action); break;
                case "IK pass in another controller": IkPass(other); Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.FX, other); break;
                case "IK pass on a synced layer": action.AddLayer(new AnimatorControllerLayer { name = "Synced", syncedLayerIndex = 0, stateMachine = new AnimatorStateMachine() }); IkPass(action); break;
                case "a parameter": action.AddParameter("LeftHandT.x", AnimatorControllerParameterType.Float); break;
                case "an override controller": Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.FX, avatar.Asset(new AnimatorOverrideController(other), "Override")); break;
                case "a station": Seat(Dances.Controller(avatar, "Seat", dance)); break;
                case "Foot IK in a station": other.layers[0].stateMachine.states[0].state.iKOnFeet = true; Seat(other); break;
                case "IK pass in a station": IkPass(other); Seat(other); break;
                case "an override controller in a station": Seat(avatar.Asset(new AnimatorOverrideController(other), "Override")); break;
                case "another Animator": avatar.Bone("Friend", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<Animator>().runtimeAnimatorController = Dances.Controller(avatar, "Friend", dance); break;
            }

            Late(avatar);

            CollectionAssert.AreEqual(onlyFeet ? Feet : All, GoalsOf(dance));
        }

        // The goals outlast the dance and so set how long it is.
        [Test]
        public void ADanceKeepsItsLength()
        {
            var avatar = Dancer(out var dance);
            AnimationUtility.SetEditorCurve(dance, EditorCurveBinding.FloatCurve("", typeof(Animator), "LeftHandT.x"), AnimationCurve.Linear(0, 0, 3, 1));
            float length = dance.length;
            Assert.AreEqual(3, length);

            Late(avatar);

            Assert.AreEqual(length, dance.length);
            CollectionAssert.AreEqual(All, GoalsOf(dance));
        }

        // Without them it would no longer be a humanoid clip.
        [Test]
        public void AClipOfNothingButGoalsStays()
        {
            var avatar = Dancer(out var dance);
            var reach = Dances.Dance(avatar, "Reach", 3, body: false);
            Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.FX, Dances.Controller(avatar, "FX2", reach));

            Late(avatar);

            CollectionAssert.IsEmpty(GoalsOf(dance));
            CollectionAssert.AreEqual(All, GoalsOf(reach));
        }

        [Test]
        public void TheCreatorsOwnClipIsNotWrittenTo()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var dance = Dances.Dance(avatar, "Dance");
            LateStage.BeginBuild();
            Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.Action, Dances.Controller(avatar, "Action", dance));

            Late(avatar);

            CollectionAssert.AreEqual(All, GoalsOf(dance));
        }
    }
}
