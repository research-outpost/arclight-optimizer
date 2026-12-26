using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Bone weights as a script can store them: need not add up to 1 nor come largest first. Unity draws them as they are, but hands them out adding
    // up to 1 and without those of 0.
    internal sealed class OddWeightTests : AvatarTests
    {
        private static readonly Vector3 Middle = new Vector3(0, 1, 0);

        private static BoneWeight Two(float first, float second) => new BoneWeight { boneIndex0 = 0, weight0 = first, boneIndex1 = 1, weight1 = second };

        private static SkinnedMeshRenderer Body(TestAvatar avatar, Mesh mesh, Func<Vector3, BoneWeight> weights) =>
            avatar.Skinned("Body", mesh, new[] { avatar.Hips, avatar.Head }, weights, avatar.Material("Skin", avatar.Picture("Skin")));

        [TestCase(.5f, .3f)]
        [TestCase(1f, .5f)]
        public void AMeshWithUnusedVerticesKeepsItsShape(float first, float second)
        {
            var avatar = NewAvatar();
            Body(avatar, VertexDataTests.Untidy(avatar, "Body", Middle), v => Two(first, second));
            Same(avatar);
        }

        // While no bone has moved, a vertex is in the same place whichever it follows.
        private static TestAvatar Nodding(TestAvatar avatar)
        {
            AnimationClip Head(string name, float z) => avatar.Clip(name, (avatar.Head, typeof(Transform), "m_LocalPosition.z", TestAvatar.Still(z)));
            avatar.Toggle("Nod", Head("Up", 0), Head("Down", .2f));
            return avatar;
        }

        // With fewer bones per vertex allowed, Unity takes the first ones, whatever they weigh.
        [TestCase("a zero between", SkinQuality.Bone2)]
        [TestCase("a zero first", SkinQuality.Bone1)]
        public void TheOrderOfTheWeightsStays(string order, SkinQuality quality)
        {
            var avatar = NewAvatar();
            Body(avatar, VertexDataTests.Untidy(avatar, "Body", Middle), v => order == "a zero between"
                ? new BoneWeight { boneIndex0 = 0, weight0 = .6f, boneIndex1 = 1, weight1 = 0, boneIndex2 = 1, weight2 = .4f }
                : new BoneWeight { boneIndex0 = v.y > 1 ? 1 : 0, weight0 = 0, boneIndex1 = v.y > 1 ? 0 : 1, weight1 = 1 }).quality = quality;
            Same(Nodding(avatar));
        }

        // Two vertices no triangle uses, one with weights that would be refused elsewhere: no reason to keep them.
        [Test]
        public void OddWeightsOfAnUnusedVertexDoNotMatter()
        {
            var avatar = NewAvatar();
            var body = Body(avatar, VertexDataTests.Untidy(avatar, "Body", Middle), v => Two(.7f, .3f));
            var weights = body.sharedMesh.boneWeights;
            weights[weights.Length - 1] = Two(.2f, .1f);
            body.sharedMesh.boneWeights = weights;
            Assert.AreEqual(25, Same(avatar).Meshes.Single().vertexCount);
        }

        [TestCase(.5f)]
        [TestCase(.9f)]
        public void AMeshWithABoneNoVertexFollowsKeepsItsShape(float weight)
        {
            var avatar = NewAvatar();
            Body(avatar, avatar.Panel("Body", Middle), v => Two(weight, 0));
            Same(avatar);
        }

        [Test]
        public void MeshesThatAreMergedKeepTheirShape()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Left", avatar.Panel("Left", new Vector3(-.3f, 1, 0)), new[] { avatar.Hips, avatar.Head }, v => Two(.5f, .3f), skin);
            avatar.Skinned("Right", avatar.Panel("Right", new Vector3(.3f, 1, 0)), new[] { avatar.Hips, avatar.Head }, v => Two(.7f, .3f), skin);
            Same(avatar);
        }

        [Test]
        public void AMeshOnOneBoneKeepsItsShape()
        {
            var avatar = NewAvatar();
            avatar.Skinned("Bell", avatar.Panel("Bell", Middle, .3f), new[] { avatar.Head }, v => new BoneWeight { weight0 = .5f }, avatar.Material("Bell", avatar.Picture("Bell"), shader: "lilToon"));
            Same(avatar);
        }

        // Two corners lie in one place in the mesh and follow the same bone, one of them by half.
        [Test]
        public void ATriangleThatOnlyItsWeightsOpenStays()
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", Middle);
            int extra = mesh.vertexCount;
            Vector3[] vertices = mesh.vertices, normals = mesh.normals; var uv = mesh.uv; var tangents = mesh.tangents;
            mesh.vertices = vertices.Append(vertices[0]).ToArray();
            mesh.normals = normals.Append(normals[0]).ToArray();
            mesh.uv = uv.Append(uv[0]).ToArray();
            mesh.tangents = tangents.Append(tangents[0]).ToArray();
            mesh.triangles = mesh.triangles.Concat(new[] { 0, 1, extra, 0, extra, 1 }).ToArray();
            var body = avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"), shader: "Unlit/Texture"));
            var weights = mesh.boneWeights;
            weights[extra].weight0 = .5f;
            mesh.boneWeights = weights;
            Same(avatar);
        }

        // In another bone's frame such a mesh is drawn in another place.
        [Test]
        public void ASharedBoxLeavesTheMeshInPlace()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Settings.unifiedBounds = true;
            avatar.Skinned("Body", avatar.Panel("Body", Middle), new[] { avatar.Hips, avatar.Head }, v => Two(.5f, .3f), avatar.Material("Skin", avatar.Picture("Skin"), shader: "lilToon")).rootBone = avatar.Head;
            Same(avatar).Says("bone weights that do not add up to 1");
        }

        // --- Size ---

        // Weights of one byte each, as a script can store them. Unity gives a copy four bytes for each.
        [TestCase(1, false)]
        [TestCase(400, true)]
        public void AMeshNeverGrows(int unused, bool goes)
        {
            const int Used = 81;
            var mesh = new Mesh();
            int count = Used + unused;
            mesh.SetVertexBufferParams(count, new VertexAttributeDescriptor(VertexAttribute.Position), new VertexAttributeDescriptor(VertexAttribute.BlendWeight, VertexAttributeFormat.UNorm8, 4, 1),
                new VertexAttributeDescriptor(VertexAttribute.BlendIndices, VertexAttributeFormat.UInt8, 4, 1));
            mesh.SetVertexBufferData(Enumerable.Range(0, count).Select(v => new Vector3(v % 9, v / 9, v % 7)).ToArray(), 0, 0, count);
            mesh.SetVertexBufferData(Enumerable.Range(0, count).SelectMany(v => new byte[] { 102, 77, 51, 25, 0, 1, 2, 3 }).ToArray(), 0, 0, count * 8, 1);
            mesh.triangles = Enumerable.Range(0, Used).ToArray();
            mesh.bindposes = Enumerable.Repeat(Matrix4x4.identity, 4).ToArray();
            var copy = UnusedVertexRemover.Compact(mesh, null, out int removed);
            Assert.AreEqual(goes ? unused : 0, removed);
            Assert.AreEqual(goes, copy != null);
            if (goes) Assert.Less(MeshCopy.Bytes(copy), MeshCopy.Bytes(mesh));
            foreach (var made in new[] { mesh, copy }) if (made) UnityEngine.Object.DestroyImmediate(made);
        }
    }
}
