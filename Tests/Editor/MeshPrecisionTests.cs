using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class MeshPrecisionTests : AvatarTests
    {
        // Positions are rounded to steps of 2^-18 m: a corner moves at most half a step per axis.
        private const float Rounded = 4e-6f;

        private TestAvatar Trimmed()
        {
            var avatar = NewAvatar();
            avatar.Settings.trimMeshPrecision = true;
            return avatar;
        }

        // Mesh Compression has already rounded such a mesh to steps of its own.
        [Test]
        public void ACompressedMeshKeepsItsVertices()
        {
            var avatar = Trimmed();
            var mesh = VertexDataTests.Compressed(avatar.Panel("Body", new Vector3(.0123456f, .9012345f, .0033333f)));
            avatar.Skinned("Body", mesh, new[] { avatar.Hips, avatar.Head }, v => new BoneWeight { boneIndex0 = v.y > .9f ? 1 : 0, weight0 = 1 }, avatar.Material("Skin"));
            CollectionAssert.AreEqual(mesh.vertices, Same(avatar).Skinned.Single().sharedMesh.vertices);
        }

        // The tattoo follows a second bone, slightly larger than it was made, or noisy in the last digit. Both have one colour, because the noise
        // alone decides which the original shows along the ear.
        [TestCase(1.0000002f)]
        [TestCase(1.3f)]
        public void MeshesThatLieOnEachOtherAreRoundedAlike(float scale)
        {
            var avatar = Trimmed();
            var centre = new Vector3(.0123456f, .9012345f, .0033333f);
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Body", avatar.Panel("Body", centre), avatar.Hips, skin);
            var ear = avatar.Bone("Ear", avatar.Head, Vector3.zero);
            var tattoo = avatar.Skinned("Tattoo", avatar.Panel("Tattoo", centre), new[] { avatar.Hips, ear },
                v => new BoneWeight { boneIndex0 = v.y > 1.05f ? 1 : 0, weight0 = 1 }, avatar.Material("Ink", null, Color.gray));
            ear.localScale = Vector3.one * scale;
            avatar.ToggleObject("Tattoo", tattoo.gameObject, start: true); // Else the two become one mesh.
            var built = Same(avatar, Rounded);
            built.Says("Trimmed the precision of 2 meshes; no vertex moved more than about 0.003 mm (0.04 mm in a pose).");
            var meshes = built.Skinned.Select(s => Observation.Vertices(s.sharedMesh)).ToList();
            Assert.AreEqual(2, meshes.Count);
            CollectionAssert.AreEqual(meshes[0], meshes[1]);
        }

        // An outfit whose armature was deleted and whose mesh was forgotten.
        [Test]
        public void AMeshWhoseBonesAreGoneDoesNotStopTheRest()
        {
            var avatar = Trimmed();
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Forgotten", avatar.Panel("Forgotten", new Vector3(-.3f, 1, 0)), avatar.Bone("Gone", avatar.Root.transform, Vector3.zero), skin);
            avatar.Skinned("Hair", avatar.Panel("Hair", new Vector3(.3f, 1.0123f, 0)), avatar.Hips, skin);
            Object.DestroyImmediate(avatar.Root.transform.Find("Gone").gameObject);
            Same(avatar, Rounded).Says("Trimmed the precision of 1 mesh");
        }

        // Stored at 1/100, as Blender writes it, hidden by a small scale: only the menu shows its size. The report has one sentence for it and for a
        // visible toy that becomes many times larger.
        [TestCase(.001f, 1)]
        [TestCase(1, 12)]
        public void AMeshThatBecomesMuchLargerIsNotTrimmed(float start, float shown)
        {
            var avatar = Trimmed();
            var outfit = avatar.Bone("Outfit", avatar.Hips, Vector3.zero);
            var mesh = Small(avatar.Panel("Coat", new Vector3(.0123456f, .9012345f, .0033333f)));
            avatar.Skinned("Coat", mesh, outfit, avatar.Material("Cloth", null, Color.gray));
            mesh.bindposes = new[] { outfit.worldToLocalMatrix * Matrix4x4.Scale(Vector3.one * 100) };
            outfit.localScale = Vector3.one * start;
            AnimationClip Scale(string name, float to) => avatar.Clip(name, "xyz".Select(axis => (outfit, typeof(Transform), "m_LocalScale." + axis, TestAvatar.Still(to))).ToArray());
            avatar.Toggle("Coat", Scale("Hide", start), Scale("Show", shown));
            var built = Same(avatar);
            built.Says("Mesh precision kept on Coat");
            built.Says(": a scale hides it or an animation makes it many times larger");
        }

        private static Mesh Small(Mesh mesh)
        {
            mesh.vertices = mesh.vertices.Select(v => v / 100).ToArray();
            mesh.RecalculateBounds();
            return mesh;
        }

        // Shaders can hide everything from one whole number of a UV to the next.
        [TestCase(.999998f)]
        [TestCase(3.999999f)]
        public void AUvStaysInItsTile(float u)
        {
            var mesh = NewAvatar().Panel("Skin", new Vector3(0, .9001234f, 0));
            var uvs = mesh.uv;
            uvs[7].x = u;
            mesh.uv = uvs;
            var trimmed = MeshPrecisionTrimmer.Trim(mesh, 1);
            Assert.IsNotNull(trimmed);
            Assert.AreEqual(Mathf.Floor(u), Mathf.Floor(trimmed.uv[7].x));
        }

        // Unity drops a movement of 0.00001 or less; this one is just longer and rounds to just less.
        [Test]
        public void ASmallMovementIsNotRoundedAway()
        {
            var mesh = NewAvatar().Panel("Skin", new Vector3(0, .9001234f, 0));
            TestAvatar.AddShape(mesh, "Twitch", new Vector3(1.001e-5f, 0, 0));
            var moves = new Vector3[mesh.vertexCount];
            MeshPrecisionTrimmer.Trim(mesh, 1).GetBlendShapeFrameVertices(0, 0, moves, null, null);
            Assert.IsTrue(moves.All(m => m.x > 0));
        }

        // d4rk hides a merged part by a bone with a NaN scale, tied to it with this weight.
        [Test]
        public void AWeightThatOnlyTiesAVertexToABoneStays()
        {
            var mesh = NewAvatar().Panel("Skin", new Vector3(0, .9001234f, 0));
            mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity, Matrix4x4.identity };
            mesh.boneWeights = mesh.vertices.Select(v => new BoneWeight { weight0 = .70001f, weight1 = .29999f, boneIndex1 = 1, weight2 = 1e-35f, boneIndex2 = 2 }).ToArray();
            var weights = MeshPrecisionTrimmer.Trim(mesh, 1).boneWeights;
            Assert.IsTrue(weights.All(w => w.weight1 == 1229 / 4096f), "The other weights were not rounded.");
            Assert.IsTrue(weights.All(w => w.weight2 == 1e-35f && w.boneIndex2 == 2), "Weight " + weights[0].weight2);
        }
    }
}
