using System;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Crops and 4 x 4 copies of one-colour textures. The meshes read a patch that, with its padding, fits in the lower left quarter. Clearing is off,
    // so what ships is the crop pass's work.
    internal sealed class TextureCropperTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0);
        private static readonly Rect Corner = new Rect(.2f, .2f, .1f, .1f);

        private TestAvatar Avatar()
        {
            var avatar = NewAvatar();
            avatar.Settings.optimizeTextures = false;
            return avatar;
        }

        private static MeshRenderer Patch(TestAvatar avatar, string name, Vector3 at, Material material) =>
            avatar.Plain(name, avatar.Panel(name, at, uv: Corner), avatar.Root.transform, material);

        private static Texture Shipped(Built built, string renderer, string property = "_MainTex") =>
            built.All<Renderer>().Single(r => r.name == renderer).sharedMaterial.GetTexture(property);

        private static void Swap(TestAvatar avatar, Renderer renderer, Material off, Material on)
        {
            AnimationClip Paint(string name, Material material)
            {
                var clip = new AnimationClip();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(renderer.transform), renderer.GetType(), "m_Materials.Array.data[0]"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = material } });
                return avatar.Asset(clip, name);
            }
            avatar.Toggle("Dye", Paint("Dye off", off), Paint("Dye on", on));
        }

        // Switching the dye off puts the slot's own material back: it and its texture ship as they are.
        [TestCase(false, 256)]
        [TestCase(true, 512)]
        public void AMaterialAClipPutsBackIsNotCropped(bool swapped, int expected)
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512));
            var patch = Patch(avatar, "Patch", Left, skin);
            if (swapped) Swap(avatar, patch, skin, avatar.Material("Dyed", null, Color.red));
            Assert.AreEqual(expected, Shipped(Same(avatar), "Patch").width);
        }

        // The particles keep the whole texture: a crop for the mesh would ship beside it.
        [TestCase(false, 256)]
        [TestCase(true, 512)]
        public void ATextureParticlesShowTooIsNotCropped(bool shared, int expected)
        {
            var avatar = Avatar();
            var texture = avatar.Picture("Skin", 512);
            Patch(avatar, "Patch", Left, avatar.Material("Skin", texture));
            var sparks = new GameObject("Sparks").AddComponent<ParticleSystem>();
            sparks.transform.SetParent(avatar.Root.transform, false);
            sparks.GetComponent<ParticleSystemRenderer>().sharedMaterial = avatar.Material("Sparks", shared ? texture : null, shader: "VRChat/Mobile/Particles/Additive");
            Assert.AreEqual(expected, Shipped(Build(avatar), "Patch").width);
        }

        // A quarter of a 32 pixel mask is 16 wide, below the smallest import size limit.
        [Test]
        public void ASmallMaskIsCroppedWithItsTexture()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512));
            skin.SetTexture("_OcclusionMap", avatar.Picture("Mask", 32));
            Patch(avatar, "Patch", Left, skin);
            var built = Same(avatar);
            Assert.AreEqual(256, Shipped(built, "Patch").width);
            Assert.AreEqual(16, Shipped(built, "Patch", "_OcclusionMap").width);
        }

        // The mask's import halves its file; a quarter would need import size 16, so the set stops at half. The mask is plain where a cut can fall:
        // scaling mixes the texels on both sides.
        [Test]
        public void ASmallMaskWithALargerFileLimitsTheCrop()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512));
            skin.SetTexture("_OcclusionMap", avatar.Texture("Mask", 128, (x, y) => Math.Min(x % 32, y % 32) < 8 || Math.Max(x % 32, y % 32) > 23 ? new Color32(128, 128, 128, 255) : new Color32(230, 230, 230, 255), i => i.maxTextureSize = 64));
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(.1f, .1f, .06f, .06f)), avatar.Root.transform, skin);
            var built = Same(avatar);
            Assert.AreEqual(256, Shipped(built, "Patch").width);
            Assert.AreEqual(32, Shipped(built, "Patch", "_OcclusionMap").width);
        }

        // Left over from Standard, read by VRChat's fallback at the main texture's tiling: cut along with it.
        [Test]
        public void AMaskOnlyTheFallbackReadsIsCroppedWithItsTexture()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512));
            skin.SetTexture("_OcclusionMap", avatar.Picture("Mask", 512));
            skin.shader = Shader.Find("VRChat/Mobile/Toon Lit");
            EditorUtility.SetDirty(skin);
            Patch(avatar, "Patch", Left, skin);
            var shown = Same(avatar).All<Renderer>().Single(r => r.name == "Patch").sharedMaterial;
            Assert.AreEqual(256, shown.mainTexture.width);
            shown.shader = Shader.Find("Standard"); // What the fallback does: it knows the slot again.
            Assert.AreEqual(256, shown.GetTexture("_OcclusionMap").width);
            Assert.AreEqual(shown.mainTextureScale, new Vector2(2, 2));
        }

        [Test]
        public void AReflectionCubemapDoesNotStopTheCrop()
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512), shader: "lilToon");
            var sky = new Cubemap(16, TextureFormat.RGBA32, true);
            foreach (CubemapFace face in Enum.GetValues(typeof(CubemapFace)))
                if (face != CubemapFace.Unknown) sky.SetPixels(Enumerable.Range(0, 256).Select(i => new Color(i / 256f, .4f, (int)face / 6f)).ToArray(), face);
            sky.Apply(true);
            skin.SetTexture("_ReflectionCubeTex", avatar.Asset(sky, "Sky"));
            skin.SetFloat("_UseReflection", 1); skin.SetFloat("_ApplyReflection", 1); skin.SetFloat("_ReflectionCubeOverride", 1); skin.SetFloat("_Metallic", .5f);
            Patch(avatar, "Patch", Left, skin);
            Assert.AreEqual(256, Shipped(Same(avatar), "Patch").width);
        }

        // Whatever lilToon version is installed: the plain, outline and fur entries with masks in use.
        [TestCase("lilToon")]
        [TestCase("Hidden/lilToonOutline")]
        [TestCase("Hidden/lilToonFur")]
        public void ALilToonMaterialIsCroppedWithItsMasksAndLooksTheSame(string entry)
        {
            var avatar = Avatar();
            Assume.That((bool)Shader.Find(entry), "Needs lilToon.");
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512), shader: entry);
            var slots = "_ShadowStrengthMask _ShadowBorderMask _ShadowBlurMask _ShadowColorTex _RimColorTex _BacklightColorTex";
            var on = "_UseShadow _UseRim _UseBacklight";
            if (entry.EndsWith("Outline")) slots += " _OutlineTex _OutlineWidthMask";
            if (entry.EndsWith("Fur")) { slots = "_ShadowStrengthMask _ShadowColorTex _FurMask _FurLengthMask"; on = "_UseShadow"; }
            foreach (string slot in slots.Split(' '))
            {
                Assert.IsTrue(skin.HasProperty(slot), slot);
                int turn = slot.Length; // No two alike.
                skin.SetTexture(slot, avatar.Texture(slot, 512, (x, y) => TestAvatar.Picture((x + 40 * turn) % 512, (y + 24 * turn) % 512, 512)));
            }
            foreach (string use in on.Split(' ')) skin.SetFloat(use, 1);
            skin.SetColor("_BacklightColor", new Color(.8f, .8f, .7f, 1));
            if (entry.EndsWith("Outline")) skin.SetFloat("_OutlineWidth", 2);
            Patch(avatar, "Patch", Left, skin);
            EditorUtility.SetDirty(skin);
            var built = Same(avatar);
            foreach (string slot in slots.Split(' ').Append("_MainTex")) Assert.LessOrEqual(Shipped(built, "Patch", slot)?.width ?? 0, 256, slot + "\n" + built.Report);
        }

        // With the avatar's shaders off it shows as Toon Standard, which reads the normal map at its own tiling. lilToon reads it at the main
        // texture's, the one a crop rewrites.
        [TestCase("", 256)]
        [TestCase("toonstandard", 512)]
        public void AFallbackShaderWithTilingsOfItsOwnStillFits(string fallback, int expected)
        {
            var avatar = Avatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512), shader: "lilToon");
            skin.SetTexture("_BumpMap", avatar.Texture("Bumps", 512, (x, y) => new Color(.5f + .4f * Mathf.Sin(x / 40f), .5f + .4f * Mathf.Sin(y / 25f), 1), i => i.textureType = TextureImporterType.NormalMap));
            skin.SetFloat("_UseBumpMap", 1);
            skin.SetOverrideTag("VRCFallback", fallback);
            skin.EnableKeyword("USE_NORMAL_MAPS");
            Patch(avatar, "Patch", Left, skin);
            Assert.AreEqual(expected, Shipped(Same(avatar), "Patch").width);

            Observation Blocked(bool arclight)
            {
                var built = Build(avatar, arclight);
                var renderer = built.All<Renderer>().Single(r => r.name == "Patch");
                var shown = new Material(renderer.sharedMaterial) { shader = Shader.Find("VRChat/Mobile/Toon Standard") };
                shown.EnableKeyword("USE_NORMAL_MAPS");
                renderer.sharedMaterial = shown;
                var seen = built.Observe();
                Object.DestroyImmediate(built.Root);
                return seen;
            }
            if (fallback != "") Assert.IsNull(Blocked(false).DifferenceTo(Blocked(true), 2e-5f, 6, 6));
        }

        // Only a clip can put the material with the mask on the mesh, and its curve keeps naming that material.
        [TestCase(false)]
        [TestCase(true)]
        public void AOneColourTextureOnlyAClipShowsIsNotCalledReplaced(bool swapped)
        {
            var avatar = Avatar();
            Material skin = avatar.Material("Skin", null, Color.gray, "lilToon"), dyed = avatar.Material("Dyed", avatar.Texture("Flat", 64, (x, y) => new Color32(200, 40, 90, 255)), shader: "lilToon");
            var patch = Patch(avatar, "Patch", Left, swapped ? skin : dyed);
            if (swapped) Swap(avatar, patch, skin, dyed);
            var built = Same(avatar);
            if (swapped) built.DoesNotSay("one-colour texture");
            else { built.Says("Replaced 1 one-colour texture"); Assert.AreEqual(4, Shipped(built, "Patch").width); }
        }

        // A wider mip filter and alpha dilation leave one colour as it is.
        [TestCase(TextureImporterMipFilter.BoxFilter, false)]
        [TestCase(TextureImporterMipFilter.KaiserFilter, true)]
        public void AOneColourTextureIsReplacedWhateverItsMipFilter(TextureImporterMipFilter filter, bool transparency)
        {
            LogAssert.ignoreFailingMessages = true; // The SDK's mip filter for Kaiser imports says it cannot run without a window.
            var avatar = Avatar();
            var flat = avatar.Texture("Flat", 256, (x, y) => new Color32(201, 37, 90, 128), i => { i.mipmapFilter = filter; i.alphaIsTransparency = transparency; });
            Patch(avatar, "Patch", Left, avatar.Material("Skin", flat, shader: "lilToon"));
            Assert.AreEqual(4, Shipped(Same(avatar), "Patch").width);
        }

        // one colour except for one level (-1: none).
        [Test]
        public void AOneColourCopyIsComparedAtEveryLevel([NUnit.Framework.Range(-1, 10)] int other)
        {
            Texture2D large = new Texture2D(1024, 1024, TextureFormat.RGBA32, true), small = new Texture2D(4, 4, TextureFormat.RGBA32, true);
            try
            {
                foreach (var texture in new[] { large, small })
                {
                    for (int level = 0; level < texture.mipmapCount; level++)
                        texture.SetPixels32(Enumerable.Repeat(texture == large && level == other ? new Color32(201, 38, 90, 255) : new Color32(201, 37, 90, 255), Math.Max(1, texture.width >> level) * Math.Max(1, texture.height >> level)).ToArray(), level);
                    texture.Apply(false);
                }
                Assert.AreEqual(other < 0, TextureCropper.SameDecoded(large, small));
            }
            finally { Object.DestroyImmediate(large); Object.DestroyImmediate(small); }
        }

        // A new import of the part would read what lies outside it: its compressed blocks are cut out as they are.
        [TestCase("kaiser")]
        [TestCase("transparency")]
        [TestCase("normal")] // Beside a texture that is cropped as an image.
        [TestCase("uncompressed")] // It has no blocks and stays.
        public void ATextureThatCannotBeImportedAgainIsCutOutOfItsBlocks(string kind)
        {
            LogAssert.ignoreFailingMessages = true; // The SDK's mip filter for Kaiser imports says it cannot run without a window.
            var avatar = Avatar();
            void Settings(TextureImporter i)
            {
                if (kind != "transparency") i.mipmapFilter = TextureImporterMipFilter.KaiserFilter; else i.alphaIsTransparency = true;
                if (kind == "uncompressed") i.textureCompression = TextureImporterCompression.Uncompressed;
                if (kind == "normal") i.textureType = TextureImporterType.NormalMap;
            }
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512, kind == "normal" ? (Action<TextureImporter>)null : Settings), shader: "lilToon");
            string slot = kind == "normal" ? "_BumpMap" : "_MainTex";
            if (kind == "normal") { skin.SetFloat("_UseBumpMap", 1); skin.SetTexture(slot, avatar.Texture("Bump", 512, (x, y) => new Color32((byte)(128 + 40 * Mathf.Sin(x * .1f)), (byte)(128 + 40 * Mathf.Sin(y * .1f)), 240, 255), Settings)); }
            var patch = Patch(avatar, "Patch", Left, skin);
            if (kind == "normal") { patch.GetComponent<MeshFilter>().sharedMesh.RecalculateTangents(); }
            var shipped = (Texture2D)Shipped(Same(avatar), "Patch", slot);
            Assert.AreEqual(kind == "uncompressed" ? 512 : 256, shipped.width);
            Assert.AreEqual(kind != "uncompressed", TextureCropper.IsBlockCopy(AssetDatabase.GetAssetPath(shipped)));
        }

        // A texel of a small level reaches far past the UVs, visible at grazing angles: a crop keeps 1/16 of the sheet around them.
        [TestCase(.0615f, true, 1024)]
        [TestCase(.0635f, true, 512)]
        [TestCase(.0615f, false, 1024)]
        [TestCase(.0635f, false, 512)]
        public void ACropKeepsAMarginAroundTheUvs(float margin, bool blocks, int width)
        {
            var avatar = Avatar();
            LogAssert.ignoreFailingMessages = true;
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 1024, i => { if (blocks) i.mipmapFilter = TextureImporterMipFilter.KaiserFilter; }));
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(.1f, .1f, .4f - margin, .4f - margin)), avatar.Root.transform, skin);
            Assert.AreEqual(width, Shipped(Same(avatar), "Patch").width);
        }

        // The margin passes the sheet's edge on one axis. A repeating lookup sees the other side there: that axis stays whole, the other is still
        // cropped. A clamped lookup sees nothing.
        [TestCase(false, true, TextureWrapMode.Repeat)]
        [TestCase(true, true, TextureWrapMode.Repeat)]
        [TestCase(false, false, TextureWrapMode.Repeat)]
        [TestCase(true, false, TextureWrapMode.Repeat)]
        [TestCase(false, true, TextureWrapMode.Clamp)]
        [TestCase(true, true, TextureWrapMode.Clamp)]
        [TestCase(false, false, TextureWrapMode.Clamp)]
        [TestCase(true, false, TextureWrapMode.Clamp)]
        public void UvsNearTheEdgeOfTheSheet(bool across, bool blocks, TextureWrapMode wrap)
        {
            var avatar = Avatar();
            LogAssert.ignoreFailingMessages = true;
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512, i => { i.wrapMode = wrap; if (blocks) i.mipmapFilter = TextureImporterMipFilter.KaiserFilter; }));
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: across ? new Rect(.6f, .03f, .2f, .3f) : new Rect(.03f, .6f, .3f, .2f)), avatar.Root.transform, skin);
            var shipped = Shipped(Same(avatar), "Patch");
            int near = wrap == TextureWrapMode.Clamp ? 256 : 512;
            Assert.AreEqual(across ? new Vector2Int(256, near) : new Vector2Int(near, 256), new Vector2Int(shipped.width, shipped.height));
        }

        // The margin holds other colours the mesh does not read: still a 4 x 4 copy, and the texture beside it, which is a picture there, stays
        // whole.
        [TestCase(false)]
        [TestCase(true)]
        public void APartOfOneColourNeedsNoMargin(bool beside)
        {
            var avatar = Avatar();
            var flat = avatar.Texture("Flat", 512, (x, y) => x < 256 && y < 256 ? new Color32(201, 37, 90, 255) : TestAvatar.Picture(x, y, 512));
            var picture = avatar.Picture("Skin", 512);
            var skin = avatar.Material("Skin", beside ? picture : flat, shader: "lilToon");
            if (beside) { skin.SetTexture("_EmissionMap", flat); skin.SetFloat("_UseEmission", 1); skin.SetColor("_EmissionColor", Color.white); }
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(.1f, .1f, .37f, .37f)), avatar.Root.transform, skin);
            var built = Same(avatar);
            Assert.AreEqual(4, Shipped(built, "Patch", beside ? "_EmissionMap" : "_MainTex").width);
            if (beside) Assert.AreEqual(512, Shipped(built, "Patch").width);
        }

        // A later optimizer copies same-sized textures into one array and asks the image file whether they are colours. A cut-out is no image file,
        // so a mask it could put there is not cut out.
        [TestCase(false, 256)]
        [TestCase(true, 512)]
        public void AMaskThatWillShareAnArrayIsNotCutOut(bool merges, int width)
        {
            var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("d4rkAvatarOptimizer")).FirstOrDefault(t => t != null);
            if (type == null) Assert.Ignore("d4rk Avatar Optimizer is not installed.");
            LogAssert.ignoreFailingMessages = true;
            string path = Folder + "/Masked.shader"; // Arclight knows where this shader reads its mask, by its name and version.
            System.IO.File.WriteAllText(path, @"Shader ""Sunao Shader/Test Masked"" {
Properties { _MainTex (""Main"", 2D) = ""white"" {} _ShadeMask (""Mask"", 2D) = ""white"" {} _VersionH (""H"", Int) = 1 _VersionM (""M"", Int) = 6
_UVAnimation (""A"", Int) = 0 _UVScrollX (""X"", Float) = 0 _UVScrollY (""Y"", Float) = 0 _DecalEnable (""D"", Int) = 0 }
SubShader { Pass { CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#include ""UnityCG.cginc""
sampler2D _MainTex; float4 _MainTex_ST; sampler2D _ShadeMask;
struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
v2f vert(appdata_base v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); o.uv = v.texcoord.xy * _MainTex_ST.xy + _MainTex_ST.zw; return o; }
float4 frag(v2f i) : SV_Target { return tex2D(_MainTex, i.uv) * tex2D(_ShadeMask, i.uv).r; }
ENDCG } } }");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var avatar = Avatar();
            for (int n = 0; n < 2; n++)
            {
                var material = avatar.Material("Skin" + n, null, shader: "Sunao Shader/Test Masked");
                material.SetTexture("_ShadeMask", avatar.Texture("Mask" + n, 512, (x, y) => TestAvatar.Picture(x + 64 * n, y, 512), i => { i.sRGBTexture = false; i.mipmapFilter = TextureImporterMipFilter.KaiserFilter; }));
                Patch(avatar, "Patch" + n, n == 0 ? Left : Right, material);
            }
            var optimizer = avatar.Root.AddComponent(type);
            foreach (string setting in new[] { "MergeDifferentPropertyMaterials", "MergeSameDimensionTextures" }) type.GetProperty(setting).SetValue(optimizer, merges);
            var built = Build(avatar);
            for (int n = 0; n < 2; n++) Assert.AreEqual(width, Shipped(built, "Patch" + n, "_ShadeMask").width);
        }

        // Unity flattens it differently from how it imports it, so a copy would be refused: none is tried, the part is cut out.
        [Test]
        public void ANormalMapThatIsNoPngGetsNoOneColourCopy()
        {
            var avatar = Avatar();
            var image = new Texture2D(512, 512, TextureFormat.RGBA32, false);
            image.SetPixels32(Enumerable.Range(0, 512 * 512).Select(i => i % 512 < 256 && i / 512 < 256 ? new Color32(128, 128, 255, 255) : new Color32((byte)(100 + i % 50), 120, 240, 255)).ToArray());
            string path = Folder + "/Bumps.tga";
            System.IO.File.WriteAllBytes(path, image.EncodeToTGA());
            Object.DestroyImmediate(image);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.NormalMap;
            importer.streamingMipmaps = true;
            importer.SaveAndReimport();
            var skin = avatar.Material("Skin", null, shader: "lilToon");
            skin.SetFloat("_UseBumpMap", 1);
            skin.SetTexture("_BumpMap", AssetDatabase.LoadAssetAtPath<Texture2D>(path));
            Patch(avatar, "Patch", Left, skin).GetComponent<MeshFilter>().sharedMesh.RecalculateTangents();
            Assert.IsTrue(TextureCropper.IsBlockCopy(AssetDatabase.GetAssetPath(Shipped(Build(avatar), "Patch", "_BumpMap"))));
        }

        // Only the rest of the texture has transparency, so a copy of the part imports in another format.
        [Test]
        public void ARefusedOneColourCopyIsNotTriedAgain()
        {
            const string Refused = "one-colour crop kept as a crop for ";
            LogAssert.ignoreFailingMessages = true;
            var avatar = Avatar();
            var flat = avatar.Texture("Flat", 512, (x, y) => x < 256 && y < 256 ? new Color32(201, 37, 90, 255) : new Color32((byte)x, (byte)y, 60, (byte)(x / 2)), i => i.mipmapFilter = TextureImporterMipFilter.KaiserFilter);
            Patch(avatar, "Patch", Left, avatar.Material("Skin", flat, shader: "lilToon"));
            Build(avatar, stops: Refused);
            Assert.AreEqual(256, Shipped(Build(avatar), "Patch").width);
            var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(flat));
            importer.anisoLevel = 4;
            importer.SaveAndReimport();
            Build(avatar, stops: Refused); // Other import settings can give another answer.
        }

        // A cut-out of colours is still compacted.
        [Test]
        public void ACutOutIsCompacted()
        {
            LogAssert.ignoreFailingMessages = true;
            var avatar = Avatar();
            avatar.Settings.compactTextures = true;
            Color32 Grain(int x, int y) { byte v = (byte)(90 + (x / 32 + y / 32) % 3 * 40 + (x * 7919 ^ y * 104729) % 5); return new Color32(v, v, v, 255); }
            var skin = avatar.Texture("Skin", 1024, Grain, i => i.mipmapFilter = TextureImporterMipFilter.KaiserFilter);
            Patch(avatar, "Patch", Left, avatar.Material("Skin", skin, shader: "lilToon"));
            var shipped = Shipped(Build(avatar), "Patch");
            Assert.AreEqual(512, shipped.width, "Nothing was cut out, so this proves nothing.");
            StringAssert.StartsWith(Folder + "/Cache/Compact/", AssetDatabase.GetAssetPath(shipped));
        }

        // The part is less than a block there: these levels are encoded anew.
        [TestCase(0, 0)]
        [TestCase(1, 0)]
        [TestCase(0, 1)]
        [TestCase(1, 1)]
        public void TheSmallestLevelsOfACutOutShowTheirPart(int column, int row)
        {
            LogAssert.ignoreFailingMessages = true;
            var avatar = Avatar();
            var source = avatar.Texture("Skin", 512, (x, y) => new Color32((byte)(x % 64 < 32 ? 200 : 190), (byte)(x < 256 ? 40 : 160), (byte)(y < 256 ? 40 : 160), 255), i => i.mipmapFilter = TextureImporterMipFilter.KaiserFilter);
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(.2f + column * .5f, .2f + row * .5f, .1f, .1f)), avatar.Root.transform, avatar.Material("Skin", source, shader: "lilToon"));
            var shipped = (Texture2D)Shipped(Same(avatar), "Patch");
            Assert.IsTrue(TextureCropper.IsBlockCopy(AssetDatabase.GetAssetPath(shipped)), "Nothing was cut out, so this proves nothing.");
            Color32[][] whole = TextureCompactor.Decode(source, source.GetRawTextureData()), part = TextureCompactor.Decode(shipped, shipped.GetRawTextureData());
            Assert.AreEqual(9, part.Length);
            for (int level = 7; level < 9; level++) // Unity returns both as whole blocks, 4 texels wide.
                for (int y = 0; y < 256 >> level; y++)
                    for (int x = 0; x < 256 >> level; x++)
                    {
                        Color32 a = whole[level][(row * (256 >> level) + y) * 4 + column * (256 >> level) + x], b = part[level][y * 4 + x];
                        Assert.LessOrEqual(Mathf.Max(Mathf.Abs(a.r - b.r), Mathf.Abs(a.g - b.g), Mathf.Abs(a.b - b.b)), 24, "level " + level + ", texel " + x + "," + y + ": " + a + " became " + b);
                    }
        }

        // The size cap can only shrink an image file. It leaves less than the cut-out would.
        [TestCase(false, 1024)]
        [TestCase(true, 2048)] // The cap leaves this one alone.
        public void ACutOutDoesNotTakeATextureFromTheSizeCap(bool listed, int expected)
        {
            LogAssert.ignoreFailingMessages = true;
            var avatar = Avatar();
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            var skin = avatar.Picture("Skin", 4096, i => { i.maxTextureSize = 4096; i.mipmapFilter = TextureImporterMipFilter.KaiserFilter; });
            if (listed) avatar.Settings.textureSizeCapExclude.Add(skin);
            Patch(avatar, "Patch", Left, avatar.Material("Skin", skin));
            var built = Build(avatar);
            Assert.AreEqual(expected, Shipped(built, "Patch").width);
            if (!listed) built.Says("1 because Texture Size Cap makes a texture smaller instead");
        }
    }
}
