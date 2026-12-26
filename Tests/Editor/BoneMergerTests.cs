using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Bones that never move apart from their parent become it; the mesh stays where it is.
    internal sealed class BoneMergerTests : AvatarTests
    {
        // The right half hangs on the ribbon, which is turned and was enlarged after the mesh was made for it.
        private static SkinnedMeshRenderer Ribbon(TestAvatar avatar, out Transform bone)
        {
            var ribbon = bone = avatar.Bone("Ribbon", avatar.Head, new Vector3(.1f, .05f, 0));
            bone.localRotation = Quaternion.Euler(10, 20, 30);
            var renderer = avatar.Skinned("Ribbon mesh", avatar.Panel("Ribbon", new Vector3(.1f, 1.3f, 0)), new[] { avatar.Hips, ribbon },
                v => new BoneWeight { boneIndex0 = v.x > .1f ? 1 : 0, weight0 = 1 }, avatar.Material("Silk", avatar.Picture("Silk")));
            bone.localScale = Vector3.one * 1.2f;
            return renderer;
        }

        // Something visible that goes where source goes.
        internal static void Follower(TestAvatar avatar, Transform source)
        {
            var bell = avatar.Plain("Bell", avatar.Panel("Bell", new Vector3(-.3f, .5f, 0), .1f), avatar.Root.transform, avatar.Material("Brass", null, Color.yellow));
            bell.gameObject.AddComponent<VRCPositionConstraint>().Sources.Add(new VRCConstraintSource(source, 1));
        }

        internal static AnimationClip Swap(TestAvatar avatar, Component target, string property, Object value)
        {
            var clip = new AnimationClip();
            AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(target.transform), target.GetType(), property), new[] { new ObjectReferenceKeyframe { time = 0, value = value } });
            return avatar.Asset(clip, "Show " + (value ? value.name : "nothing"));
        }

        // The Hips hold the mesh's box, so everything folds into them.
        [Test]
        public void ABoneThatNeverMovesBecomesItsParent()
        {
            var avatar = NewAvatar();
            Ribbon(avatar, out _);
            var built = Same(avatar);
            CollectionAssert.AreEqual(new[] { "Hips", "Hips" }, built.Skinned.Single().bones.Select(b => b.name));
            foreach (string name in new[] { "Ribbon", "Head", "Chest" }) Assert.IsNull(built.Find(name), name);
            built.Says("Merged 3 bones that never move");
        }

        // An empty Root Transform swings the PhysBone's own object. A saved clip can only empty the field, not name an object.
        [TestCase(false)]
        [TestCase(true)]
        public void ABoneThatSwingsOnceAClipClearsTheRootStays(bool cleared)
        {
            var avatar = NewAvatar();
            Vector3 down = Vector3.down * .15f;
            var tail = avatar.Bone("Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            var tailTip = avatar.Bone("Tail tip", tail, down);
            var fin = avatar.Bone("Fin", avatar.Hips, new Vector3(.2f, 0, 0));
            var finTip = avatar.Bone("Fin tip", fin, down);
            void Mesh(string name, float x, Transform top, Transform tip) => avatar.Skinned(name, avatar.Panel(name, new Vector3(x, .7f, 0), .2f), new[] { top, tip },
                v => new BoneWeight { boneIndex0 = v.y < .7f ? 1 : 0, weight0 = 1 }, avatar.Material(name, avatar.Picture(name)));
            Mesh("Fur", 0, tail, tailTip);
            Mesh("Scales", .2f, fin, finTip);
            var physBone = avatar.PhysBone(fin);
            physBone.rootTransform = tail;
            avatar.Toggle("Switch", avatar.Clip("Off"), cleared ? Swap(avatar, physBone, "rootTransform", null) : avatar.Clip("On"));
            Assert.AreEqual(cleared, Same(avatar).Find("Fin tip") != null);
        }

        [TestCase("A clip moves it")]
        [TestCase("A light sits on it")]
        [TestCase("A light hangs on it")]
        [TestCase("Something follows it")]
        [TestCase("It holds the box of the mesh")]
        [TestCase("The mesh is lit from it")]
        [TestCase("A clip swaps the mesh")]
        [TestCase("A clip swaps the mesh and never puts it back")]
        [TestCase("Cloth simulates the mesh")]
        [TestCase("A clip shows the mesh on another object")]
        [TestCase("It is below an excluded bone")]
        [TestCase("The mesh is excluded")]
        [TestCase("A plain object draws the mesh too")]
        public void ABoneStaysWhen(string reason)
        {
            var avatar = NewAvatar();
            var mesh = Ribbon(avatar, out var bone);
            Mesh Smaller()
            {
                var other = avatar.Panel("Smaller", new Vector3(.1f, 1.3f, 0), .3f);
                other.boneWeights = other.vertices.Select(v => new BoneWeight { boneIndex0 = v.x > .1f ? 1 : 0, weight0 = 1 }).ToArray();
                other.bindposes = mesh.sharedMesh.bindposes;
                EditorUtility.SetDirty(other);
                return other;
            }
            switch (reason)
            {
                case "A clip moves it": avatar.Toggle("Wave", avatar.Clip("Off", (bone, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(.1f))), avatar.Clip("On", (bone, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(.2f)))); break;
                case "A light sits on it": bone.gameObject.AddComponent<Light>(); break;
                case "A light hangs on it": avatar.Bone("Lamp", bone, Vector3.zero).gameObject.AddComponent<Light>(); break;
                case "Something follows it": Follower(avatar, bone); break;
                case "It holds the box of the mesh": mesh.rootBone = bone; break;
                case "The mesh is lit from it": mesh.probeAnchor = bone; break;
                case "A clip swaps the mesh": avatar.Toggle("Small", Swap(avatar, mesh, "m_Mesh", mesh.sharedMesh), Swap(avatar, mesh, "m_Mesh", Smaller())); break;
                case "A clip swaps the mesh and never puts it back": avatar.Toggle("Small", avatar.Clip("Off"), Swap(avatar, mesh, "m_Mesh", Smaller())); break;
                case "Cloth simulates the mesh": mesh.gameObject.AddComponent<Cloth>(); break;
                case "A clip shows the mesh on another object":
                    var other = avatar.Skinned("Other mesh", avatar.Panel("Other", new Vector3(-.3f, .6f, 0), .2f), new[] { avatar.Hips, avatar.Head }, v => new BoneWeight { weight0 = 1 }, avatar.Material("Wool", null, Color.white));
                    avatar.Toggle("Borrow", Swap(avatar, other, "m_Mesh", other.sharedMesh), Swap(avatar, other, "m_Mesh", mesh.sharedMesh));
                    break;
                case "It is below an excluded bone": avatar.Settings.exclude.Add(bone.parent); break; // The list names the parent, so nothing else keeps the bone.
                case "The mesh is excluded": avatar.Settings.exclude.Add(mesh.transform); break;
                case "A plain object draws the mesh too": avatar.Plain("Copy", mesh.sharedMesh, avatar.Root.transform, avatar.Material("Paper", null, Color.white)).transform.position = new Vector3(-.4f, 0, 0); break;
                default: Assert.Fail(reason); break;
            }
            var built = Same(avatar);
            Assert.IsNotNull(built.Find("Ribbon"));
            Assert.AreEqual("Ribbon", built.Find("Ribbon mesh").GetComponent<SkinnedMeshRenderer>().bones[1].name);
        }

        // With Update When Offscreen Unity measures the box along the bones, and sorts what lies above queue 2500 by its centre.
        [Test]
        public void ATurnedBoneStaysWhereItsBoxSortsTheMesh()
        {
            var avatar = NewAvatar();
            Material Glass(string name, Color color) => avatar.Material(name, null, color, "Sprites/Default"); // Queue 3000, and what is drawn later covers the rest.
            var turned = avatar.Bone("Turned", avatar.Hips, Vector3.zero);
            turned.localRotation = Quaternion.Euler(45, 0, 0);
            // Pane with a sill: its box differs along turned axes.
            var pane = avatar.Panel("Pane", new Vector3(0, 1, 0), .8f);
            pane.vertices = pane.vertices.Select(v => v.y < 1 ? new Vector3(v.x, 1, 1 - v.y) : v).ToArray();
            avatar.Skinned("Pane", pane, turned, Glass("Pane", Color.red)).updateWhenOffscreen = true;
            avatar.Skinned("Drape", avatar.Panel("Drape", new Vector3(0, 1.2f, .15f)), avatar.Hips, Glass("Drape", Color.green)).localBounds =
                new Bounds(avatar.Hips.InverseTransformPoint(new Vector3(0, 1.15f, .15f)), Vector3.one);
            Same(avatar);
        }

        // One mesh on two objects, a toggle showing the second. Same bones: changed once for both. Bones of their own: each would need a copy, which
        // costs more than a bone.
        [TestCase(false)]
        [TestCase(true)]
        public void AMeshTwoObjectsShareStaysOne(bool bonesOfItsOwn)
        {
            var avatar = NewAvatar();
            var first = Ribbon(avatar, out var bone);
            var second = Object.Instantiate(first, avatar.Root.transform);
            second.name = "Second ribbon mesh";
            if (bonesOfItsOwn) second.bones = new[] { avatar.Hips, avatar.Bone("Second ribbon", avatar.Head, new Vector3(-.3f, .05f, 0)) };
            avatar.ToggleObject("Second", second.gameObject);
            var built = Same(avatar);
            Assert.AreEqual(2, built.Skinned.Length);
            Assert.AreEqual(1, built.Meshes.Count());
            Assert.AreEqual(bonesOfItsOwn, (bool)built.Find("Ribbon"));
            Assert.AreEqual(bonesOfItsOwn, (bool)built.Find("Second ribbon"));
        }
    }
}
