using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Meshes that read a texture at a point or along a line: parts coloured from a palette, meshes without real UVs. The graphics card mixes the four
    // texels around such a point, across the texture's border too when it repeats.
    internal sealed class PointUvTests : AvatarTests
    {
        private const int Size = 512, Swatch = 64;

        // Colours far apart, in swatches.
        private static Color32 Palette(int x, int y)
        {
            int i = x / Swatch + y / Swatch * (Size / Swatch);
            return Color.HSVToRGB(i * .381966f % 1, .7f, .85f);
        }

        // No two neighbours are alike.
        private static Color32 Gradient(int x, int y) => new Color32((byte)(x * 255 / (Size - 1)), (byte)(255 - y * 255 / (Size - 1)), (byte)((x + y) % 2 * 90 + 60), 255);

        // at maps each corner's place on the panel (0 to 1 on both axes) to its UV.
        private static Renderer Panel(TestAvatar avatar, Texture2D texture, Func<Vector2, Vector2> at, string shader = "Standard")
        {
            var mesh = avatar.Panel("Panel", new Vector3(0, 1, 0), .6f);
            mesh.uv = mesh.uv.Select(at).ToArray();
            EditorUtility.SetDirty(mesh);
            return avatar.Plain("Panel", mesh, avatar.Root.transform, avatar.Material("Paint", texture, shader: shader));
        }

        private static Texture Shipped(Built built) => built.All<Renderer>().Single(r => r.name == "Panel").sharedMaterial.mainTexture;
        private static string PathOf(Texture texture) => AssetDatabase.GetAssetPath(texture);

        [Test]
        public void APointKeepsTheColourTheCardMixes([Values("palette", "gradient")] string picture, [Values(TextureWrapMode.Repeat, TextureWrapMode.Clamp, TextureWrapMode.Mirror)] TextureWrapMode wrap,
            [Values(0f, .4f, .5f, 1f)] float u, [Values(0f, .5f)] float v)
        {
            var avatar = NewAvatar();
            Panel(avatar, avatar.Texture("Paint", Size, picture == "palette" ? (Func<int, int, Color32>)Palette : Gradient, i => i.wrapMode = wrap), corner => new Vector2(u, v));
            Same(avatar, shade: 0, strayPixels: 0);
        }

        // On the texture's border along a line, and where four swatches meet with triangles far smaller than a texel.
        [TestCase("line")]
        [TestCase("tiny")]
        public void AThinTriangleKeepsTheColourTheCardMixes(string shape)
        {
            var avatar = NewAvatar();
            Panel(avatar, avatar.Texture("Paint", Size, Palette), corner => shape == "line" ? new Vector2(0, corner.y) : new Vector2(.5f, .5f) + corner * 1e-4f);
            Same(avatar, shade: 1, strayPixels: 0);
        }

        // Clamp presses all beyond the border flat onto it, however large the triangle. Four textures wide, the pictures show levels whose
        // compression blocks also hold texels the line does not read, as at any island's edge, hence the one without compression.
        [TestCase(1f, 4f, TextureImporterCompression.Uncompressed)]
        [TestCase(1f, 2f, TextureImporterCompression.Compressed)]
        [TestCase(.8f, 4f, TextureImporterCompression.Compressed)]
        public void WhatClampPressesToALineKeepsItsColour(float from, float width, TextureImporterCompression compression)
        {
            var avatar = NewAvatar();
            Panel(avatar, avatar.Texture("Paint", Size, (x, y) => x < Size - 2 ? Palette(x, y) : new Color32(20, 200, 60, 255), i => { i.wrapMode = TextureWrapMode.Clamp; i.textureCompression = compression; }), corner => new Vector2(from + width * corner.x, corner.y * .5f));
            Same(avatar);
        }

        // One flat triangle's worth of points among islands that have an area.
        [Test]
        public void APointInsideANormalMeshKeepsItsColour()
        {
            var avatar = NewAvatar();
            Panel(avatar, avatar.Texture("Paint", Size, Palette), corner => corner.x < .6f ? new Vector2(.75f, .75f) : new Vector2(.2f, .2f) + corner * .1f);
            Same(avatar, shade: 1, strayPixels: 0);
        }

        [Test]
        public void AMeshWithoutUvsKeepsItsColour()
        {
            var avatar = NewAvatar();
            var mesh = Panel(avatar, avatar.Texture("Paint", Size, Palette), corner => corner).GetComponent<MeshFilter>().sharedMesh;
            mesh.uv = null;
            EditorUtility.SetDirty(mesh);
            Same(avatar, shade: 0, strayPixels: 0);
        }

        // A lower texture quality, or mipmap streaming short of memory, shows a smaller mip level. Its compression blocks also hold texels the point
        // does not read, as at any island's edge, hence the 8.
        [TestCase(1)]
        [TestCase(2)]
        public void APointKeepsItsColourAtASmallerLevel(int limit)
        {
            var avatar = NewAvatar();
            Panel(avatar, avatar.Texture("Paint", Size, Palette), corner => Vector2.zero);
            int before = QualitySettings.globalTextureMipmapLimit;
            try
            {
                var original = Build(avatar, arclight: false);
                QualitySettings.globalTextureMipmapLimit = limit;
                var expected = original.Observe();
                QualitySettings.globalTextureMipmapLimit = before;
                UnityEngine.Object.DestroyImmediate(original.Root);
                var built = Build(avatar);
                QualitySettings.globalTextureMipmapLimit = limit;
                Assert.IsNull(expected.DifferenceTo(built.Observe(), shade: 8, strayPixels: 0, changedPixels: int.MaxValue));
            }
            finally { QualitySettings.globalTextureMipmapLimit = before; }
        }

        // The half-size level looks right in every texel but the one the point reads beside its own.
        [Test]
        public void APointBetweenTwoTexelsIsNotShrunk()
        {
            var avatar = NewAvatar();
            avatar.Settings.optimizeTextures = false;
            avatar.Settings.shrinkSmoothTextures = true;
            int at = Size / 2;
            Panel(avatar, avatar.Texture("Paint", Size, (x, y) => x == at - 1 ? new Color32(0, 0, 0, 255) : x == at - 2 ? new Color32(200, 200, 200, 255) : new Color32(146, 146, 146, 255)), corner => Vector2.one * ((at + .25f) / Size));
            Assert.AreEqual(Size, Shipped(Same(avatar)).width);
        }

        // The point of palettes: it lies well inside a swatch, and only that colour has to ship.
        [Test]
        public void ASwatchStillBecomesAOneColourCopy()
        {
            var avatar = NewAvatar();
            Assume.That((bool)Shader.Find("lilToon"), "Needs lilToon.");
            avatar.Settings.optimizeTextures = false;
            Panel(avatar, avatar.Texture("Paint", Size, Palette), corner => Vector2.one * (Swatch * 1.5f / Size), "lilToon");
            Assert.AreEqual(4, Shipped(Same(avatar)).width);
        }

        [Test]
        public void TheOtherSwatchesAreStillCleared()
        {
            var avatar = NewAvatar();
            var paint = avatar.Texture("Paint", Size, Palette);
            Panel(avatar, paint, corner => Vector2.one * (Swatch * 1.5f / Size));
            var built = Same(avatar, shade: 0, strayPixels: 0);
            Assert.AreNotEqual(PathOf(paint), PathOf(Shipped(built)));
            built.Says("1 replaced or merged");
        }

        // Steps that move or cut the texture instead: points on a corner of four swatches beside an island with an area. From 1024 texels on,
        // repacking moves whole compression blocks.
        [TestCase("cropped", "Cropped 1 texture")]
        [TestCase("repacked", "Repacked 1 texture")]
        public void APointKeepsItsColourInATextureThatIs(string step, string says)
        {
            var avatar = NewAvatar();
            avatar.Settings.optimizeTextures = false;
            avatar.Settings.repackTextures = step == "repacked";
            var point = Vector2.one * (step == "cropped" ? .25f : .75f);
            var panel = Panel(avatar, avatar.Texture("Paint", 2 * Size, (x, y) => Palette(x / 2, y / 2)), corner => point);
            avatar.Plain("Island", avatar.Panel("Island", new Vector3(0, .5f, 0), .3f, uv: new Rect(.14f, .14f, .08f, .08f)), avatar.Root.transform, panel.sharedMaterial);
            Same(avatar, shade: 1, strayPixels: 0).Says(says);
        }

        // Where four swatches meet is not one colour, so no one-colour copy stands for it.
        [Test]
        public void ACornerOfFourSwatchesIsNoOneColourCopy()
        {
            var avatar = NewAvatar();
            Assume.That((bool)Shader.Find("lilToon"), "Needs lilToon.");
            Panel(avatar, avatar.Texture("Paint", Size, Palette), corner => Vector2.one * ((float)Swatch / Size), "lilToon");
            Assert.AreNotEqual(4, Shipped(Same(avatar, shade: 0, strayPixels: 0)).width);
        }
    }
}
