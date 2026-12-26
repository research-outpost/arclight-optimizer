using System;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class MaterialMergeTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0);

        private static int Merge(TestAvatar avatar) => DuplicateMaterialMerger.Merge(avatar.Root, new RuntimeAnimatorController[0], motion => false, asset => true);

        private static Material[] Shipped(TestAvatar avatar) => avatar.Root.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Distinct().ToArray();

        // Unity batches small plain meshes with one material, and the batch's object frame is the world's. AudioLink's Position mode (5) reads that
        // frame.
        [TestCase(0, 1)]
        [TestCase(5, 2)]
        public void PlainMeshesWhoseShaderReadsTheObjectKeepAMaterialEach(int audioLinkMode, int materials)
        {
            var avatar = NewAvatar();
            Material Gem(string name)
            {
                var gem = avatar.Material(name, null, Color.gray, "lilToon");
                gem.SetFloat("_UseAudioLink", 1);
                gem.SetFloat("_AudioLinkUVMode", audioLinkMode);
                return gem;
            }
            avatar.Plain("Left", avatar.Panel("Left", Left), avatar.Head, Gem("Gem L"));
            avatar.Plain("Right", avatar.Panel("Right", Right), avatar.Head, Gem("Gem R"));
            Assert.AreEqual(2 - materials, Merge(avatar));
            Assert.AreEqual(materials, Shipped(avatar).Length);
        }

        // The trail keeps its material whatever happens, so that one must be the keeper.
        [Test]
        public void TheMaterialATrailAlsoUsesIsTheOneKept()
        {
            var avatar = NewAvatar();
            Material one = avatar.Material("One", null, Color.gray), two = avatar.Material("Two", null, Color.gray);
            avatar.Skinned("Left", avatar.Panel("Left", Left), avatar.Hips, one);
            avatar.Skinned("Right", avatar.Panel("Right", Right), avatar.Hips, two);
            avatar.Bone("Trail", avatar.Hips, Vector3.zero).gameObject.AddComponent<TrailRenderer>().sharedMaterial = two;
            Assert.AreEqual(1, Merge(avatar));
            CollectionAssert.AreEqual(new[] { two }, Shipped(avatar));
        }

        // Two lights with identical cookies share the excluded light's, which stays as it is.
        [Test]
        public void AnExcludedLightKeepsItsCookie()
        {
            var avatar = NewAvatar();
            Light Lamp(string name)
            {
                var light = avatar.Bone(name, avatar.Head, Vector3.up).gameObject.AddComponent<Light>();
                light.type = LightType.Spot;
                light.cookie = avatar.Texture(name, 64, (x, y) => TestAvatar.Picture(x, y, 64), importer =>
                {
                    importer.textureType = TextureImporterType.Cookie;
                    importer.wrapMode = TextureWrapMode.Clamp;
                });
                return light;
            }
            Light free = Lamp("Free"), listed = Lamp("Listed");
            avatar.Settings.exclude.Add(listed.transform);
            var lights = Build(avatar).All<Light>();
            Assert.AreEqual(2, lights.Length);
            Assert.IsTrue(lights.All(light => light.cookie == listed.cookie));
        }
    }
}
