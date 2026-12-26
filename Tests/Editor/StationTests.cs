using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A seat with its own pose: VRChat plays its controller on the sitting avatar in place of the Sitting layer. The pose is not played here, so each
    // test asks for what it needs.
    internal sealed class StationTests : AvatarTests
    {
        private TestAvatar Avatar()
        {
            var avatar = NewAvatar();
            avatar.Settings.keepMmdShapes = false;
            return avatar;
        }

        // over: through an override controller, as when a creator only swaps a finished seat's pose.
        private (VRCStation Station, AnimatorState State) Seat(TestAvatar avatar, AnimationClip pose, bool over = false)
        {
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Seat.controller");
            var state = controller.layers[0].stateMachine.AddState("Sit");
            state.motion = pose;
            var station = avatar.Bone("Seat", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<VRCStation>();
            station.animatorController = controller;
            if (over)
            {
                state.motion = avatar.Clip("Stand in", (avatar.Hips, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(0)));
                var swapped = avatar.Asset(new AnimatorOverrideController(controller), "Seat override");
                swapped[(AnimationClip)state.motion] = pose;
                station.animatorController = swapped;
            }
            return (station, state);
        }

        private static SkinnedMeshRenderer Coat(TestAvatar avatar, string name, float x, Transform top) =>
            avatar.Skinned(name, avatar.Panel(name, new Vector3(x, 1.1f, 0), .3f), new[] { avatar.Hips, top }, v => new BoneWeight { boneIndex0 = v.y > 1.1f ? 1 : 0, weight0 = 1 },
                avatar.Material(name, null, Color.gray, "lilToon"));

        [TestCase(null, false)] // Nothing sits.
        [TestCase("pose", true)]
        [TestCase("override", true)]
        [TestCase("editor only", false)]
        public void ABoneTheSittingPoseMovesStays(string seat, bool stays)
        {
            var avatar = Avatar();
            var tail = avatar.Bone("Tail", avatar.Head, new Vector3(0, .1f, 0));
            Coat(avatar, "Coat", 0, tail);
            var pose = avatar.Clip("Sit", (tail, typeof(Transform), "localEulerAnglesRaw.x", TestAvatar.Still(80)));
            if (seat != null && Seat(avatar, pose, seat == "override").Station is var station && seat == "editor only") station.tag = "EditorOnly";
            Assert.AreEqual(stays, Same(avatar).Find("Tail") != null);
        }

        // A clip can give the seat another controller; only then it has the pose.
        [Test]
        public void ABoneOnlyASwappedInPoseMovesStays()
        {
            var avatar = Avatar();
            var tail = avatar.Bone("Tail", avatar.Head, new Vector3(0, .1f, 0));
            Coat(avatar, "Coat", 0, tail);
            var (station, _) = Seat(avatar, null);
            avatar.Toggle("Lie down", null, BoneMergerTests.Swap(avatar, station, "animatorController", Lying(avatar, tail)));
            var built = Build(avatar, stops: "changes the Animator Controller of|could not be fully read|could not read all of");
            Assert.IsNotNull(built.Find("Tail"));
            StringAssert.StartsWith("The Console names the object", FailureTests.InTheWindow().OfType<SimpleError>().Single().FormatHint());
            built.Says("An animation changes the Animator Controller of Seat. Arclight can't see what the new one animates, so no texture was cleaned.");
        }

        private AnimatorController Lying(TestAvatar avatar, Transform tail)
        {
            var lying = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Lying.controller");
            lying.layers[0].stateMachine.AddState("Lie").motion = avatar.Clip("Lie", (tail, typeof(Transform), "localEulerAnglesRaw.x", TestAvatar.Still(80)));
            return lying;
        }

        // An object only the pose shows, with a shape only the pose raises.
        [TestCase(false)]
        [TestCase(true)]
        public void WhatOnlyTheSittingPoseShowsStays(bool sits)
        {
            var avatar = Avatar();
            var blanket = Coat(avatar, "Blanket", 0, avatar.Head);
            TestAvatar.AddShape(blanket.sharedMesh, "Spread", new Vector3(0, .1f, 0));
            blanket.gameObject.SetActive(false);
            Coat(avatar, "Coat", .4f, avatar.Head);
            if (sits) Seat(avatar, avatar.Clip("Sit", (blanket.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)), (blanket.transform, typeof(SkinnedMeshRenderer), "blendShape.Spread", TestAvatar.Still(100))));
            var shown = Same(avatar).Find("Blanket");
            Assert.AreEqual(sits, shown != null);
            if (sits) Assert.AreEqual(1, shown.GetComponent<SkinnedMeshRenderer>().sharedMesh.blendShapeCount);
        }

        // Arclight cannot send the pose's curves to another mesh.
        [TestCase("m_IsActive")]
        [TestCase("m_Enabled")]
        [TestCase("material._Cutoff")]
        public void AMeshTheSittingPoseChangesStaysApart(string property)
        {
            var avatar = Avatar();
            var coat = Coat(avatar, "Coat", -.2f, avatar.Head);
            coat.probeAnchor = Coat(avatar, "Skirt", .2f, avatar.Head).probeAnchor = avatar.Hips;
            Seat(avatar, avatar.Clip("Sit", (coat.transform, property == "m_IsActive" ? typeof(GameObject) : typeof(SkinnedMeshRenderer), property, TestAvatar.Still(0))));
            Assert.AreEqual(2, Same(avatar).Skinned.Length);
        }

        // Its paths and its mask's cannot follow an object that moves up.
        [TestCase(false)]
        [TestCase(true)]
        public void AContainerTheSeatNamesStays(bool byMask)
        {
            var avatar = Avatar();
            var outfits = avatar.Bone("Outfits", avatar.Root.transform, Vector3.zero);
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", Vector3.up), outfits, avatar.Material("Jacket", avatar.Picture("Jacket")));
            var (station, _) = Seat(avatar, byMask ? avatar.Clip("Sit") : avatar.Clip("Sit", (jacket.transform, typeof(MeshRenderer), "m_Enabled", TestAvatar.Still(0))));
            if (byMask)
            {
                var mask = new AvatarMask { transformCount = 1 };
                mask.SetTransformPath(0, "Outfits/Jacket");
                var layers = ((AnimatorController)station.animatorController).layers;
                layers[0].avatarMask = avatar.Asset(mask, "Mask");
                ((AnimatorController)station.animatorController).layers = layers;
            }
            Assert.IsNotNull(Same(avatar).Find("Outfits"));
        }

        // The pose shares the avatar's parameters: a driver may write one only it reads.
        [TestCase(false)]
        [TestCase(true)]
        public void ADriverOfAValueTheSeatReadsStays(bool sits)
        {
            var avatar = Avatar();
            avatar.Parameter("Slouch", expression: false);
            var hat = avatar.Plain("Hat", avatar.Panel("Hat", Vector3.up), avatar.Root.transform, avatar.Material("Hat"));
            var layer = avatar.ToggleObject("Hat", hat.gameObject);
            layer.stateMachine.states.Single(s => s.state.name == "On").state.AddStateMachineBehaviour<VRCAvatarParameterDriver>()
                .parameters.Add(new VRC.SDKBase.VRC_AvatarParameterDriver.Parameter { name = "Slouch", value = 1 });
            var (station, state) = Seat(avatar, null);
            if (sits)
            {
                var controller = (AnimatorController)station.animatorController;
                controller.AddParameter("Slouch", AnimatorControllerParameterType.Bool);
                state.AddTransition(controller.layers[0].stateMachine.AddState("Slouch")).AddCondition(AnimatorConditionMode.If, 0, "Slouch");
            }
            Assert.AreEqual(sits ? 1 : 0, Same(avatar).Fx.layers.SelectMany(l => l.stateMachine.states).SelectMany(s => s.state.behaviours).OfType<VRCAvatarParameterDriver>().Count());
        }

        // A state without a clip writes nothing, so what the pose does there shows.
        [TestCase(false)]
        [TestCase(true)]
        public void AToggleThatLetsTheSittingPoseShowStays(bool sits)
        {
            var avatar = Avatar();
            var coat = Coat(avatar, "Coat", 0, avatar.Head);
            TestAvatar.AddShape(coat.sharedMesh, "Lift", new Vector3(0, .1f, 0));
            AnimationClip Lift(string name, float value) => avatar.Clip(name, (coat.transform, typeof(SkinnedMeshRenderer), "blendShape.Lift", TestAvatar.Still(value)));
            avatar.Toggle("Lift", null, Lift("Lift on", 50), writeDefaults: true);
            if (sits) Seat(avatar, Lift("Sit", 100));
            foreach (string other in new[] { "Hat", "Bag" }) // Layers for it to join.
            {
                var part = avatar.Plain(other, avatar.Panel(other, new Vector3(other == "Hat" ? -.4f : .4f, .5f, 0), .2f), avatar.Root.transform, avatar.Material(other));
                AnimationClip Shown(string name, float value) => avatar.Clip(name, (part.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(value)));
                avatar.Toggle(other, Shown(other + " off", 0), Shown(other + " on", 1), writeDefaults: true);
            }
            Assert.AreEqual(sits, Same(avatar).Fx.layers.Any(l => l.name == "Lift"));
        }

        // On load VRChat gives a station a collider, and a Unity constraint a constraint of its own. Clips can drive both.
        [TestCase(typeof(VRCStation), typeof(BoxCollider), "m_Enabled", true)]
        [TestCase(typeof(UnityEngine.Animations.PositionConstraint), typeof(VRC.SDK3.Dynamics.Constraint.Components.VRCPositionConstraint), "IsActive", true)]
        [TestCase(typeof(AudioSource), typeof(BoxCollider), "m_Enabled", false)]
        public void ACurveOnWhatVRChatAddsStays(System.Type there, System.Type added, string property, bool stays)
        {
            var avatar = Avatar();
            var platform = avatar.Bone("Platform", avatar.Root.transform, Vector3.zero);
            platform.gameObject.AddComponent(there);
            var clip = avatar.Clip("Fly", (platform, added, property, TestAvatar.Still(0)), (avatar.Hips, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(0)));
            avatar.Layer("Fly").stateMachine.AddState("Fly").motion = clip;
            avatar.Layer("Platform").stateMachine.AddState("Platform").motion = avatar.Clip("Platform", (platform, added, property, TestAvatar.Still(0)));
            bool reported = AvatarAnalyzer.Group(AvatarAnalyzer.Check(avatar.Root)).Any(f => f.Key.StartsWith("path|FX", System.StringComparison.Ordinal));
            bool removed = AnimationKeyReducer.RemoveDead(new[] { Object.Instantiate(clip) }, avatar.Root.transform, new HashSet<AnimationClip>(), new HashSet<Transform>()) > 0;
            bool layer = Build(avatar).Fx.layers.Any(l => l.name == "Platform");
            Assert.AreEqual($"reported {!stays}, curve removed {!stays}, layer kept {stays}", $"reported {reported}, curve removed {removed}, layer kept {layer}");
        }

        // A control in the seat names a layer by position: it must stay, and stay there.
        [Test]
        public void ALayerTheSeatTurnsUpStays()
        {
            var avatar = Avatar();
            AnimationClip Shows(string name) => avatar.Clip(name, (avatar.Plain(name, avatar.Panel(name, Vector3.up, .2f), avatar.Root.transform, avatar.Material(name)).transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(0)));
            foreach (string name in new[] { "Idle", "Raised" }) avatar.Layer(name, 0).stateMachine.AddState(name).motion = Shows(name);
            var control = Seat(avatar, null).State.AddStateMachineBehaviour<VRCAnimatorLayerControl>();
            control.playable = VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX; control.layer = 2; control.goalWeight = 1;
            var layers = Same(avatar).Fx.layers;
            Assert.AreEqual("Raised", layers[2].name);
            Assert.IsNotNull(layers[2].stateMachine.states.Single().state.motion);
        }

        // The curve of a shape that only the mesh worn while sitting has.
        [TestCase(false)]
        [TestCase(true)]
        public void ACurveForTheMeshTheSittingPoseSwapsInStays(bool sits)
        {
            LateStage.BeginBuild(); // What follows counts as made by the build.
            var avatar = Avatar();
            var coat = Coat(avatar, "Coat", 0, avatar.Head);
            var folded = Object.Instantiate(coat.sharedMesh);
            TestAvatar.AddShape(folded, "Lift", new Vector3(0, .1f, 0));
            avatar.Asset(folded, "Folded");
            if (sits) Seat(avatar, BoneMergerTests.Swap(avatar, coat, "m_Mesh", folded));
            var clip = avatar.Clip("Lift", (coat.transform, typeof(SkinnedMeshRenderer), "blendShape.Lift", TestAvatar.Still(100)), (avatar.Hips, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(0)));
            avatar.Layer("Lift").stateMachine.AddState("Lift").motion = clip;
            LateStage.Run(avatar.Root, animations: true);
            Assert.AreEqual(sits, AnimationUtility.GetCurveBindings(clip).Any(b => b.propertyName == "blendShape.Lift"));
        }
    }
}
