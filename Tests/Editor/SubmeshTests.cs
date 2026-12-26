using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class SubmeshTests : AvatarTests
    {
        // Colours every triangle by its number, which restarts at 0 in every submesh.
        private const string Numbered = @"Shader ""Test/Poiyomi Numbered Triangles""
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
            float4 vert(float4 position : POSITION) : SV_POSITION { return UnityObjectToClipPos(position); }
            float4 frag(float4 position : SV_POSITION, uint number : SV_PrimitiveID) : SV_Target { return float4(frac(number * float3(.37, .61, .83)), 1); }
            ENDCG
        }
    }
}";

        private static Mesh TwoPanels(TestAvatar avatar) =>
            avatar.Join("Body", avatar.Panel("Left", new Vector3(.25f, 1, 0)), avatar.Panel("Right", new Vector3(-.25f, 1, 0)));

        [Test]
        public void TwoSlotsWithOneMaterialBecomeOne()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"));
            avatar.Skinned("Body", TwoPanels(avatar), avatar.Hips, skin, skin);
            Assert.AreEqual(1, Same(avatar).Meshes.Single().subMeshCount);
        }

        [Test]
        public void AShaderThatNumbersTrianglesKeepsItsSlots()
        {
            Directory.CreateDirectory(Folder + "/Shaders");
            File.WriteAllText(Folder + "/Shaders/Numbered.shader", Numbered);
            AssetDatabase.ImportAsset(Folder + "/Shaders", ImportAssetOptions.ImportRecursive | ImportAssetOptions.ForceSynchronousImport);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Shader>(Folder + "/Shaders/Numbered.shader"));
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", shader: "Test/Poiyomi Numbered Triangles");
            avatar.Skinned("Body", TwoPanels(avatar), avatar.Hips, skin, skin);
            Assert.AreEqual(2, Same(avatar).Meshes.Single().subMeshCount);
        }

        [TestCase("Standard")]
        [TestCase("lilToon")]
        public void ATriangleWithTwoEqualCornersGoes(string shader)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", new Vector3(0, 1, 0));
            int drawn = mesh.triangles.Length;
            mesh.triangles = mesh.triangles.Concat(new[] { 0, 0, 1 }).ToArray();
            avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"), shader: shader));
            Assert.AreEqual(drawn, (int)Same(avatar).Meshes.Single().GetIndexCount(0));
        }

        // Unity takes an animated property's resting value from slot 0, also when slot 0 has nothing to draw.
        [TestCase(false)]
        [TestCase(true)]
        public void AFirstSlotThatDrawsNothingHoldsTheRestingValue(bool flat)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Join("Body", avatar.Panel("Upper", new Vector3(0, 1.4f, 0)), avatar.Panel("Lower", new Vector3(0, 1, 0)));
            mesh.SetTriangles(flat ? new[] { 0, 0, 1, 2, 2, 3 } : new int[0], 0);
            EditorUtility.SetDirty(mesh);
            var body = avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("First", null, Color.green), avatar.Material("Second", null, Color.red));
            avatar.Toggle("Blue", avatar.Clip("Nothing"), avatar.Clip("Blue", "rgba".Select(c => (body.transform, typeof(SkinnedMeshRenderer), "material._Color." + c,
                TestAvatar.Still(c == 'r' || c == 'g' ? 0 : 1))).ToArray()), writeDefaults: true);
            Same(avatar);
        }
    }
}
