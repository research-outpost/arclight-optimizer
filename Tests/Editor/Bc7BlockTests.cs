using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    [Category("Fast")]
    public sealed unsafe class Bc7BlockTests
    {
        // Mode 6 (one pair, 7-bit colours and alpha with a low bit each, 4-bit indices), every texel on the first end.
        [Test]
        public void AFlatModeSixBlockIsItsFirstEndColour()
        {
            ulong low = 1UL << 6;
            int at = 7;
            foreach (int end in new[] { 100, 0, 50, 0, 25, 0, 127, 0 }) { low |= (ulong)end << at; at += 7; } // r0 r1 g0 g1 b0 b1 a0 a1
            low |= 1UL << 63; // The first end's low bit.
            var texels = stackalloc byte[64];
            Bc7Block.Decode(low, 0, texels);
            for (int i = 0; i < 16; i++)
                CollectionAssert.AreEqual(new byte[] { 201, 101, 51, 255 }, new[] { texels[i * 4], texels[i * 4 + 1], texels[i * 4 + 2], texels[i * 4 + 3] }, "texel " + i);
        }

        [Test]
        public void AReservedModeIsTransparentBlack()
        {
            var texels = stackalloc byte[64];
            for (int i = 0; i < 64; i++) texels[i] = 7;
            Bc7Block.Decode(0, ulong.MaxValue, texels);
            for (int i = 0; i < 64; i++) Assert.AreEqual(0, texels[i]);
        }

        internal const int Blocks = 512;

        // Random blocks of one mode, eight per way to divide a block among its pairs.
        internal static ulong[] Random(int mode)
        {
            var blocks = new ulong[Blocks * 2];
            ulong next = 0x9E3779B97F4A7C15 + (ulong)mode;
            for (int i = 0; i < blocks.Length; i++)
            {
                next ^= next << 13; next ^= next >> 7; next ^= next << 17;
                blocks[i] = i % 2 == 0 ? (next >> 6 << 6 | (uint)(i / 2 % 64)) << mode + 1 | 1UL << mode : next;
            }
            return blocks;
        }

        // Hashes of what another decoder (Pillow's) makes of the same blocks; Bc7OnTheGpuTests shows where a mismatch is.
        [TestCase(0, 0x4f272d7a6e5a0f21UL)]
        [TestCase(1, 0x5240973eead46220UL)]
        [TestCase(2, 0xbdfbe7b02c55a160UL)]
        [TestCase(3, 0x4e2dd65c5e04cae2UL)]
        [TestCase(4, 0x5524f0a1dd79e56eUL)]
        [TestCase(5, 0x49dff00a6d431556UL)]
        [TestCase(6, 0x5bad2fa05bc0ad3fUL)]
        [TestCase(7, 0x559e4b4a44e61ad0UL)]
        public void EveryModeAndPartitionDecodes(int mode, ulong expected)
        {
            var blocks = Random(mode);
            var texels = stackalloc byte[64];
            ulong hash = 0xcbf29ce484222325;
            for (int b = 0; b < Blocks; b++)
            {
                Bc7Block.Decode(blocks[b * 2], blocks[b * 2 + 1], texels);
                for (int i = 0; i < 64; i++) hash = (hash ^ texels[i]) * 0x100000001b3;
            }
            Assert.AreEqual(expected.ToString("x"), hash.ToString("x"));
        }
    }

    public sealed unsafe class Bc7OnTheGpuTests
    {
        [Test]
        public void TheDecoderAgreesWithTheGpu([NUnit.Framework.Range(0, 7)] int mode)
        {
            const int width = 128, height = Bc7BlockTests.Blocks * 16 / width;
            var blocks = Bc7BlockTests.Random(mode);
            var bytes = new byte[blocks.Length * 8];
            System.Buffer.BlockCopy(blocks, 0, bytes, 0, bytes.Length);
            var texture = new Texture2D(width, height, TextureFormat.BC7, false, true) { filterMode = FilterMode.Point };
            var read = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            var target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var active = RenderTexture.active;
            try
            {
                texture.LoadRawTextureData(bytes); texture.Apply(false);
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                var seen = read.GetPixels32();
                var texels = stackalloc byte[64];
                for (int b = 0; b < Bc7BlockTests.Blocks; b++)
                {
                    Bc7Block.Decode(blocks[b * 2], blocks[b * 2 + 1], texels);
                    for (int i = 0; i < 16; i++)
                        Assert.AreEqual(seen[(b / (width / 4) * 4 + i / 4) * width + b % (width / 4) * 4 + i % 4], new Color32(texels[i * 4], texels[i * 4 + 1], texels[i * 4 + 2], texels[i * 4 + 3]), "block " + b + ", texel " + i);
                }
            }
            finally
            {
                RenderTexture.active = active; RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(texture); Object.DestroyImmediate(read);
            }
        }
    }
}
