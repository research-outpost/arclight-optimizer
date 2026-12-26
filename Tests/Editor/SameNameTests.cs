using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Two objects of one name under one parent. Unity animates only the first, so while it is there the second never moves.
    internal sealed class SameNameTests : AvatarTests
    {
        [Test]
        public void AToggleOfAnEmptyObjectDoesNotReachItsNamesake()
        {
            var avatar = NewAvatar();
            var empty = avatar.Bone("Hat", avatar.Head, Vector3.zero);
            avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, 0)), avatar.Head, avatar.Material("Hat", null, Color.red));
            avatar.ToggleObject("Hat", empty.gameObject);
            Same(avatar);
        }

        // The old hair is switched off for good; its slider still plays and must not shape the new hair.
        [Test]
        public void ACurveOfAHiddenMeshDoesNotReachItsNamesake()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Hair", null, Color.gray);
            SkinnedMeshRenderer Hair(string mesh, float size)
            {
                var panel = avatar.Panel(mesh, new Vector3(0, 1.4f, 0), size);
                TestAvatar.AddShape(panel, "Long", new Vector3(0, -.3f, 0));
                return avatar.Skinned("Hair", panel, avatar.Head, skin);
            }
            var old = Hair("Old hair", .3f);
            Hair("New hair", .4f);
            avatar.Slider("Length", (old.transform, typeof(SkinnedMeshRenderer), "blendShape.Long", AnimationCurve.Linear(0, 0, 1, 100)));
            old.gameObject.SetActive(false);
            Assert.AreEqual(1, Same(avatar).Skinned.Length);
        }

        // The first hat is a bone that carries the brim. The toggle names a component only the second has, so it changes neither.
        [Test]
        public void ACurveABoneCannotUseDoesNotReachItsNamesake()
        {
            var avatar = NewAvatar();
            avatar.Skinned("Brim", avatar.Panel("Brim", new Vector3(0, 1.2f, 0)), avatar.Bone("Hat", avatar.Head, Vector3.zero), avatar.Material("Brim", null, Color.blue));
            ToggleRenderer(avatar, avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, 0)), avatar.Head, avatar.Material("Hat", null, Color.red)));
            Same(avatar);
        }

        // Same with a chain's end bone, which shares its path through a parent of the same name.
        [Test]
        public void ACurveAnEndBoneCannotUseDoesNotReachItsNamesake()
        {
            var avatar = NewAvatar();
            var tail = avatar.Bone("Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            avatar.Bone("End", tail, new Vector3(0, 0, -.2f));
            avatar.Skinned("Fur", avatar.Panel("Fur", new Vector3(0, 1, 0)), tail, avatar.Material("Fur", null, Color.gray));
            avatar.PhysBone(tail);
            ToggleRenderer(avatar, avatar.Plain("End", avatar.Panel("Bow", new Vector3(0, 1.5f, 0)), avatar.Bone("Tail", avatar.Hips, Vector3.zero), avatar.Material("Bow", null, Color.red)));
            Same(avatar);
        }

        private static void ToggleRenderer(TestAvatar avatar, MeshRenderer renderer)
        {
            AnimationClip Clip(string name, float value) => avatar.Clip(name, (renderer.transform, typeof(MeshRenderer), "m_Enabled", TestAvatar.Still(value)));
            avatar.Toggle("Show", Clip("Hidden", 0), Clip("Shown", 1));
        }

        // In the other order the curve already reaches the visible one, so the hidden one can go.
        [Test]
        public void TheSecondOfTwoNamesakesIsStillRemoved()
        {
            var avatar = NewAvatar();
            var hat = avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, 0)), avatar.Head, avatar.Material("Hat", null, Color.red));
            avatar.Bone("Hat", avatar.Head, Vector3.zero);
            avatar.ToggleObject("Hat", hat.gameObject, start: true);
            Assert.AreEqual(1, Same(avatar).All<Transform>().Count(t => t.name == "Hat"));
        }
    }
}
