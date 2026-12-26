using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Texture Size Cap, Shrink, Repack and Compact. Clearing is off, so what ships is their work.
    internal sealed class TextureSizeTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0);

        // These options redraw a texture: many pixels change, each by less than can be seen (the shade of Same). Where the option must keep its hands
        // off, the limit for a lossless build holds.
        private Built Same(TestAvatar avatar, bool redrawn) => Same(avatar, changedPixels: redrawn ? int.MaxValue : 184);

        private TestAvatar Avatar()
        {
            var avatar = NewAvatar();
            avatar.Settings.optimizeTextures = false;
            return avatar;
        }

        private static void Set(Material material, params (string Name, float Value)[] values)
        {
            foreach (var (name, value) in values)
            {
                if (!material.HasProperty(name)) throw new InvalidOperationException(material.shader.name + " has no " + name + ".");
                material.SetFloat(name, value);
            }
            EditorUtility.SetDirty(material);
        }

        private static MeshRenderer Patch(TestAvatar avatar, string name, Vector3 at, Material material, Rect? uv = null) =>
            avatar.Plain(name, avatar.Panel(name, at, uv: uv), avatar.Root.transform, material);

        private static Texture2D Shipped(Built built, string renderer, string property = "_MainTex", int slot = 0) =>
            (Texture2D)built.All<Renderer>().Single(r => r.name == renderer).sharedMaterials[slot].GetTexture(property);

        // --- Texture Size Cap ---

        // The second build finds the capped copy in the cache.
        [Test]
        public void ACappedTextureCountsAsSavedInEveryBuild()
        {
            var avatar = Avatar();
            Patch(avatar, "Patch", Left, avatar.Material("Skin", avatar.Picture("Skin", 512)));
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            var large = avatar.Picture("Large", 2048);
            Patch(avatar, "Other", Right, avatar.Material("Large", large));
            string Saved(Built built) => built.Report.Split('\n').Single(l => l.StartsWith("  Textures: ", StringComparison.Ordinal)).Trim();
            string first = Saved(Build(avatar)), second = Saved(Build(avatar));
            StringAssert.Contains("capped 1 texture", first);
            StringAssert.DoesNotContain("could not be estimated", second);
            Assert.AreEqual(first, second);
        }

        // The excluded coat keeps its materials, also those its toggle brings in, and with them the full-size texture.
        [TestCase(false, 1024)]
        [TestCase(true, 2048)]
        public void ATextureAClipBringsToAnExcludedObjectIsNotCapped(bool shared, int expected)
        {
            var avatar = Avatar();
            var texture = avatar.Picture("Cloth", 2048);
            Patch(avatar, "Shirt", Left, avatar.Material("Shirt", texture));
            Material plain = avatar.Material("Plain", null, Color.gray), dyed = avatar.Material("Dyed", shared ? texture : null, Color.red);
            var coat = Patch(avatar, "Coat", Right, plain);
            AnimationClip Paint(string name, Material material)
            {
                var clip = new AnimationClip();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(coat.transform), typeof(MeshRenderer), "m_Materials.Array.data[0]"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = material } });
                return avatar.Asset(clip, name);
            }
            avatar.Toggle("Dye", Paint("Dye off", plain), Paint("Dye on", dyed));
            avatar.Settings.exclude.Add(coat.transform);
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            Assert.AreEqual(expected, Shipped(Build(avatar), "Shirt").width);
        }

        // Another tool can assign the controller again. An Animator then writes back what a slot its clips swap held when it was bound.
        [Test]
        public void ASlotAClipSwapsKeepsTheCappedMaterialWhenItsAnimatorIsBoundAgain()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 64));
            var patch = Patch(avatar, "Patch", Left, skin);
            avatar.Toggle("Dye", avatar.Clip("Dye off"), BoneMergerTests.Swap(avatar, patch, "m_Materials.Array.data[0]", avatar.Material("Red", null, Color.red)));
            var animator = avatar.Root.GetComponent<Animator>();
            animator.runtimeAnimatorController = avatar.Fx;
            animator.Rebind();
            var capped = new Texture2D(32, 32);
            TextureSizeCapPass.Repoint(avatar.Root, new List<Renderer> { patch }, new Dictionary<Texture2D, Texture2D> { [(Texture2D)skin.mainTexture] = capped }, (from, to) => { });
            Assert.AreSame(capped, patch.sharedMaterial.mainTexture);
            animator.runtimeAnimatorController = null;
            animator.runtimeAnimatorController = avatar.Fx;
            Assert.AreSame(capped, patch.sharedMaterial.mainTexture);
            Object.DestroyImmediate(capped);
        }

        // --- Shrink Smooth Textures ---

        // No sharp detail, and compressed well enough that the half size shows it all.
        internal static Texture2D Smooth(TestAvatar avatar, string name, Action<TextureImporter> settings = null)
        {
            float Wave(int at, float phase) => .5f + .3f * Mathf.Sin(at * 6.2832f / 512 + phase);
            return avatar.Texture(name, 512, (x, y) => new Color(Wave(x, 0), Wave(y, 1.6f), .5f, Wave(x + y, 0)), i => { i.textureCompression = TextureImporterCompression.CompressedHQ; settings?.Invoke(i); });
        }

        // Blur is a mip level: with fewer levels the same number is a blurrier one.
        [TestCase(0, false)]
        [TestCase(2.5f, true)]
        public void ABlurredMatcapKeepsItsSize(float blur, bool stays)
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", null, Color.gray, "lilToon");
            skin.SetTexture("_MatCapTex", Smooth(avatar, "Matcap"));
            Set(skin, ("_UseMatCap", 1), ("_MatCapLod", blur));
            Patch(avatar, "Patch", Left, skin);
            avatar.Settings.shrinkSmoothTextures = true;
            int width = Shipped(Same(avatar, redrawn: !stays), "Patch", "_MatCapTex").width;
            if (stays) Assert.AreEqual(512, width); else Assert.Less(width, 512, "The matcap never shrinks, so the other case proves nothing.");
        }

        [Test]
        public void ANormalMapImportedAsAPictureIsNotShrunk()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", Smooth(avatar, "Soft"));
            var bumps = Smooth(avatar, "Bumps", i => i.sRGBTexture = false);
            skin.SetTexture("_BumpMap", bumps);
            skin.EnableKeyword("_NORMALMAP");
            Patch(avatar, "Patch", Left, skin);
            avatar.Settings.shrinkSmoothTextures = true;
            var built = Build(avatar);
            Assert.Less(Shipped(built, "Patch").width, 512, "Nothing shrinks, so this proves nothing.");
            Assert.AreSame(bumps, Shipped(built, "Patch", "_BumpMap"));
        }

        // --- Compact Textures ---

        // Many blocks that are nearly, but not quite, the same.
        internal static Color32 Grain(int x, int y) { int v = 90 + (x / 32 + y / 32) % 3 * 40 + (x * 7919 ^ y * 104729) % 5; return new Color32((byte)v, (byte)v, (byte)v, 255); }

        // The same ramp in every block, off by one here and there: BC4 stores the blocks differently, though none is nearer than another.
        private static Color32 Ramp(int x, int y, int n)
        {
            uint hash = (uint)(x * 7919 ^ y * 104729 ^ n * 31) * 2654435761u >> 16;
            byte v = (byte)(90 + (y % 4 * 4 + x % 4) * 56 / 15 + hash % 3);
            return new Color32(v, v, v, 255);
        }

        [Test]
        public void ANormalMapImportedAsAPictureIsNotCompacted()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Texture("Grain", 512, Grain));
            var bumps = avatar.Texture("Bumps", 512, Grain, i => i.sRGBTexture = false);
            skin.SetTexture("_BumpMap", bumps);
            skin.EnableKeyword("_NORMALMAP");
            Patch(avatar, "Patch", Left, skin);
            avatar.Settings.compactTextures = true;
            var built = Build(avatar);
            StringAssert.StartsWith(Folder + "/Cache/Compact/", AssetDatabase.GetAssetPath(Shipped(built, "Patch")), "Nothing is compacted, so this proves nothing.");
            Assert.AreSame(bumps, Shipped(built, "Patch", "_BumpMap"));
        }

        // Preserve Coverage forbids making the texture again. Compacting does not, so what no triangle reads still becomes one block.
        [Test]
        public void ASheetThatPreservesCoverageLosesItsUnreadBlocks()
        {
            const int size = 512;
            var avatar = Avatar();
            var hair = avatar.Texture("Hair", size, (x, y) => new Color32((byte)(x % 256), (byte)(y % 256), 90, (byte)((x * 7 + y * 3) % 256)), i => { i.mipMapsPreserveCoverage = true; i.alphaTestReferenceValue = .5f; });
            var material = avatar.Material("Hair", hair);
            Set(material, ("_Mode", 1), ("_Cutoff", .5f));
            material.EnableKeyword("_ALPHATEST_ON"); material.renderQueue = (int)RenderQueue.AlphaTest;
            Patch(avatar, "Patch", Left, material, new Rect(0, 0, .4f, .4f));
            avatar.Settings.compactTextures = true;
            var shipped = Shipped(Build(avatar), "Patch");
            Assert.AreEqual(size, shipped.width);
            Assert.AreEqual(TextureFormat.DXT5, shipped.format);
            var raw = shipped.GetRawTextureData();
            string Block(int x, int y) => BitConverter.ToString(raw, (y * size / 4 + x) * 16, 16);
            var far = Enumerable.Range(80, 40).SelectMany(y => Enumerable.Range(80, 40).Select(x => Block(x, y))).Distinct().ToList();
            Assert.AreEqual(1, far.Count);
        }

        // A square of blocks of the largest level.
        private static List<string> Blocks(Texture2D texture, int from, int count)
        {
            var raw = texture.GetRawTextureData();
            int bytes = texture.format == TextureFormat.DXT1 ? 8 : 16, across = texture.width / 4;
            return Enumerable.Range(from, count).SelectMany(y => Enumerable.Range(from, count).Select(x => BitConverter.ToString(raw, (y * across + x) * bytes, bytes))).ToList();
        }

        private static Color32 Bumps(int x, int y) => new Color(.5f + .1f * Mathf.Sin(x * .7f), .5f + .1f * Mathf.Cos(y * .9f), .95f, x % 7 / 7f);

        // Preserve Coverage keeps the texture pass from redrawing it, so its unread blocks are still there at the end.
        private Material Whole(TestAvatar avatar, string shader = "Standard", int blue = 90, int size = 512)
        {
            var material = avatar.Material("Skin", avatar.Texture("Skin", size, (x, y) => new Color32((byte)(x % 256), (byte)(y % 256), (byte)(blue >> (x / 16 + y / 16) % 24), (byte)((x * 7 + y * 3) % 256)), i => { i.mipMapsPreserveCoverage = true; i.alphaTestReferenceValue = .5f; }), shader: shader);
            if (shader != "Standard") return material;
            Set(material, ("_Mode", 1), ("_Cutoff", .5f));
            material.EnableKeyword("_ALPHATEST_ON"); material.SetOverrideTag("RenderType", "TransparentCutout"); material.renderQueue = (int)RenderQueue.AlphaTest;
            return material;
        }

        // Compact Textures clears too, and does not touch the rest of a normal map.
        [TestCase(false)]
        [TestCase(true)]
        public void WhatNoTriangleReadsIsClearedInEveryUpload(bool compact)
        {
            var avatar = NewAvatar();
            avatar.Settings.compactTextures = compact;
            var skin = Whole(avatar);
            skin.SetTexture("_BumpMap", avatar.Texture("Bumps", 512, Bumps, i => { i.textureType = TextureImporterType.NormalMap; i.mipMapsPreserveCoverage = true; }));
            skin.EnableKeyword("_NORMALMAP");
            Patch(avatar, "Patch", Left, skin, new Rect(0, 0, .4f, .4f));
            var built = compact ? Build(avatar) : Same(avatar);
            foreach (string property in new[] { "_MainTex", "_BumpMap" })
            {
                Texture2D before = (Texture2D)skin.GetTexture(property), after = Shipped(built, "Patch", property);
                Assert.Greater(Blocks(before, 80, 40).Distinct().Count(), 100, property);
                Assert.AreEqual(1, Blocks(after, 80, 40).Distinct().Count(), property);
                if (!compact || property == "_BumpMap") CollectionAssert.AreEqual(Blocks(before, 0, 54), Blocks(after, 0, 54), property); // The patch and the texels around it.
                Assert.AreEqual((before.width, before.format, before.mipmapCount), (after.width, after.format, after.mipmapCount), property);
            }
            built.Says(compact ? "Compacted 2 textures" : "Cleared what no triangle shows in 2 textures");
        }

        [TestCase("Nothing clears textures")]
        [TestCase("Nobody knows how its shader reads it")]
        [TestCase("A particle system reads it")]
        [TestCase("A menu shows it")]
        public void ATextureStaysWholeWhen(string reason)
        {
            var avatar = NewAvatar();
            string shader = "Standard";
            if (reason.StartsWith("Nobody"))
            {
                System.IO.File.WriteAllText(Folder + "/Odd.shader", "Shader \"Test/Odd\" { Properties { _MainTex (\"Main\", 2D) = \"white\" {} } SubShader { Pass { SetTexture [_MainTex] { combine texture } } } }");
                AssetDatabase.ImportAsset(Folder + "/Odd.shader", ImportAssetOptions.ForceSynchronousImport);
                shader = "Test/Odd";
            }
            var skin = Whole(avatar, shader, size: reason.StartsWith("A menu") ? 256 : 512); // Larger icons are redrawn before this.
            Patch(avatar, "Patch", Left, skin, new Rect(0, 0, .4f, .4f));
            if (reason.StartsWith("Nothing")) avatar.Settings.optimizeTextures = false;
            if (reason.StartsWith("A particle")) { var shape = avatar.Bone("Sparks", avatar.Hips, Vector3.zero).gameObject.AddComponent<ParticleSystem>().shape; shape.texture = (Texture2D)skin.mainTexture; }
            if (reason.StartsWith("A menu"))
            {
                avatar.ToggleObject("Hat", avatar.Plain("Hat", avatar.Panel("Hat", Right), avatar.Root.transform, avatar.Material("Hat")).gameObject);
                avatar.Descriptor.expressionsMenu.controls.Single().icon = (Texture2D)skin.mainTexture;
                EditorUtility.SetDirty(avatar.Descriptor.expressionsMenu);
            }
            Assert.AreSame(skin.mainTexture, Shipped(Build(avatar), "Patch"));
        }

        // A file with another picture under the marker of the old one.
        internal static void Damage(string path)
        {
            string mark = AssetImporter.GetAtPath(path).userData;
            var wrong = new Texture2D(16, 16, TextureFormat.RGBA32, true);
            wrong.Apply();
            UnityEditorInternal.InternalEditorUtility.SaveToSerializedFileAndForget(new Object[] { wrong }, path, false);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            Assert.AreEqual(mark, AssetImporter.GetAtPath(path).userData);
            Object.DestroyImmediate(wrong);
        }

        // A later build finds the cleared copy by all it was made from, and only uses it while it still is that.
        [TestCase("other triangles")]
        [TestCase("other settings")]
        [TestCase("damaged")]
        public void AClearedCopyOfAnEarlierBuildIsNotUsedWhen(string changed)
        {
            var avatar = NewAvatar();
            var skin = Whole(avatar);
            var source = (Texture2D)skin.mainTexture;
            var patch = Patch(avatar, "Patch", Left, skin, new Rect(0, 0, .4f, .4f));
            var first = Shipped(Build(avatar), "Patch");
            Assert.AreNotSame(source, first);
            var data = first.GetRawTextureData();
            if (changed == "other triangles")
            {
                var mesh = patch.GetComponent<MeshFilter>().sharedMesh;
                mesh.uv = mesh.uv.Select(v => v + new Vector2(.5f, .5f)).ToArray();
                EditorUtility.SetDirty(mesh);
            }
            else if (changed == "damaged") Damage(AssetDatabase.GetAssetPath(first));
            else { var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(source)); importer.ignoreMipmapLimit = !importer.ignoreMipmapLimit; importer.SaveAndReimport(); }
            var second = Shipped(Build(avatar), "Patch");
            Assert.AreEqual((512, source.format, source.ignoreMipmapLimit), (second.width, second.format, second.ignoreMipmapLimit));
            if (changed == "other triangles") CollectionAssert.AreEqual(Blocks(source, 66, 46), Blocks(second, 66, 46));
            else CollectionAssert.AreEqual(data, second.GetRawTextureData());
        }

        // A slot the shader does not have is still read once VRChat shows Standard instead.
        [TestCase("lilToon")]
        [TestCase("VRChat/Mobile/Toon Lit")]
        public void WhatOnlyTheFallbackReadsStays(string shader)
        {
            var avatar = NewAvatar();
            Material one = Whole(avatar), two = avatar.Material("Two", avatar.Picture("Two"));
            two.SetTexture("_OcclusionMap", one.mainTexture);
            two.shader = Shader.Find(shader);
            EditorUtility.SetDirty(two);
            Assert.IsFalse(two.HasProperty("_OcclusionMap"), "Not left over, so this proves nothing.");
            Patch(avatar, "Patch", Left, one, new Rect(0, 0, .4f, .4f));
            Patch(avatar, "Other", Right, two, new Rect(.55f, .55f, .4f, .4f));
            var built = Build(avatar);
            var shown = built.All<Renderer>().Single(r => r.name == "Other").sharedMaterial;
            Texture2D held = null; // GetTexture does not know the slot.
            using (var serialized = new SerializedObject(shown))
            {
                var slots = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                for (int i = 0; i < slots.arraySize; i++)
                    if (slots.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue == "_OcclusionMap") held = (Texture2D)slots.GetArrayElementAtIndex(i).FindPropertyRelative("second.m_Texture").objectReferenceValue;
            }
            Assert.AreNotSame(one.mainTexture, held, "Nothing is cleared, so this proves nothing.");
            CollectionAssert.AreEqual(Blocks((Texture2D)one.mainTexture, 72, 48), Blocks(held, 72, 48));
        }

        // Two files with one picture become one texture, and each patch reads another part of it.
        [Test]
        public void ATextureThatStandsForTwoFilesKeepsWhatBothShow()
        {
            var avatar = NewAvatar();
            Material one = Whole(avatar), two = Whole(avatar);
            two.color = new Color(.9f, .9f, .9f);
            EditorUtility.SetDirty(two);
            Patch(avatar, "Patch", Left, one, new Rect(0, 0, .4f, .4f));
            Patch(avatar, "Other", Right, two, new Rect(.55f, .55f, .4f, .4f));
            var built = Same(avatar);
            CollectionAssert.AreEqual(Blocks((Texture2D)one.mainTexture, 0, 50), Blocks(Shipped(built, "Patch"), 0, 50));
            CollectionAssert.AreEqual(Blocks((Texture2D)one.mainTexture, 72, 48), Blocks(Shipped(built, "Other"), 72, 48));
        }

        // Clearing alone costs no measuring build. Compact Textures measures, and drops a copy that is larger.
        [TestCase(false)]
        [TestCase(true)]
        public void OnlyACompactedTextureIsMeasured(bool compacts)
        {
            var avatar = NewAvatar();
            // Refusals are remembered in the project's Library, so no two runs use the same picture.
            int seed = Guid.NewGuid().GetHashCode();
            var skin = Whole(avatar, blue: seed);
            Patch(avatar, "Patch", Left, skin, new Rect(0, 0, .4f, .4f));
            avatar.Settings.compactTextures = compacts;
            int asked = 0;
            var measure = BundleSizeEstimator.MeasureOverride;
            BundleSizeEstimator.MeasureOverride = path => { if (!path.StartsWith(Folder + "/Cache/Compact/", StringComparison.Ordinal)) return measure(path); asked++; return 1 << 30; };
            var shipped = Shipped(Build(avatar), "Patch");
            Assert.AreEqual((compacts, compacts), (asked > 0, shipped == skin.mainTexture));
        }

        // --- d4rk ---

        // d4rk copies same-sized textures into one array and asks the image file whether they are colours. A mask it could put there stays an image
        // file; it never takes one from lilToon. A file marked as colours does not change d4rk's answer either.
        [TestCase("Masked", false, true)]
        [TestCase("Masked", true, false)]
        [TestCase("lilToon", true, true)]
        [TestCase("Masked", false, true, true)]
        [TestCase("Masked", true, false, true)]
        [TestCase("Masked", true, true, true, true)]
        public void MasksThatWillShareAnArrayStayImageFiles(string shader, bool merges, bool compacted, bool oneChannel = false, bool colours = false)
        {
            var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("d4rkAvatarOptimizer")).FirstOrDefault(t => t != null);
            if (type == null) Assert.Ignore("d4rk Avatar Optimizer is not installed.");
            var avatar = Avatar();
            string mask = "_AlphaMask";
            if (shader == "Masked")
            {
                mask = "_Mask";
                string path = Folder + "/Masked.shader";
                System.IO.File.WriteAllText(path, @"Shader ""Test/Masked"" {
Properties { _MainTex (""Main"", 2D) = ""white"" {} _Mask (""Mask"", 2D) = ""white"" {} }
SubShader { Pass { CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include ""UnityCG.cginc""
sampler2D _MainTex; sampler2D _Mask;
struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
v2f vert(appdata_base v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); o.uv = v.texcoord.xy; return o; }
float4 frag(v2f i) : SV_Target { return tex2D(_MainTex, i.uv) * tex2D(_Mask, i.uv).r; }
ENDCG } } }");
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                shader = "Test/Masked";
            }
            else shader = "Hidden/lilToonCutout"; // The plain one ignores the alpha mask.
            Texture2D[] masks = new[] { 0, 1 }.Select(n => avatar.Texture("Mask" + n, 512, (x, y) => oneChannel ? Ramp(x, y, n) : Grain(x + 32 * n, y), i =>
            {
                i.sRGBTexture = colours;
                if (oneChannel) i.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, maxTextureSize = 512, format = TextureImporterFormat.BC4 });
            })).ToArray();
            for (int n = 0; n < 2; n++)
            {
                var material = avatar.Material("Skin" + n, null, shader: shader);
                material.SetTexture(mask, masks[n]);
                if (mask == "_AlphaMask") Set(material, ("_AlphaMaskMode", 1));
                Patch(avatar, "Patch" + n, n == 0 ? Left : Right, material);
            }
            var optimizer = avatar.Root.AddComponent(type);
            foreach (string setting in new[] { "MergeDifferentPropertyMaterials", "MergeSameDimensionTextures" }) type.GetProperty(setting).SetValue(optimizer, merges);
            avatar.Settings.compactTextures = true;
            var built = Build(avatar);
            for (int n = 0; n < 2; n++)
                Assert.AreEqual(compacted, AssetDatabase.GetAssetPath(Shipped(built, "Patch" + n, mask)).StartsWith(Folder + "/Cache/Compact/", StringComparison.Ordinal), masks[n].name);
        }

        // The same for normal maps, whatever their format: as a file that is no image, one would no longer fit the other.
        [TestCase(TextureImporterFormat.BC5, true)]
        [TestCase(TextureImporterFormat.BC5, false)]
        [TestCase(TextureImporterFormat.DXT5, true)]
        [TestCase(TextureImporterFormat.BC7, true)]
        public void NormalMapsThatWillShareAnArrayStayImageFiles(TextureImporterFormat format, bool merges)
        {
            var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("d4rkAvatarOptimizer")).FirstOrDefault(t => t != null);
            if (type == null) Assert.Ignore("d4rk Avatar Optimizer is not installed.");
            const string poiyomi = "Assets/_PoiyomiShaders/Shaders/10.0/Toon/Poiyomi Toon.shader"; // d4rk cannot read Unity's own shaders.
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(poiyomi);
            Assume.That((bool)shader, "Needs " + poiyomi + ".");
            var avatar = NewAvatar();
            for (int n = 0; n < 2; n++)
            {
                var material = avatar.Material("Skin" + n, avatar.Picture("Skin" + n, 512), shader: shader.name);
                material.SetTexture("_BumpMap", avatar.Texture("Bumps" + n, 512, (x, y) => Bumps(x + 32 * n, y), i =>
                {
                    i.textureType = TextureImporterType.NormalMap;
                    i.mipMapsPreserveCoverage = true;
                    i.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, maxTextureSize = 512, format = format });
                }));
                material.EnableKeyword("_NORMALMAP");
                var parts = new Mesh(); // Two far corners: nothing to crop.
                parts.CombineMeshes(new[] { avatar.Panel("Low" + n, n == 0 ? Left : Right, uv: Low), avatar.Panel("High" + n, (n == 0 ? Left : Right) + Vector3.up * .5f, uv: High) }.Select(m => new CombineInstance { mesh = m, transform = Matrix4x4.identity }).ToArray(), true, true);
                avatar.Plain("Patch" + n, avatar.Asset(parts, "Parts" + n), avatar.Root.transform, material);
            }
            var optimizer = avatar.Root.AddComponent(type);
            foreach (string setting in new[] { "MergeDifferentPropertyMaterials", "MergeSameDimensionTextures" }) type.GetProperty(setting).SetValue(optimizer, merges);
            var built = Build(avatar);
            for (int n = 0; n < 2; n++)
                Assert.AreEqual(!merges, AssetDatabase.GetAssetPath(Shipped(built, "Patch" + n, "_BumpMap")).StartsWith(Folder + "/Cache/Compact/", StringComparison.Ordinal), "Bumps" + n);
        }

        // --- Repack Textures ---

        // Opposite corners: nothing to crop, much to move together.
        private static readonly Rect Low = new Rect(.02f, .02f, .3f, .3f), High = new Rect(.68f, .68f, .3f, .3f);

        private MeshRenderer TwoParts(TestAvatar avatar, Material material, Rect? low = null)
        {
            avatar.Settings.repackTextures = true;
            var mesh = new Mesh();
            mesh.CombineMeshes(new[] { avatar.Panel("Low", Left, uv: low ?? Low), avatar.Panel("High", Right, uv: High) }.Select(m => new CombineInstance { mesh = m, transform = Matrix4x4.identity }).ToArray(), true, true);
            return avatar.Plain("Parts", avatar.Asset(mesh, "Parts"), avatar.Root.transform, material);
        }

        private static bool Repacked(Texture2D texture, int size) => texture.width * texture.height < size * size;

        // The smaller mips are made again, and an average would thin out what the import kept thick.
        [TestCase(false)]
        [TestCase(true)]
        public void ASheetThatPreservesCoverageIsNotRepacked(bool preserves)
        {
            const int size = 512;
            var avatar = Avatar();
            var hair = avatar.Texture("Hair", size, (x, y) => new Color32((byte)(x % 256), (byte)(y % 256), 90, (byte)(x % 8 < 3 ? 255 : 0)), i => { i.mipMapsPreserveCoverage = preserves; i.alphaTestReferenceValue = .5f; });
            var material = avatar.Material("Hair", hair);
            Set(material, ("_Mode", 1), ("_Cutoff", .5f));
            material.EnableKeyword("_ALPHATEST_ON"); material.renderQueue = (int)RenderQueue.AlphaTest;
            TwoParts(avatar, material);
            Assert.AreEqual(!preserves, Repacked(Shipped(Build(avatar), "Parts"), size));
        }

        // Mesh Compression rounds the UVs, and would round moved ones to another place in the picture.
        [TestCase(false)]
        [TestCase(true)]
        public void ACompressedMeshKeepsItsPlacesInThePicture(bool compressed)
        {
            var avatar = Avatar();
            var parts = TwoParts(avatar, avatar.Material("Skin", avatar.Texture("Skin", 512, (x, y) => new Color32((byte)(x % 256), (byte)(y % 256), 90, 255))));
            var filter = parts.GetComponent<MeshFilter>();
            if (compressed) filter.sharedMesh = VertexDataTests.Compressed(filter.sharedMesh);
            Assert.AreEqual(!compressed, Repacked(Shipped(Build(avatar), "Parts"), 512));
        }

        // Shrinking gives the sheet a copy that is no image file and has no import settings of its own. The waves are fine enough that
        // it halves once: smaller, there would be nothing to repack.
        [TestCase(false, "Repacked")]
        [TestCase(true, "Shrunk")]
        public void AShrunkSheetThatPreservesCoverageIsNotRepacked(bool preserves, string last)
        {
            var avatar = Avatar();
            var hair = avatar.Texture("Hair", 1024, (x, y) => { float v = .5f + .3f * Mathf.Sin((x + y) * 6.2832f / 40); return new Color(v, v, v, v); },
                i => { i.textureCompression = TextureImporterCompression.CompressedHQ; i.mipMapsPreserveCoverage = preserves; i.alphaTestReferenceValue = .5f; });
            var material = avatar.Material("Hair", hair);
            Set(material, ("_Mode", 1), ("_Cutoff", .5f));
            material.EnableKeyword("_ALPHATEST_ON"); material.renderQueue = (int)RenderQueue.AlphaTest;
            TwoParts(avatar, material);
            avatar.Settings.shrinkSmoothTextures = true;
            var built = Build(avatar);
            built.Says("Shrank 1 smooth texture");
            StringAssert.StartsWith(Folder + "/Cache/" + last + "/", AssetDatabase.GetAssetPath(Shipped(built, "Parts")));
        }

        // A decal layer without a picture is a coloured rectangle that its tiling places on UV0.
        [TestCase(0, false)]
        [TestCase(1, false)]
        [TestCase(1, true)]
        public void ACutLayerWithoutATextureStaysInPlace(int decal, bool switched)
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 1024), shader: "lilToon");
            Set(skin, ("_UseMain2ndTex", switched ? 0 : 1), ("_Main2ndTexIsDecal", decal));
            skin.SetColor("_Color2nd", decal == 0 ? new Color(1, 0, 0, .2f) : Color.red);
            skin.SetTextureScale("_Main2ndTex", new Vector2(8, 8));
            skin.SetTextureOffset("_Main2ndTex", new Vector2(-1, -1));
            var parts = TwoParts(avatar, skin);
            if (switched) avatar.Slider("Layer", (parts.transform, typeof(MeshRenderer), "material._UseMain2ndTex", AnimationCurve.Linear(0, 0, 1, 1)));
            var built = Same(avatar, redrawn: decal == 0);
            Assert.AreEqual(decal == 0, Repacked(Shipped(built, "Parts"), 1024));
        }

        // Moved UVs with the old texture, or the other way round, would show.
        [TestCase(typeof(Mesh), 2)]
        [TestCase(typeof(Texture2D), 1)]
        [TestCase(typeof(Material), 1)]
        public void ARepackThatFailsLeavesWhatIsDrawn(Type type, int nth)
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 1024));
            var parts = new[] { TwoParts(avatar, skin), TwoParts(avatar, skin, new Rect(.02f, .1f, .3f, .3f)) };
            string Look() => string.Join(" ", parts.Select(p => p.GetComponent<MeshFilter>().sharedMesh.GetInstanceID() + "/" + p.sharedMaterial.GetInstanceID()));
            string before = Look();
            var context = new BuildContext(avatar.Root, null);
            void Run(Action<Object, Object> register) => new Stage(new Settings { RepackTextures = true }, () => AvatarAnalysis.Build(context)).Run(new[] { TextureRepacker.Step(context, register) });
            int seen = 0;
            LogAssert.Expect(LogType.Exception, "Exception: cut");
            Run((from, to) => { if (to.GetType() == type && ++seen == nth) throw new Exception("cut"); });
            Assert.AreEqual(nth, seen);
            Assert.AreEqual(before, Look());
            Run((from, to) => { });
            Assert.AreNotEqual(before, Look());
        }

        // Also when it fails with one half on the avatar: some meshes moved, or the slots changed and the meshes not yet.
        [TestCase("Edit+Look", "On", 1)]
        [TestCase("Edit+Look", "On", 2)]
        [TestCase("TextureSizeCapPass", "Repoint", 1)]
        public void ARepackThatFailsHalfwayIsTakenBack(string type, string name, int nth)
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 1024));
            var parts = new[] { TwoParts(avatar, skin), TwoParts(avatar, skin, new Rect(.02f, .1f, .3f, .3f)) };
            string Look() => string.Join(" ", parts.Select(p => p.GetComponent<MeshFilter>().sharedMesh.GetInstanceID() + "/" + p.sharedMaterial.GetInstanceID() + "/" + p.sharedMaterial.mainTexture.GetInstanceID()));
            string before = Look(), broken = null;
            var context = new BuildContext(avatar.Root, null);
            void Run() => new Stage(new Settings { RepackTextures = true }, () => AvatarAnalysis.Build(context)).Run(new[] { TextureRepacker.Step(context, (a, b) => { }) });
            LogAssert.ignoreFailingMessages = true;
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
            var method = typeof(TextureRepacker).Assembly.GetType("ResearchOutpost.AvatarTextureOptimizer.Editor." + type, true).GetMethods(any).First(m => m.Name == name);
            int at = 0;
            using (Fault.AtCalls(_ => { if (++at == nth) { broken = Look(); throw new InvalidOperationException(Fault.Words); } }, true, method)) Run();
            Assert.IsNotNull(broken, "Nothing was broken.");
            Assert.AreNotEqual(before, broken, "Nothing was changed yet, so this proves nothing.");
            Assert.AreEqual(before, Look());
            Run();
            Assert.AreNotEqual(before, Look());
        }

        // Skin and cloth are two sets on one mesh.
        [Test]
        public void AMeshThatMovesTwiceCountsOnce()
        {
            var avatar = Avatar();
            avatar.Settings.repackTextures = true;
            Vector3 up = new Vector3(0, .5f, 0);
            Mesh Half(string name, Vector3 by)
            {
                var mesh = new Mesh();
                mesh.CombineMeshes(new[] { avatar.Panel(name + "Low", Left + by, uv: Low), avatar.Panel(name + "High", Right + by, uv: High) }.Select(m => new CombineInstance { mesh = m, transform = Matrix4x4.identity }).ToArray(), true, true);
                return avatar.Asset(mesh, name);
            }
            avatar.Plain("Body", avatar.Join("Body", Half("Skin", Vector3.zero), Half("Cloth", up)), avatar.Root.transform,
                avatar.Material("Skin", avatar.Picture("Skin", 1024)), avatar.Material("Cloth", avatar.Texture("Cloth", 1024, (x, y) => TestAvatar.Picture(1023 - y, x, 1024))));
            var built = Same(avatar, redrawn: true);
            built.Says("Repacked 2 textures");
            built.Says("moved the UVs of 1 mesh to match");
        }

        // Filtering reads one texel past the edge. A texture that repeats shows its other side there, which can move along as a cell; one
        // that clamps shows its edge again.
        [TestCase(TextureWrapMode.Repeat, true)]
        [TestCase(TextureWrapMode.Clamp, false)]
        [TestCase(TextureWrapMode.Mirror, false)]
        public void APartAtTheEdgeOfAClampedTextureStays(TextureWrapMode mode, bool moves)
        {
            var avatar = Avatar();
            TwoParts(avatar, avatar.Material("Skin", avatar.Picture("Skin", 1024, i => i.wrapMode = mode)), new Rect(0, .02f, .3f, .3f));
            Assert.AreEqual(moves, Repacked(Shipped(Same(avatar, redrawn: moves), "Parts"), 1024));
        }

        // Every block of the pattern is the same, but not a single colour: it has to follow the UVs.
        [Test]
        public void AFinePatternMovesWithItsSheet()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 1024));
            skin.SetTexture("_EmissionMap", avatar.Texture("Screen", 512, (x, y) => (x / 2 + y / 2) % 2 == 0 ? Color.white : Color.black, i => i.mipmapEnabled = false));
            skin.SetColor("_EmissionColor", Color.white * .3f);
            skin.EnableKeyword("_EMISSION");
            skin.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
            TwoParts(avatar, skin);
            var built = Build(avatar);
            Texture2D main = Shipped(built, "Parts"), screen = Shipped(built, "Parts", "_EmissionMap");
            Assert.IsTrue(Repacked(main, 1024), "Nothing is repacked, so this proves nothing.");
            Assert.AreEqual((main.width / 2, main.height / 2), (screen.width, screen.height));
        }

        // Its own picture scrolls, so it takes no part, but a slot left from an earlier shader holds the sheet.
        [Test]
        public void AMaterialThatOnlyHoldsTheSheetKeepsItsTiling()
        {
            var avatar = Avatar();
            var sheet = avatar.Picture("Skin", 1024);
            TwoParts(avatar, avatar.Material("Skin", sheet));
            var flow = avatar.Material("Flow", avatar.Picture("Water"), shader: "Standard (Specular setup)");
            flow.SetTexture("_SpecGlossMap", sheet);
            flow.shader = Shader.Find("lilToon");
            flow.SetVector("_MainTex_ScrollRotate", new Vector4(.1f, 0, 0, 0));
            flow.SetTextureScale("_MainTex", new Vector2(2, 3));
            EditorUtility.SetDirty(flow);
            Patch(avatar, "Flow", new Vector3(0, .5f, 0), flow);
            var built = Build(avatar);
            Assert.IsTrue(Repacked(Shipped(built, "Parts"), 1024), "Nothing is repacked, so this proves nothing.");
            Assert.AreEqual(new Vector2(2, 3), built.All<Renderer>().Single(r => r.name == "Flow").sharedMaterial.GetTextureScale("_MainTex"));
        }

        // --- Names of the copies ---

        // Ignore Mipmap Limit changes no pixel: only the copy's name can tell that the cached one has the other setting.
        [TestCase("Shrunk")]
        [TestCase("Repacked")]
        public void ACopyTakesTheMipmapLimitOfItsSource(string folder)
        {
            var avatar = Avatar();
            var picture = folder == "Shrunk" ? Smooth(avatar, "Soft") : avatar.Texture("Sheet", 512, (x, y) => new Color32((byte)(x % 256), (byte)(y % 256), 90, 255));
            var material = avatar.Material("Skin", picture);
            if (folder == "Shrunk") { Patch(avatar, "Parts", Left, material); avatar.Settings.shrinkSmoothTextures = true; } else TwoParts(avatar, material);
            string Ships(bool ignored)
            {
                var copy = Shipped(Build(avatar), "Parts");
                string path = AssetDatabase.GetAssetPath(copy);
                StringAssert.StartsWith(Folder + "/Cache/" + folder + "/", path);
                Assert.AreEqual(ignored, copy.ignoreMipmapLimit);
                return path;
            }
            string first = Ships(false);
            var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(picture));
            importer.ignoreMipmapLimit = true;
            importer.SaveAndReimport();
            Assert.AreNotEqual(first, Ships(true));
        }

        [Test]
        public void ACopysNameHoldsTheGroupAndPackingOfItsSource()
        {
            var picture = NewAvatar().Picture("Skin", 64);
            Assert.AreEqual("", TextureCompactor.Unusual(picture), "Every copy users have would be made again.");
            var names = new System.Collections.Generic.HashSet<string> { "" };
            foreach (var (property, set) in new (string, Action<UnityEditor.SerializedProperty>)[] { ("m_MipmapLimitGroupName", p => p.stringValue = "Avatars"), ("m_LightmapFormat", p => p.intValue = 3) })
            {
                var changed = new Texture2D(4, 4);
                using (var serialized = new SerializedObject(changed)) { set(serialized.FindProperty(property)); serialized.ApplyModifiedPropertiesWithoutUndo(); }
                Assert.IsTrue(names.Add(TextureCompactor.Unusual(changed)), property);
                Object.DestroyImmediate(changed);
            }
        }

        [Test]
        public void AMultiMaterialIsRepacked()
        {
            var avatar = Avatar();
            TwoParts(avatar, avatar.Material("Skin", avatar.Picture("Skin", 1024), shader: "_lil/lilToonMulti"));
            Assert.IsTrue(Repacked(Shipped(Same(avatar, redrawn: true), "Parts"), 1024));
        }

        // lilToon Multi asks keywords, whatever its switches say. Not in a build: lilToon sets the keywords from the switches again there.
        [TestCase("", null, true)]
        [TestCase("_COLORADDSUBDIFF_ON", null, true)]
        [TestCase("_COLORADDSUBDIFF_ON", "_Main2ndTexIsDecal", false)]
        [TestCase("_COLORCOLOR_ON", "_Main3rdTexIsDecal", false)]
        [TestCase("_SPECGLOSSMAP", null, false)]
        [TestCase("_MAPPING_6_FRAMES_LAYOUT", null, false)]
        [TestCase("GEOM_TYPE_BRANCH_DETAIL", null, false)]
        [TestCase("GEOM_TYPE_FROND", null, false)]
        public void AKeywordOfAMultiMaterialCanReadTheUvs(string keyword, string switchedOn, bool onlyTextures)
        {
            var skin = NewAvatar().Material("Skin", null, shader: "_lil/lilToonMulti");
            if (keyword.Length > 0) skin.EnableKeyword(keyword);
            if (switchedOn != null) skin.SetFloat(switchedOn, 1);
            Assert.AreEqual(onlyTextures, TextureRepacker.ReadsUvOnlyForTextures(skin));
        }

        // lilSSAO's noise in UV space, and three of lilToon's switches.
        [TestCase("_SSAONoiseSpace")]
        [TestCase("_UseGlitter")]
        [TestCase("_UseAudioLink")]
        [TestCase("_UDIMDiscardCompile")]
        public void AnEffectThatReadsTheUvsIsKnown(string effect)
        {
            var skin = new Material(ShaderUtil.CreateShaderAsset("Shader \"Hidden/ArclightTest/Effects\" { Properties { " + effect + " (\"Effect\", Float) = 0 } SubShader { Pass { } } }", false));
            Assert.IsFalse(TextureRepacker.EffectsReadUvs(skin, false));
            skin.SetFloat(effect, 1);
            Assert.IsTrue(TextureRepacker.EffectsReadUvs(skin, false));
        }

        [TestCase("past", "their UVs run past the edge of the texture")]
        [TestCase("edge", "their UVs touch the edge of a texture that does not repeat")]
        [TestCase("full", "moving their parts together would save too little")]
        [TestCase("mips", "a texture of theirs is imported with Preserve Coverage, Replicate Border or Fadeout to Gray")]
        [TestCase("raw", "a texture of theirs is uncompressed or crunched, or its sides are not powers of two")]
        [TestCase("channel", "a texture of theirs is read through another UV map than the first")]
        [TestCase("tiling", "their textures do not all share one tiling and offset")]
        [TestCase("shared", "their UVs cannot be moved: another material reads the same part of a mesh, or an animation, another component or an excluded object changes or needs it")]
        public void TheReasonForNotRepackingIsTrue(string kind, string reason)
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512, i =>
            {
                if (kind == "edge") i.wrapMode = TextureWrapMode.Clamp;
                if (kind == "mips") i.borderMipmap = true;
                if (kind == "raw") i.textureCompression = TextureImporterCompression.Uncompressed;
            }));
            if (kind == "tiling")
            {
                skin.SetTexture("_DetailAlbedoMap", avatar.Picture("Detail", 512));
                skin.SetTextureScale("_DetailAlbedoMap", new Vector2(2, 2));
                skin.EnableKeyword("_DETAIL_MULX2");
                Set(skin);
            }
            var parts = TwoParts(avatar, skin, kind == "past" ? new Rect(-.1f, .02f, .3f, .3f) : kind == "edge" ? new Rect(0, .02f, .3f, .3f) : kind == "full" ? new Rect(.01f, .01f, .95f, .95f) : (Rect?)null);
            if (kind == "channel")
            {
                var mesh = parts.GetComponent<MeshFilter>().sharedMesh;
                mesh.uv2 = mesh.uv;
                skin.SetTexture("_DetailAlbedoMap", avatar.Picture("Detail", 512));
                skin.SetFloat("_UVSec", 1);
                skin.EnableKeyword("_DETAIL_MULX2");
                Set(skin);
            }
            if (kind == "shared") avatar.Plain("Again", parts.GetComponent<MeshFilter>().sharedMesh, avatar.Root.transform, avatar.Material("Plain", color: Color.red));
            Build(avatar).Says("1 material whose textures were not repacked. 1 because " + reason);
        }

        [Test]
        public void OptionsOnlyForPcAreNamed()
        {
            var settings = NewAvatar().Settings;
            Assert.IsNull(Settings.SkippedOffPc(settings));
            settings.textureSizeCap = TextureSizeCap.Size1024;
            settings.compactTextures = true;
            Assert.AreEqual("Skipped, because this is not a PC build: Texture Size Cap, Compact Textures.", Settings.SkippedOffPc(settings));
        }

        // A measured bundle holds numbers made from the asset's GUID, which is random for every file made in a build.
        [Test]
        public void TheGuidDoesNotDecideWhichTextureIsSmaller()
        {
            BundleSizeEstimator.MeasureOverride = null;
            string original = AssetDatabase.GetAssetPath(NewAvatar().Picture("Skin", 256)), meta = System.IO.File.ReadAllText(original + ".meta");
            Texture2D Same(string name, int number)
            {
                string path = Folder + "/" + name + ".png";
                System.IO.File.Copy(original, path);
                System.IO.File.WriteAllText(path + ".meta", meta.Replace(AssetDatabase.AssetPathToGUID(original), Hash128.Compute("Arclight" + number).ToString()));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            }
            long Bytes(Texture2D texture) { Assert.IsTrue(BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(texture), out long bytes)); return bytes; }
            var twins = Enumerable.Range(0, 8).Select(i => Same("Twin" + i, i)).ToArray();
            Assert.Greater(twins.Select(Bytes).Distinct().Count(), 1, "The GUIDs do not show in the size, so this proves nothing.");
            foreach (var a in twins)
                foreach (var b in twins)
                {
                    long before = Bytes(a), after = Bytes(b);
                    Assert.IsFalse(BundleSizeEstimator.IsSmaller(a, b, ref before, ref after), a.name + " and " + b.name + " hold the same pixels.");
                    Assert.AreEqual(before, after);
                }
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(AutomaticTextureOptimizer.CacheFolder + "/ArclightMeasure.asset"));
        }

        // The user said how a shader Arclight does not know reads its textures, and this pass runs once the component is gone.
        [Test]
        public void CompactingKnowsWhatUnsupportedShadersAllows()
        {
            long Bytes(bool allowed)
            {
                var avatar = Avatar();
                avatar.Settings.compactTextures = true;
                avatar.Settings.allowUnsupportedShaders = allowed;
                var noise = new System.Random(7);
                Patch(avatar, "Patch", Left, avatar.Material("Skin", avatar.Texture("Skin", 512, (x, y) => x < 160 && y < 160 ? TestAvatar.Picture(x, y, 512) : new Color32((byte)noise.Next(256), (byte)noise.Next(256), (byte)noise.Next(256), 255)), shader: "Mobile/Diffuse"), new Rect(0, 0, .25f, .25f));
                string shipped = AssetDatabase.GetAssetPath(Shipped(Build(avatar), "Patch"));
                Assert.IsTrue(BundleSizeEstimator.TryMeasure(shipped, out long bytes));
                return bytes;
            }
            Assert.Less(Bytes(true), Bytes(false) / 2);
        }
    }
}
