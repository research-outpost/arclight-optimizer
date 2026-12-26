using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class DuplicateMeshTests : AvatarTests
    {
        private static MeshRenderer Sign(TestAvatar avatar, Mesh mesh, bool left)
        {
            var sign = avatar.Plain(left ? "Left" : "Right", mesh, avatar.Root.transform, avatar.Material("Sign", null, left ? Color.red : Color.blue));
            sign.transform.position = new Vector3(left ? .3f : -.3f, 1, 0);
            return sign;
        }

        // Without tangents, so no other pass copies them.
        private static Mesh Panel(TestAvatar avatar, string name)
        {
            var mesh = avatar.Panel(name, Vector3.zero);
            mesh.tangents = null;
            EditorUtility.SetDirty(mesh);
            return mesh;
        }

        [TestCase("nothing", 1)]
        [TestCase("a corner", 2)]
        [TestCase("the order of a triangle", 2)]
        [TestCase("the box", 2)]
        [TestCase("Mesh Compression", 2)]
        [TestCase("the detail its textures are streamed at", 2)]
        public void MeshesThatDifferIn(string difference, int meshes)
        {
            var avatar = NewAvatar();
            Mesh left = Panel(avatar, "One"), right = Panel(avatar, "Two");
            if (difference == "a corner") right.vertices = right.vertices.Select((v, i) => i == 0 ? v + new Vector3(0, .05f, 0) : v).ToArray();
            if (difference == "the order of a triangle") right.triangles = right.triangles.Select((v, i) => i == 0 ? right.triangles[1] : i == 1 ? right.triangles[0] : v).ToArray();
            right.bounds = left.bounds;
            if (difference == "the box") right.bounds = new Bounds(Vector3.zero, Vector3.one);
            if (difference == "Mesh Compression") MeshUtility.SetMeshCompression(right, ModelImporterMeshCompression.High);
            if (difference == "the detail its textures are streamed at")
                using (var serialized = new SerializedObject(right))
                {
                    serialized.FindProperty("m_MeshMetrics[0]").floatValue = 5;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
            Sign(avatar, left, true); Sign(avatar, right, false);
            var built = Same(avatar);
            Assert.AreEqual(meshes, built.Meshes.Count());
            if (meshes == 1) built.Says("1 duplicate merged");
        }

        // One keeps what it has, and nobody else takes it over.
        [Test]
        public void AnExcludedObjectKeepsItsOwnMesh()
        {
            var avatar = NewAvatar();
            Sign(avatar, Panel(avatar, "One"), true);
            var mesh = Panel(avatar, "Two");
            avatar.Settings.exclude.Add(Sign(avatar, mesh, false).transform);
            var built = Same(avatar);
            Assert.AreEqual(2, built.Meshes.Count());
            Assert.AreSame(mesh, built.Find("Right").GetComponent<MeshFilter>().sharedMesh);
        }

        // Two of one shape, each on its own switch and bone. The bone has moved since its mesh was made and never moves again: it goes, the mesh
        // keeps the way.
        [TestCase("nothing", 1)]
        [TestCase("how far a shape moves them", 2)]
        [TestCase("where their bone went", 2)]
        public void SkinnedMeshesThatDifferIn(string difference, int meshes)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"));
            foreach (bool second in new[] { false, true })
            {
                string name = second ? "Two" : "One";
                var mesh = avatar.Panel(name, new Vector3(0, 1, 0));
                if (difference == "how far a shape moves them") TestAvatar.AddShape(mesh, "Smile", new Vector3(0, second ? .1f : .2f, 0), v => v.y > 1);
                var bone = avatar.Bone(name + " bone", avatar.Hips, Vector3.zero);
                var renderer = VertexDataTests.Packed(avatar.Skinned(name, mesh, bone, skin));
                if (difference == "where their bone went" && second) bone.localPosition = new Vector3(.3f, 0, 0);
                if (mesh.blendShapeCount > 0) avatar.Slider(name + " smile", (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
                avatar.ToggleObject(name, renderer.gameObject);
            }
            Assert.AreEqual(meshes, Same(avatar).Meshes.Count());
        }

        // Bought twice, in two folders. Read/Write is off, as on most models, so only the files can tell they are equal. The last is as long and as
        // large, but its light comes from elsewhere.
        [TestCase(1, "0 0 1", 1)]
        [TestCase(2, "0 0 1", 2)]
        [TestCase(1, "0 1 0", 2)]
        public void AModelBoughtTwiceIsUploadedOnce(float scale, string normal, int meshes)
        {
            var avatar = NewAvatar();
            Mesh Model(string folder, float size, string facing)
            {
                Directory.CreateDirectory(Folder + "/" + folder);
                string path = Folder + "/" + folder + "/Sign.obj", n = (.2f * size).ToString(System.Globalization.CultureInfo.InvariantCulture);
                File.WriteAllText(path, "o Sign\nv -" + n + " -.2 0\nv " + n + " -.2 0\nv 0 .2 0\nvt 0 0\nvt 1 0\nvt .5 1\nvn " + facing + "\nf 1/1/1 2/2/1 3/3/1\n");
                AssetDatabase.ImportAsset(Folder + "/" + folder, ImportAssetOptions.ImportRecursive | ImportAssetOptions.ForceSynchronousImport);
                var mesh = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().Single();
                Assert.IsFalse(mesh.isReadable);
                return mesh;
            }
            Sign(avatar, Model("Shop", 1, "0 0 1"), true); Sign(avatar, Model("Gift", scale, normal), false);
            Assert.AreEqual(meshes, Same(avatar).Meshes.Count());
        }

        private static Mesh Large(Mesh mesh, int[] triangles)
        {
            mesh.indexFormat = IndexFormat.UInt32;
            mesh.triangles = triangles;
            EditorUtility.SetDirty(mesh);
            return mesh;
        }

        [Test]
        public void IndicesThatFitTakeHalfTheRoom()
        {
            var avatar = NewAvatar();
            var mesh = Panel(avatar, "Sign");
            Sign(avatar, Large(mesh, mesh.triangles), true);
            var built = Same(avatar);
            Assert.AreEqual(IndexFormat.UInt16, built.Meshes.Single().indexFormat);
            built.Says("1 index buffer halved");
        }

        // The second part's indices start at its own first vertex.
        [Test]
        public void IndicesThatCountFromALaterVertexTakeHalfTheRoom()
        {
            var avatar = NewAvatar();
            var mesh = avatar.Join("Signs", Panel(avatar, "One"), avatar.Panel("Two", new Vector3(0, .5f, 0)));
            mesh.tangents = null;
            int[] first = mesh.GetTriangles(0), second = mesh.GetTriangles(1);
            mesh.indexFormat = IndexFormat.UInt32;
            mesh.subMeshCount = 2;
            mesh.SetIndices(first, MeshTopology.Triangles, 0);
            mesh.SetIndices(second.Select(i => i - 25).ToArray(), MeshTopology.Triangles, 1, true, 25);
            EditorUtility.SetDirty(mesh);
            avatar.Plain("Signs", mesh, avatar.Root.transform, avatar.Material("Red", null, Color.red), avatar.Material("Blue", null, Color.blue));
            var built = Same(avatar).Meshes.Single();
            Assert.AreEqual(IndexFormat.UInt16, built.indexFormat);
            Assert.AreEqual(25, built.GetBaseVertex(1), "Another pass counted them anew, so this proves nothing.");
        }

        // The last 16-bit number means "start a new strip" to some graphics cards. Few triangles, to be compared soon; the unused vertices stay
        // because Unity measures the mesh by them.
        [TestCase(1, IndexFormat.UInt16)]
        [TestCase(0, IndexFormat.UInt32)]
        public void TheLastNumberOf16BitsIsNotUsed(int spared, IndexFormat format)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Sign", new Vector3(0, 1, 0), cells: 255);
            mesh.tangents = null;
            var triangles = mesh.triangles;
            Assert.AreEqual(ushort.MaxValue, triangles.Max());
            Large(mesh, triangles.Skip(triangles.Length - 6 * 255).Take(6 * (255 - spared)).ToArray());
            avatar.Skinned("Sign", mesh, avatar.Hips, avatar.Material("Sign", null, Color.red)).updateWhenOffscreen = true;
            var built = Same(avatar).Meshes.Single();
            Assert.AreEqual(65536, built.vertexCount);
            Assert.AreEqual(format, built.indexFormat);
        }

        [Test]
        public void AnExcludedObjectKeepsItsIndices()
        {
            var avatar = NewAvatar();
            var mesh = Panel(avatar, "Sign");
            avatar.Settings.exclude.Add(Sign(avatar, Large(mesh, mesh.triangles), true).transform);
            Assert.AreEqual(IndexFormat.UInt32, Same(avatar).Meshes.Single().indexFormat);
        }
    }
}
