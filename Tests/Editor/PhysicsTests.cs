using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class PhysicsTests : AvatarTests
    {
        // A chain of two bones that swings a small mesh.
        private static VRCPhysBone Chain(TestAvatar avatar, string name, Transform parent, Vector3 local)
        {
            var root = avatar.Bone(name, parent, local);
            var tip = avatar.Bone(name + " tip", root, new Vector3(0, .1f, 0));
            avatar.Skinned(name + " mesh", avatar.Panel(name, tip.position, .1f, 1), tip, avatar.Material(name, null, Color.gray));
            return avatar.PhysBone(root);
        }

        // An ear with a ribbon that swings by itself. With Ignore Other Phys Bones the ear has one child left, its tip, so its root swings, and what
        // sits on it must. Without, it has two and VRChat holds the root still.
        [TestCase(true, ExpectedResult = 2)]
        [TestCase(false, ExpectedResult = 1)]
        public int AMeshOnARootThatSwingsStaysApart(bool ignoreOthers)
        {
            var avatar = NewAvatar();
            var ear = Chain(avatar, "Ear", avatar.Head, new Vector3(0, .1f, 0));
            ear.ignoreOtherPhysBones = ignoreOthers;
            Chain(avatar, "Ribbon", ear.transform, new Vector3(.1f, 0, 0));
            var metal = avatar.Material("Metal", null, Color.yellow, "lilToon");
            foreach (var (bone, name) in new[] { (ear.transform, "Ring"), (avatar.Head, "Crown") })
            {
                bone.gameObject.AddComponent<MeshFilter>().sharedMesh = avatar.Panel(name, Vector3.zero, .1f, 1);
                var renderer = bone.gameObject.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = metal;
                renderer.lightProbeUsage = LightProbeUsage.Off; renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            }
            return Same(avatar).All<MeshRenderer>().Length;
        }

        // A point still lies inside the sender that touches it, and a box takes its shape from Size alone.
        [TestCase(ContactBase.ShapeType.Sphere)]
        [TestCase(ContactBase.ShapeType.Box)]
        public void AReceiverWithNoRadiusStays(ContactBase.ShapeType shape)
        {
            var avatar = NewAvatar();
            var receiver = avatar.Head.gameObject.AddComponent<VRCContactReceiver>();
            receiver.receiverType = ContactReceiver.ReceiverType.Proximity;
            receiver.shapeType = shape; receiver.radius = 0; receiver.height = 0;
            receiver.parameter = "Nose";
            avatar.Settings.keepOscParameters = true; // Nothing here reads it.
            receiver.collisionTags = new List<string> { "Hand" };
            Assert.AreEqual(1, Same(avatar).All<VRCContactReceiver>().Length);
        }

        // A clip names an entry by its number.
        [TestCase(false, ExpectedResult = 2)]
        [TestCase(true, ExpectedResult = 3)]
        public int AListOfCollidersAClipChangesKeepsItsNumbers(bool changed)
        {
            var avatar = NewAvatar();
            var tail = Chain(avatar, "Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            var legs = Enumerable.Range(0, 2).Select(i => { var leg = avatar.Hips.gameObject.AddComponent<VRCPhysBoneCollider>(); leg.radius = .1f + i; return leg; }).ToList();
            tail.colliders = new List<VRCPhysBoneColliderBase> { null, legs[0], legs[1] };
            avatar.Toggle("Soft", avatar.Clip("Soft off"), changed ? BoneMergerTests.Swap(avatar, tail, "colliders.Array.data[1]", null) : avatar.Clip("Soft on"));
            return Same(avatar).All<VRCPhysBone>().Single().colliders.Count;
        }

        // Each entry pushes once, and one push seldom frees the bone, so a repeat counts. Two equal colliders become one listed twice, unless one
        // also pushes chains that never list it.
        [TestCase(VRCPhysBoneBase.AdvancedBool.False, true, ExpectedResult = 1)]
        [TestCase(VRCPhysBoneBase.AdvancedBool.False, false, ExpectedResult = 1)] // An avatar switched off in the scene.
        [TestCase(VRCPhysBoneBase.AdvancedBool.True, true, ExpectedResult = 2)]
        public int EveryListedColliderStillPushes(VRCPhysBoneBase.AdvancedBool global, bool active)
        {
            var avatar = NewAvatar();
            var tail = Chain(avatar, "Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            var legs = Enumerable.Range(0, 2).Select(_ => { var leg = avatar.Hips.gameObject.AddComponent<VRCPhysBoneCollider>(); leg.radius = .1f; leg.globalCollision = global; return leg; }).ToList();
            tail.colliders = new List<VRCPhysBoneColliderBase> { legs[0], null, legs[1], legs[0] };
            var built = Same(avatar, active: active);
            var listed = built.All<VRCPhysBone>().Single().colliders;
            Assert.AreEqual(3, listed.Count);
            Assert.IsTrue(listed.All(c => c));
            return built.All<VRCPhysBoneCollider>().Length;
        }

        // Is Animated stays while the scale above a chain can change; a parent constraint only moves and turns it.
        [TestCase(typeof(VRCParentConstraint), false)]
        [TestCase(typeof(VRCScaleConstraint), true)]
        [TestCase(typeof(UnityEngine.Animations.ParentConstraint), false)]
        [TestCase(typeof(UnityEngine.Animations.ScaleConstraint), true)]
        public void OnlyAScaleConstraintKeepsAChainAnimated(System.Type type, bool animated)
        {
            var avatar = NewAvatar();
            var holder = avatar.Bone("Holder", avatar.Hips, new Vector3(0, 0, -.1f));
            Chain(avatar, "Tail", holder, Vector3.zero).isAnimated = true;
            var constraint = holder.gameObject.AddComponent(type);
            if (constraint is VRCConstraintBase vrc) { vrc.Sources.Add(new VRCConstraintSource(avatar.Head, 1)); vrc.IsActive = true; }
            else
            {
                var unity = (UnityEngine.Animations.IConstraint)constraint;
                unity.AddSource(new UnityEngine.Animations.ConstraintSource { sourceTransform = avatar.Head, weight = 1 });
                unity.constraintActive = true;
            }
            Assert.AreEqual(animated, Same(avatar).All<VRCPhysBone>().Single().isAnimated);
        }

        // Stub moves nothing: its PhysBone goes, and the bones only the network ID list still names. Tail, later in that list, keeps the number it
        // has without Arclight, or players would see each other's grabs elsewhere.
        [Test]
        public void ThePhysBoneListOfTheDescriptorKeepsNoBoneAlive()
        {
            var avatar = NewAvatar();
            var stub = avatar.Bone("Stub", avatar.Hips, new Vector3(0, .1f, 0));
            avatar.Bone("Stub tip", stub, new Vector3(0, .1f, 0));
            avatar.PhysBone(stub);
            Chain(avatar, "Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            int Id(Built built)
            {
                Assert.IsTrue(NetworkIdPins.Pin(built.Root)); // The SDK's own step, which comes after NDMF.
                return built.Root.GetComponent<VRCAvatarDescriptor>().NetworkIDCollection.Single(p => p.gameObject.name == "Tail").ID;
            }
            var after = Same(avatar);
            Assert.IsNull(after.Find("Stub"));
            Assert.IsNull(after.Find("Stub tip"));
            int id = Id(after);
            Object.DestroyImmediate(after.Root);
            Assert.AreEqual(Id(Build(avatar, arclight: false)), id);
        }
    }
}
