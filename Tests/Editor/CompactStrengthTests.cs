using System;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // At the Gentle strength, whatever the picture, Compact Textures moves no channel of a texel by more than one level.
    internal sealed class CompactStrengthTests : AvatarTests
    {
        private const int Size = 256;

        // Soft slopes with a fine grain: many blocks nearly alike, few the same. Alpha runs from clear to opaque and back.
        private static Color32 Skin(int x, int y)
        {
            int grain = (x * 7919 ^ y * 104729 ^ x * y * 31) >> 3 & 3;
            int alpha = Math.Abs((x + y) % 512 - 256) * 3 / 2 - 64;
            return new Color32((byte)(150 + x / 8 + y / 37 + grain), (byte)(110 + y / 8 + grain / 2), (byte)(95 + (x + y) / 16), (byte)Math.Max(0, Math.Min(255, alpha)));
        }

        private static byte[] Encoded(TextureFormat format, Func<int, int, Color32> picture = null)
        {
            var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true);
            try
            {
                texture.SetPixels32(Enumerable.Range(0, Size * Size).Select(i => (picture ?? Skin)(i % Size, i / Size)).ToArray());
                texture.Apply();
                EditorUtility.CompressTexture(texture, format, TextureCompressionQuality.Normal);
                Assert.AreEqual(format, texture.format);
                return texture.GetRawTextureData();
            }
            finally { Object.DestroyImmediate(texture); }
        }

        private static byte[] Rewritten(byte[] raw, TextureFormat format, int bound, byte[] source = null)
        {
            using (var blocks = new NativeArray<byte>(raw, Allocator.TempJob))
            {
                BlockReuse.Run(blocks, format, Size / 4, Size / 4, source, null, bound);
                return blocks.ToArray();
            }
        }

        // Unity's decoder, not the one that chose the blocks.
        private static Color32[] Texels(byte[] raw, TextureFormat format)
        {
            var texture = new Texture2D(Size, Size, format, false, true);
            try { texture.LoadRawTextureData(raw); return texture.GetPixels32(); }
            finally { Object.DestroyImmediate(texture); }
        }

        private static int Distinct(byte[] raw, int size) => Enumerable.Range(0, raw.Length / size).Select(b => BitConverter.ToString(raw, b * size, size)).Distinct().Count();

        [TestCase(TextureFormat.DXT1, 8, 1)]
        [TestCase(TextureFormat.DXT5, 16, 1)]
        [TestCase(TextureFormat.BC4, 8, 1)]
        [TestCase(TextureFormat.BC7, 16, 1)]
        [TestCase(TextureFormat.DXT1, 8, 2)]
        [TestCase(TextureFormat.BC7, 16, 2)]
        public void NoTexelMovesFurtherThanTheBound(TextureFormat format, int blockSize, int bound)
        {
            var before = Encoded(format);
            var after = Rewritten(before, format, bound);
            Assert.Less(Distinct(after, blockSize), Distinct(before, blockSize), "No block repeats another, so this proves nothing.");
            var a = Texels(before, format);
            var b = Texels(after, format);
            int worst = 0;
            for (int i = 0; i < a.Length; i++)
                for (int c = 0; c < 4; c++) worst = Math.Max(worst, Math.Abs(a[i][c] - b[i][c]));
            Assert.That(worst, Is.InRange(1, bound));
        }

        // What this PC's graphics card makes of the blocks; cards do not mix DXT colours as the format defines it.
        [TestCase(TextureFormat.DXT1)]
        [TestCase(TextureFormat.DXT5)]
        [TestCase(TextureFormat.BC4)]
        [TestCase(TextureFormat.BC7)]
        public void TheCardShowsNoMoreThanTheBoundEither(TextureFormat format)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("No graphics card.");
            var before = Encoded(format);
            var a = OnTheCard(before, format);
            var b = OnTheCard(Rewritten(before, format, 1), format);
            float worst = 0;
            for (int i = 0; i < a.Length; i++) worst = Math.Max(worst, Math.Abs(a[i] - b[i]) * 255);
            Assert.That(worst, Is.InRange(.5f, 1.05f)); // A card keeps BC4's fractions, rounded in steps of its own.
        }

        private static float[] OnTheCard(byte[] raw, TextureFormat format)
        {
            var texture = new Texture2D(Size, Size, format, false, true) { filterMode = FilterMode.Point };
            var read = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
            var target = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var active = RenderTexture.active;
            try
            {
                texture.LoadRawTextureData(raw);
                texture.Apply(false);
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                return read.GetRawTextureData<float>().ToArray();
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(texture);
                Object.DestroyImmediate(read);
            }
        }

        // One level less than opaque lets the background through, one more than clear draws a haze.
        [TestCase(TextureFormat.DXT5)]
        [TestCase(TextureFormat.BC7)]
        public void OpaqueAndClearTexelsStayExact(TextureFormat format)
        {
            var before = Encoded(format);
            var a = Texels(before, format);
            var b = Texels(Rewritten(before, format, 1), format);
            Assert.Greater(a.Count(t => t.a == 255), 1000);
            Assert.Greater(a.Count(t => t.a == 0), 1000);
            Assert.IsTrue(Enumerable.Range(0, a.Length).Any(i => a[i].a != b[i].a), "No alpha moved, so this proves nothing.");
            for (int i = 0; i < a.Length; i++) if (a[i].a == 255 || a[i].a == 0) Assert.AreEqual(a[i].a, b[i].a, "texel " + i);
        }

        // From clear to opaque and back, slowest near the ends, with a grain of one level.
        private static Color32 Fade(int x, int y)
        {
            float t = Mathf.Clamp01((Math.Abs((x + y) % 512 - 256) - 48) / 140f);
            byte v = (byte)Math.Min(255, (int)(t * t * (3 - 2 * t) * 255) + (t > 0 && t < 1 ? (x * 7919 ^ y * 104729) >> 3 & 1 : 0));
            return new Color32(v, v, v, v);
        }

        // At the standard strength too: a card with a cutoff near 0 draws a haze where it was clear, and one level less than opaque is a hole.
        [TestCase(TextureFormat.DXT5, true)]
        [TestCase(TextureFormat.DXT5, false)]
        [TestCase(TextureFormat.BC4, true)]
        [TestCase(TextureFormat.BC4, false)]
        public void AClearOrOpaqueBlockStaysSoAtTheStandardStrength(TextureFormat format, bool measured)
        {
            int size = format == TextureFormat.BC4 ? 8 : 16;
            var before = Encoded(format, Fade);
            var source = measured ? Enumerable.Range(0, Size * Size).SelectMany(i => { var c = Fade(i % Size, i / Size); return new[] { c.r, c.g, c.b, c.a }; }).ToArray() : null;
            var after = Rewritten(before, format, 0, source);
            int clear = 0, opaque = 0, haze = 0, holes = 0;
            for (int at = 0; at < before.Length; at += size)
            {
                int[] a = Parts(before, at), b = Parts(after, at);
                if (a.All(v => v == 0)) { clear++; if (b.Any(v => v != 0)) haze++; }
                if (a.All(v => v == 255 * 35)) { opaque++; if (b.Any(v => v != 255 * 35)) holes++; }
            }
            Assert.Greater(clear, 100);
            Assert.Greater(opaque, 100);
            Assert.Greater(Enumerable.Range(0, before.Length / size).Count(b => !Parts(before, b * size).SequenceEqual(Parts(after, b * size))), 100, "Few blocks changed, so this proves nothing.");
            Assert.AreEqual((0, 0), (haze, holes), "clear blocks with a haze and opaque blocks with a hole, of " + clear + " and " + opaque);
        }

        // Every channel runs slowly into black and into white and stays there for a while.
        private static Color32 Ends(int x, int y)
        {
            byte Slope(int along, int seed)
            {
                int grain = ((x + seed) * 7919 ^ y * 104729 ^ x * y * 31) >> 3 & 1;
                return (byte)Math.Max(0, Math.Min(255, Math.Abs(along % 512 - 256) * 2 - 128 + grain));
            }
            return new Color32(Slope(x + y, 0), Slope(x + 2 * y + 90, 1), Slope(2 * x + y + 200, 2), Slope(x + y + 300, 3));
        }

        // Black next to a glow, white in a mask: one level there is a haze or a hole, not a shade.
        [TestCase(TextureFormat.BC4)]
        [TestCase(TextureFormat.BC7)]
        public void BlackAndWhiteStayExactInEveryChannel(TextureFormat format)
        {
            var before = Encoded(format, Ends);
            var a = Texels(before, format);
            var b = Texels(Rewritten(before, format, 1), format);
            for (int c = 0; c < (format == TextureFormat.BC4 ? 1 : 4); c++)
            {
                int channel = c;
                Assert.Greater(a.Count(t => t[channel] == 0), 1000);
                Assert.Greater(a.Count(t => t[channel] == 255), 1000);
                Assert.IsTrue(Enumerable.Range(0, a.Length).Any(i => a[i][channel] != b[i][channel]), "Nothing moved in channel " + c + ", so this proves nothing.");
                Assert.AreEqual(0, Enumerable.Range(0, a.Length).Count(i => (a[i][channel] == 0 || a[i][channel] == 255) && a[i][channel] != b[i][channel]), "channel " + c);
                if (c == 3) Assert.AreEqual(0, Enumerable.Range(0, a.Length).Count(i => a[i][channel] != 0 && b[i][channel] == 0), "texels that turned clear");
            }
        }

        // Nearly clear blocks beside clear ones, one level apart, must not take their place.
        [Test]
        public void NoNearlyClearBc7TexelTurnsClear()
        {
            Color32 Haze(int x, int y) { var c = Skin(x, y); c.a = (byte)((x / 4 * 7919 ^ y / 4 * 104729) >> 3 & 1); return c; }
            var before = Encoded(TextureFormat.BC7, Haze);
            var after = Rewritten(before, TextureFormat.BC7, 1);
            CollectionAssert.AreNotEqual(before, after);
            var a = Texels(before, TextureFormat.BC7);
            var b = Texels(after, TextureFormat.BC7);
            Assert.Greater(a.Count(t => t.a == 1), 1000);
            Assert.Greater(a.Count(t => t.a == 0), 1000);
            Assert.AreEqual(0, Enumerable.Range(0, a.Length).Count(i => a[i].a != 0 && b[i].a == 0));
        }

        // The format mixes two end values in sevenths or fifths. A texel a fifth of a level from clear rounds to clear, and a card still draws it.
        [TestCase(TextureFormat.DXT5)]
        [TestCase(TextureFormat.BC4)]
        public void BlackAndWhiteAreJudgedBeforeRounding(TextureFormat format)
        {
            int size = format == TextureFormat.BC4 ? 8 : 16;
            var random = new System.Random(3);
            var patterns = Enumerable.Range(0, 12).Select(_ => Enumerable.Range(0, 6).Select(__ => (byte)random.Next(256)).ToArray()).ToArray();
            var before = new byte[Size * Size / 16 * size];
            for (int at = 0; at < before.Length; at += size)
            {
                int from = random.Next(2) * 252;
                before[at] = (byte)(from + random.Next(4));
                before[at + 1] = (byte)(from + random.Next(4));
                patterns[random.Next(patterns.Length)].CopyTo(before, at + 2);
            }
            var after = Rewritten(before, format, 1);
            CollectionAssert.AreNotEqual(before, after);
            int moved = 0, cleared = 0;
            for (int at = 0; at < before.Length; at += size)
            {
                int[] a = Parts(before, at), b = Parts(after, at);
                for (int i = 0; i < 16; i++)
                {
                    if ((a[i] == 0 || a[i] == 255 * 35) && a[i] != b[i]) moved++;
                    if (a[i] != 0 && b[i] == 0) cleared++;
                }
            }
            Assert.AreEqual(0, moved, "black or white texels that moved");
            if (format == TextureFormat.DXT5) Assert.AreEqual(0, cleared, "texels that turned clear");
        }

        // The sixteen values of a BC4 block, or a DXT5 block's alpha, in 35ths of a level.
        private static int[] Parts(byte[] raw, int at)
        {
            int a = raw[at], b = raw[at + 1];
            ulong picks = BitConverter.ToUInt64(raw, at) >> 16;
            return Enumerable.Range(0, 16).Select(i =>
            {
                int pick = (int)(picks >> i * 3 & 7);
                if (pick < 2) return (pick == 0 ? a : b) * 35;
                if (a > b) return ((8 - pick) * a + (pick - 1) * b) * 5;
                return pick == 6 ? 0 : pick == 7 ? 255 * 35 : ((6 - pick) * a + (pick - 1) * b) * 7;
            }).ToArray();
        }

        [Test]
        public void ItIsOffUntilChosen()
        {
            var settings = NewAvatar().Settings;
            Assert.IsFalse(settings.compactTextures);
            Assert.AreEqual(CompactStrength.Standard, settings.compactStrength);
        }

        // Each strength has its own copy in the cache, so changing the setting never ships the other one's.
        [Test]
        public void EachStrengthShipsItsOwnCopy()
        {
            var avatar = NewAvatar();
            avatar.Settings.optimizeTextures = false;
            var picture = avatar.Texture("Skin", 512, (x, y) => { var c = Skin(x, y); c.r -= (byte)(y / 37); c.a = 255; return c; }, i => i.textureCompression = TextureImporterCompression.CompressedHQ);
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Skin", picture));
            Texture2D Shipped(CompactStrength strength)
            {
                avatar.Settings.compactTextures = true;
                avatar.Settings.compactStrength = strength;
                return (Texture2D)Build(avatar).Find("Patch").GetComponent<Renderer>().sharedMaterial.mainTexture;
            }
            var standard = Shipped(CompactStrength.Standard);
            var gentle = Shipped(CompactStrength.Gentle);
            StringAssert.StartsWith(Folder + "/Cache/Compact/", AssetDatabase.GetAssetPath(standard));
            StringAssert.StartsWith(Folder + "/Cache/Compact/", AssetDatabase.GetAssetPath(gentle));
            Assert.AreNotEqual(AssetDatabase.GetAssetPath(standard), AssetDatabase.GetAssetPath(gentle));
            int Worst(Texture2D texture)
            {
                var a = TextureCompactor.Decode(picture, picture.GetRawTextureData())[0];
                var b = TextureCompactor.Decode(texture, texture.GetRawTextureData())[0];
                return Enumerable.Range(0, a.Length).Max(i => Enumerable.Range(0, 4).Max(c => Math.Abs(a[i][c] - b[i][c])));
            }
            Assert.AreEqual(1, Worst(gentle));
            Assert.Greater(Worst(standard), 1);
        }
    }
}
