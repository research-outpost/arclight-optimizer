using System.Linq;
using NUnit.Framework;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // The one box every mesh gets must hold it in any pose.
    internal sealed class BoundsUnifierTests : AvatarTests
    {
        // A raycast puts the lamp on whatever it hits, which can be outside any box around the body.
        [TestCase(false)]
        [TestCase(true)]
        public void AMeshARaycastPlacesKeepsItsOwnBox(bool placed)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            var stand = avatar.Bone("Stand", avatar.Hips, Vector3.zero);
            if (placed) avatar.Hips.gameObject.AddComponent<VRCRaycast>().ResultTransform = stand;
            var lamp = avatar.Skinned("Lamp", avatar.Panel("Lamp", stand.position, .1f), stand, avatar.Material("Lamp", avatar.Picture("Lamp")));
            Assert.AreEqual(placed, lamp.localBounds == Build(avatar).Skinned.Single().localBounds);
        }

        [TestCase(1f, 1f, 1.13f)]
        [TestCase(3f, 1f, 3.93f)] // A turn below a stretched chest makes the arm three times as long, but not the way to the chest.
        [TestCase(1f, 3f, 1.28f)] // Only what hangs on a stretched hand can get longer.
        public void TheSharedBoxHoldsAnArmInAnyPose(float chestHeight, float handHeight, float room)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            avatar.Head.parent.localScale = new Vector3(1, chestHeight, 1);
            var hand = avatar.Root.GetComponentsInChildren<Transform>().First(t => t.name == "LeftHand");
            hand.localScale = new Vector3(1, handHeight, 1);
            avatar.Skinned("Glove", avatar.Panel("Glove", hand.position, .1f), hand, avatar.Material("Glove", avatar.Picture("Glove")));

            var built = Build(avatar);
            var glove = built.Skinned.Single();
            Assert.AreEqual("Hips", glove.rootBone.name);
            Assert.AreEqual(Vector3.zero, glove.localBounds.center, "The mesh kept its own box, so this proves nothing.");
            Assert.LessOrEqual(glove.localBounds.extents.x, room, "The box is larger than it has to be.");
            var shoulder = built.Find("LeftUpperArm");
            var baked = new Mesh();
            for (int angle = 0; angle < 360; angle += 15)
            {
                shoulder.localRotation = Quaternion.Euler(0, 0, angle);
                glove.BakeMesh(baked, true);
                foreach (var vertex in baked.vertices)
                    Assert.IsTrue(glove.localBounds.Contains(glove.rootBone.InverseTransformPoint(glove.transform.TransformPoint(vertex))), "Outside the box at " + angle + " degrees.");
            }
            Object.DestroyImmediate(baked);
        }

        // A mesh in a mirrored frame shows its other side when moved to one that is not.
        [Test]
        public void AMirroredMeshKeepsItsRootBone()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            var mirror = avatar.Bone("Mirror", avatar.Hips, Vector3.zero);
            mirror.localScale = new Vector3(-1, 1, 1);
            var skin = avatar.Material("Skin", null, Color.gray, "lilToon");
            avatar.Skinned("Shoe", avatar.Panel("Shoe", new Vector3(0, 1, 0)), new[] { avatar.Hips, avatar.Head },
                v => new BoneWeight { boneIndex0 = v.y > 1 ? 1 : 0, weight0 = 1 }, skin).rootBone = mirror;
            Same(avatar).Says("Shoe (");
        }

        [Test]
        public void AMeshThatAClipMirrorsKeepsItsRootBone()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            var mirror = avatar.Bone("Mirror", avatar.Hips, Vector3.zero);
            const float end = -1;
            avatar.Skinned("Shoe", avatar.Panel("Shoe", new Vector3(0, 1, 0)), new[] { avatar.Hips, avatar.Head },
                v => new BoneWeight { boneIndex0 = v.y > 1 ? 1 : 0, weight0 = 1 }, avatar.Material("Skin", null, Color.gray, "lilToon")).rootBone = mirror;
            avatar.Slider("Flip", (mirror, typeof(Transform), "m_LocalScale.x", AnimationCurve.Linear(0, 1, 1, end)),
                (mirror, typeof(Transform), "m_LocalScale.y", AnimationCurve.Constant(0, 1, 1)), (mirror, typeof(Transform), "m_LocalScale.z", AnimationCurve.Constant(0, 1, 1)));
            Same(avatar).Says("Shoe (");
        }

        // Cloth moves in the space of the root bone, and particles are born in it.
        [TestCase(true, "Cloth simulates it")]
        [TestCase(false, "a particle system emits from it")]
        public void AMeshThatClothOrParticlesUseKeepsItsRootBone(bool cloth, string why)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            var chest = avatar.Head.parent; // Not the head: Modular Avatar swaps root bones there.
            string name = chest.name;
            var cape = avatar.Skinned("Cape", avatar.Panel("Cape", new Vector3(0, 1, 0)), chest, avatar.Material("Skin", null, Color.gray, "lilToon"));
            cape.rootBone = chest;
            cape.probeAnchor = avatar.Hips;
            if (cloth) cape.gameObject.AddComponent<Cloth>();
            else
            {
                var shape = avatar.Bone("Sparks", avatar.Hips, Vector3.zero).gameObject.AddComponent<ParticleSystem>().shape;
                shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
                shape.skinnedMeshRenderer = cape;
            }
            var built = Build(avatar);
            Assert.AreEqual(name, built.Skinned.Single().rootBone.name);
            built.Says("Cape (" + why + ")");
        }

        [Test]
        public void AnAvatarWithoutHipsIsToldWhyNothingChanged()
        {
            var avatar = NewAvatar();
            avatar.Settings.unifiedBounds = true;
            avatar.Skinned("Shirt", avatar.Panel("Shirt", new Vector3(0, 1, 0)), avatar.Hips, avatar.Material("Skin", null, Color.gray));
            Build(avatar).Says("Unified Bounds changed nothing");
        }

        // The build removes the shape and the hidden mesh, so neither needs room.
        [Test]
        public void TheSharedBoxHoldsOnlyWhatShips()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            var skin = avatar.Material("Skin", null, Color.gray);
            var shirt = avatar.Panel("Shirt", new Vector3(0, 1, 0));
            TestAvatar.AddShape(shirt, "Far", new Vector3(0, 0, 20));
            avatar.Skinned("Shirt", shirt, avatar.Hips, skin);
            avatar.Skinned("Hidden", avatar.Panel("Hidden", new Vector3(0, 1, 20)), avatar.Hips, skin).gameObject.SetActive(false);
            Assert.Less(Build(avatar).Skinned.Single().localBounds.size.x, 5);
        }

        // Unity places particles that move with their system in the root bone space of the mesh they come out of.
        [Test]
        public void ParticlesStayOnTheMeshTheyComeOutOf()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            var hat = avatar.Skinned("Hat", avatar.Panel("Hat", avatar.Head.position), avatar.Head, avatar.Material("Skin", null, Color.gray, "lilToon"));
            hat.rootBone = avatar.Head;
            var sparks = avatar.Bone("Sparks", avatar.Head, Vector3.zero).gameObject.AddComponent<ParticleSystem>();
            sparks.GetComponent<ParticleSystemRenderer>().sharedMaterial = avatar.Material("Spark", null, Color.yellow);
            var shape = sparks.shape;
            shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
            shape.skinnedMeshRenderer = hat;
            Same(avatar);
        }

        // Unity sorts what lies above queue 2500 by the centre of its box, farthest first. One box for all would leave that to chance.
        [TestCase(2460, true)]
        [TestCase(3000, false)]
        public void SeeThroughMeshesStaySortedByDistance(int queue, bool shared)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            SkinnedMeshRenderer Glass(string name, Color color, float z)
            {
                var material = avatar.Material(name, null, color, "Hidden/lilToonTransparent");
                material.SetFloat("_SrcBlend", 1); material.SetFloat("_DstBlend", 10); material.SetFloat("_ZWrite", 0);
                material.renderQueue = queue;
                var renderer = avatar.Skinned(name, avatar.Panel(name, new Vector3(0, .95f, z)), avatar.Hips, material);
                renderer.probeAnchor = avatar.Hips;
                renderer.localBounds = new Bounds(avatar.Hips.InverseTransformPoint(new Vector3(0, .95f, z)), Vector3.one * .6f);
                return renderer;
            }
            Glass("Far", new Color(0, 1, 0, .6f), -.2f);
            Glass("Near", new Color(1, 0, 0, .6f), .2f);
            Assert.AreEqual(shared, Same(avatar).Skinned.Select(r => r.localBounds).Distinct().Count() == 1);
        }
    }
}
