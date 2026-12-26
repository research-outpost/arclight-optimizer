using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class MenuIconTests : AvatarTests
    {
        private string Icons => Folder + "/Cache/MenuIcons/";

        // seed: refusals are remembered in the project's Library, so no two runs may use the same picture.
        private static Color32 Drawn(int x, int y, int size, bool cut, int seed)
        {
            var colour = TestAvatar.Picture(x, y, size);
            colour.b = (byte)(seed >> (x + y) % 24);
            colour.a = (byte)(cut && (x < 8 || y < 8) ? 0 : 255);
            return colour;
        }

        // Set to a format with alpha, like an icon once drawn with transparency.
        private TestAvatar WithIcon(out Texture2D icon, bool mipmaps, bool cut)
        {
            const int size = 128;
            int seed = Guid.NewGuid().GetHashCode();
            var avatar = NewAvatar();
            icon = avatar.Texture("Icon", size, (x, y) => Drawn(x, y, size, cut, seed), i => { i.mipmapEnabled = mipmaps; i.SetPlatformTextureSettings(WithAlpha); });
            avatar.ToggleObject("Hat", avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Hat")).gameObject);
            avatar.Descriptor.expressionsMenu.controls.Single().icon = icon;
            EditorUtility.SetDirty(avatar.Descriptor.expressionsMenu);
            return avatar;
        }

        private static TextureImporterPlatformSettings WithAlpha => new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.DXT5 };

        private static Texture2D Icon(Built built) => built.Root.GetComponent<VRCAvatarDescriptor>().expressionsMenu.controls.Single().icon;

        // Every texture asked for its size from here on.
        private static List<string> Asked()
        {
            var asked = new List<string>();
            var measure = BundleSizeEstimator.MeasureOverride;
            BundleSizeEstimator.MeasureOverride = path => { asked.Add(path); return measure(path); };
            return asked;
        }

        // Nothing about it can be made smaller without a loss.
        [Test]
        public void AnIconThatIsAsSmallAsItGetsIsNotCopied()
        {
            var avatar = WithIcon(out var icon, mipmaps: false, cut: true);
            var asked = Asked();
            Assert.AreSame(icon, Icon(Build(avatar)));
            Assert.IsEmpty(asked.Where(path => path.StartsWith(Icons, StringComparison.Ordinal)), "A copy was made to find that out.");
        }

        [Test]
        public void AnOpaqueIconIsNarrowedAndMeasuredOnce()
        {
            var avatar = WithIcon(out var icon, mipmaps: false, cut: false);
            Assert.AreEqual(TextureFormat.DXT5, icon.format);
            // Sizes are remembered under this hash: a copy changed after measuring is measured again next build.
            var measured = new Dictionary<string, string>();
            var measure = BundleSizeEstimator.MeasureOverride;
            BundleSizeEstimator.MeasureOverride = path => { if (path.Length > 0) measured[path] = AssetDatabase.GetAssetDependencyHash(path).ToString(); return measure(path); };
            var copy = Icon(Build(avatar));
            string made = AssetDatabase.GetAssetPath(copy);
            StringAssert.StartsWith(Icons, made);
            Assert.AreEqual(TextureFormat.DXT1, copy.format);
            Assert.AreEqual(AssetDatabase.GetAssetDependencyHash(made).ToString(), measured[made]);
            BundleSizeEstimator.MeasureOverride = measure;
            Assert.AreEqual(made, AssetDatabase.GetAssetPath(Icon(Build(avatar))));
        }

        // The measuring stand-in does not count mipmaps, so this copy comes out as large as its icon.
        [Test]
        public void ACopyThatIsNoSmallerIsNotMadeAgain()
        {
            var avatar = WithIcon(out var icon, mipmaps: true, cut: true);
            var asked = Asked();
            Assert.AreSame(icon, Icon(Build(avatar)));
            Assert.IsNotEmpty(asked.Where(path => path.StartsWith(Icons, StringComparison.Ordinal)), "No copy was made, so this proves nothing.");
            asked.Clear();
            Assert.AreSame(icon, Icon(Build(avatar)));
            Assert.IsEmpty(asked.Where(path => path.StartsWith(Icons, StringComparison.Ordinal)));
        }

        // Nothing can be measured in Play Mode.
        [Test]
        public void ACopyKeptUnmeasuredIsMeasuredByTheNextUpload()
        {
            var avatar = WithIcon(out var icon, mipmaps: true, cut: true);
            var measure = BundleSizeEstimator.MeasureOverride;
            BundleSizeEstimator.MeasureOverride = _ => 0;
            string made = AssetDatabase.GetAssetPath(Icon(Build(avatar)));
            StringAssert.StartsWith(Icons, made);
            BundleSizeEstimator.MeasureOverride = measure;
            Assert.AreSame(icon, Icon(Build(avatar)));
            Assert.IsTrue(File.Exists(made), "An avatar baked before can use it. The cleanup knows.");
        }

        // An Android build leaves the PC format alone.
        [Test]
        public void ACopyMadeOnAndroidIsNarrowedOnPc()
        {
            var avatar = WithIcon(out _, mipmaps: true, cut: false);
            string made = AssetDatabase.GetAssetPath(Icon(Build(avatar)));
            StringAssert.StartsWith(Icons, made);
            string guid = AssetDatabase.AssetPathToGUID(made);
            var importer = (TextureImporter)AssetImporter.GetAtPath(made);
            importer.SetPlatformTextureSettings(WithAlpha);
            importer.SaveAndReimport();
            Assert.AreEqual(TextureFormat.DXT5, AssetDatabase.LoadAssetAtPath<Texture2D>(made).format);
            var copy = Icon(Build(avatar));
            Assert.AreEqual(made, AssetDatabase.GetAssetPath(copy));
            Assert.AreEqual(TextureFormat.DXT1, copy.format);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(made), "A baked avatar loses its icon.");
        }

        // Tools draw icons during the build and leave them readable, with all levels. There is no file to import again.
        [TestCase(128, 0, 128)]
        [TestCase(128, 64, 64)]
        [TestCase(200, 64, 100)] // The next level has 50 texels, no whole number of blocks.
        public void AnIconWithoutAFileKeepsOnlyTheLevelItNeeds(int size, int cap, int expected)
        {
            var avatar = WithIcon(out _, mipmaps: true, cut: true);
            var made = Unsaved(avatar, size, true, true);
            var level = made.GetPixelData<byte>(size / expected - 1).ToArray();
            avatar.Descriptor.expressionsMenu.controls.Single().icon = made;
            avatar.Settings.menuIconCap = (MenuIconCap)cap;
            var icon = Icon(Build(avatar));
            Assert.AreEqual((expected, 1, false, made.format, made.wrapMode), (icon.width, icon.mipmapCount, icon.isReadable, icon.format, icon.wrapMode));
            CollectionAssert.AreEqual(level, icon.GetRawTextureData());
        }

        private static Texture2D Unsaved(TestAvatar avatar, int size, bool mipmaps, bool readable)
        {
            var made = new Texture2D(size, size, TextureFormat.RGBA32, mipmaps) { name = "Drawn", wrapMode = TextureWrapMode.Clamp };
            made.SetPixels32(Enumerable.Range(0, size * size).Select(i => Drawn(i % size, i / size, size, true, 7)).ToArray());
            made.Apply(true);
            made.Compress(true);
            if (!readable) made.Apply(false, true);
            return avatar.Asset(made, "Drawn");
        }

        // One as small as it gets, and one whose levels cannot be taken apart.
        [TestCase(false)]
        [TestCase(true)]
        public void AnIconWithoutAFileIsLeftAloneWhen(bool crunched)
        {
            var avatar = WithIcon(out var icon, mipmaps: true, cut: true);
            Texture2D made;
            if (crunched)
            {
                var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(icon));
                importer.isReadable = true;
                importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.DXT5Crunched });
                importer.SaveAndReimport();
                made = avatar.Asset(UnityEngine.Object.Instantiate(icon), "Drawn");
                Assert.AreEqual(TextureFormat.DXT5Crunched, made.format);
            }
            else made = Unsaved(avatar, 128, false, false);
            avatar.Descriptor.expressionsMenu.controls.Single().icon = made;
            Assert.AreEqual(AssetDatabase.GetAssetPath(made), AssetDatabase.GetAssetPath(Icon(Build(avatar))));
        }

        // Found again by what it was made from, and used only while still that.
        [TestCase("damaged")]
        [TestCase("other settings")]
        public void AnOldCopyOfAnIconWithoutAFileIsNotUsedWhen(string changed)
        {
            var avatar = WithIcon(out _, mipmaps: true, cut: true);
            var made = Unsaved(avatar, 128, true, true);
            avatar.Descriptor.expressionsMenu.controls.Single().icon = made;
            var first = Icon(Build(avatar));
            var data = first.GetRawTextureData();
            if (changed == "damaged") TextureSizeTests.Damage(AssetDatabase.GetAssetPath(first));
            else { made.ignoreMipmapLimit = !made.ignoreMipmapLimit; EditorUtility.SetDirty(made); }
            var second = Icon(Build(avatar));
            Assert.AreEqual((128, made.format, made.ignoreMipmapLimit), (second.width, second.format, second.ignoreMipmapLimit));
            CollectionAssert.AreEqual(data, second.GetRawTextureData());
        }

        // Cap and narrower format are set in one step.
        [Test]
        public void ACappedIconIsNarrowedToo()
        {
            var avatar = WithIcon(out _, mipmaps: true, cut: false);
            var icon = Icon(Build(avatar));
            var copy = CappedCopy.Make(icon, 64, dropMips: true, narrowOpaque: true, Folder + "/Cache/Test", "Test:", "cap", allowCacheSource: true, out _, out _);
            Assert.AreEqual((64, 64, TextureFormat.DXT1, 1), (copy.width, copy.height, copy.format, copy.mipmapCount));
        }
    }
}
