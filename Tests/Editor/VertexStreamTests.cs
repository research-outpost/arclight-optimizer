using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Which vertex data a material on an audited lilToon shader still needs.
    internal sealed class VertexStreamTests
    {
        private static bool Needs(string shader, VertexAttribute attribute, string fallback, params (string Name, float Value)[] values)
        {
            var found = Shader.Find(shader);
            Assume.That((bool)found && VertexStreamStripper.IsAuditedLilToonShader(found, out _), "Needs a lilToon version Arclight has checked.");
            var material = new Material(found);
            material.SetOverrideTag("VRCFallback", fallback);
            foreach (var (name, value) in values)
            {
                Assert.IsTrue(material.HasProperty(name), name);
                material.SetFloat(name, value);
            }
            return VertexStreamStripper.Reads(material, attribute, _ => false);
        }

        [TestCase("", false)]
        [TestCase("Toon", false)]
        [TestCase("MobileToon", true)]
        [TestCase("toonstandard", true)]
        [TestCase("Particle", true)]
        public void ColoursStayForAFallbackThatTintsWithThem(string fallback, bool needed) => Assert.AreEqual(needed, Needs("lilToon", VertexAttribute.Color, fallback));

        [Test]
        public void ALayerForOneSideNeedsTangentsWithoutBeingADecal([Values("2nd", "3rd")] string layer, [Values("IsLeftOnly", "IsRightOnly", "ShouldFlipMirror")] string side)
        {
            Assert.IsTrue(Needs("lilToon", VertexAttribute.Tangent, "", ("_UseMain" + layer + "Tex", 1), ("_Main" + layer + "Tex" + side, 1)));
            Assert.IsFalse(Needs("lilToon", VertexAttribute.Tangent, "", ("_Main" + layer + "Tex" + side, 1)), "The layer is off.");
        }

        [Test]
        public void AnOutlineNeedsTangentsAtVectorScaleZero()
        {
            Assert.IsTrue(Needs("Hidden/lilToonOutline", VertexAttribute.Tangent, "", ("_OutlineVectorScale", 0)));
            Assert.IsFalse(Needs("lilToon", VertexAttribute.Tangent, ""));
        }

        // Drawn with its fallback Standard's shadow pass, which reads tangents for a height map as well as for a normal map.
        [TestCase("_BumpMap")]
        [TestCase("_ParallaxMap")]
        public void AMapThatStandardsShadowReadsWithTangentsKeepsThem(string map)
        {
            var shader = ShaderUtil.CreateShaderAsset("Shader \"Hidden/ArclightTest/Borrower\" { Properties { " + map + "(\"\", 2D) = \"black\" {} } SubShader { Pass { CGPROGRAM\n" +
                "#pragma vertex vert\n#pragma fragment frag\n#include \"UnityCG.cginc\"\nfloat4 vert(float4 p : POSITION) : SV_POSITION { return UnityObjectToClipPos(p); }\n" +
                "fixed4 frag() : SV_Target { return 1; }\nENDCG } } Fallback \"Standard\" }", true);
            var material = new Material(shader);
            try
            {
                Assert.IsFalse(VertexStreamStripper.Reads(material, VertexAttribute.Tangent, _ => false), "Nothing reads tangents without the map.");
                Assert.IsTrue(VertexStreamStripper.Reads(material, VertexAttribute.Tangent, name => name == map), "An animation assigns the map.");
                material.SetTexture(map, Texture2D.whiteTexture);
                Assert.IsTrue(VertexStreamStripper.Reads(material, VertexAttribute.Tangent, _ => false));
            }
            finally { Object.DestroyImmediate(material); Object.DestroyImmediate(shader); }
        }
    }
}
