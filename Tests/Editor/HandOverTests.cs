using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A pass that tried and gave up must leave nothing that stops the others; one that took something away frees what only that held.
    internal sealed class HandOverTests : AvatarTests
    {
        // The hat matches the body in every setting and is made ready to join it, but its UVs are of another kind. It is put back, and later passes
        // still clean both.
        [Test]
        public void MeshesThatDoNotMergeAreStillCleaned()
        {
            var avatar = NewAvatar();
            avatar.Humanoid(); // For a lighting point the meshes share.
            Mesh Untidy(string name, Vector3 at)
            {
                var mesh = VertexDataTests.Untidy(avatar, name, at);
                mesh.colors = mesh.vertices.Select(v => Color.red).ToArray();
                return mesh;
            }
            var hatMesh = Untidy("Hat", new Vector3(0, 1.4f, 0));
            hatMesh.SetUVs(0, hatMesh.uv.Select(v => new Vector3(v.x, v.y, 1)).ToList());
            var felt = avatar.Material("Felt", avatar.Picture("Felt"), shader: "lilToon");
            VertexDataTests.Packed(avatar.Skinned("Body", Untidy("Body", new Vector3(0, .8f, 0)), new[] { avatar.Hips, avatar.Head }, v => new BoneWeight { boneIndex0 = v.y > .8f ? 1 : 0, weight0 = 1 }, felt));
            avatar.Plain("Hat", hatMesh, avatar.Head, felt);
            var built = Same(avatar);
            var hat = built.Find("Hat").GetComponent<MeshRenderer>();
            Assert.IsTrue(hat && built.Skinned.Length == 1, "They merged, or the hat was not put back.");
            Assert.AreEqual(2, built.Meshes.Count());
            foreach (var mesh in built.Meshes)
            {
                Assert.AreEqual(25, mesh.vertexCount);
                Assert.IsFalse(mesh.HasVertexAttribute(VertexAttribute.Color));
            }
            Assert.AreSame(built.Find("Body").GetComponent<Renderer>().probeAnchor, hat.probeAnchor);
        }

        // A clip moves the charm, so it is no part of the Hips. The mesh lists it but no vertex follows it, or one does by a hair: another optimizer
        // hides a merged part with such a weight. named: a Play Audio behaviour names it too, in vain, as it has no sound.
        [TestCase(0, false, false)]
        [TestCase(0, true, false)]
        [TestCase(1e-35f, false, true)]
        public void ABoneNoVertexFollowsGoes(float weight, bool named, bool stays)
        {
            var avatar = NewAvatar();
            var charm = avatar.Bone("Charm", avatar.Hips, new Vector3(.1f, 0, 0));
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, 1, 0)), new[] { avatar.Hips, charm },
                v => new BoneWeight { boneIndex0 = 0, weight0 = 1, boneIndex1 = 1, weight1 = weight }, avatar.Material("Skin", avatar.Picture("Skin")));
            var layer = avatar.Toggle("Charm", avatar.Clip("Off", (charm, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(.1f))), avatar.Clip("On", (charm, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(.2f))));
            if (named) layer.stateMachine.states[1].state.AddStateMachineBehaviour<VRCAnimatorPlayAudio>().SourcePath = avatar.PathOf(charm);
            avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, .5f, 0)), avatar.Bone("Outfits", avatar.Root.transform, Vector3.zero), avatar.Material("Cloth", avatar.Picture("Cloth"))); // Work for the pass that asks where the target is.
            var built = Same(avatar);
            Assert.AreEqual(stays ? 2 : 1, built.Skinned.Single().bones.Length);
            Assert.AreEqual(stays, (bool)built.Find("Charm"));
        }

        // Never plays by itself, so without the behaviour nobody hears it.
        [TestCase(true)]
        [TestCase(false)]
        public void ASoundStaysForTheBehaviourThatPlaysIt(bool named)
        {
            var avatar = NewAvatar();
            var speaker = avatar.Speaker("Speaker", avatar.Root.transform, avatar.Sound("Voice", TestAvatar.Voice));
            speaker.playOnAwake = false;
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Cloth", avatar.Picture("Cloth")));
            var on = avatar.ToggleObject("Jacket", jacket.gameObject).stateMachine.states[1].state;
            if (named) on.AddStateMachineBehaviour<VRCAnimatorPlayAudio>().SourcePath = "Speaker";
            Assert.AreEqual(named ? 1 : 0, Same(avatar).All<AudioSource>().Length);
        }

        // Each follows the other. A light on one shows where both are.
        [TestCase(false)]
        [TestCase(true)]
        public void UnseenConstraintsThatHoldEachOtherGo(bool lit)
        {
            var avatar = NewAvatar();
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, 1, 0)), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            Transform one = avatar.Bone("One", avatar.Hips, Vector3.up), two = avatar.Bone("Two", avatar.Hips, Vector3.down);
            one.gameObject.AddComponent<VRCPositionConstraint>().Sources.Add(new VRCConstraintSource(two, 1));
            two.gameObject.AddComponent<VRCPositionConstraint>().Sources.Add(new VRCConstraintSource(one, 1));
            if (lit) two.gameObject.AddComponent<Light>();
            Assert.AreEqual(lit ? 2 : 0, Same(avatar).All<VRCPositionConstraint>().Length);
        }
    }
}
