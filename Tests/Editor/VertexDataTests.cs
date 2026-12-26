using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Vertices nobody sees and data no material reads go. What anything could tell apart stays.
    internal sealed class VertexDataTests : AvatarTests
    {
        private const int Needed = 25; // What the panel is made of.
        private static readonly Vector3 Middle = new Vector3(0, 1, 0);

        // Shows one thing a vertex shader can ask for.
        private const string Shown = @"Shader ""Test/Shows NAME""
{
    SubShader
    {
        Tags { ""RenderType"" = ""Opaque"" ""Queue"" = ""Geometry"" }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.0
            #include ""UnityCG.cginc""
            struct v2f { float4 position : SV_POSITION; float4 shown : TEXCOORD0; };
            v2f vert(float4 position : POSITION, INPUT) { v2f o; o.position = UnityObjectToClipPos(position); o.shown = SHOWN; return o; }
            float4 frag(v2f i) : SV_Target { return float4(i.shown.rgb, 1); }
            ENDCG
        }
    }
}";

        private Material Showing(TestAvatar avatar, string name, string input, string shown)
        {
            Directory.CreateDirectory(Folder + "/Shaders");
            string path = Folder + "/Shaders/" + name + ".shader";
            File.WriteAllText(path, Shown.Replace("NAME", name).Replace("INPUT", input).Replace("SHOWN", shown));
            AssetDatabase.ImportAsset(Folder + "/Shaders", ImportAssetOptions.ImportRecursive | ImportAssetOptions.ForceSynchronousImport);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Shader>(path));
            return avatar.Material(name, shader: "Test/Shows " + name);
        }

        // A panel with a vertex no triangle uses and one that repeats vertex 1, which a triangle uses in its place. No tangents, so every material
        // here reads all it has.
        internal static Mesh Untidy(TestAvatar avatar, string name, Vector3 centre)
        {
            var mesh = avatar.Panel(name, centre);
            var triangles = mesh.triangles;
            triangles[System.Array.LastIndexOf(triangles, 1)] = Needed;
            Vector3[] vertices = mesh.vertices, normals = mesh.normals; var uv = mesh.uv;
            mesh.vertices = vertices.Append(vertices[1]).Append(centre).ToArray();
            mesh.normals = normals.Append(normals[1]).Append(normals[1]).ToArray();
            mesh.uv = uv.Append(uv[1]).Append(uv[1]).ToArray();
            mesh.tangents = null;
            mesh.triangles = triangles;
            EditorUtility.SetDirty(mesh);
            return mesh;
        }

        // Weights as importers store them, with no room for bones a vertex does not have.
        internal static SkinnedMeshRenderer Packed(SkinnedMeshRenderer renderer)
        {
            var mesh = renderer.sharedMesh;
            using (var counts = new NativeArray<byte>(mesh.GetBonesPerVertex().ToArray(), Allocator.Temp))
            using (var weights = new NativeArray<BoneWeight1>(mesh.GetAllBoneWeights().ToArray(), Allocator.Temp)) mesh.SetBoneWeights(counts, weights);
            EditorUtility.SetDirty(mesh);
            return renderer;
        }

        // The box is larger than the panel, as one made by hand is, and stays.
        [TestCase(true)]
        [TestCase(false)]
        public void VerticesNoTriangleNeedsGo(bool skinned)
        {
            var avatar = NewAvatar();
            var mesh = Untidy(avatar, "Body", Middle);
            var box = mesh.bounds = new Bounds(Middle, Vector3.one * 2);
            var skin = avatar.Material("Skin", avatar.Picture("Skin"));
            if (skinned) Packed(avatar.Skinned("Body", mesh, avatar.Hips, skin)); else avatar.Plain("Body", mesh, avatar.Root.transform, skin);
            var built = Same(avatar);
            Assert.AreEqual(Needed, built.Meshes.Single().vertexCount);
            Assert.AreEqual(box, built.Meshes.Single().bounds);
            built.Says("Removed 2 vertices that no triangle uses");
        }

        // As an importer leaves it: rounded already. Unity rounds only what it reads from a file.
        internal static Mesh Compressed(Mesh mesh)
        {
            MeshUtility.SetMeshCompression(mesh, ModelImporterMeshCompression.High);
            EditorUtility.SetDirty(mesh);
            AssetDatabase.SaveAssets();
            string path = AssetDatabase.GetAssetPath(mesh), copy = AssetDatabase.GenerateUniqueAssetPath(path);
            Assert.IsTrue(AssetDatabase.CopyAsset(path, copy));
            var rounded = AssetDatabase.LoadAssetAtPath<Mesh>(copy);
            EditorUtility.SetDirty(rounded); // A second save rounds its normals for good.
            return rounded;
        }

        // Mesh Compression makes a mesh half as large. A vertex it needs for its steps stays with the rest.
        [TestCase(null, ExpectedResult = Needed)]
        [TestCase("place", ExpectedResult = Needed + 2)]
        [TestCase("normal", ExpectedResult = Needed + 2)]
        [TestCase("colour", ExpectedResult = Needed + 2)]
        public int ACompressedMeshStaysCompressed(string outermost)
        {
            var avatar = NewAvatar();
            var mesh = Untidy(avatar, "Body", Middle);
            if (outermost == "normal") mesh.normals = mesh.normals.Select((n, i) => i == Needed + 1 ? Vector3.right : n).ToArray();
            if (outermost == "colour") mesh.colors = mesh.vertices.Select((v, i) => i == Needed + 1 ? Color.white : new Color(.5f, .5f + v.x, .2f, .5f)).ToArray();
            if (outermost == "place") mesh.vertices = mesh.vertices.Select((v, i) => i == Needed + 1 ? Vector3.up * 3 : v).ToArray();
            mesh = Compressed(mesh);
            avatar.Plain("Body", mesh, avatar.Root.transform, outermost == "colour" ? avatar.Material("Skin", avatar.Picture("Skin"), shader: "Sprites/Default") : avatar.Material("Skin", avatar.Picture("Skin")));
            var shipped = Same(avatar).Meshes.Single();
            Assert.AreEqual(ModelImporterMeshCompression.High, MeshUtility.GetMeshCompression(shipped));
            return shipped.vertexCount;
        }

        // Scripts set four weights a vertex, needed or not. The copy has room for the needed ones alone.
        [Test]
        public void VerticesOfAMeshWithRoomForMoreWeightsGo()
        {
            var avatar = NewAvatar();
            avatar.Skinned("Body", Untidy(avatar, "Body", Middle), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            Assert.AreEqual(Needed, Same(avatar).Meshes.Single().vertexCount);
        }

        // Unity measures such a mesh by its vertices every frame, unused ones too. A repeated one changes no measure.
        [Test]
        public void AMeshMeasuredByItsVerticesLosesOnlyRepeatedOnes()
        {
            var avatar = NewAvatar();
            Packed(avatar.Skinned("Body", Untidy(avatar, "Body", Middle), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")))).updateWhenOffscreen = true;
            Assert.AreEqual(Needed + 1, Same(avatar).Meshes.Single().vertexCount);
        }

        [TestCase("Its shader numbers the vertices")]
        [TestCase("A clip brings a shader that numbers them")]
        [TestCase("Cloth simulates it")]
        [TestCase("An effect starts from it")]
        [TestCase("A clip swaps it")]
        [TestCase("Something collides with it")]
        [TestCase("It is excluded")]
        [TestCase("Another mesh gives it data")]
        public void AMeshKeepsItsVerticesWhen(string reason)
        {
            var avatar = NewAvatar();
            var mesh = Untidy(avatar, "Body", Middle);
            var skin = avatar.Material("Skin", avatar.Picture("Skin"));
            Material Numbered() => Showing(avatar, "Numbers", "uint number : SV_VertexID", "float4(frac(number * float3(.37, .61, .83)), 1)");
            Renderer body = reason == "Another mesh gives it data" ? avatar.Plain("Body", mesh, avatar.Root.transform, skin) : (Renderer)Packed(avatar.Skinned("Body", mesh, avatar.Hips, skin));
            switch (reason)
            {
                case "Its shader numbers the vertices": body.sharedMaterial = Numbered(); break;
                case "A clip brings a shader that numbers them":
                    avatar.Toggle("Numbers", BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[0]", skin), BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[0]", Numbered()));
                    break;
                case "Cloth simulates it": body.gameObject.AddComponent<Cloth>(); break;
                case "An effect starts from it": Emit(avatar, body); break;
                case "A clip swaps it": avatar.Toggle("Same", avatar.Clip("Off"), BoneMergerTests.Swap(avatar, body, "m_Mesh", mesh)); break;
                case "Something collides with it": avatar.Bone("Collider", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<MeshCollider>().sharedMesh = mesh; break;
                case "It is excluded": avatar.Settings.exclude.Add(body.transform); break;
                case "Another mesh gives it data": ((MeshRenderer)body).additionalVertexStreams = Untidy(avatar, "Stream", Middle); break;
                default: Assert.Fail(reason); break;
            }
            var after = Same(avatar).Find("Body");
            Assert.AreEqual(Needed + 2, (after.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : after.GetComponent<SkinnedMeshRenderer>().sharedMesh).vertexCount);
        }

        private static void Emit(TestAvatar avatar, Renderer from)
        {
            var system = avatar.Bone("Sparks", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<ParticleSystem>();
            var shape = system.shape;
            shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
            shape.meshShapeType = ParticleSystemMeshShapeType.Vertex;
            shape.skinnedMeshRenderer = (SkinnedMeshRenderer)from;
            shape.useMeshColors = true;
            system.GetComponent<Renderer>().sharedMaterial = avatar.Material("Spark", null, Color.yellow);
        }

        // It lies where another does and is not the same: the one the triangle names must stay.
        [TestCase("follows another bone")]
        [TestCase("is moved by a shape")]
        [TestCase("is lit differently by a shape")]
        [TestCase("has its normal map turned by a shape")]
        [TestCase("has another colour")]
        [TestCase("has another place in the picture")]
        public void AVertexStaysThat(string difference)
        {
            var avatar = NewAvatar();
            var mesh = Untidy(avatar, "Body", Middle);
            var material = avatar.Material("Skin", avatar.Picture("Skin"));
            if (difference == "has another colour")
            {
                mesh.colors = mesh.vertices.Select((v, i) => i == Needed ? Color.red : Color.white).ToArray();
                material = Showing(avatar, "Colours", "float4 colour : COLOR", "colour");
            }
            if (difference == "has another place in the picture") mesh.uv = mesh.uv.Select((v, i) => i == Needed ? v + new Vector2(0, .5f) : v).ToArray();
            Vector3[] Alone(Vector3 delta) => mesh.vertices.Select((v, i) => i == Needed ? delta : Vector3.zero).ToArray();
            if (difference == "is moved by a shape") mesh.AddBlendShapeFrame("Pull", 100, Alone(new Vector3(0, .1f, 0)), null, null);
            if (difference == "is lit differently by a shape") mesh.AddBlendShapeFrame("Pull", 100, Alone(Vector3.zero), Alone(new Vector3(3, 0, 0)), null);
            if (difference == "has its normal map turned by a shape")
            {
                mesh.tangents = mesh.vertices.Select(v => new Vector4(1, 0, 0, 1)).ToArray();
                mesh.AddBlendShapeFrame("Pull", 100, Alone(Vector3.zero), null, Alone(new Vector3(-2, 0, 0)));
                material = Bumpy(avatar);
            }
            var tail = avatar.Bone("Tail", avatar.Hips, Vector3.zero);
            var body = avatar.Skinned("Body", mesh, new[] { avatar.Hips, tail }, v => new BoneWeight { weight0 = 1 }, material);
            if (difference == "follows another bone")
            {
                mesh.boneWeights = mesh.vertices.Select((v, i) => new BoneWeight { boneIndex0 = i == Needed ? 1 : 0, weight0 = 1 }).ToArray();
                avatar.Toggle("Wag", avatar.Clip("Off", (tail, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(0))), avatar.Clip("On", (tail, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(.1f))));
            }
            Packed(body);
            if (mesh.blendShapeCount > 0) avatar.Slider("Pull", (body.transform, typeof(SkinnedMeshRenderer), "blendShape.Pull", AnimationCurve.Linear(0, 0, 1, 100)));
            Assert.AreEqual(Needed + 1, Same(avatar).Meshes.Single().vertexCount);
        }

        // Only once the colours are gone, which no material reads, does the vertex equal the other.
        [Test]
        public void VerticesThatDifferOnlyInUnreadDataBecomeOne()
        {
            var avatar = NewAvatar();
            var mesh = Untidy(avatar, "Body", Middle);
            mesh.colors = mesh.vertices.Select((v, i) => i == Needed ? Color.red : Color.white).ToArray();
            Packed(avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"))));
            var built = Same(avatar);
            Assert.AreEqual(Needed, built.Meshes.Single().vertexCount);
            built.Says("Merged 1 more duplicate vertex");
        }

        // --- Channels ---

        // Reads positions and one UV. Standard may read tangents even without a normal map.
        private const string Bare = "Unlit/Texture";

        // Everything a mesh can have beyond a position, a normal and one UV.
        private static Mesh Full(TestAvatar avatar)
        {
            var mesh = avatar.Panel("Body", Middle);
            mesh.colors = mesh.vertices.Select(v => new Color(1, .5f + v.x, 0, 1)).ToArray();
            mesh.SetUVs(3, mesh.vertices.Select(v => new Vector4(.5f + v.x, 1, 0, 0)).ToList());
            EditorUtility.SetDirty(mesh);
            return mesh;
        }

        private static readonly VertexAttribute[] Extra = { VertexAttribute.Tangent, VertexAttribute.Color, VertexAttribute.TexCoord3 };

        private static VertexAttribute[] Left(Mesh mesh) => Extra.Where(mesh.HasVertexAttribute).ToArray();

        [TestCase(true)]
        [TestCase(false)]
        public void DataNoMaterialReadsGoes(bool skinned)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: Bare);
            if (skinned) avatar.Skinned("Body", Full(avatar), avatar.Hips, skin); else avatar.Plain("Body", Full(avatar), avatar.Root.transform, skin);
            var built = Same(avatar);
            Assert.IsEmpty(Left(built.Meshes.Single()));
            built.Says("1 with unused vertex channels removed");
        }

        // All UVs of a compressed mesh are rounded together, so one that reaches further than the first cannot go.
        [TestCase(1, 0)]
        [TestCase(9, 1)]
        public void ACompressedMeshKeepsAUvThatDecidesItsSteps(int reach, int left)
        {
            var avatar = NewAvatar();
            var mesh = Full(avatar);
            mesh.SetUVs(3, mesh.uv.Select(v => v * reach).ToList());
            avatar.Plain("Body", Compressed(mesh), avatar.Root.transform, avatar.Material("Skin", avatar.Picture("Skin"), shader: Bare));
            CollectionAssert.AreEqual(new[] { VertexAttribute.TexCoord3 }.Take(left), Left(Same(avatar).Meshes.Single()));
        }

        // Nothing is left to remove.
        [Test]
        public void ACompressedMeshThatKeepsAllItsDataIsNotCopied()
        {
            var avatar = NewAvatar();
            var mesh = Full(avatar);
            mesh.tangents = null; mesh.colors = null;
            mesh.SetUVs(3, mesh.uv.Select(v => v * 9).ToList());
            avatar.Plain("Body", Compressed(mesh), avatar.Root.transform, avatar.Material("Skin", avatar.Picture("Skin"), shader: Bare));
            Same(avatar).DoesNotSay("unused vertex channels removed");
        }

        // Reads tangents.
        private static Material Bumpy(TestAvatar avatar)
        {
            var material = avatar.Material("Bumpy", avatar.Picture("Skin"));
            material.SetTexture("_BumpMap", avatar.Texture("Bumps", 64, (x, y) => new Color32((byte)(x / 8 % 2 == 0 ? 90 : 160), 128, 255, 255), i => i.textureType = TextureImporterType.NormalMap));
            material.EnableKeyword("_NORMALMAP");
            return material;
        }

        // Each keeps what it reads and nothing else.
        [TestCase("a normal map", VertexAttribute.Tangent, false)]
        [TestCase("a normal map", VertexAttribute.Tangent, true)]
        [TestCase("the colours", VertexAttribute.Color, false)]
        [TestCase("the colours", VertexAttribute.Color, true)]
        [TestCase("the fourth UV", VertexAttribute.TexCoord3, false)]
        [TestCase("the fourth UV", VertexAttribute.TexCoord3, true)]
        public void DataAMaterialReadsStays(string reads, VertexAttribute channel, bool swappedIn)
        {
            var avatar = NewAvatar();
            var material = reads == "a normal map" ? Bumpy(avatar) : reads == "the colours" ? Showing(avatar, "Colours", "float4 colour : COLOR", "colour") : Showing(avatar, "Fourth", "float4 uv : TEXCOORD3", "uv");
            var plain = avatar.Material("Skin", avatar.Picture("Skin"), shader: Bare);
            var body = avatar.Skinned("Body", Full(avatar), avatar.Hips, swappedIn ? plain : material);
            if (swappedIn) avatar.Toggle("Show", BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[0]", plain), BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[0]", material));
            CollectionAssert.AreEqual(new[] { channel }, Left(Same(avatar).Meshes.Single()));
        }

        // The switch is off on the material, and a clip turns it on.
        [TestCase(false)]
        [TestCase(true)]
        public void DataASwitchTurnsOnStays(bool switched)
        {
            var avatar = NewAvatar();
            var body = avatar.Skinned("Body", Full(avatar), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"), shader: "lilToon"));
            if (switched) avatar.Slider("Shine", (body.transform, typeof(SkinnedMeshRenderer), "material._UseAnisotropy", AnimationCurve.Linear(0, 0, 1, 1)));
            Assert.AreEqual(switched, Same(avatar).Meshes.Single().HasVertexAttribute(VertexAttribute.Tangent));
        }

        // lilToon can hide the vertices whose number, held by one of the UVs, is on a list. Here it hides the upper half.
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        public void TheUvThatHidesPartsStays(int uv)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", Middle);
            for (int i = 4; i < 8; i++) mesh.SetUVs(i, mesh.vertices.Select(v => new Vector2(v.y > 1 ? 1 : 0, 0)).ToList());
            EditorUtility.SetDirty(mesh);
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: "lilToon");
            skin.SetFloat("_IDMaskFrom", uv); skin.SetFloat("_IDMask8", 1); skin.SetFloat("_IDMaskIndex8", 1);
            avatar.Skinned("Body", mesh, avatar.Hips, skin);
            var built = Same(avatar).Meshes.Single();
            CollectionAssert.AreEqual(new[] { uv }, Enumerable.Range(4, 4).Where(i => built.HasVertexAttribute(VertexAttribute.TexCoord0 + i)));
        }

        // The colours can say how wide lilToon draws the outline, which goes outward by the normal and the tangent.
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void AnOutlineKeepsWhatItIsDrawnFrom(int widthFromColours)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", Middle);
            mesh.colors = mesh.vertices.Select(v => v.y > 1 ? new Color(0, .5f, 1, 0) : new Color(1, .5f, 1, 1)).ToArray();
            EditorUtility.SetDirty(mesh);
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: "Hidden/lilToonOutline");
            skin.SetFloat("_OutlineWidth", 10); skin.SetFloat("_OutlineFixWidth", 0); skin.SetFloat("_OutlineVertexR2Width", widthFromColours); // Ten centimetres, to be seen.
            avatar.Skinned("Body", mesh, avatar.Hips, skin);
            CollectionAssert.AreEqual(widthFromColours == 0 ? new[] { VertexAttribute.Tangent } : new[] { VertexAttribute.Tangent, VertexAttribute.Color }, Left(Same(avatar).Meshes.Single()));
        }

        // One mesh, two materials: what only one of them reads becomes the same everywhere else, which downloads as almost nothing.
        [TestCase(false)]
        [TestCase(true)]
        public void DataOnlyAnotherSlotReadsIsLevelled(bool swappedIn)
        {
            var avatar = NewAvatar();
            Mesh one = Full(avatar), two = Full(avatar);
            two.vertices = two.vertices.Select(v => v + new Vector3(.45f, 0, 0)).ToArray();
            var bumpy = avatar.Material("Bumpy", avatar.Picture("Skin"));
            bumpy.SetTexture("_BumpMap", avatar.Texture("Bumps", 64, (x, y) => new Color32((byte)(x / 8 % 2 == 0 ? 90 : 160), 128, 255, 255), i => i.textureType = TextureImporterType.NormalMap));
            bumpy.EnableKeyword("_NORMALMAP");
            Material plain = avatar.Material("Plain", avatar.Picture("Plain"), shader: "lilToon"), tinted = Showing(avatar, "Colours", "float4 colour : COLOR", "colour");
            var both = avatar.Join("Both", one, two, one);
            both.colors32 = both.colors32; // As a model file has them, a byte each.
            var body = avatar.Skinned("Body", both, avatar.Hips, bumpy, plain, tinted);
            if (swappedIn) avatar.Toggle("Show", BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[1]", plain), BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[1]", bumpy));
            var mesh = Same(avatar).Meshes.Single();
            Vector4[] tangents = mesh.tangents; var colours = mesh.colors32;
            var missing = new Vector4(1, 0, 0, 1); // What a shader reads where the mesh has none.
            Assert.AreEqual(swappedIn, mesh.GetIndices(1).Any(v => tangents[v] != missing));
            Assert.IsTrue(mesh.GetIndices(1).All(v => colours[v].Equals(new Color32(255, 255, 255, 255))));
            Assert.IsTrue(mesh.GetIndices(0).All(v => tangents[v] != missing));
            Assert.IsTrue(mesh.GetIndices(2).Any(v => !colours[v].Equals(new Color32(255, 255, 255, 255))));
        }

        // Only the first of three slots reads both, or the second once a clip puts that material there. A shape that turns tangents could
        // turn the one every shader is given for a missing one into nothing, so those all stay.
        [TestCase("nothing", false)]
        [TestCase("nothing", true)]
        [TestCase("vertices", false)]
        [TestCase("tangents", false)]
        [TestCase("a material", false)]
        public void ASlotThatReadsNeitherHoldsWhatShadersAreGivenForMissingData(string moved, bool floats)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Join("Body", new[] { 1.4f, .9f, .4f }.Select(y => avatar.Panel("Part" + y, new Vector3(0, y, 0))).ToArray());
            if (floats) mesh.colors = mesh.vertices.Select((v, i) => new Color(i / 99f, .3f, .3f, 1)).ToArray();
            else mesh.colors32 = mesh.vertices.Select((v, i) => new Color32((byte)i, 9, 9, 255)).ToArray();
            EditorUtility.SetDirty(mesh);
            var bumpy = avatar.Material("Bumpy", avatar.Picture("Bumpy"), shader: "lilToon");
            bumpy.SetFloat("_UseBumpMap", 1);
            bumpy.SetTexture("_BumpMap", avatar.Picture("Bump", 64));
            bumpy.SetOverrideTag("VRCFallback", "ToonStandard"); // Reads colours.
            var up = mesh.vertices.Select(v => new Vector3(0, .05f, 0)).ToArray();
            bool shape = moved == "vertices" || moved == "tangents";
            if (shape) mesh.AddBlendShapeFrame("Smile", 100, up, null, moved == "tangents" ? up : null);
            var plain = avatar.Material("Plain", avatar.Picture("Plain"), shader: "lilToon");
            var body = avatar.Skinned("Body", mesh, avatar.Hips, bumpy, plain, plain);
            if (shape) avatar.Slider("Smile", (body.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
            if (moved == "a material") avatar.Toggle("Show", BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[1]", plain), BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[1]", bumpy));
            var built = Same(avatar).Meshes.Single();
            Vector4[] tangents = built.tangents; var colours = built.colors32;
            for (int slot = 0; slot < built.subMeshCount; slot++)
            {
                var used = built.GetIndices(slot).Distinct().ToList();
                bool read = slot == 0 || moved == "a material" && slot == 1;
                Assert.AreEqual(!read && moved != "tangents", used.All(i => tangents[i] == new Vector4(1, 0, 0, 1)), "tangents of slot " + slot);
                Assert.AreEqual(!read, used.All(i => colours[i].Equals(new Color32(255, 255, 255, 255))), "colours of slot " + slot);
            }
        }

        // Mesh Compression rounds to steps that depend on every value: changing unread ones could change what is read.
        [TestCase(false)]
        [TestCase(true)]
        public void ACompressedMeshIsNotLevelled(bool compressed)
        {
            var avatar = NewAvatar();
            Mesh one = Full(avatar), two = Full(avatar);
            two.vertices = two.vertices.Select(v => v + new Vector3(.45f, 0, 0)).ToArray();
            var both = avatar.Join("Both", one, two);
            avatar.Plain("Body", compressed ? Compressed(both) : both, avatar.Root.transform, Bumpy(avatar), avatar.Material("Plain", avatar.Picture("Plain"), shader: "lilToon"));
            var mesh = Same(avatar).Meshes.Single();
            var tangents = mesh.tangents;
            Assert.AreEqual(!compressed, mesh.GetIndices(1).All(v => tangents[v] == new Vector4(1, 0, 0, 1)));
            Assert.IsFalse(mesh.HasVertexAttribute(VertexAttribute.Color), "What no slot reads still goes.");
        }

        // Materials past the last submesh draw that one again, so it keeps what any of them reads.
        [Test]
        public void ALaterMaterialReadsTheLastSubmesh()
        {
            var avatar = NewAvatar();
            Mesh one = Full(avatar), two = Full(avatar);
            two.vertices = two.vertices.Select(v => v + new Vector3(.45f, 0, 0)).ToArray();
            var bumpy = avatar.Material("Bumpy", avatar.Picture("Skin"));
            bumpy.SetTexture("_BumpMap", avatar.Texture("Bumps", 64, (x, y) => new Color32((byte)(x / 8 % 2 == 0 ? 90 : 160), 128, 255, 255), i => i.textureType = TextureImporterType.NormalMap));
            bumpy.EnableKeyword("_NORMALMAP");
            var plain = avatar.Material("Plain", avatar.Picture("Plain"), shader: "lilToon");
            avatar.Skinned("Body", avatar.Join("Both", one, two), avatar.Hips, plain, plain, bumpy);
            var mesh = Same(avatar).Meshes.Single();
            var tangents = mesh.tangents;
            var missing = new Vector4(1, 0, 0, 1);
            Assert.IsTrue(mesh.GetIndices(0).All(v => tangents[v] == missing));
            Assert.IsTrue(mesh.GetIndices(1).All(v => tangents[v] != missing));
        }

        // lilToon reads two parts of a UV, another shader may read all four.
        [TestCase("lilToon", 2)]
        [TestCase("Standard", 4)]
        public void AUvKeepsThePartsAShaderMayRead(string shader, int parts)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", Middle);
            mesh.SetUVs(0, mesh.uv.Select(v => new Vector4(v.x, v.y, 1, 1)).ToList());
            EditorUtility.SetDirty(mesh);
            avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"), shader: shader));
            Assert.AreEqual(parts, Same(avatar).Meshes.Single().GetVertexAttributeDimension(VertexAttribute.TexCoord0));
        }

        [TestCase("An effect takes its colours")]
        [TestCase("Cloth simulates it")]
        [TestCase("A clip swaps it")]
        [TestCase("Something collides with it")]
        [TestCase("Only a filter holds it too")]
        [TestCase("It is excluded")]
        public void AMeshKeepsItsDataWhen(string reason)
        {
            var avatar = NewAvatar();
            var body = avatar.Skinned("Body", Full(avatar), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"), shader: Bare));
            switch (reason)
            {
                case "An effect takes its colours": Emit(avatar, body); break;
                case "Cloth simulates it": body.gameObject.AddComponent<Cloth>(); break;
                case "A clip swaps it": avatar.Toggle("Same", avatar.Clip("Off"), BoneMergerTests.Swap(avatar, body, "m_Mesh", body.sharedMesh)); break;
                case "Something collides with it": avatar.Bone("Collider", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<MeshCollider>().sharedMesh = body.sharedMesh; break;
                case "Only a filter holds it too": // On an object that something else keeps.
                    var holder = avatar.Bone("Holder", avatar.Root.transform, Vector3.zero).gameObject;
                    holder.AddComponent<MeshFilter>().sharedMesh = body.sharedMesh;
                    avatar.Settings.exclude.Add(holder.transform);
                    break;
                case "It is excluded": avatar.Settings.exclude.Add(body.transform); break;
                default: Assert.Fail(reason); break;
            }
            CollectionAssert.AreEqual(Extra, Left(Same(avatar).Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMesh));
        }
    }
}
