using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.TestTools;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Records what is left for Unity to compile, after every other filter in the project.
    public sealed class VariantRecorder : IPreprocessShaders
    {
        internal static List<(string Shader, string Pass, string Stage, string Keywords)> Left;
        public int callbackOrder => int.MaxValue;
        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data) =>
            Left?.AddRange(data.Select(d => (shader.name, snippet.passName, snippet.shaderType.ToString(), string.Join(" ", d.shaderKeywordSet.GetShaderKeywords().Select(k => k.name).OrderBy(k => k, StringComparer.Ordinal)))));
    }

    // Real bundles of synthetic shaders; colour says which variant drew: red without GLOW, green with it, blue is the world's own keyword.
    internal sealed class UnusedVariantTests : AvatarTests
    {
        private const string Glow = "shader_feature_local GLOW";
        private const string Light = "Tags { \"LightMode\" = \"ForwardBase\" }";

        [TearDown]
        public void Disarm() { UnusedVariants.End(); VariantRecorder.Left = null; Shader.DisableKeyword("ARCLIGHT_TEST_WORLD"); }

        private string ShaderName(string file) => "Hidden/ArclightTest/" + Path.GetFileName(Folder) + "/" + file;

        private Shader Write(string file, string body)
        {
            string path = Folder + "/" + file + ".shader";
            File.WriteAllText(path, "Shader \"" + ShaderName(file) + "\" { SubShader { " + body + " } }");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return AssetDatabase.LoadAssetAtPath<Shader>(path);
        }

        private Shader Lamp(string pragmas = Glow, string file = "Lamp") => Write(file, @"Pass { Name ""MAIN"" " + Light + @" CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_fwdbase
#pragma multi_compile _ ARCLIGHT_TEST_WORLD
#pragma " + pragmas.Replace("\n", "\n#pragma ") + @"
#include ""UnityCG.cginc""
float4 vert(float4 p : POSITION) : SV_POSITION { return UnityObjectToClipPos(p); }
fixed4 frag() : SV_Target { fixed4 c = fixed4(1, 0, 0, 1);
#if defined(GLOW) || defined(SHINE) || defined(_METALLICGLOSSMAP)
    c = fixed4(0, 1, 0, 1);
#endif
#ifdef ARCLIGHT_TEST_WORLD
    c.b = 1;
#endif
    return c; }
ENDCG }");

        private Material Use(Shader shader, string name, params string[] keywords)
        {
            var material = new Material(shader) { name = name };
            foreach (string keyword in keywords) material.EnableKeyword(keyword);
            AssetDatabase.CreateAsset(material, Folder + "/" + name + ".mat");
            return material;
        }

        private static GameObject Avatar(params Material[] materials)
        {
            var root = new GameObject("Avatar");
            foreach (var material in materials)
            {
                var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quad.name = material.name;
                quad.transform.SetParent(root.transform, false);
                quad.GetComponent<Renderer>().sharedMaterial = material;
            }
            return root;
        }

        // A new name each time, as the SDK does: Unity does not import a prefab again that is saved unchanged.
        private string Save(GameObject root)
        {
            string path = Folder + "/" + Guid.NewGuid().ToString("N") + ".prefab";
            PrefabUtility.SaveAsPrefabAsset(root, path);
            return path;
        }

        // The variants of a shader Unity got to compile, and the colour of each renderer drawn from the loaded bundle.
        private (string[] Variants, Dictionary<string, string> Colours) Bundle(string prefab, string shader = "Lamp")
        {
            string folder = "Temp/ArclightVariants-" + Guid.NewGuid().ToString("N"), name = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(folder);
            VariantRecorder.Left = new List<(string, string, string, string)>();
            AssetBundle bundle = null;
            try
            {
                Assert.IsTrue(BuildPipeline.BuildAssetBundles(folder, new[] { new AssetBundleBuild { assetBundleName = name, assetNames = new[] { prefab } } }, BuildAssetBundleOptions.None, BuildTarget.StandaloneWindows64));
                bundle = AssetBundle.LoadFromFile(folder + "/" + name);
                return (VariantRecorder.Left.Where(v => v.Shader == ShaderName(shader) && v.Stage == "Fragment").Select(v => v.Keywords).ToArray(), Colours(bundle.LoadAllAssets<GameObject>().Single()));
            }
            finally
            {
                VariantRecorder.Left = null;
                if (bundle) bundle.Unload(true);
                Directory.Delete(folder, true);
            }
        }

        private static Dictionary<string, string> Colours(GameObject prefab)
        {
            var result = new Dictionary<string, string>();
            var others = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects().Where(o => o.activeSelf).ToList();
            foreach (var other in others) other.SetActive(false); // Only what the bundle holds may be in the picture.
            var target = new RenderTexture(4, 4, 16, RenderTextureFormat.ARGB32);
            var camera = new GameObject("Camera").AddComponent<Camera>();
            var root = UnityEngine.Object.Instantiate(prefab);
            var pixels = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                camera.enabled = false; camera.orthographic = true; camera.orthographicSize = .2f; camera.transform.position = new Vector3(0, 0, -1);
                camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.black; camera.targetTexture = target;
                var renderers = root.GetComponentsInChildren<Renderer>(true);
                foreach (var shown in renderers)
                    foreach (bool world in new[] { false, true })
                    {
                        foreach (var r in renderers) r.enabled = r == shown;
                        if (world) Shader.EnableKeyword("ARCLIGHT_TEST_WORLD"); else Shader.DisableKeyword("ARCLIGHT_TEST_WORLD");
                        camera.Render();
                        RenderTexture.active = target;
                        pixels.ReadPixels(new Rect(0, 0, 4, 4), 0, 0);
                        RenderTexture.active = null;
                        var c = pixels.GetPixels32()[5];
                        result[shown.name + (world ? "+world" : "")] = c.r / 255 + "" + c.g / 255 + c.b / 255;
                    }
                return result;
            }
            finally
            {
                camera.targetTexture = null;
                foreach (var other in others) other.SetActive(true);
                UnityEngine.Object.DestroyImmediate(camera.gameObject); UnityEngine.Object.DestroyImmediate(root); UnityEngine.Object.DestroyImmediate(target); UnityEngine.Object.DestroyImmediate(pixels);
            }
        }

        private static bool Has(string variant, string keyword) => variant.Split(' ').Contains(keyword);

        // Bundles the avatar as it is and as Arclight's upload does: same drawing, and only the expected variants left out.
        private void Dropped(GameObject root, Func<string, bool> expected, string shader = "Lamp")
        {
            var (all, colours) = Bundle(Save(root), shader);
            Assert.IsNotEmpty(all);
            UnusedVariants.Begin("avatar");
            var (left, after) = Bundle(Save(root), shader);
            UnusedVariants.End();
            CollectionAssert.AreEquivalent(all.Where(v => !expected(v)), left);
            CollectionAssert.AreEquivalent(colours, after);
        }

        // The last one is on Unity's own keyword list too, and lilToon uses it for something else.
        [TestCase(Glow, "GLOW")]
        [TestCase("shader_feature GLOW", "GLOW")]
        [TestCase("multi_compile_local _ GLOW", "GLOW")]
        [TestCase("shader_feature_local _METALLICGLOSSMAP", "_METALLICGLOSSMAP")]
        public void VariantsWithoutAKeywordEveryMaterialHasOnAreLeftOut(string pragma, string keyword)
        {
            var root = Avatar(Use(Lamp(pragma), "On", keyword));
            var (all, _) = Bundle(Save(root));
            Assert.AreEqual(all.Length, 2 * all.Count(v => !Has(v, keyword)), "Unity left the variants out itself, so this proves nothing.");
            UnusedVariants.Begin("avatar(Clone)");
            var (left, colours) = Bundle(Save(root));
            CollectionAssert.AreEquivalent(all.Where(v => Has(v, keyword)), left);
            Assert.AreEqual("010", colours["On"]);
            Assert.AreEqual("011", colours["On+world"]);
            LogAssert.Expect(LogType.Log, new Regex(@"^Arclight Optimizer: left out \d+ of \d+ compiled shader versions that avatar never uses\.$"));
            UnusedVariants.End();
        }

        // Each has a keyword on, but not the same one.
        [Test]
        public void TwoMaterialsWithDifferentKeywordsKeepOneVariantEach()
        {
            var shader = Lamp("shader_feature_local _ GLOW SHINE");
            Dropped(Avatar(Use(shader, "A", "GLOW"), Use(shader, "B", "SHINE")), v => !Has(v, "GLOW") && !Has(v, "SHINE"));
        }

        [Test]
        public void AMaterialWithTheKeywordOffKeepsItsVariants()
        {
            var shader = Lamp();
            Dropped(Avatar(Use(shader, "On", "GLOW"), Use(shader, "Off")), v => false);
        }

        [Test]
        public void AMaterialOnlyAClipSwapsInKeepsItsVariants()
        {
            var shader = Lamp();
            var off = Use(shader, "Off");
            var root = Avatar(Use(shader, "On", "GLOW"));
            var clip = new AnimationClip();
            AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("On", typeof(MeshRenderer), "m_Materials.Array.data[0]"), new[] { new ObjectReferenceKeyframe { value = off } });
            AssetDatabase.CreateAsset(clip, Folder + "/Swap.anim");
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Swap.controller");
            controller.layers[0].stateMachine.AddState("Swap").motion = clip;
            root.AddComponent<Animator>().runtimeAnimatorController = controller;
            Dropped(root, v => false);
        }

        // The other shader's material has the keyword off; Unity compiles what it draws under the name of the shader it borrows from.
        [Test]
        public void AShaderAnotherOneBorrowsAPassFromKeepsItsVariants()
        {
            var lamp = Lamp();
            var borrows = Write("Borrows", "UsePass \"" + ShaderName("Lamp") + "/MAIN\"");
            Dropped(Avatar(Use(lamp, "On", "GLOW"), Use(borrows, "Off")), v => false);
        }

        // On one line, both on: Unity has no variant with the two, and picks one of the others.
        [Test]
        public void KeywordsWithoutAVariantOfTheirOwnKeepEverything()
        {
            Dropped(Avatar(Use(Lamp("multi_compile_local _ GLOW SHINE"), "Both", "GLOW", "SHINE")), v => false);
        }

        // A graphics card may be able to run only the variant without the keyword.
        [Test]
        public void AVariantThatNeedsMoreOfTheGraphicsCardReplacesNone()
        {
            Dropped(Avatar(Use(Lamp(Glow + "\nrequire cubearray : GLOW"), "On", "GLOW")), v => false);
        }

        // Whoever switched it on: what the light needs changes from world to world.
        [Test]
        public void AKeywordOfTheLightOnAMaterialKeepsEverything()
        {
            Dropped(Avatar(Use(Lamp(), "Lit", "LIGHTPROBE_SH", "SHADOWS_SCREEN")), v => false);
        }

        [TestCase("no build")]
        [TestCase("a build that was given up")]
        [TestCase("a bundle that is not the avatar")]
        [TestCase("the SDK is done")]
        public void OnlyTheBundleOfTheAvatarIsFiltered(string when)
        {
            var root = Avatar(Use(Lamp(), "On", "GLOW"));
            string prefab = Save(root);
            var (all, _) = Bundle(prefab);
            if (when != "no build") UnusedVariants.Begin("avatar");
            if (when == "a build that was given up") { Save(root); EditorApplication.delayCall(); }
            if (when == "the SDK is done")
            {
                Save(root);
                foreach (var type in TypeCache.GetTypesDerivedFrom<IVRCSDKPostprocessAvatarCallback>().Where(t => t.Name == "UnusedVariants"))
                    ((IVRCSDKPostprocessAvatarCallback)Activator.CreateInstance(type, true)).OnPostprocessAvatar();
            }
            CollectionAssert.AreEquivalent(all, Bundle(prefab).Variants);
        }

        // Other tools run after Arclight, and one may switch the keyword off.
        [Test]
        public void TheMaterialsAreReadFromTheSavedAvatar()
        {
            var material = Use(Lamp("multi_compile_local _ GLOW"), "Changed", "GLOW");
            var root = Avatar(material);
            UnusedVariants.Begin("avatar");
            material.DisableKeyword("GLOW");
            var (left, colours) = Bundle(Save(root));
            Assert.IsTrue(left.Any(v => !Has(v, "GLOW")));
            Assert.AreEqual("100", colours["Changed"]);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TheLateStageOfAnArclightBuildStartsIt(bool enabled)
        {
            var root = Avatar(Use(Lamp(), "On", "GLOW"));
            new Settings { Enabled = enabled }.Hand(root);
            var stage = TypeCache.GetTypesDerivedFrom<IVRCSDKPreprocessAvatarCallback>().Single(t => t.Name == "PostOptimizerMerge");
            Assert.IsTrue(((IVRCSDKPreprocessAvatarCallback)Activator.CreateInstance(stage, true)).OnPreprocessAvatar(root));
            Assert.AreEqual(!enabled, Bundle(Save(root)).Variants.Any(v => !Has(v, "GLOW")));
        }
    }
}
