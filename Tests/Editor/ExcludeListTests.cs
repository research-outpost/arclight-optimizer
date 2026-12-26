using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A listed texture stays listed when an earlier pass puts a copy in its place.
    internal sealed class ExcludeListTests : AvatarTests
    {
        [TestCase(false, 1024)]
        [TestCase(true, 2048)]
        public void TheSizeCapLeavesAListedTextureAlone(bool listed, int expected)
        {
            var avatar = NewAvatar();
            var texture = avatar.Picture("Skin", 2048);
            // The mesh misses a strip on each side, so the texture is cleaned but not cropped.
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(.1f, .1f, .8f, .8f)), avatar.Root.transform, avatar.Material("Skin", texture));
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            if (listed) avatar.Settings.textureSizeCapExclude.Add(texture);
            var shipped = Build(avatar).Materials.Single().mainTexture;
            Assert.AreNotSame(texture, shipped, "The texture was not replaced, so this proves nothing.");
            Assert.AreEqual(expected, shipped.width);
        }

        // A listed texture loses its second copy in memory like any other, and the cap still finds it.
        [Test]
        public void AListedTextureLosesItsReadableCopy()
        {
            var avatar = NewAvatar();
            var texture = avatar.Picture("Skin", 2048, importer => importer.isReadable = true);
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Skin", texture));
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            avatar.Settings.textureSizeCapExclude.Add(texture);
            var shipped = Build(avatar).Materials.Single().mainTexture;
            Assert.IsFalse(shipped.isReadable);
            Assert.AreEqual(2048, shipped.width);
        }
    }
}
