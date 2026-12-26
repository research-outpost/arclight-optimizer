using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // PhysBones and constraints on bones whose mesh is gone all go, also where one holds another.
    internal sealed class BoneCleanerTests : AvatarTests
    {
        private static Transform[] Skirt(TestAvatar avatar)
        {
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, 1, 0)), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            var skirt = avatar.Bone("Skirt", avatar.Hips, new Vector3(0, -.1f, .1f));
            var middle = avatar.Bone("Skirt middle", skirt, new Vector3(0, -.1f, 0));
            var tip = avatar.Bone("Skirt tip", middle, new Vector3(0, -.1f, 0));
            tip.localRotation = Quaternion.Euler(10, 0, 0); // So that no endpoint takes its place.
            return new[] { skirt, middle, tip };
        }

        private static VRCPositionConstraint Constraint(Transform on, Transform source, Transform target = null)
        {
            var constraint = on.gameObject.AddComponent<VRCPositionConstraint>();
            constraint.TargetTransform = target;
            constraint.Sources.Add(new VRCConstraintSource(source, 1));
            return constraint;
        }

        private void AssertNothingIsLeft(TestAvatar avatar)
        {
            var built = Same(avatar);
            Assert.IsEmpty(built.All<VRCPhysBone>());
            Assert.IsEmpty(built.All<VRCPositionConstraint>());
            Assert.IsNull(built.Find("Skirt tip")); // A PhysBone's object stays: the descriptor's list of network IDs names it.
        }

        // The outer one on the bones themselves, or on an object of its own that comes later.
        [TestCase(true)]
        [TestCase(false)]
        public void AnUnseenPhysBoneInsideAnotherGoesWithIt(bool onTheBones)
        {
            var avatar = NewAvatar();
            var skirt = Skirt(avatar);
            avatar.PhysBone(skirt[1]);
            avatar.PhysBone(onTheBones ? skirt[0] : avatar.Bone("PhysBones", avatar.Root.transform, Vector3.zero)).rootTransform = skirt[0];
            AssertNothingIsLeft(avatar);
        }

        // Unity draws the vertices of a missing bone, but only while the list holds another bone.
        [Test]
        public void AMeshOnAMissingBoneIsStillDrawn()
        {
            var avatar = NewAvatar();
            var gone = avatar.Bone("Gone", avatar.Head, Vector3.zero);
            avatar.Skinned("Hair", avatar.Panel("Hair", new Vector3(0, 1, 0)), new[] { gone, avatar.Head }, v => new BoneWeight { weight0 = 1 }, avatar.Material("Hair", color: Color.green));
            UnityEngine.Object.DestroyImmediate(gone.gameObject);
            Same(avatar);
        }

        // Asks the pass itself: Modular Avatar gives every PhysBone a Root Transform.
        [Test]
        public void AnUnseenPhysBoneWithoutARootTransformGoesToo()
        {
            var avatar = NewAvatar();
            var skirt = Skirt(avatar);
            avatar.PhysBone(skirt[1]);
            avatar.PhysBone(avatar.Bone("PhysBones", avatar.Root.transform, Vector3.zero)).rootTransform = skirt[0];
            int gone = 0;
            var stage = new Stage(new Settings { Meshes = true }, () => AvatarAnalysis.Build(avatar.Root, Enumerable.Empty<KeyValuePair<object, VirtualAnimatorController>>())) { MeshesFinal = true };
            stage.Run(new[] { new UnseenPhysBones { Tell = (edit, done) => gone = done.PhysBones } });
            Assert.AreEqual(2, gone);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AnUnseenConstraintInsideAnotherGoesWithIt(bool onTheBones)
        {
            var avatar = NewAvatar();
            var skirt = Skirt(avatar);
            Constraint(skirt[1], avatar.Head);
            Constraint(onTheBones ? skirt[0] : avatar.Bone("Constraints", avatar.Root.transform, Vector3.zero), avatar.Head, skirt[0]);
            AssertNothingIsLeft(avatar);
        }

        // Nothing sees what the constraint moves, and only the constraint sees what the PhysBone moves.
        [Test]
        public void APhysBoneOnlyAnUnseenConstraintReadsGoesWithIt()
        {
            var avatar = NewAvatar();
            var skirt = Skirt(avatar);
            avatar.PhysBone(skirt[0]);
            Constraint(avatar.Bone("Pointer", avatar.Hips, Vector3.zero), skirt[1]);
            AssertNothingIsLeft(avatar);
        }

        [Test]
        public void WhatMovesTheMeshStays()
        {
            var avatar = NewAvatar();
            var skirt = Skirt(avatar);
            avatar.PhysBone(skirt[0]);
            avatar.Skinned("Skirt mesh", avatar.Panel("Skirt mesh", new Vector3(0, .6f, .1f)), skirt[1], avatar.Material("Cloth", null, Color.gray));
            Assert.AreEqual(1, Same(avatar).All<VRCPhysBone>().Length);
        }
    }
}
