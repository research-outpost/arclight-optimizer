using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class BlendShapeDeltaTests : AvatarTests
    {
        // Moves positions, normals and tangents. The material reads tangents only with a normal map.
        private static SkinnedMeshRenderer Smile(TestAvatar avatar, bool readsTangents = false)
        {
            var mesh = avatar.Panel("Face", new Vector3(0, 1, 0));
            Vector3[] Move(float x, float y, float z) => mesh.vertices.Select(v => v.y > 1 ? new Vector3(x, y, z) : Vector3.zero).ToArray();
            mesh.AddBlendShapeFrame("Smile", 100, Move(0, .1f, 0), Move(.5f, 0, 0), Move(0, .5f, 0));
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: readsTangents ? "Standard" : "Unlit/Texture"); // Standard may read tangents without one too.
            if (readsTangents)
            {
                skin.SetTexture("_BumpMap", avatar.Texture("Bumps", 64, (x, y) => new Color32((byte)(x / 8 % 2 == 0 ? 90 : 160), 128, 255, 255), i => i.textureType = TextureImporterType.NormalMap));
                skin.EnableKeyword("_NORMALMAP");
            }
            var face = avatar.Skinned("Face", mesh, avatar.Hips, skin);
            avatar.Slider("Smile", (face.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
            return face;
        }

        // As the mesh file says it.
        internal static (bool Normals, bool Tangents)[] Stored(Mesh mesh)
        {
            using (var serialized = new SerializedObject(mesh))
            {
                var frames = serialized.FindProperty("m_Shapes.shapes");
                return Enumerable.Range(0, frames.arraySize).Select(i => frames.GetArrayElementAtIndex(i))
                    .Select(f => (f.FindPropertyRelative("hasNormals").boolValue, f.FindPropertyRelative("hasTangents").boolValue)).ToArray();
            }
        }

        private static (bool Normals, bool Tangents) Stored(Built built) => Stored(built.Find("Face").GetComponent<SkinnedMeshRenderer>().sharedMesh).Single();

        [TestCase(false)]
        [TestCase(true)]
        public void AShapeStoresOnlyWhatTheMeshHas(bool readsTangents)
        {
            var avatar = NewAvatar();
            Smile(avatar, readsTangents);
            var built = Same(avatar);
            Assert.AreEqual((true, readsTangents), Stored(built));
            if (!readsTangents) built.Says("removed normal or tangent deltas that move nothing from 1 frame");
        }

        // Made without tangents, but the shape has them.
        private static SkinnedMeshRenderer Bare(TestAvatar avatar)
        {
            var face = Smile(avatar);
            face.sharedMesh.tangents = null;
            EditorUtility.SetDirty(face.sharedMesh);
            Assert.IsTrue(Stored(face.sharedMesh).Single().Tangents, "Unity dropped them itself, so this proves nothing.");
            return face;
        }

        [Test]
        public void APlainObjectOfTheSameMeshTakesTheCopy()
        {
            var avatar = NewAvatar();
            avatar.Plain("Mask", Bare(avatar).sharedMesh, avatar.Root.transform, avatar.Material("Paper", null, Color.white)).transform.position = new Vector3(.4f, 0, 0);
            var built = Same(avatar);
            Assert.AreEqual((true, false), Stored(built));
            Assert.AreEqual(1, built.Meshes.Count());
        }

        [TestCase("A clip swaps it")]
        [TestCase("Something collides with it")]
        [TestCase("It is excluded")]
        [TestCase("An excluded object draws it too")]
        public void AMeshKeepsItsShapesWhen(string reason)
        {
            var avatar = NewAvatar();
            var face = Bare(avatar);
            switch (reason)
            {
                case "A clip swaps it": avatar.Toggle("Same", avatar.Clip("Off"), BoneMergerTests.Swap(avatar, face, "m_Mesh", face.sharedMesh)); break;
                case "Something collides with it": avatar.Bone("Collider", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<MeshCollider>().sharedMesh = face.sharedMesh; break;
                case "It is excluded": avatar.Settings.exclude.Add(face.transform); break;
                case "An excluded object draws it too":
                    var mask = avatar.Plain("Mask", face.sharedMesh, avatar.Root.transform, avatar.Material("Paper", null, Color.white));
                    mask.transform.position = new Vector3(.4f, 0, 0);
                    avatar.Settings.exclude.Add(mask.transform);
                    break;
                default: Assert.Fail(reason); break;
            }
            Assert.AreEqual((true, true), Stored(Same(avatar)));
        }

        // One shape, looked at where a frame may go.
        private static void Smiling(TestAvatar avatar, Mesh mesh, float weight)
        {
            var face = avatar.Skinned("Face", mesh, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            avatar.Slider("Smile", (face.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
            avatar.States.Add(("Smile " + weight, new System.Collections.Generic.Dictionary<string, float> { ["Smile"] = weight / 100 }));
        }

        // Halfway in weight or a quarter of the way, and as far in place or not. The box is larger than the panel, as a hand-made one is, and stays.
        [TestCase(75, .09375f, 2)]
        [TestCase(75, .1f, 3)]
        [TestCase(62.5f, .078125f, 2)]
        [TestCase(62.5f, .09375f, 3)]
        public void AFrameOnTheWayBetweenTwoOthersGoes(float weight, float middle, int frames)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Face", new Vector3(0, 1, 0));
            TestAvatar.AddFrames(mesh, "Smile", v => v.y > 1, (50, new Vector3(0, .0625f, 0)), (weight, new Vector3(0, middle, 0)), (100, new Vector3(0, .125f, 0)));
            var box = mesh.bounds = new Bounds(new Vector3(0, 1, 0), Vector3.one * 2);
            Smiling(avatar, mesh, weight);
            var built = Same(avatar).Meshes.Single();
            Assert.AreEqual(frames, built.GetBlendShapeFrameCount(0));
            Assert.AreEqual(box, built.bounds);
        }

        // Its positions are halfway, but its normals are not.
        [Test]
        public void AFrameWithNormalsOfItsOwnStays()
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Face", new Vector3(0, 1, 0));
            Vector3[] All(Vector3 delta) => Enumerable.Repeat(delta, mesh.vertexCount).ToArray();
            foreach (var (weight, up, turn) in new[] { (50f, .0625f, .1f), (75f, .09375f, 1.5f), (100f, .125f, .1f) })
                mesh.AddBlendShapeFrame("Smile", weight, All(new Vector3(0, up, 0)), All(new Vector3(turn, 0, 0)), null);
            Smiling(avatar, mesh, 75);
            Assert.AreEqual(3, Same(avatar).Meshes.Single().GetBlendShapeFrameCount(0));
        }
    }
}
