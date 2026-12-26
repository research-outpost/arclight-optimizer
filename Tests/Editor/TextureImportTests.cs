using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Import settings that make the texture in the game differ from the picture in the file.
    internal sealed class TextureImportTests : AvatarTests
    {
        private TestAvatar Wearing(Texture2D texture, bool cutout = false)
        {
            var avatar = NewAvatar();
            var material = avatar.Material("Skin", texture);
            if (cutout)
            {
                material.SetFloat("_Mode", 1); material.SetFloat("_Cutoff", .5f);
                material.EnableKeyword("_ALPHATEST_ON"); material.renderQueue = (int)RenderQueue.AlphaTest;
                EditorUtility.SetDirty(material);
            }
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, material);
            return avatar;
        }

        // A normal map of which the mesh reads one corner: slopes in every direction there, other slopes in the rest.
        private Texture2D Slopes(string name, byte alpha = 255, Action<TextureImporter> settings = null) => NewAvatar("Unused").Texture(name, 512, (x, y) =>
        {
            float angle = (x * 5 + y * 3) * .05f, tilt = .35f + .3f * Mathf.Sin(x * .11f) * Mathf.Cos(y * .07f);
            var n = new Vector3(Mathf.Cos(angle) * tilt, Mathf.Sin(angle * .7f) * tilt, 1).normalized;
            return new Color32((byte)(127.5f + 127 * n.x), (byte)(127.5f + 127 * n.y), (byte)(127.5f + 127 * n.z), alpha);
        }, i => { i.textureType = TextureImporterType.NormalMap; settings?.Invoke(i); });

        private TestAvatar WearingNormals(Texture2D normals)
        {
            var avatar = NewAvatar();
            var material = avatar.Material("Skin");
            material.SetTexture("_BumpMap", normals); material.EnableKeyword("_NORMALMAP");
            EditorUtility.SetDirty(material);
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, material);
            return avatar;
        }

        private static Texture ShippedNormals(Built built) => built.Materials.Single().GetTexture("_BumpMap");

        private static Texture2D Shipped(Built built) => (Texture2D)built.Materials.Single().mainTexture;

        // Moves a sheet to another file type, with the same settings.
        private Texture2D As(string extension, Func<Texture2D, byte[]> encode, Texture2D sheet, Action<TextureImporter> settings)
        {
            var image = new Texture2D(2, 2);
            image.LoadImage(File.ReadAllBytes(AssetDatabase.GetAssetPath(sheet)));
            string path = Folder + "/Moved" + extension;
            File.WriteAllBytes(path, encode(image));
            Object.DestroyImmediate(image);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            settings(importer);
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // Alpha Is Transparency paints clear texels in the colours around them; an opaque shader shows them.
        [TestCase(TextureImporterCompression.Compressed)]
        [TestCase(TextureImporterCompression.CompressedHQ)]
        public void ClearTexelsAnOpaqueShaderShowsKeepTheirColour(TextureImporterCompression compression)
        {
            var sheet = NewAvatar("Unused").Texture("Sheet", 512, (x, y) => x > 256 || y > 256 ? new Color32(220, 30, 20, 255) : x < 120 ? new Color32(20, 60, 220, 255) : new Color32(255, 255, 255, 0),
                i => { i.alphaIsTransparency = true; i.textureCompression = compression; i.wrapMode = TextureWrapMode.Clamp; });
            Assert.AreNotEqual(sheet, Shipped(Same(Wearing(sheet))));
        }

        // The settings swap red and blue. A replacement with the swap in both its pixels and its settings swaps them back.
        [Test]
        public void AChannelSwizzleIsAppliedOnce()
        {
            var texture = As(".tga", i => i.EncodeToTGA(), NewAvatar("Unused").Sheet("Sheet", 512, .4f), i => { i.swizzleR = TextureImporterSwizzle.B; i.swizzleB = TextureImporterSwizzle.R; });
            var built = Same(Wearing(texture));
            Assert.AreNotSame(texture, Shipped(built), "The texture was not replaced, so this proves nothing.");
        }

        // The file has no transparency. The settings take alpha from its red channel, and the shader cuts by it.
        [Test]
        public void AlphaMadeFromAnotherChannelIsKept()
        {
            var texture = NewAvatar("Unused").Sheet("Sheet", 512, .4f, i =>
            {
                i.swizzleA = TextureImporterSwizzle.R;
                i.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.DXT5, maxTextureSize = 512 });
            });
            Same(Wearing(texture, cutout: true));
        }

        // The same data, or unread blocks replaced by one block in each level.
        private static void NotDrawnAgain(Texture2D source, Texture2D shipped)
        {
            Assert.AreEqual((source.width, source.height, source.format, source.mipmapCount), (shipped.width, shipped.height, shipped.format, shipped.mipmapCount));
            byte[] a = source.GetRawTextureData(), b = shipped.GetRawTextureData();
            int size = source.format == TextureFormat.DXT1 ? 8 : 16, start = 0;
            for (int level = 0; level < source.mipmapCount; level++)
            {
                int count = Math.Max(1, source.width >> level + 2) * Math.Max(1, source.height >> level + 2);
                var changed = Enumerable.Range(start, count).Where(i => !a.AsSpan(i * size, size).SequenceEqual(b.AsSpan(i * size, size))).ToList();
                Assert.LessOrEqual(changed.Select(i => BitConverter.ToString(b, i * size, size)).Distinct().Count(), 1, "Level " + level);
                Assert.Less(changed.Count, count, "Level " + level);
                start += count;
            }
            Assert.AreEqual(a.Length, start * size);
        }

        // Unity scales each smaller mip's alpha so that as much of the whole image passes the cutoff as at full size: what is cleared far away
        // changes the hair that is used.
        [TestCase(false)]
        [TestCase(true)]
        public void ASheetThatPreservesCoverageIsNotDrawnAgain(bool preserves)
        {
            const int size = 512;
            var texture = NewAvatar("Unused").Texture("Hair", size, (x, y) => { var c = (Color32)Color.HSVToRGB(x / (float)size, .5f, .8f); c.a = (byte)((x * 7 + y * 3) % 256); return c; },
                i => { i.mipMapsPreserveCoverage = preserves; i.alphaTestReferenceValue = .5f; });
            var shipped = Shipped(Build(Wearing(texture, cutout: true)));
            if (preserves) NotDrawnAgain(texture, shipped);
            else Assert.AreNotSame(texture, shipped, "The texture is never replaced, so the other case proves nothing.");
        }

        // A file without transparency passes any cutoff everywhere: nothing to preserve.
        [Test]
        public void AnOpaqueSheetThatPreservesCoverageIsCleared()
        {
            var texture = As(".jpg", i => i.EncodeToJPG(95), NewAvatar("Unused").Sheet("Sheet", 512, .4f), i => { i.mipMapsPreserveCoverage = true; i.alphaTestReferenceValue = .5f; i.streamingMipmaps = true; });
            Assert.AreNotSame(texture, Shipped(Build(Wearing(texture, cutout: true))));
        }

        // Unity's import turns the green channel over and stores a normal map's X and Y in other channels than the file. A replacement is imported
        // again, so its pixels must have neither done.
        [TestCase(".png", false)]
        [TestCase(".png", true)]
        [TestCase(".tga", false)]
        [TestCase(".tga", true)]
        public void ANormalMapIsReplacedByTheSameSlopes(string extension, bool flip)
        {
            void Settings(TextureImporter i) { i.textureType = TextureImporterType.NormalMap; i.flipGreenChannel = flip; i.streamingMipmaps = true; }
            var normals = Slopes("Slopes", settings: Settings);
            if (extension != ".png") normals = As(extension, i => i.EncodeToTGA(), normals, Settings);
            Assert.AreNotSame(normals, ShippedNormals(Same(WearingNormals(normals))), "The normal map was not replaced, so this proves nothing.");
        }

        // Refused only after every pixel was read, so the answer is kept for the next build.
        [Test]
        public void ANormalMapWithAlphaIsReadOnce()
        {
            var normals = Slopes("Slopes", alpha: 200);
            NotDrawnAgain(normals, (Texture2D)ShippedNormals(Build(WearingNormals(normals))));
            var cache = AssetDatabase.LoadAssetAtPath<TextureOptimizationManifest>(Folder + "/Cache/" + AutomaticTextureOptimizer.CacheFileName);
            StringAssert.Contains("alpha", cache.unchangedTextures.Single().retainedReason);
        }

        // 16 bits in file and game. A copy through an 8-bit picture has 256 steps left.
        [Test]
        public void ADeepTiffIsNotRoundedToEightBits()
        {
            const int size = 256;
            string path = Folder + "/Deep.tif";
            File.WriteAllBytes(path, Tiff(size, (x, y) => x < 110 && y < 110 ? 20000 + x * 7 + y * 3 : (x * 7919 + y * 104729) % 65536));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.sRGBTexture = false; importer.mipmapEnabled = false;
            importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.R16, maxTextureSize = size });
            importer.SaveAndReimport();
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            Assert.AreEqual(TextureFormat.R16, texture.format);
            var shipped = Shipped(Build(Wearing(texture)));
            Assert.Greater(Steps(shipped), 256 * 2, shipped.name);
            Assert.IsTrue(PngPixels.KnownMismatch(texture), "The next build flattens the file again to find the same.");
        }

        // The usual deep file: compressed for the game, which leaves none of the extra bits.
        [Test]
        public void ADeepTiffThatIsCompressedIsStillReplaced()
        {
            const int size = 512;
            string path = Folder + "/Deep.tif";
            Color32 Colour(int x, int y) => TestAvatar.Picture(x < 240 && y < 240 ? x : size - 1 - x, y, size);
            int Low(int x, int y) => (x * 31 + y * 17) % 256;
            File.WriteAllBytes(path, Tiff(size, (x, y) => Colour(x, y).r * 256 + Low(x, y), (x, y) => Colour(x, y).g * 256 + Low(x, y), (x, y) => Colour(x, y).b * 256 + Low(x, y)));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            Assert.AreEqual(TextureFormat.DXT1, texture.format);
            Assert.AreNotSame(texture, Shipped(Build(Wearing(texture))));
        }

        // NDMF's manual bake imports nothing until it is done, so a copy made meanwhile is no answer.
        [Test]
        public void AComparisonThatCouldNotBeMadeIsMadeLater()
        {
            var texture = NewAvatar("Unused").Picture("Skin", 128);
            var pixels = PngPixels.Decode(File.ReadAllBytes(AssetDatabase.GetAssetPath(texture)), out var info);
            AssetDatabase.StartAssetEditing();
            try { Assert.IsNull(PngPixels.ImportMatches(texture, pixels, info, Folder)); }
            finally { AssetDatabase.StopAssetEditing(); }
            Assert.AreEqual(true, PngPixels.ImportMatches(texture, pixels, info, Folder));
            pixels[0].r ^= 255;
            Assert.AreEqual(true, PngPixels.ImportMatches(texture, pixels, info, Folder), "The answer is remembered.");
        }

        // Trailing bytes, as some tools leave, in a file with colour settings that have to be left out of it.
        [Test]
        public void BytesAfterThePictureAreIgnored()
        {
            var texture = NewAvatar("Unused").Picture("Skin", 64);
            byte[] png = File.ReadAllBytes(AssetDatabase.GetAssetPath(texture));
            var gamma = new byte[] { 0, 0, 0, 4, (byte)'g', (byte)'A', (byte)'M', (byte)'A', 0, 0, 0xB1, 0x8F, 0x0B, 0xFC, 0x61, 0x05 };
            var file = png.Take(33).Concat(gamma).Concat(png.Skip(33)).Concat(Enumerable.Repeat((byte)0x7F, 40)).ToArray();
            CollectionAssert.AreEqual(PngPixels.Decode(png, out _), PngPixels.Decode(file, out var info));
            Assert.AreEqual(1, info.ColourMetadata.Count);
        }

        // Whether Photoshop's white matte is taken out of the colours. In no public settings type.
        [Test]
        public void ACopyTakesOverTheMatteSetting()
        {
            var avatar = NewAvatar("Unused");
            TextureImporter Importer(Texture2D texture) => (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture));
            var from = Importer(avatar.Picture("From", 32)); var to = Importer(avatar.Picture("To", 32));
            using (var serialized = new SerializedObject(from))
            {
                var matte = serialized.FindProperty("m_PSDRemoveMatte");
                Assert.IsNotNull(matte, "Unity stores it under another name.");
                Assert.IsFalse(matte.boolValue);
                matte.boolValue = true;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            TextureSafety.CopyImporter(from, to);
            using (var serialized = new SerializedObject(to)) Assert.IsTrue(serialized.FindProperty("m_PSDRemoveMatte").boolValue);
        }

        // Files that import the same on one platform and not on another are duplicates on the first alone.
        [Test]
        public void AnIosOverrideSeparatesDuplicatesOnIos()
        {
            var avatar = NewAvatar("Unused");
            var plain = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(avatar.Picture("A", 64)));
            var smaller = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(avatar.Picture("B", 64,
                i => i.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "iPhone", overridden = true, maxTextureSize = 32 }))));
            Assert.AreNotEqual(TextureSafety.DuplicateKey(plain, BuildTarget.iOS), TextureSafety.DuplicateKey(smaller, BuildTarget.iOS));
            Assert.AreEqual(TextureSafety.DuplicateKey(plain, BuildTarget.StandaloneWindows64), TextureSafety.DuplicateKey(smaller, BuildTarget.StandaloneWindows64));
        }

        private static int Steps(Texture2D texture)
        {
            var target = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
            var active = RenderTexture.active;
            var pixels = new Texture2D(texture.width, texture.height, TextureFormat.RFloat, false, true);
            try
            {
                Graphics.Blit(texture, target); RenderTexture.active = target;
                pixels.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
                return Enumerable.Range(0, 100 * 100).Select(i => pixels.GetPixel(i % 100, i / 100).r).Distinct().Count();
            }
            finally { RenderTexture.active = active; RenderTexture.ReleaseTemporary(target); Object.DestroyImmediate(pixels); }
        }

        // 16 bits per sample: one is a grey picture, three a coloured one.
        private static byte[] Tiff(int size, params Func<int, int, int>[] samples)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                int count = samples.Length, length = size * size * 2 * count;
                var tags = new (ushort Tag, ushort Type, int Count, int Value)[] { (256, 3, 1, size), (257, 3, 1, size), (258, 3, count, count == 1 ? 16 : 8), (259, 3, 1, 1), (262, 3, 1, count == 1 ? 1 : 2),
                    (273, 4, 1, 16), (277, 3, 1, count), (278, 3, 1, size), (279, 4, 1, length), (284, 3, 1, 1) };
                writer.Write((byte)'I'); writer.Write((byte)'I'); writer.Write((ushort)42); writer.Write(16 + length);
                for (int i = 0; i < 4; i++) writer.Write((ushort)16); // Where tag 258 points when its values do not fit into it.
                for (int y = size - 1; y >= 0; y--) for (int x = 0; x < size; x++) foreach (var sample in samples) writer.Write((ushort)sample(x, y));
                writer.Write((ushort)tags.Length);
                foreach (var tag in tags) { writer.Write(tag.Tag); writer.Write(tag.Type); writer.Write(tag.Count); writer.Write(tag.Value); }
                writer.Write(0u);
                return stream.ToArray();
            }
        }
    }
}
