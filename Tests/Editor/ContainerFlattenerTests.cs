using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Empty objects that only hold others go, each on its own merits.
    internal sealed class ContainerFlattenerTests : AvatarTests
    {
        private static Transform Container(TestAvatar avatar, string name, string child, float height, Transform parent = null)
        {
            var container = avatar.Bone(name, parent ? parent : avatar.Root.transform, Vector3.zero);
            avatar.Plain(child, avatar.Panel(child, new Vector3(0, height, 0)), container, avatar.Material(child, avatar.Picture(child)));
            return container;
        }

        [Test]
        public void ACurveLeftOverOnOneContainerKeepsOnlyThatOne()
        {
            var avatar = NewAvatar();
            var named = Container(avatar, "Old outfit", "Shirt", .6f);
            var free = Container(avatar, "Outfits", "Jacket", 1.1f);
            avatar.ToggleObject("Jacket", free.GetChild(0).gameObject);
            foreach (var clip in avatar.Fx.animationClips)
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(avatar.PathOf(named), typeof(MeshRenderer), "m_Enabled"), TestAvatar.Still(1));
            var built = Same(avatar);
            Assert.IsNull(built.Find("Outfits"));
            Assert.IsNotNull(built.Find("Old outfit"), "A curve names it.");
        }

        // Its own objects are found by their paths; everything outside it is not its business.
        [TestCase(true)]
        [TestCase(false)]
        public void APropWithItsOwnAnimationKeepsOnlyItsOwnContainers(bool legacy)
        {
            var avatar = NewAvatar();
            Container(avatar, "Outfits", "Jacket", 1.1f);
            var prop = avatar.Bone("Prop", avatar.Root.transform, new Vector3(0, 0, .1f));
            var inside = Container(avatar, "Parts", "Wheel", .6f, prop);
            var clip = new AnimationClip { legacy = legacy };
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Parts/Wheel", typeof(MeshRenderer), "m_Enabled"), TestAvatar.Still(1));
            avatar.Asset(clip, "Spin");
            if (legacy) prop.gameObject.AddComponent<Animation>().AddClip(clip, "Spin");
            else
            {
                var animator = prop.gameObject.AddComponent<Animator>();
                animator.avatar = avatar.Asset(AvatarBuilder.BuildGenericAvatar(prop.gameObject, ""), "Prop rig");
                var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Prop.controller");
                controller.layers[0].stateMachine.AddState("Spin").motion = clip;
                animator.runtimeAnimatorController = controller;
            }
            var built = Same(avatar);
            Assert.IsNull(built.Find("Outfits"));
            Assert.IsNotNull(built.Find(inside.name));
        }

        // A curve's path can only change in a clip that plays on one object.
        [Test]
        public void AClipTwoPropsPlayKeepsTheContainersItNames()
        {
            var avatar = NewAvatar();
            avatar.Toys(toy => Container(avatar, "Parts", "Wheel", 1, toy), EditorCurveBinding.FloatCurve("Parts/Wheel", typeof(MeshRenderer), "m_Enabled"), 1);
            RunShared(avatar, new ContainerFlattener());
            Assert.AreEqual(2, avatar.Root.GetComponentsInChildren<Transform>(true).Count(t => t.name == "Parts"));
        }

        // One mask path cannot name what both controllers mean once a container above it is gone for one of them.
        [Test]
        public void AMaskThatAPropUsesTooKeepsTheContainersItNames()
        {
            var avatar = NewAvatar();
            var outfits = Container(avatar, "Outfits", "Jacket", 1.1f);
            var prop = avatar.Bone("Prop", avatar.Root.transform, new Vector3(0, 0, .1f));
            avatar.Plain("Wheel", avatar.Panel("Wheel", new Vector3(0, .6f, 0)), prop, avatar.Material("Wheel", avatar.Picture("Wheel")));
            avatar.ToggleObject("Jacket", outfits.GetChild(0).gameObject);
            var mask = new AvatarMask { transformCount = 1 };
            mask.SetTransformPath(0, "Outfits/Jacket");
            mask.SetTransformActive(0, true);
            avatar.Asset(mask, "Mask");
            void Use(AnimatorController controller) { var layers = controller.layers; layers[layers.Length - 1].avatarMask = mask; controller.layers = layers; }
            Use(avatar.Fx);
            var own = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Prop.controller");
            own.layers[0].stateMachine.AddState("Spin").motion = avatar.Clip("Spin", (avatar.Root.transform, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(0)));
            Use(own);
            prop.gameObject.AddComponent<Animator>().runtimeAnimatorController = own;
            RunShared(avatar, new ContainerFlattener());
            Assert.IsTrue(outfits, "The mask names what is in it.");
        }

        // Dance worlds animate the path "Body" of every avatar. The mask in VRChat's own layers names it too, so an avatar that replaces them all is
        // a separate case.
        [TestCase(true)]
        [TestCase(false)]
        public void AFaceBelowAContainerDoesNotBecomeTheBodyOfDanceWorlds(bool defaultLayers)
        {
            var avatar = NewAvatar();
            if (!defaultLayers)
            {
                var empty = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Empty.controller");
                foreach (var layers in new[] { avatar.Descriptor.baseAnimationLayers, avatar.Descriptor.specialAnimationLayers })
                    for (int i = 0; i < layers.Length; i++)
                        if (layers[i].isDefault) { layers[i].isDefault = false; layers[i].animatorController = empty; }
            }
            var meshes = avatar.Bone("Meshes", avatar.Root.transform, Vector3.zero);
            Container(avatar, "Face", "Body", 1.1f, meshes);
            var built = Same(avatar);
            Assert.AreNotSame(built.Root.transform, built.Find("Body").parent);
            Assert.IsNull(built.Find("Meshes"), "The container above it can still go.");
        }
    }
}
