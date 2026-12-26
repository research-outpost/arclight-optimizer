using System.Linq;
using NUnit.Framework;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // What one pass removes must not go on holding back the passes after it.
    internal sealed class LeftoverTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0);

        // VRChat gives the avatar's own Animator its controller, so most avatars ship without one, some with the component off. The outfit's has none
        // either, and nobody gives it one.
        [TestCase(true, true)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void HumanBonesWithoutWeightsStay(bool controller, bool enabled)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var animator = avatar.Root.GetComponent<Animator>();
            animator.runtimeAnimatorController = controller ? avatar.Fx : null;
            animator.enabled = enabled;
            avatar.Skinned("Body", avatar.Panel("Body", Left), avatar.Hips, avatar.Material("Skin", null, Color.gray));
            var outfit = avatar.Bone("Outfit", avatar.Root.transform, Vector3.zero);
            avatar.Bone("Outfit bone", outfit, Vector3.up);
            outfit.gameObject.AddComponent<Animator>();
            var built = Same(avatar);
            var mapped = built.Root.GetComponent<Animator>();
            var lost = animator.avatar.humanDescription.human.Select(b => b.boneName).Where(name => !built.Find(name)).ToList();
            Assert.IsEmpty(lost, "Bones of the rig are gone.");
            Assert.IsTrue(mapped.isHuman && mapped.GetBoneTransform(HumanBodyBones.Head) && mapped.GetBoneTransform(HumanBodyBones.LeftFoot));
            Assert.IsNull(built.Find("Outfit"));
        }

        // A culled Animator runs only while one of its renderers is in view, also one that has no mesh and draws nothing.
        [TestCase(AnimatorCullingMode.CullCompletely, true)]
        [TestCase(AnimatorCullingMode.AlwaysAnimate, false)]
        public void ARendererWithoutAMeshStaysWhereItStopsAnAnimator(AnimatorCullingMode mode, bool stays)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            avatar.Skinned("Body", avatar.Panel("Body", Left), avatar.Hips, avatar.Material("Skin", null, Color.gray));
            avatar.Bone("No sensor", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<SkinnedMeshRenderer>();
            var watcher = avatar.Bone("Watcher", avatar.Root.transform, Vector3.zero);
            var sensor = avatar.Bone("Sensor", watcher, Vector3.up).gameObject.AddComponent<SkinnedMeshRenderer>();
            sensor.localBounds = new Bounds(Vector3.up, Vector3.one * .5f);
            avatar.Bone("Plain sensor", watcher, Vector3.up).gameObject.AddComponent<MeshRenderer>();
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Watcher.controller");
            controller.layers[0].stateMachine.AddState("Seen").motion = avatar.Clip("Seen", (watcher, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(0)));
            var animator = watcher.gameObject.AddComponent<Animator>();
            animator.runtimeAnimatorController = controller;
            animator.cullingMode = mode;
            var built = Build(avatar);
            Assert.IsNull(built.Find("No sensor"));
            Assert.AreEqual(stays, (bool)built.Find("Sensor"));
            Assert.AreEqual(stays, (bool)built.Find("Plain sensor"));
            if (!stays) return;
            var kept = built.Find("Sensor").GetComponent<SkinnedMeshRenderer>();
            Assert.IsTrue(kept && kept.enabled && !kept.updateWhenOffscreen && !kept.rootBone && kept.GetComponentInParent<Animator>());
            Assert.AreEqual(sensor.localBounds, kept.localBounds);
        }

        // The layer has no weight and nothing raises it: it goes, and with it the only thing that could show the object.
        [Test]
        public void AnObjectOnlyADeadLayerShowsIsRemoved()
        {
            var avatar = NewAvatar();
            avatar.Settings.keepMmdShapes = false; // Would keep the first three FX layers, also one that never plays.
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, skin);
            var ghost = avatar.Plain("Ghost", avatar.Panel("Ghost", Right), avatar.Root.transform, skin);
            avatar.ToggleObject("Ghost", ghost.gameObject);
            var layers = avatar.Fx.layers;
            layers[layers.Length - 1].defaultWeight = 0;
            avatar.Fx.layers = layers;
            Assert.IsNull(Same(avatar).Find("Ghost"));
        }

        // The second PhysBone's object never turns on. Once it is gone nothing else moves the tail.
        [Test]
        public void ARemovedPhysBoneNoLongerMovesItsBones()
        {
            var avatar = NewAvatar();
            var tail = avatar.Bone("Tail", avatar.Hips, Vector3.back * .1f);
            var tip = avatar.Bone("Tip", tail, Vector3.back * .2f);
            avatar.Skinned("Tail", avatar.Panel("Tail", Left), new[] { tail, tip }, v => new BoneWeight { boneIndex0 = v.y > 1 ? 1 : 0, weight0 = 1 }, avatar.Material("Tail", null, Color.gray));
            avatar.PhysBone(tail).isAnimated = true;
            var old = avatar.Bone("Old", avatar.Root.transform, Vector3.zero).gameObject;
            old.AddComponent<VRCPhysBone>().rootTransform = tail;
            old.SetActive(false);
            Assert.IsFalse(Build(avatar).All<VRCPhysBone>().Single().isAnimated);
        }
    }
}
