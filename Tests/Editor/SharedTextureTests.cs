using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class SharedTextureTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0);

        // The trail's material is not rewritten, so its texture ships whole; a cleaned copy would come on top.
        [TestCase(false)]
        [TestCase(true)]
        public void ATextureATrailAlsoShowsIsNotUploadedTwice(bool trail)
        {
            var avatar = NewAvatar();
            var sheet = avatar.Sheet("Skin", 512, .4f);
            var patch = avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material("Skin", sheet));
            if (trail) avatar.Bone("Trail", avatar.Hips, Vector3.zero).gameObject.AddComponent<TrailRenderer>().sharedMaterial = avatar.Material("Trail", sheet);
            var built = Build(avatar);
            Assert.AreEqual(trail, built.Find(patch.name).GetComponent<MeshRenderer>().sharedMaterial.mainTexture == sheet);
            if (trail) built.Says("Also used by a particle, trail, line or another component");
        }

        // A projector draws with a material of its own.
        [TestCase(false)]
        [TestCase(true)]
        public void ATextureInAComponentsMaterialIsNotUploadedTwice(bool held)
        {
            var avatar = NewAvatar();
            var sheet = avatar.Sheet("Skin", 512, .4f);
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material("Skin", sheet));
            if (held) avatar.Bone("Lamp", avatar.Hips, Vector3.zero).gameObject.AddComponent<Projector>().material = avatar.Material("Beam", sheet);
            Assert.AreEqual(held, Build(avatar).Find("Patch").GetComponent<MeshRenderer>().sharedMaterial.mainTexture == sheet);
        }

        // A particle system takes colours and gaps from a texture it names itself.
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ATextureAParticleShapeReadsIsNotUploadedTwice(bool held, bool capped)
        {
            var avatar = NewAvatar();
            var sheet = avatar.Sheet("Skin", capped ? 2048 : 512, .4f);
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material("Skin", sheet));
            var shape = avatar.Bone("Sparks", avatar.Hips, Vector3.zero).gameObject.AddComponent<ParticleSystem>().shape;
            if (held) shape.texture = sheet;
            if (capped) { avatar.Settings.optimizeTextures = false; avatar.Settings.textureSizeCap = TextureSizeCap.Size1024; }
            Assert.AreEqual(held, Build(avatar).Find("Patch").GetComponent<MeshRenderer>().sharedMaterial.mainTexture == sheet);
        }

        // Shown on the trail only by a clip: a material it swaps in, or a texture it puts into the trail's own.
        [TestCase("m_Materials.Array.data[0]")]
        [TestCase("material._MainTex")]
        public void ATextureAClipPutsOnATrailIsNotUploadedTwice(string property)
        {
            var avatar = NewAvatar();
            var sheet = avatar.Sheet("Skin", 512, .4f);
            var patch = avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material("Skin", sheet));
            var trail = avatar.Bone("Trail", avatar.Hips, Vector3.zero).gameObject.AddComponent<TrailRenderer>();
            trail.sharedMaterial = avatar.Material("Plain", avatar.Picture("Plain", 64));
            AnimationClip Show(string name, Object value)
            {
                var clip = new AnimationClip();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(trail.transform), typeof(TrailRenderer), property),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = value } });
                return avatar.Asset(clip, name);
            }
            bool texture = property == "material._MainTex";
            avatar.Toggle("Dye", Show("Dye off", texture ? (Object)trail.sharedMaterial.mainTexture : trail.sharedMaterial), Show("Dye on", texture ? (Object)sheet : avatar.Material("Dyed", sheet)));
            Assert.AreSame(sheet, Build(avatar).Find(patch.name).GetComponent<MeshRenderer>().sharedMaterial.mainTexture);
        }

        // Textures of one material are cropped together; a small one the trail also shows does not hold back a large one.
        [TestCase(false)]
        [TestCase(true)]
        public void ASmallTextureATrailAlsoShowsDoesNotStopTheCrop(bool trail)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 1024));
            var mask = avatar.Picture("Mask", 64);
            skin.SetTexture("_OcclusionMap", mask);
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(.2f, .2f, .1f, .1f)), avatar.Root.transform, skin);
            if (trail) avatar.Bone("Trail", avatar.Hips, Vector3.zero).gameObject.AddComponent<TrailRenderer>().sharedMaterial = avatar.Material("Trail", mask);
            Assert.AreEqual(512, Build(avatar).Find("Patch").GetComponent<MeshRenderer>().sharedMaterial.mainTexture.width);
        }

        // One of two identical files is also on a trail: meshes and trail can all show that one.
        [TestCase("A")]
        [TestCase("B")]
        public void TheFileATrailAlsoShowsIsTheOneKept(string onTrail)
        {
            var avatar = NewAvatar();
            Texture2D a = avatar.Picture("A"), b = avatar.Picture("B"), shown = onTrail == "A" ? a : b;
            avatar.Plain("Left", avatar.Panel("Left", Left), avatar.Root.transform, avatar.Material("Left", a));
            avatar.Plain("Right", avatar.Panel("Right", Right), avatar.Root.transform, avatar.Material("Right", b, new Color(.9f, .9f, .9f)));
            avatar.Bone("Trail", avatar.Hips, Vector3.zero).gameObject.AddComponent<TrailRenderer>().sharedMaterial = avatar.Material("Trail", shown);
            CollectionAssert.AreEqual(new[] { shown }, Build(avatar).Materials.Select(m => m.mainTexture).Distinct());
        }

        // The trail shares a mesh's material and reads all of the small texture: that material's tiling stays, even where cropping it with a large
        // texture would save more than the small one costs.
        [Test]
        public void AMaterialATrailSharesIsNotCropped()
        {
            var avatar = NewAvatar();
            var small = avatar.Picture("Small", 64);
            Material large = avatar.Material("Large", avatar.Picture("Large", 1024)), both = avatar.Material("Both", small);
            large.SetTexture("_OcclusionMap", small);
            var corner = new Rect(.2f, .2f, .1f, .1f);
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: corner), avatar.Root.transform, large);
            avatar.Plain("Badge", avatar.Panel("Badge", Right, uv: corner), avatar.Root.transform, both);
            var trail = avatar.Bone("Trail", avatar.Hips, Vector3.zero).gameObject.AddComponent<TrailRenderer>();
            trail.sharedMaterial = both;
            var shipped = Build(avatar).Find("Trail").GetComponent<TrailRenderer>().sharedMaterial;
            Assert.AreSame(small, shipped.mainTexture);
            Assert.AreEqual(Vector2.one, shipped.mainTextureScale);
        }

        // Of two identical files the first by path is kept; a list naming the other means this one too.
        [TestCase(false, TextureFormat.DXT1)]
        [TestCase(true, TextureFormat.BC7)]
        public void ATextureThatReplacesAListedOneKeepsItsFormat(bool listed, TextureFormat expected)
        {
            var avatar = NewAvatar();
            var second = Twice(avatar, 256);
            avatar.Settings.narrowOpaqueTextures = true;
            if (listed) avatar.Settings.narrowOpaqueExclude.Add(second);
            Assert.AreEqual(expected, Shipped(avatar).format);
        }

        // The smaller format shows bands where the original does not.
        [Test]
        public void TheReportNamesTheCostOfNarrowing()
        {
            var avatar = NewAvatar();
            Twice(avatar, 256);
            avatar.Settings.narrowOpaqueTextures = true;
            var built = Build(avatar);
            built.Says("Stored as DXT1 on PC, in half the space (Narrow Opaque Textures). Very smooth gradients can show bands.");
            built.DoesNotSay("leaves out only channels");
        }

        [TestCase(false, 1024)]
        [TestCase(true, 2048)]
        public void ATextureThatReplacesAListedOneKeepsItsSize(bool listed, int expected)
        {
            var avatar = NewAvatar();
            var second = Twice(avatar, 2048);
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            if (listed) avatar.Settings.textureSizeCapExclude.Add(second);
            Assert.AreEqual(expected, Shipped(avatar).width);
        }

        // Two meshes, each with a file of the same picture. Returns the one merged away.
        private static Texture2D Twice(TestAvatar avatar, int size)
        {
            Texture2D Copy(string name) => avatar.Picture(name, size, importer =>
            {
                var pc = importer.GetPlatformTextureSettings("Standalone");
                pc.overridden = true;
                pc.format = TextureImporterFormat.BC7;
                importer.SetPlatformTextureSettings(pc);
            });
            Texture2D first = Copy("A"), second = Copy("B");
            avatar.Plain("Left", avatar.Panel("Left", Left, uv: new Rect(.1f, .1f, .8f, .8f)), avatar.Root.transform, avatar.Material("Left", first));
            avatar.Plain("Right", avatar.Panel("Right", Right, uv: new Rect(.1f, .1f, .8f, .8f)), avatar.Root.transform, avatar.Material("Right", second, new Color(.9f, .9f, .9f)));
            return second;
        }

        private Texture2D Shipped(TestAvatar avatar) => (Texture2D)Build(avatar).Materials.Select(m => m.mainTexture).Distinct().Single();

        // Poiyomi finds a locked material's renamed properties by its name.
        [Test]
        public void AReplacedMaterialKeepsItsName()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Sheet("Skin", 512, .4f));
            avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, skin);
            var shipped = Build(avatar).Materials.Single();
            Assert.AreNotSame(skin, shipped, "The material was not replaced, so this proves nothing.");
            Assert.AreEqual(skin.name, shipped.name);
        }
    }
}
