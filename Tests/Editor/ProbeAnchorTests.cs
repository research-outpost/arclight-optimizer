using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Nothing in the scene has probes, so pictures cannot tell; the anchors are read instead.
    internal sealed class ProbeAnchorTests : AvatarTests
    {
        private static MeshRenderer Hat(TestAvatar avatar)
        {
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .9f, 0)), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            var hat = avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, 0), .2f), avatar.Head, avatar.Material("Felt", null, Color.red));
            hat.probeAnchor = avatar.Head;
            return hat;
        }

        // The test skeleton has a spine and no chest. hidden: the hat is shown by a switch.
        [TestCase(false)]
        [TestCase(true)]
        public void EveryMeshIsLitFromOnePoint(bool hidden)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var hat = Hat(avatar);
            if (hidden) avatar.ToggleObject("Hat", hat.gameObject);
            var built = Same(avatar);
            var spine = built.Root.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Spine);
            Assert.AreEqual(2, built.All<Renderer>().Length);
            Assert.IsTrue(built.All<Renderer>().All(r => r.probeAnchor == spine));
            built.Says("Gave 2 meshes the same lighting point");
        }

        [Test]
        public void AnExcludedMeshKeepsItsLightingPoint()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.exclude.Add(Hat(avatar).transform);
            var built = Same(avatar);
            Assert.AreSame(built.Find("Head"), built.Find("Hat").GetComponent<Renderer>().probeAnchor);
            Assert.IsNotNull(built.Find("Body").GetComponent<Renderer>().probeAnchor, "The pass did nothing, so this proves nothing.");
        }

        [Test]
        public void ParticlesKeepTheirLightingPoint()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            Hat(avatar);
            avatar.Bone("Sparks", avatar.Head, Vector3.zero).gameObject.AddComponent<ParticleSystem>().GetComponent<Renderer>().sharedMaterial = avatar.Material("Spark", null, Color.yellow);
            var built = Same(avatar);
            Assert.IsFalse(built.Find("Sparks").GetComponent<Renderer>().probeAnchor);
            Assert.IsNotNull(built.Find("Body").GetComponent<Renderer>().probeAnchor, "The pass did nothing, so this proves nothing.");
        }

        [Test]
        public void AnAvatarThatIsNoHumanKeepsItsLightingPoints()
        {
            var avatar = NewAvatar();
            Hat(avatar);
            var built = Same(avatar);
            Assert.IsFalse(built.Find("Body").GetComponent<Renderer>().probeAnchor);
            Assert.IsTrue(built.Find("Hat").GetComponent<Renderer>().probeAnchor);
        }
    }
}
