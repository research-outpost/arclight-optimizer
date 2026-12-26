using System.IO;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Unity keeps an error on the whole shader, from whatever variant, until it is imported again.
    internal sealed class ShaderErrorTests : AvatarTests
    {
        // The error is a read of the material's leftover texture, never declared by the shader: where that fails for the avatar too, no check may
        // call the texture unread.
        private static string Pass(string wrong, string tags = "") => "Pass { " + tags + @" CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma shader_feature_local WRONG
sampler2D _Used;
struct f { float4 p : SV_POSITION; float2 uv : TEXCOORD0; };
f vert(float4 p : POSITION, float2 uv : TEXCOORD0) { f o; o.p = p; o.uv = uv; return o; }
fixed4 frag(f i) : SV_Target {
#if " + wrong + @"
    return _Old;
#endif
    return tex2D(_Used, i.uv); }
ENDCG }
";

        private const string Surface = @"CGPROGRAM
#pragma surface surf Lambert
sampler2D _Used;
struct Input { float2 uv_Used; };
void surf(Input i, inout SurfaceOutput o) { o.Albedo = tex2D(_Used, i.uv_Used).rgb * _Old; }
ENDCG
";

        [TestCase("a variant nothing draws", false)]
        [TestCase("the pass for baking light", false)]
        [TestCase("every variant", true)]
        [TestCase("the surface function", true)] // Unity replaces what the author wrote with a blank pass, and that one compiles.
        public void OnlyAnErrorInWhatIsDrawnKeepsEverything(string where, bool kept)
        {
            LogAssert.ignoreFailingMessages = true; // Unity logs the errors this test makes.
            string path = Folder + "/Wrong.shader", name = "Hidden/ArclightTest/" + Path.GetFileName(Folder) + "/Wrong";
            File.WriteAllText(path, "Shader \"" + name + "\" { Properties { _Used (\"Used\", 2D) = \"white\" {} } SubShader { " +
                (where == "the surface function" ? Surface : Pass(where == "every variant" ? "1" : "defined(WRONG)")) +
                (where == "the pass for baking light" ? Pass("1", "Tags { \"LightMode\" = \"Meta\" }") : "") + "} }");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            var material = new Material(shader);
            using (var serialized = new SerializedObject(material))
                foreach (var (list, value) in new[] { ("m_TexEnvs", "m_Texture"), ("m_Floats", null) })
                {
                    var array = serialized.FindProperty("m_SavedProperties." + list);
                    array.InsertArrayElementAtIndex(0);
                    array.GetArrayElementAtIndex(0).FindPropertyRelative("first").stringValue = value != null ? "_Old" : "_OldValue";
                    if (value != null) array.GetArrayElementAtIndex(0).FindPropertyRelative("second." + value).objectReferenceValue = Texture2D.whiteTexture;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
            for (int p = 0; p < material.passCount; p++) ShaderUtil.CompilePass(material, p, true);
            if (where == "a variant nothing draws")
                ShaderUtil.GetShaderData(shader).ActiveSubshader.GetPass(0).CompileVariant(ShaderType.Fragment, new[] { "WRONG" }, ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
            Assert.IsTrue(ShaderUtil.ShaderHasError(shader), "Unity recorded no error, so this proves nothing.");

            VertexStreamStripper.NewBuild();
            Assert.AreEqual(kept ? "" : "_Old _OldValue", string.Join(" ", StaleTextureCleaner.StaleTextures(material).Concat(StaleTextureCleaner.StaleValues(material))));
            Assert.AreEqual(kept, VertexStreamStripper.Inputs(material).Contains(VertexAttribute.Tangent));
            Assert.AreEqual(kept, SkinnedMeshMerger.ReadsVertexId(material));
            if (where != "the pass for baking light") Assert.AreEqual(!kept, DegenerateTriangleRemover.TriangleCountInvisible(material)); // It asks that pass too.
            Assert.IsTrue(ShaderUtil.ShaderHasError(shader), "A check cleared an error it did not make, which other tools ask for.");
        }
    }
}
