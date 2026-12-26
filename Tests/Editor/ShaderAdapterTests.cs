using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // What the shader adapters say about a texture slot: mesh UV, tiling, offset, sampler, channels that count, and whether the material can still be
    // cropped. Installed shaders are used as they are; a family not installed is a stub with its name and properties, as adapters look at names,
    // properties and a version, never code.
    internal sealed class ShaderAdapterTests : AvatarTests
    {
        private readonly List<Object> made = new List<Object>();
        private readonly List<Action> restore = new List<Action>();

        [TearDown]
        public void Restore()
        {
            foreach (var step in restore) step();
            foreach (var thing in made) if (thing) Object.DestroyImmediate(thing);
            restore.Clear(); made.Clear();
            ShaderAdapterRegistry.CropBasisTargetOverride = null;
        }

        private T Made<T>(T thing) where T : Object { made.Add(thing); return thing; }

        private Texture2D Image(TextureWrapMode wrap = TextureWrapMode.Repeat) => Made(new Texture2D(4, 4) { wrapMode = wrap });

        private static string PoiyomiFile(string entry) => "Assets/_PoiyomiShaders/Shaders/" + entry + ".shader";

        private Material Poiyomi(string entry, params (string Name, float Value)[] values)
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(PoiyomiFile(entry));
            Assume.That((bool)shader, "Needs Poiyomi " + entry + ".");
            return With(Made(new Material(shader)), values);
        }

        private static Material With(Material material, params (string Name, float Value)[] values)
        {
            foreach (var (name, value) in values)
            {
                Assert.IsTrue(material.HasProperty(name), material.shader.name + " has no " + name + ", so this proves nothing.");
                material.SetFloat(name, value);
            }
            return material;
        }

        private Shader Stub(string name, string properties)
        {
            string path = Folder + "/Stub" + made.Count + ".shader";
            File.WriteAllText(path, "Shader \"" + name + "\"\n{\nProperties\n{\n" + properties + "\n}\nSubShader { Pass { } }\n}\n");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            Assert.AreEqual(name, shader.name);
            return shader;
        }

        private Material StubMaterial(string name, string properties) => Made(new Material(Stub(name, properties)));

        private static string Textures(params string[] names) => string.Join("\n", names.Select(n => n + "(\"\", 2D) = \"white\" {}"));
        private static string Floats(params string[] names) => string.Join("\n", names.Select(n => n + "(\"\", Float) = 0"));
        private static string Vectors(params string[] names) => string.Join("\n", names.Select(n => n + "(\"\", Vector) = (0, 0, 0, 0)"));

        // VRCFury's patched copy of an unlocked shader: every property, and a name that no longer says which entry it was.
        private Material SpsCopy(string entry, params (string Name, float Value)[] values)
        {
            Assume.That(File.Exists(PoiyomiFile(entry)), "Needs Poiyomi " + entry + ".");
            var lines = File.ReadLines(PoiyomiFile(entry)).SkipWhile(l => l.Trim() != "Properties").TakeWhile(l => l.Trim() != "SubShader").ToList();
            int open = lines.FindIndex(l => l.Trim() == "{"), close = lines.FindLastIndex(l => l.Trim() == "}");
            return With(StubMaterial("Hidden/SPSPatched/Copy", string.Join("\n", lines.GetRange(open + 1, close - open - 1))), values);
        }

        private void Pretend(Type adapter, string readField, string valueField, string version)
        {
            foreach (var (name, value) in new[] { (readField, (object)true), (valueField, version) })
            {
                var field = adapter.GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
                object old = field.GetValue(null);
                restore.Add(() => field.SetValue(null, old));
                field.SetValue(null, value);
            }
        }

        private static SamplingDescription Read(Material material, string property) => ShaderAdapterRegistry.Describe(material, property);

        private static SamplingDescription Modeled(Material material, string property)
        {
            var read = Read(material, property);
            Assert.IsTrue(read.Supported && !read.NotSampled, property + ": " + read.Reason);
            return read;
        }

        private static void Refused(Material material, string property) =>
            Assert.IsFalse(Read(material, property).Supported, property + " of " + material.shader.name + " is modeled.");

        private static bool Reads(SamplingDescription read, int uv, Vector2 scale, Vector2 offset) =>
            read.GetPaths().Any(p => p.UvChannel == uv && p.Scale == scale && p.Offset == offset);

        private static void HasPath(SamplingDescription read, int uv, Vector2 scale, Vector2 offset) =>
            Assert.IsTrue(Reads(read, uv, scale, offset), "No path at UV" + uv + " * " + scale + " + " + offset + ". Paths: " + Paths(read));

        private static string Paths(SamplingDescription read) => string.Join("; ", read.GetPaths().Select(p => "UV" + p.UvChannel + " * " + p.Scale + " + " + p.Offset));

        // ---- Poiyomi ----

        // Whoever blocks the avatar's shaders sees Unity's Standard, which has one tiling for all: the main texture's, at UV0.
        [TestCase("9.3/Pro/Poiyomi Pro")]
        [TestCase("10.0/Toon/Poiyomi Toon")]
        [TestCase("11.0/Toon/Poiyomi Toon")]
        public void TheShaderFallbackReadsMainAndEmissionAtUv0(string entry)
        {
            var material = Poiyomi(entry, ("_MainTexUV", 1), ("_EmissionMapUV", 0));
            material.SetTexture("_MainTex", Image()); material.SetTexture("_EmissionMap", Image());
            Vector2 main = new Vector2(2, 1), own = new Vector2(3, 3), shift = new Vector2(.25f, 0);
            material.SetTextureScale("_MainTex", main); material.SetTextureOffset("_MainTex", shift);
            material.SetTextureScale("_EmissionMap", own);
            HasPath(Modeled(material, "_MainTex"), 1, main, shift);
            HasPath(Modeled(material, "_MainTex"), 0, main, shift);
            Assert.IsFalse(Reads(Modeled(material, "_EmissionMap"), 0, main, shift), "Standard reads it only with its keyword on.");
            material.EnableKeyword("_EMISSION");
            HasPath(Modeled(material, "_EmissionMap"), 0, own, Vector2.zero);
            HasPath(Modeled(material, "_EmissionMap"), 0, main, shift);
            material.SetFloat("_MainTexUV", 0);
            Assert.AreEqual(1, Modeled(material, "_MainTex").GetPaths().Count(), "The same place twice.");
            material.SetFloat("_MainTexUV", 1);
            material.SetOverrideTag("VRCFallback", "Hidden");
            Assert.IsFalse(Reads(Modeled(material, "_MainTex"), 0, main, shift), "Nobody is shown a fallback.");
        }

        // Standard reads a map when the material has its keyword on, the detail maps at the detail tiling.
        [TestCase("VRChat/Mobile/Toon Standard", "_BumpMap", "_NORMALMAP", false)]
        [TestCase("VRChat/Mobile/Toon Standard", "_OcclusionMap", null, false)]
        [TestCase("VRChat/Mobile/Toon Standard", "_DetailMask", "_DETAIL_MULX2", false)]
        [TestCase("VRChat/Mobile/Toon Standard", "_DetailNormalMap", "_DETAIL_MULX2", true)]
        [TestCase("lilToon", "_MetallicGlossMap", "_METALLICGLOSSMAP", false)]
        public void TheStandardFallbackReadsEveryMapItsOwnWay(string shader, string slot, string keyword, bool detail)
        {
            var material = Made(new Material(Shader.Find(shader)));
            foreach (string feature in new[] { "USE_NORMAL_MAPS", "USE_OCCLUSION_MAP", "USE_DETAIL_MAPS" }) material.EnableKeyword(feature);
            if (slot == "_MetallicGlossMap") With(material, ("_UseReflection", 1));
            material.SetTexture("_MainTex", Image());
            material.SetTexture(slot, Image());
            Vector2 main = new Vector2(2, 1), details = new Vector2(5, 5);
            material.SetTextureScale("_MainTex", main);
            if (detail) { material.SetTexture("_DetailAlbedoMap", Image()); material.SetTextureScale("_DetailAlbedoMap", details); }
            material.SetTextureScale(slot, new Vector2(3, 3));
            var own = shader == "lilToon" ? new Vector2(6, 3) : new Vector2(3, 3); // lilToon counts the main tiling in.
            HasPath(Modeled(material, slot), 0, own, Vector2.zero);
            var expected = detail ? details : main;
            if (keyword != null)
            {
                Assert.IsFalse(Reads(Modeled(material, slot), 0, expected, Vector2.zero), "Read without " + keyword + ".");
                material.EnableKeyword(keyword);
            }
            HasPath(Modeled(material, slot), 0, expected, Vector2.zero);
            HasPath(Modeled(material, slot), 0, own, Vector2.zero);
        }

        // With its height map on, Standard moves every lookup by the view direction.
        [Test]
        public void AStandardFallbackWithParallaxIsRefused()
        {
            var material = Made(new Material(Shader.Find("lilToon")));
            material.SetTexture("_MainTex", Image());
            Modeled(material, "_MainTex");
            material.EnableKeyword("_PARALLAXMAP");
            Refused(material, "_MainTex");
        }

        // Toon Standard reads each map at that map's own tiling.
        [Test]
        public void TheToonStandardFallbackReadsEveryMapAtItsOwnTiling()
        {
            var shader = Shader.Find("Standard");
            var material = Made(new Material(shader));
            foreach (string name in new[] { "_MainTex", "_BumpMap" }) material.SetTexture(name, Image());
            Vector2 main = new Vector2(2, 1), own = new Vector2(3, 3);
            material.SetTextureScale("_MainTex", main);
            material.SetTextureScale("_BumpMap", own);
            material.EnableKeyword("_NORMALMAP");
            Assert.IsFalse(Reads(Modeled(material, "_BumpMap"), 0, own, Vector2.zero));
            material.SetOverrideTag("VRCFallback", "toonstandard");
            HasPath(Modeled(material, "_BumpMap"), 0, main, Vector2.zero);
            HasPath(Modeled(material, "_BumpMap"), 0, own, Vector2.zero);
        }

        // The avatar's shader reads the map through the main texture's sampler, the fallback through the map's own.
        [Test]
        public void TheShaderFallbackUsesTheMapsOwnSampler()
        {
            var material = Poiyomi("10.0/Toon/Poiyomi Toon");
            var clamped = Image(TextureWrapMode.Clamp);
            material.SetTexture("_MainTex", Image());
            material.SetTexture("_EmissionMap", clamped);
            CollectionAssert.AreEquivalent(new[] { TextureWrapMode.Repeat }, Modeled(material, "_EmissionMap").GetPaths().Select(p => p.WrapU(clamped)));
            material.EnableKeyword("_EMISSION");
            CollectionAssert.AreEquivalent(new[] { TextureWrapMode.Repeat, TextureWrapMode.Clamp }, Modeled(material, "_EmissionMap").GetPaths().Select(p => p.WrapU(clamped)));
        }

        [TestCase("10.0/Pro/Poiyomi Pro Triplanar Projection")]
        [TestCase("11.0/Pro/Poiyomi Pro Triple Outline")]
        public void APatchedCopyOfAnUnmodeledPoiyomiEntryIsRefused(string entry)
        {
            Refused(SpsCopy(entry), "_MainTex");
            Refused(Poiyomi(entry), "_MainTex");
        }

        [TestCase("10.0/Toon/Poiyomi Toon Grab Pass")]
        [TestCase("10.0/Toon/Poiyomi Toon Lil Fur")]
        public void APatchedCopyOfAPoiyomiEntryThatUsesMainAlphaKeepsIt(string entry)
        {
            Assert.AreEqual(TextureChannels.All, Modeled(SpsCopy(entry, ("_AlphaForceOpaque", 1)), "_MainTex").Channels);
            Assert.AreEqual(TextureChannels.RGB, Modeled(SpsCopy("10.0/Toon/Poiyomi Toon", ("_AlphaForceOpaque", 1)), "_MainTex").Channels, "The plain entry never uses it.");
        }

        [Test]
        public void APatchedCopyOfPoiyomiFurReadsTheFurMaskAtRawUv0()
        {
            var material = SpsCopy("10.0/Toon/Poiyomi Toon Lil Fur", ("_FurMaskUV", 1));
            HasPath(Modeled(material, "_FurMask"), 0, Vector2.one, Vector2.zero);
        }

        [TestCase("9.3")]
        [TestCase("10.0")]
        [TestCase("11.0")]
        public void PoiyomiParticleQuadsShowTheWholeTexture(string version)
        {
            Refused(Poiyomi(version + "/Pro/Poiyomi Pro Particle"), "_MainTex");
            Refused(Poiyomi(version + "/Pro/Poiyomi Pro Two Pass Particle"), "_EmissionMap");
            Modeled(Poiyomi(version + "/Pro/Poiyomi Pro"), "_MainTex");
        }

        [TestCase("9.3", false)]
        [TestCase("10.0", false)]
        [TestCase("11.0", true)]
        public void PoiyomiDissolvePyramidsMoveUv0(string version, bool keepsUv0)
        {
            string entry = version + "/Pro/Poiyomi Pro Geometric Dissolve";
            Assert.AreEqual(keepsUv0, Read(Poiyomi(entry, ("_GeoDissolveShapeType", 1), ("_GeoDissolveUV", 4)), "_MainTex").Supported);
            Modeled(Poiyomi(entry, ("_GeoDissolveShapeType", 0), ("_GeoDissolveUV", 4)), "_MainTex");
            var still = Modeled(Poiyomi(entry, ("_GeoDissolveShapeType", 1), ("_GeoDissolveUV", 0)), "_MainTex");
            if (!keepsUv0) CollectionAssert.Contains(still.MaterialInputs, "_GeoDissolveUV", "An animation of the coordinate would go unnoticed.");
        }

        [TestCase("9.3/Pro/Poiyomi Pro Fur")]
        [TestCase("9.3/Pro/Poiyomi Pro World Fur")]
        public void PoiyomiProFurReadsItsMaskAtTheSelectedUv(string entry)
        {
            var material = Poiyomi(entry, ("_FurMaskUV", 1));
            material.SetTextureScale("_FurMask", new Vector2(2, 3));
            HasPath(Modeled(material, "_FurMask"), 1, new Vector2(2, 3), Vector2.zero);
            material.SetVector("_FurMaskPan", new Vector4(1, 0, 0, 0));
            Refused(material, "_FurMask");
        }

        [TestCase("9.3")]
        [TestCase("10.0")]
        [TestCase("11.0")]
        public void PoiyomiProFurReadsItsMaskThroughTheMainSampler(string version)
        {
            var material = Poiyomi(version + "/Pro/Poiyomi Pro Fur");
            var mask = Image();
            TextureWrapMode First() => Modeled(material, "_FurMask").Paths[0].WrapU(mask);
            material.SetTexture("_MainTex", Image(TextureWrapMode.Clamp));
            Assert.AreEqual(TextureWrapMode.Clamp, First());
            material.SetTexture("_MainTex", Image());
            Assert.AreEqual(TextureWrapMode.Repeat, First());
        }

        [TestCase("9.3/Toon/Poiyomi Toon Lil Fur")]
        [TestCase("9.3/Toon/Poiyomi Toon Lil Fur Two Pass")]
        public void PoiyomiLilFurStrandsReadUv0(string entry)
        {
            var material = Poiyomi(entry, ("_MainTexUV", 1));
            material.SetTextureScale("_MainTex", new Vector2(2, 2));
            material.SetTextureScale("_FurNoiseMask", new Vector2(8, 8));
            var main = Modeled(material, "_MainTex");
            HasPath(main, 1, new Vector2(2, 2), Vector2.zero);
            HasPath(main, 0, new Vector2(2, 2), Vector2.zero);
            HasPath(Modeled(material, "_FurNoiseMask"), 0, new Vector2(8, 8), Vector2.zero);
        }

        [Test]
        public void PoiyomiOcclusionFadesByMainAlpha()
        {
            const string entry = "10.0/Pro/Poiyomi Pro";
            Assert.AreEqual(TextureChannels.All, Modeled(Poiyomi(entry, ("_SSAOEnabled", 1), ("_SSAOAlphaFade", 1)), "_MainTex").Channels);
            Assert.AreEqual(TextureChannels.RGB, Modeled(Poiyomi(entry, ("_SSAOEnabled", 1), ("_SSAOAlphaFade", 0)), "_MainTex").Channels);
            Assert.AreEqual(TextureChannels.RGB, Modeled(Poiyomi(entry), "_MainTex").Channels);
        }

        // A clip made for the locked material animates _MainTex_<name>_ST, which no scan can tie to _MainTex.
        [Test]
        public void ARenamedPoiyomiPropertyHidesItsAnimation()
        {
            var material = Poiyomi("10.0/Toon/Poiyomi Toon");
            Assert.IsNotNull(Modeled(material, "_MainTex").MaterialInputs);
            material.SetOverrideTag("_MainTexAnimated", "2");
            Assert.IsNull(Modeled(material, "_MainTex").MaterialInputs);
            Assert.IsNotNull(Modeled(material, "_BumpMap").MaterialInputs, "Only lookups that read the renamed property are affected.");
        }

        // Arclight leaves excluded objects as they are, so locking their materials would change nothing.
        [TestCase(false)]
        [TestCase(true)]
        public void TheTipToLockPoiyomiLeavesOutExcludedObjects(bool excluded)
        {
            var avatar = NewAvatar();
            var coat = avatar.Skinned("Coat", avatar.Panel("Coat", new Vector3(0, 1, 0)), avatar.Hips, avatar.Asset(new Material(Poiyomi("10.0/Toon/Poiyomi Toon")), "Coat"));
            if (excluded) avatar.Settings.exclude.Add(coat.transform);
            Assert.AreEqual(!excluded, Build(avatar).Report.IndexOf("lock 1 Poiyomi material in", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private Material LockedPoiyomi(string entry, string savedName = null)
        {
            var material = Poiyomi(entry);
            var original = material.shader;
            string label = original.GetPropertyDescription(original.FindPropertyIndex("shader_master_label"));
            material.SetTexture("_MainTex", Image());
            material.shader = Stub("Hidden/Locked/.poiyomi/Poiyomi Toon/abc", "[HideInInspector] shader_master_label (\"" + label + "\", Float) = 0\n" + Textures("_MainTex"));
            material.SetOverrideTag("OriginalShader", savedName ?? original.name);
            material.SetOverrideTag("OriginalShaderGUID", AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(original)));
            return material;
        }

        [Test]
        public void ALockedPoiyomiMaterialWithARenamedControlIsRefused()
        {
            var material = LockedPoiyomi("10.0/Toon/Poiyomi Toon");
            Modeled(material, "_MainTex");
            material.SetOverrideTag("_AlphaForceOpaqueAnimated", "2");
            Refused(material, "_MainTex");
            Modeled(material, "_BumpMap");
        }

        [Test]
        public void ALockedPoiyomiMaterialIsKnownAfterItsShaderMoved()
        {
            Modeled(LockedPoiyomi("10.0/Toon/Poiyomi Toon", ".poiyomi/Poiyomi Toon"), "_MainTex");
            Refused(LockedPoiyomi("10.0/Toon/Poiyomi Toon", ".poiyomi/Poiyomi Pro"), "_MainTex");
        }

        [TestCase("9.3", true)]
        [TestCase("10.0", false)]
        [TestCase("11.0", false)]
        public void PoiyomiGlitterMapsAreCroppedOnlyWhereTheMipFollows(string version, bool cropped)
        {
            ShaderAdapterRegistry.CropBasisTargetOverride = true;
            string entry = version + "/Toon/Poiyomi Toon";
            Assert.AreEqual(cropped ? "_GlitterColorMap" : null, Modeled(Poiyomi(entry, ("_GlitterEnable", 1)), "_GlitterColorMap").Paths[0].Basis);
            Assert.AreEqual("_GlitterColorMap", Modeled(Poiyomi(entry, ("_GlitterEnable", 0)), "_GlitterColorMap").Paths[0].Basis);
        }

        // ---- Slots left by another shader ----

        private Material Converted(Shader shader)
        {
            var material = Made(new Material(Shader.Find("Standard")));
            foreach (string slot in new[] { "_MainTex", "_OcclusionMap", "_DetailAlbedoMap", "_ParallaxMap" }) material.SetTexture(slot, Image());
            material.mainTextureScale = new Vector2(2, 2);
            material.shader = shader;
            return material;
        }

        [Test]
        public void SlotsLeftFromStandardDoNotBlockTheMaterial([Values("lilToon", "Poiyomi")] string family)
        {
            ShaderAdapterRegistry.CropBasisTargetOverride = true;
            var shader = family == "lilToon" ? Shader.Find("lilToon") : AssetDatabase.LoadAssetAtPath<Shader>(PoiyomiFile("10.0/Toon/Poiyomi Toon"));
            Assume.That((bool)shader, "Needs " + family + ".");
            var material = Converted(shader);
            Assert.IsTrue(Read(material, "_DetailAlbedoMap").NotSampled, Read(material, "_DetailAlbedoMap").Reason);
            // VRChat's Standard fallback does read this one, with the main texture's tiling.
            var occlusion = Modeled(material, "_OcclusionMap");
            Assert.AreEqual(TextureChannels.G, occlusion.Channels);
            HasPath(occlusion, 0, new Vector2(2, 2), Vector2.zero);
            Assert.AreEqual("_MainTex", occlusion.Paths[0].Basis);
        }

        // These call every slot they lack unread. The fallback reads it all the same, with the keyword it needs.
        [TestCase("Sunao Shader/Cutout")]
        [TestCase("orels1/Toon/v2/Main")]
        [TestCase("Mochie/Standard")]
        [TestCase("Mochie/Uber")]
        [TestCase("Toon/Toon")]
        [TestCase("UnlitWF/WF_UnToon_Opaque")]
        [TestCase("Silent/Filamented")]
        [TestCase("Poiyomi")]
        [TestCase("VRChat/Mobile/Toon Lit")]
        [TestCase("NonToon")]
        public void ASlotOnlyTheStandardFallbackReadsCounts(string name)
        {
            var shader = name.StartsWith("VRChat") ? Shader.Find(name) : name == "NonToon" ? NonToon() : name == "Poiyomi" ? AssetDatabase.LoadAssetAtPath<Shader>(PoiyomiFile("10.0/Toon/Poiyomi Toon"))
                : Stub(name, Textures("_MainTex") + "\n" + Floats("_VersionH", "_VersionM", "_MainTexUVSet"));
            Assume.That((bool)shader, "Needs " + name + ".");
            var material = Made(new Material(Shader.Find("Standard")));
            foreach (string slot in new[] { "_MainTex", "_OcclusionMap", "_MetallicGlossMap" }) material.SetTexture(slot, Image());
            material.mainTextureScale = new Vector2(2, 2);
            material.shader = shader;
            material.shaderKeywords = new string[0]; // Unity can turn on Standard's by itself.
            if (name.StartsWith("Sunao")) With(material, ("_VersionH", 1), ("_VersionM", 6));
            var occlusion = Modeled(material, "_OcclusionMap");
            Assert.AreEqual(TextureChannels.G, occlusion.Channels);
            HasPath(occlusion, 0, new Vector2(2, 2), Vector2.zero);
            if (material.HasProperty("_MetallicGlossMap")) return;
            Assert.IsTrue(Read(material, "_MetallicGlossMap").NotSampled, "Standard reads it only with its keyword on.");
            material.shaderKeywords = material.shaderKeywords.Append("_METALLICGLOSSMAP").ToArray();
            HasPath(Modeled(material, "_MetallicGlossMap"), 0, new Vector2(2, 2), Vector2.zero);
            material.SetOverrideTag("VRCFallback", "Hidden");
            Assert.IsTrue(Read(material, "_MetallicGlossMap").NotSampled, "Nobody is shown a fallback.");
        }

        private static Shader NonToon() => AssetDatabase.FindAssets("t:Shader", new[] { "Packages/jp.lilxyzw.nontoon" }).Select(g => AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(g)))
            .FirstOrDefault(s => s && ShaderAdapterRegistry.Recognizes(new Material(s)));

        [Test]
        public void ASlotTheToonStandardFallbackReadsStaysRefused()
        {
            var shader = Shader.Find("lilToon");
            Assume.That((bool)shader, "Needs lilToon.");
            var material = Converted(shader);
            material.SetOverrideTag("VRCFallback", "toonstandard");
            Refused(material, "_DetailAlbedoMap");
        }

        // The Multi outline entry has its own _DETAIL_MULX2 keyword (outline tone correction), so it ships with the material.
        [Test]
        public void ADetailSlotIsRefusedWhileTheFallbacksDetailKeywordIsOn()
        {
            var shader = Shader.Find("Hidden/lilToonMultiOutline");
            Assume.That((bool)shader, "Needs lilToon.");
            var material = Converted(shader);
            var details = new[] { "_DetailMask", "_DetailAlbedoMap", "_DetailNormalMap" };
            foreach (string detail in details) Assert.IsTrue(Read(material, detail).NotSampled, Read(material, detail).Reason);
            material.EnableKeyword("_DETAIL_MULX2");
            foreach (string detail in details) Refused(material, detail);
            Assert.IsTrue(Read(material, "_SpecGlossMap").NotSampled, "Only the detail maps need that keyword.");
        }

        // A keyword the new shader does not declare stays saved on the material, and ships when no pass clears it (Optimize Meshes off).
        [TestCase("lilToon", "_DETAIL_MULX2", "_DetailMask", "_DetailAlbedoMap", "_DetailNormalMap")]
        [TestCase("Poiyomi", "_DETAIL_MULX2", "_DetailAlbedoMap")]
        [TestCase("Poiyomi", "_PARALLAXMAP", "_ParallaxMap")]
        public void ASlotIsRefusedWhileALeftoverKeywordLetsTheFallbackReadIt(string family, string keyword, params string[] slots)
        {
            var shader = family == "lilToon" ? Shader.Find("lilToon") : AssetDatabase.LoadAssetAtPath<Shader>(PoiyomiFile("10.0/Toon/Poiyomi Toon"));
            Assume.That((bool)shader, "Needs " + family + ".");
            var material = Converted(shader);
            foreach (string slot in slots) Assert.IsTrue(Read(material, slot).NotSampled, Read(material, slot).Reason);
            material.shaderKeywords = material.shaderKeywords.Append(keyword).ToArray();
            Assert.IsFalse(material.IsKeywordEnabled(keyword), shader.name + " declares " + keyword + ", so this proves nothing.");
            foreach (string slot in slots) Refused(material, slot);
            Assert.IsTrue(Read(material, "_SpecGlossMap").NotSampled, "Only those slots need that keyword.");
        }

        // ---- Poiyomi Toon 8.1 ----

        private Material Toon81(string release = "8.1.167", string name = ".poiyomi/Poiyomi 8.1/Poiyomi Toon", string label = null) => StubMaterial(name,
            "shader_master_label(\"<color=#E75898ff>" + (label ?? "Poiyomi " + release) + "</color>\", Float) = 0\n" + Textures("_MainTex", "_RedTexture", "_MirrorTexture", "_OutlineMask", "_ClippingMask", "_Matcap") + "\n" +
            Floats("_MainTexUV", "_RedTextureUV", "_MirrorTextureUV", "_OutlineMaskUV", "_ClippingMaskUV", "_PoiParallax", "_ParallaxUV", "_HeightStrength", "_VideoEffectsEnable"));

        // Each release was read by itself; Pro was never public. What nobody read keeps its textures.
        [TestCase("Poiyomi 8.1.167", ".poiyomi/Poiyomi 8.1/Poiyomi Toon", true)]
        [TestCase("Poiyomi 8.1.156", ".poiyomi/Poiyomi 8.1/Poiyomi Toon Outline Early", true)]
        [TestCase("Poiyomi 8.1.167", ".poiyomi/Old Versions/8.1/Poiyomi Grab Pass", true)]
        [TestCase("Poiyomi 8.1.162", ".poiyomi/Poiyomi 8.1/Poiyomi Toon World", true)]
        [TestCase("Poiyomi 8.1.165", ".poiyomi/Poiyomi 8.1/Poiyomi Toon Grab Pass", true)]
        [TestCase("Poiyomi 8.1.164", ".poiyomi/Poiyomi 8.1/Poiyomi Toon", false)]
        [TestCase("Poiyomi 8.1.168", ".poiyomi/Poiyomi 8.1/Poiyomi Toon", false)]
        [TestCase("Poiyomi 8.0.426", ".poiyomi/Poiyomi 8.0/Poiyomi Toon", false)]
        [TestCase("Poiyomi 8.1.167", ".poiyomi/Poiyomi 8.1/Poiyomi Pro", false)]
        [TestCase("Poiyomi 8.1.167", ".poiyomi/Poiyomi 8.1/Poiyomi Toon Custom", false)]
        public void OnlyPoiyomi81ReleasesSomeoneReadAreTrusted(string label, string name, bool trusted) =>
            Assert.AreEqual(trusted, Read(Toon81(name: name, label: label), "_MainTex").Supported);

        [Test]
        public void Poiyomi81IsReadByItsOwnRules()
        {
            ShaderAdapterRegistry.CropBasisTargetOverride = true;
            var material = Toon81();
            var mask = Image(TextureWrapMode.Clamp);
            material.SetTexture("_MainTex", Image(TextureWrapMode.Mirror));
            material.SetTexture("_OutlineMask", mask);
            material.SetTextureScale("_RedTexture", new Vector2(2, 2));
            HasPath(Modeled(material, "_RedTexture"), 0, new Vector2(2, 2), Vector2.zero); // 9.x adds the colour layer's tiling.
            Assert.AreEqual(TextureWrapMode.Mirror, Modeled(material, "_RedTexture").Paths.Single().WrapU(mask));
            Assert.AreEqual(TextureWrapMode.Clamp, Modeled(material, "_OutlineMask").Paths.Single().WrapU(mask), "It has a sampler of its own.");
            Assert.AreEqual(TextureChannels.R, Modeled(material, "_ClippingMask").Channels);
            Assert.AreEqual("_MainTex", Modeled(material, "_MainTex").Paths.Single().Basis);
            With(material, ("_VideoEffectsEnable", 1));
            Assert.IsNull(Modeled(material, "_MainTex").Paths.Single().Basis);
            Refused(material, "_Matcap");
        }

        [TestCase("8.1.161", 1)]
        [TestCase("8.1.162", 3)]
        public void Poiyomi81ReadsTheMirrorTilingFromRelease162(string release, float scale)
        {
            var material = Toon81(release);
            material.SetTextureScale("_MirrorTexture", new Vector2(3, 3));
            HasPath(Modeled(material, "_MirrorTexture"), 0, new Vector2(scale, scale), Vector2.zero);
        }

        [TestCase("8.1.156", false)]
        [TestCase("8.1.160", true)]
        public void LockingIsAdvisedWhereTheLockedMaterialCanBeRead(string release, bool advised) => Assert.AreEqual(advised, PoiyomiAdapter.ReadsLocked(Toon81(release).shader));

        // 8.1 puts the height map's coordinate in the channel's place, however weak the effect.
        [Test]
        public void Poiyomi81ParallaxCountsAtZeroStrength()
        {
            var material = With(Toon81(), ("_PoiParallax", 1), ("_RedTextureUV", 1));
            Refused(material, "_MainTex");
            Modeled(material, "_RedTexture");
        }

        // Its locker saves only the original shader's name, so the name and the release must both lead to what was locked.
        [TestCase("8.1.167", "", true)]
        [TestCase("8.1.166", "", false)]
        [TestCase("8.1.167", null, false)]
        public void ALockedPoiyomi81MaterialNeedsTheReleaseItWasLockedWith(string installed, string keywords, bool trusted)
        {
            string name = ".poiyomi/Poiyomi 8.1/Poiyomi Toon";
            Assume.That(Shader.Find(name), Is.Null, "Needs a project without Poiyomi 8.1.");
            Assert.AreEqual(installed, PoiyomiAdapter.Version(Toon81(installed).shader));
            var locked = Toon81(name: "Hidden/Locked/" + name + "/" + new string('0', 32));
            locked.SetOverrideTag("OriginalShader", name);
            if (keywords != null) locked.SetOverrideTag("OriginalKeywords", "POI_NONE");
            var read = Read(locked, "_MainTex");
            Assert.AreEqual(trusted, read.Supported, read.Reason);
            if (!trusted) return;
            Assert.AreEqual("poiyomi-8.1-static-v1/8.1.167/locked", read.AdapterId);
            Assert.IsNull(read.Paths.Single().Basis, "The lock can bake the tiling into the code.");
        }

        // ---- lilToon ----

        // 1.x releases are named one by one, because each was compared with 2.x. An unread version keeps its textures.
        [TestCase("1.8.0", true)]
        [TestCase("1.8.5", true)]
        [TestCase("1.9.0", true)]
        [TestCase("1.10.3", true)]
        [TestCase("2.0.0", true)]
        [TestCase("2.4.1", true)]
        [TestCase("1.7.3", false)]
        [TestCase("1.8.6", false)]
        [TestCase("1.9.1", false)]
        [TestCase("1.10.4", false)]
        [TestCase("1.10.3-beta.1", false)]
        [TestCase("1.10.3+changed", false)]
        [TestCase("1.10.3\n", false)]
        [TestCase("3.0.0", false)]
        [TestCase(null, false)]
        public void OnlyLilToonVersionsSomeoneReadAreTrusted(string version, bool trusted) =>
            Assert.AreEqual(trusted, LilToonSourceGuard.IsCompatibleVersion(version));

        // Cached results are found by this name, so support for another version must not change it.
        [Test]
        public void TheLilToonCacheNameStays()
        {
            LilToonSourceGuard.BeginScan();
            StringAssert.StartsWith("liltoon-2.x-static-v9/", Modeled(LilToon("lts", 0), "_MainTex").AdapterId);
        }

        // lilSSAO builds its containers from the installed lilToon's templates, and only those of 2.x were read.
        [TestCase(false)]
        [TestCase(true)]
        public void LilSsaoIsNotTrustedOnLilToon1x(bool older)
        {
            Assume.That(LilToonSourceGuard.Validate(), Is.Null, "Needs lilToon.");
            string path = Folder + "/lts.lilcontainer";
            File.WriteAllText(path, "Shader \"Hidden/lilToon/lilSSAO/" + Folder.Substring(7) + "\"\n{\nProperties\n{\n" + Textures("_MainTex", "_RimShadeMask") + "\n" + Vectors("_MainTex_ScrollRotate") + "\n" +
                Floats("_lilToonVersion", "_UseMain2ndTex", "_Main2ndTex_UVMode", "_EmissionMap_UVMode", "_ShiftBackfaceUV") + "\n}\nSubShader { Pass { } }\n}\n");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            Assert.IsTrue((bool)shader, "The container was not imported.");
            var installed = typeof(LilToonSourceGuard).GetProperty("Installed1x", BindingFlags.Static | BindingFlags.NonPublic);
            object old = installed.GetValue(null);
            restore.Add(() => installed.SetValue(null, old));
            installed.SetValue(null, older);
            var material = Made(new Material(shader));
            material.SetTexture("_MainTex", Image());
            var read = Read(material, "_MainTex");
            Assert.AreEqual(!older, read.Supported, read.Reason);
        }

        // The same files count the same wherever they lie, so caches from one install are found again after a move to the other.
        [Test]
        public void ALilToonUnderAssetsCountsLikeThePackage()
        {
            LilToonSourceGuard.BeginScan();
            Assume.That(LilToonSourceGuard.Validate(), Is.Null, "Needs lilToon.");
            string from = Path.GetFullPath(FileUtil.GetPhysicalPath(LilToonSourceGuard.Root)), to = Path.GetFullPath(Folder + "/Copy~"); // Unity does not import a folder with this ending.
            foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                string copy = to + file.Substring(from.Length);
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.Copy(file, copy);
            }
            Assert.IsNull(LilToonSourceGuard.ValidatePackage(Folder + "/Copy~", out string fingerprint, out _));
            Assert.AreEqual(LilToonSourceGuard.SourceFingerprint, fingerprint);
        }

        // The folder is found by its GUID, which this test gives to a folder of its own with one of lilToon's entries in it.
        [TestCase("2.4.1", true, true)]
        [TestCase("2.0.0", true, false)]
        [TestCase("1.7.3", false, false)]
        [TestCase(null, false, false)]
        public void ALilToonUnderAssetsIsTrustedByItsVersion(string version, bool modeled, bool audited)
        {
            string folder = LilToonSourceGuard.ShaderFolder;
            restore.Add(() => { LilToonSourceGuard.ShaderFolder = folder; LilToonSourceGuard.BeginScan(); });
            AssetDatabase.CreateFolder(Folder, "First");
            AssetDatabase.CreateFolder(Folder + "/First", "Shader");
            File.WriteAllText(Folder + "/First/Shader/lts.shader", "Shader \"Hidden/ArclightTest/lilToon" + Folder.Substring(7) + "\"\n{\nProperties\n{\n" + Textures("_MainTex") + "\n" + Vectors("_MainTex_ScrollRotate") + "\n}\nSubShader { Pass { } }\n}\n");
            if (version != null) File.WriteAllText(Folder + "/First/package.json", "{ \"name\": \"jp.lilxyzw.liltoon\", \"version\": \"" + version + "\" }");
            AssetDatabase.Refresh();
            LilToonSourceGuard.ShaderFolder = AssetDatabase.AssetPathToGUID(Folder + "/First/Shader");
            foreach (string place in new[] { "First", "Second" })
            {
                if (place == "Second") Assert.IsEmpty(AssetDatabase.MoveAsset(Folder + "/First", Folder + "/Second"));
                LilToonSourceGuard.BeginScan();
                Assert.AreEqual(Folder + "/" + place, LilToonSourceGuard.Root);
                Assert.AreEqual(version, LilToonSourceGuard.Version);
                var material = Made(new Material(AssetDatabase.LoadAssetAtPath<Shader>(Folder + "/" + place + "/Shader/lts.shader")));
                material.SetTexture("_MainTex", Image());
                var read = Read(material, "_MainTex");
                Assert.AreEqual(modeled, read.Supported, read.Reason);
                Assert.AreEqual(audited, VertexStreamStripper.IsAuditedLilToonShader(material.shader, out _));
                if (version == null) Assert.AreEqual("lilToon is in Assets without its package.json, so Arclight cannot tell its version. Install lilToon through the Creator Companion or ALCOM.", read.Reason);
            }
            Assert.IsTrue(AssetDatabase.DeleteAsset(Folder + "/Second"));
            LilToonSourceGuard.BeginScan();
            Assert.AreEqual("Packages/jp.lilxyzw.liltoon", LilToonSourceGuard.Root);
        }

        private Material LilToon(string file, float alphaMode)
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(LilToonSourceGuard.Root + "/Shader/" + file + ".shader");
            Assume.That((bool)shader, "Needs lilToon.");
            var material = Made(new Material(shader));
            foreach (string slot in new[] { "_MainTex", "_OutlineTex", "_Main2ndBlendMask", "_Main3rdBlendMask" }) material.SetTexture(slot, Image());
            material.SetTextureScale("_OutlineTex", new Vector2(2, 2));
            return With(material, ("_Main2ndTexAlphaMode", alphaMode), ("_Main3rdTexAlphaMode", alphaMode));
        }

        [TestCase("lts_cutout_o", 2, true)]
        [TestCase("lts_trans_o", 1, true)]
        [TestCase("lts_cutout_o", 0, false)]
        [TestCase("lts_o", 2, false)]
        [TestCase("lts_cutout", 2, false)]
        public void LilToonLayerMasksAreReadAtTheOutlineUv(string file, int alphaMode, bool read)
        {
            var material = LilToon(file, alphaMode);
            foreach (string mask in new[] { "_Main2ndBlendMask", "_Main3rdBlendMask" })
            {
                var paths = Modeled(material, mask);
                HasPath(paths, 0, Vector2.one, Vector2.zero);
                Assert.AreEqual(read, Reads(paths, 0, new Vector2(2, 2), Vector2.zero), mask + ": " + Paths(paths));
            }
        }

        // The crop rewrites the tiling of every slot a path names: the outline's must be named while nothing else names it.
        [Test]
        public void LilToonLayerMasksNameTheOutlineTiling()
        {
            var material = LilToon("lts_cutout_o", 2);
            material.SetTextureScale("_OutlineTex", Vector2.one);
            Assert.IsFalse(Modeled(material, "_Main2ndBlendMask").Paths.Any(p => p.Basis == "_OutlineTex"), "The outline texture's own path names it.");
            material.SetTexture("_OutlineTex", null);
            Assert.IsTrue(Modeled(material, "_Main2ndBlendMask").Paths.Any(p => p.Basis == "_OutlineTex"));
        }

        [Test]
        public void TheSpsBakeDoesNotBlockALilToonCrop()
        {
            var material = StubMaterial("Hidden/SPSPatched/Copy", Textures("_MainTex", "_RimShadeMask", "_SPS_Bake") + "\n" + Vectors("_MainTex_ScrollRotate") + "\n" +
                Floats("_lilToonVersion", "_UseMain2ndTex", "_Main2ndTex_UVMode", "_EmissionMap_UVMode", "_ShiftBackfaceUV"));
            var bake = Read(material, "_SPS_Bake");
            Assert.IsFalse(bake.Supported);
            Assert.IsTrue(bake.ReadsNoOtherTransform);
        }

        // Every lilToon shader that can sit on a plug, as VRCFury copies it, and with one property of its own added.
        [Test]
        public void OnlyACustomLilToonShaderIsRefusedOnceSpsPatchedIt()
        {
            Assume.That(AssetDatabase.IsValidFolder(LilToonSourceGuard.Root), "Needs lilToon.");
            int read = 0;
            foreach (string entry in LilToonAdapter.Variants)
            {
                var lines = File.ReadLines(LilToonSourceGuard.Root + "/Shader/" + entry).SkipWhile(l => l.Trim() != "Properties").TakeWhile(l => !l.Trim().StartsWith("SubShader") && !l.Trim().StartsWith("HLSLINCLUDE")).ToList();
                int open = lines.FindIndex(l => l.Trim() == "{"), close = lines.FindLastIndex(l => l.Trim() == "}");
                string own = string.Join("\n", lines.GetRange(open + 1, close - open - 1)) + "\n" + Textures("_SPS_Bake", "_SSAOMask");
                var copy = StubMaterial("Hidden/SPSPatched/Copy" + made.Count, own);
                if (!SpsLilToonAdapter.HasLilToonInventory(copy)) continue; // Lite and the fake shadow never counted as lilToon here.
                copy.SetTexture("_MainTex", Image());
                Modeled(copy, "_MainTex");
                read++;
                if (entry != "lts.shader") continue;
                var custom = StubMaterial("Hidden/SPSPatched/Custom", own + "\n" + Floats("_AtlasRows"));
                custom.SetTexture("_MainTex", Image());
                Refused(custom, "_MainTex");
            }
            Assert.AreEqual(39, read);
        }

        // ---- VRChat's mobile shaders ----

        // The panel stays clear of the sheet's border, where a repeating texture's padding carries on at the far side and nothing can go.
        [Test]
        public void AMatcapLitMaterialIsCroppedAndLooksTheSame()
        {
            var avatar = NewAvatar();
            var sheet = avatar.Sheet("Sheet", 512, .2f);
            var material = avatar.Material("Skin", sheet, shader: "VRChat/Mobile/MatCap Lit");
            material.SetTexture("_MatCap", avatar.Picture("Matcap", 64));
            EditorUtility.SetDirty(material);
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(.1f, .1f, .1f, .1f)), avatar.Root.transform, material);
            var built = Same(avatar);
            var shipped = built.Materials.Single();
            Assert.Less(shipped.mainTexture.width, sheet.width, "The main texture was not cropped.\n" + built.Report);
            Assert.AreEqual(64, shipped.GetTexture("_MatCap").width);
        }

        // ---- Families that are not installed ----

        private Material Sunao(params string[] textures) => With(StubMaterial("Sunao Shader/Cutout", Textures(textures.Append("_MainTex").ToArray()) + "\n" +
            Floats("_VersionH", "_VersionM", "_DecalEnable")), ("_VersionH", 1), ("_VersionM", 6));

        [Test]
        public void SunaoShadowsReadTheAlphaMaskThroughItsOwnSampler()
        {
            ShaderAdapterRegistry.CropBasisTargetOverride = true;
            var material = Sunao("_AlphaMask");
            material.SetTexture("_MainTex", Image());
            var mask = Image(TextureWrapMode.Clamp);
            material.SetTexture("_AlphaMask", mask);
            var read = Modeled(material, "_AlphaMask");
            CollectionAssert.AreEquivalent(new[] { TextureWrapMode.Repeat, TextureWrapMode.Clamp }, read.Paths.Select(p => p.WrapU(mask)));
            Assert.IsTrue(read.Paths.All(p => p.Basis == "_MainTex"));
            material.SetTexture("_AlphaMask", Image());
            Assert.AreEqual(1, Modeled(material, "_AlphaMask").Paths.Count, "The same wrap mode adds nothing.");
        }

        [Test]
        public void ASunaoMatcapDoesNotBlockTheCrop() => Assert.IsTrue(Read(Sunao("_MatCap"), "_MatCap").ReadsNoOtherTransform);

        private Material Orl(string name, params string[] textures)
        {
            Pretend(typeof(OrelsToonAdapter), "generatorRead", "generatorVersion", "7.3.0");
            ShaderAdapterRegistry.CropBasisTargetOverride = true;
            var material = StubMaterial("orels1/Toon/" + name, Textures(textures.Append("_MainTex").ToArray()) + "\n" + Floats("_MainTexUVSet", "_OcclusionTiling", "_OcclusionChannel", "_EmissionMapChannel"));
            return With(material, ("_OcclusionTiling", 1));
        }

        [TestCase("Cutout")]
        [TestCase("LTCGI Cutout")]
        [TestCase("v2/Cutout")]
        [TestCase("v2/Cutout LTCGI")]
        public void OrlCutoutShadowsReadTheAlbedoAtRawUv0(string name)
        {
            var material = Orl(name);
            Assert.AreEqual(1, Modeled(material, "_MainTex").Paths.Count, "The same lookup twice adds nothing.");
            Assert.IsNull(Modeled(material, "_MainTex").Paths[0].Basis);
            material.mainTextureScale = new Vector2(.5f, .5f);
            HasPath(Modeled(material, "_MainTex"), 0, new Vector2(.5f, .5f), Vector2.zero);
            HasPath(Modeled(material, "_MainTex"), 0, Vector2.one, Vector2.zero);
        }

        [TestCase("Main")]
        [TestCase("v2/Main")]
        public void OrlKeepsWhatTheStandardFallbackReads(string name)
        {
            var material = Orl(name, "_OcclusionMap", "_EmissionMap");
            Assert.AreEqual("_MainTex", Modeled(material, "_MainTex").Paths[0].Basis);
            Assert.AreEqual(TextureChannels.R | TextureChannels.G, Modeled(material, "_OcclusionMap").Channels);
            With(material, ("_EmissionMapChannel", 1));
            Assert.AreEqual(TextureChannels.RGB, Modeled(material, "_EmissionMap").Channels);
        }

        [TestCase("Main")]
        [TestCase("v2/Main")]
        public void OrlOcclusionKeepsTheAreaTheStandardFallbackReads(string name)
        {
            var material = Orl(name, "_OcclusionMap");
            material.mainTextureScale = new Vector2(2, 2);
            material.SetTexture("_MainTex", Image());
            material.SetTexture("_OcclusionMap", Image());
            Assert.AreEqual(1, Modeled(material, "_OcclusionMap").Paths.Count, "The same lookup twice adds nothing.");
            With(material, ("_OcclusionTiling", 4));
            HasPath(Modeled(material, "_OcclusionMap"), 0, new Vector2(8, 8), Vector2.zero);
            HasPath(Modeled(material, "_OcclusionMap"), 0, new Vector2(2, 2), Vector2.zero);
            With(material, ("_OcclusionTiling", 1), ("_MainTexUVSet", 1));
            HasPath(Modeled(material, "_OcclusionMap"), 0, new Vector2(2, 2), Vector2.zero);
            Assert.IsTrue(Modeled(material, "_OcclusionMap").Paths.All(p => p.Basis == "_MainTex"), "Both lookups follow a crop of the albedo.");
            With(material, ("_MainTexUVSet", 0));
            var clamped = Image(TextureWrapMode.Clamp);
            material.SetTexture("_OcclusionMap", clamped);
            Assert.IsTrue(Modeled(material, "_OcclusionMap").Paths.Any(p => p.WrapU(clamped) == TextureWrapMode.Clamp), "The fallback uses the map's own sampler.");
        }

        [TestCase("Main", "_MainTex")]
        [TestCase("Main", "_EmissionMap")]
        [TestCase("Cutout", "_MainTex")]
        [TestCase("v2/Main", "_MainTex")]
        [TestCase("v2/Main", "_EmissionMap")]
        public void OrlKeepsTheAreaTheStandardFallbackReads(string name, string property)
        {
            var material = Orl(name, "_EmissionMap");
            material.mainTextureScale = new Vector2(2, 2);
            material.SetTexture("_MainTex", Image());
            material.SetTexture("_EmissionMap", Image());
            int paths = Modeled(material, property).Paths.Count;
            Assert.AreEqual(name == "Cutout" ? 2 : 1, paths, "The same lookup twice adds nothing.");
            With(material, ("_MainTexUVSet", 1));
            var read = Modeled(material, property);
            Assert.AreEqual(paths + 1, read.Paths.Count);
            HasPath(read, 1, new Vector2(2, 2), Vector2.zero);
            HasPath(read, 0, new Vector2(2, 2), Vector2.zero);
            if (name != "Cutout") Assert.IsTrue(read.Paths.All(p => p.Basis == "_MainTex"), "Both lookups follow a crop of the albedo.");
        }

        [Test]
        public void TheFallbackReadsOrlEmissionThroughItsOwnSampler()
        {
            var material = Orl("v2/Main", "_EmissionMap");
            var clamped = Image(TextureWrapMode.Clamp);
            material.SetTexture("_MainTex", Image());
            material.SetTexture("_EmissionMap", clamped);
            CollectionAssert.AreEquivalent(new[] { TextureWrapMode.Repeat, TextureWrapMode.Clamp }, Modeled(material, "_EmissionMap").Paths.Select(p => p.WrapU(clamped)));
        }

        [Test]
        public void OrlDecalsDoNotBlockTheCrop()
        {
            var material = Orl("v2/Main", "_Decal0Map", "_Decal3Map");
            foreach (string decal in new[] { "_Decal0Map", "_Decal3Map" })
            {
                Refused(material, decal);
                Assert.IsTrue(Read(material, decal).ReadsNoOtherTransform);
            }
        }

        private Material UnlitWF(string entry, string version)
        {
            var material = StubMaterial("UnlitWF/" + entry, "_CurrentVersion(\"" + version + "\", Float) = 0\n" + Textures("_MainTex", "_AL_MaskTex"));
            material.mainTextureScale = new Vector2(2, 2);
            material.mainTextureOffset = new Vector2(.5f, 0);
            return material;
        }

        [TestCase("WF_UnToon_TransCutout", true)]
        [TestCase("WF_UnToon_Transparent", true)]
        [TestCase("WF_UnToon_Opaque", false)]
        public void UnlitWFShadowsApplyTheMainTilingTwice(string entry, bool twice)
        {
            var material = UnlitWF(entry, "2026/11/01 (2.15.0)");
            foreach (string property in new[] { "_MainTex", "_AL_MaskTex" })
                Assert.AreEqual(twice, Reads(Modeled(material, property), 0, new Vector2(4, 4), new Vector2(1.5f, 0)), property + ": " + Paths(Modeled(material, property)));
            material.mainTextureScale = Vector2.one; material.mainTextureOffset = Vector2.zero;
            Assert.AreEqual(2, Modeled(material, "_MainTex").Paths.Count, "An identity applied twice adds nothing.");
        }

        [TestCase("2.13.0", false)]
        [TestCase("2.14.0", true)]
        [TestCase("2.15.0", true)]
        public void UnlitWFIsModeledForTheComparedVersions(string version, bool modeled) =>
            Assert.AreEqual(modeled, Read(UnlitWF("WF_UnToon_Opaque", "2026/08/02 (" + version + ")"), "_MainTex").Supported);

        [Test]
        public void UnityToonReadsTheClippingMaskThroughItsOwnSampler()
        {
            Pretend(typeof(UnityToonAdapter), "versionRead", "version", "0.16.1-preview");
            var material = StubMaterial("Toon/Toon", Textures("_MainTex", "_ClippingMask", "_1st_ShadeMap"));
            material.SetTexture("_MainTex", Image());
            var clamped = Image(TextureWrapMode.Clamp);
            Assert.IsTrue(Modeled(material, "_ClippingMask").Paths.All(p => p.WrapU(clamped) == TextureWrapMode.Clamp));
            Assert.AreEqual(TextureWrapMode.Repeat, Modeled(material, "_1st_ShadeMap").Paths[0].WrapU(clamped));
        }

        private Material MochieUber(string label)
        {
            Pretend(typeof(MochieUberAdapter), "labelRead", "versionLabel", label);
            return StubMaterial("Mochie/Uber", Textures("_MainTex", "_EmissionMap2", "_MatcapNormal0", "_MatcapNormal1") + "\n" + Vectors("_MatcapNormal1Scroll"));
        }

        [Test]
        public void MochieScalesTheSecondEmissionOffset()
        {
            var material = MochieUber("v1.35.2");
            material.SetTextureScale("_EmissionMap2", new Vector2(2, 4));
            material.SetTextureOffset("_EmissionMap2", new Vector2(.25f, .125f));
            HasPath(Modeled(material, "_EmissionMap2"), 0, new Vector2(2, 4), new Vector2(.5f, .5f));
        }

        [TestCase("v1.35", true)]
        [TestCase("v1.35.2", false)]
        public void AnOldMochieReadsTheFirstMatcapNormalTwice(string label, bool twice)
        {
            var material = MochieUber(label);
            Assert.AreEqual(1, Modeled(material, "_MatcapNormal0").Paths.Count);
            material.SetTextureScale("_MatcapNormal1", new Vector2(3, 3));
            Assert.AreEqual(twice, Reads(Modeled(material, "_MatcapNormal0"), 0, new Vector2(3, 3), Vector2.zero));
            material.SetVector("_MatcapNormal1Scroll", new Vector4(1, 0, 0, 0));
            Assert.AreEqual(!twice, Read(material, "_MatcapNormal0").Supported);
        }

        [Test]
        public void MochiesDefaultTexturesDoNotBlockTheCrop()
        {
            Pretend(typeof(MochieStandardAdapter), "labelRead", "versionLabel", "v2.14.2");
            var slots = new[] { "_DefaultSampler", "_DefaultDetailSampler", "_DFG", "_WindNoiseTex", "_NoiseTexSSR", "_RainSheet", "_DropletMask" };
            var material = StubMaterial("Mochie/Standard", Textures(slots.Append("_RainMask").ToArray()));
            foreach (string slot in slots) Assert.IsTrue(Read(material, slot).ReadsNoOtherTransform, slot);
            Assert.IsFalse(Read(material, "_RainMask").ReadsNoOtherTransform);
        }

        // lilToon Multi turns this keyword on for its rim light and the other for its matcap. VRChat's Standard fallback reads smoothness from the
        // metallic map's alpha with the first, and from the main texture's with both.
        [TestCase("", TextureChannels.R)]
        [TestCase("_METALLICGLOSSMAP", TextureChannels.R | TextureChannels.A)]
        [TestCase("_METALLICGLOSSMAP _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", TextureChannels.R)]
        public void TheMetallicMapKeepsTheAlphaTheFallbackReads(string keywords, TextureChannels channels)
        {
            var shader = Shader.Find("_lil/lilToonMulti");
            Assume.That((bool)shader, "Needs lilToon.");
            var material = Made(new Material(shader));
            material.SetTexture("_MetallicGlossMap", Image());
            foreach (string keyword in keywords.Split(' ').Where(k => k.Length > 0)) material.EnableKeyword(keyword);
            Assert.AreEqual(channels, Read(material, "_MetallicGlossMap").Channels);
        }
    }
}
