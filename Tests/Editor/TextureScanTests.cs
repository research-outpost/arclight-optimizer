using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Which parts of a texture the scan finds in use, and what must not keep it from looking. The lower left part of each sheet
    // belongs to the mesh; the rest can go.
    internal sealed class TextureScanTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0);
        private static Rect Corner(float used) => new Rect(0, 0, used, used);

        private MeshRenderer Patch(TestAvatar avatar, out Texture2D sheet, float used = .4f)
        {
            sheet = avatar.Sheet("Sheet", 512, .4f);
            return avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: Corner(used)), avatar.Root.transform, avatar.Material("Skin", sheet));
        }

        private static void Replaced(Built built, Texture2D sheet) =>
            CollectionAssert.DoesNotContain(built.Materials.Select(m => AssetDatabase.GetAssetPath(m.mainTexture)), AssetDatabase.GetAssetPath(sheet));

        // The clip dates from when the patch was at the avatar's root.
        [TestCase("material._Color.b")]
        [TestCase("material._MainTex_ST.x")]
        public void ACurveOfAPathThatIsGoneStopsNothing(string property)
        {
            var avatar = NewAvatar();
            var patch = Patch(avatar, out var sheet).transform;
            var clip = avatar.Clip("Old", (patch, typeof(MeshRenderer), property, TestAvatar.Still(.5f)));
            patch.SetParent(avatar.Bone("Outfit", avatar.Root.transform, new Vector3(0, .01f, 0)), true);
            AnimationClip Green(string name, float value) => avatar.Clip(name, (patch, typeof(MeshRenderer), "material._Color.g", TestAvatar.Still(value)));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(avatar.PathOf(patch), typeof(MeshRenderer), "material._Color.g"), TestAvatar.Still(.5f)); // Or the layer does nothing and is removed.
            avatar.Toggle("Old", Green("New", 1), clip);
            Replaced(Same(avatar), sheet);
        }

        // 130 colours of four channels each. Colours have no say in which texels are read.
        [Test]
        public void ManyColourCurvesStopNothing()
        {
            var avatar = NewAvatar();
            var patch = Patch(avatar, out var sheet).transform;
            avatar.Parameter("Hue", AnimatorControllerParameterType.Float);
            var wheel = new BlendTree { name = "Hue", blendType = BlendTreeType.Simple1D, blendParameter = "Hue", useAutomaticThresholds = false };
            AssetDatabase.AddObjectToAsset(wheel, avatar.Fx);
            wheel.children = Enumerable.Range(0, 130).Select(i =>
            {
                var color = Color.HSVToRGB(i / 130f, .5f, 1);
                var clip = new AnimationClip { name = "Hue " + i };
                for (int c = 0; c < 4; c++)
                    AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Patch", typeof(MeshRenderer), "material._Color." + "rgba"[c]), TestAvatar.Still(color[c]));
                AssetDatabase.AddObjectToAsset(clip, avatar.Fx);
                return new ChildMotion { motion = clip, threshold = i / 129f, timeScale = 1 };
            }).ToArray();
            avatar.Layer("Hue").stateMachine.AddState("Hue").motion = wheel;
            Replaced(Same(avatar), sheet);
        }

        [Test]
        public void ARendererWithNoMeshFilterStopsNothing()
        {
            var avatar = NewAvatar();
            Patch(avatar, out var sheet);
            var stray = avatar.Bone("Stray", avatar.Root.transform, Vector3.zero);
            stray.gameObject.AddComponent<MeshRenderer>();
            avatar.Settings.exclude.Add(stray); // Or it is removed before the scan.
            Replaced(Same(avatar), sheet);
        }

        // Unity never draws a submesh past the last material slot.
        [Test]
        public void ASubmeshWithNoSlotStopsNothing()
        {
            var avatar = NewAvatar();
            avatar.Settings.optimizeMeshes = false; // Or the submesh is removed before the scan.
            var sheet = avatar.Sheet("Sheet", 512, .4f);
            var mesh = avatar.Join("Body", avatar.Panel("Drawn", Left, uv: Corner(.4f)), avatar.Panel("Undrawn", Right));
            avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", sheet));
            Replaced(Same(avatar), sheet);
        }

        // The stream's UVs lie in the part of the sheet the mesh itself does not use.
        [Test]
        public void AVertexStreamWithItsOwnUvsKeepsTheTexture()
        {
            var avatar = NewAvatar();
            Patch(avatar, out _).additionalVertexStreams = avatar.Panel("Stream", Left, uv: new Rect(.5f, .5f, .4f, .4f));
            Same(avatar);
        }

        // One Direct tree holds the slider, weighted by a value that is always 1.
        [Test]
        public void AStackedSliderThatMovesTheTextureIsBounded()
        {
            var avatar = NewAvatar();
            var patch = Patch(avatar, out var sheet, .3f).transform;
            AnimationClip Shift(string name, float x) => avatar.Clip(name, new[] { 1, 1, x, 0 }.Select((v, i) =>
                (patch, typeof(MeshRenderer), "material._MainTex_ST." + "xyzw"[i], TestAvatar.Still(v))).ToArray());
            avatar.SliderStack("One", ("Shift", Shift("Shift off", 0), Shift("Shift on", .1f)));
            Replaced(Same(avatar), sheet);
        }

        // Unity animates a tiling/offset for the whole renderer, starting from the first slot's material. The second slot's own offset
        // shows another quarter of its picture.
        [Test]
        public void EverySlotShowsTheFirstSlotsOffsetWhileNoClipSetsIt()
        {
            var avatar = NewAvatar();
            var body = TwoSlots(avatar, new Vector2(.5f, .5f));
            avatar.Toggle("Shift", avatar.Clip("Shift off"), avatar.Clip("Shift on", new[] { 1, 1, .5f, .5f }.Select((v, i) =>
                (body, typeof(SkinnedMeshRenderer), "material._MainTex_ST." + "xyzw"[i], TestAvatar.Still(v))).ToArray()), writeDefaults: true);
            Same(avatar);
        }

        // Unity sets the parts of a tiling/offset that have no curve to 0, so the panel shows one point at the lower border.
        [Test]
        public void APartOfATilingWithNoCurveIsZero()
        {
            var avatar = NewAvatar();
            var body = TwoSlots(avatar, new Vector2(0, .25f));
            AnimationClip Shift(string name, float x) => avatar.Clip(name, (body, typeof(SkinnedMeshRenderer), "material._MainTex_ST.z", TestAvatar.Still(x)));
            avatar.Toggle("Shift", Shift("Shift off", .6f), Shift("Shift on", .75f));
            Same(avatar);
        }

        private Transform TwoSlots(TestAvatar avatar, Vector2 secondOffset)
        {
            var mesh = avatar.Join("Body", avatar.Panel("First", Left), avatar.Panel("Second", Right, uv: Corner(.5f)));
            Material first = avatar.Material("First", avatar.Picture("First", 512)), second = avatar.Material("Second", avatar.Texture("Second", 512, (x, y) => TestAvatar.Picture(511 - x, y < 480 ? y : 0, 512), // Its lower edge carries on around the border.
                i => i.textureCompression = TextureImporterCompression.Uncompressed)); // One texel can fill the whole panel, and the padding beside it would show in its compressed block.
            second.mainTextureOffset = secondOffset;
            return avatar.Skinned("Body", mesh, avatar.Hips, first, second).transform;
        }

        // The mask type only picks which channels of the shadow mask lilToon reads.
        [Test]
        public void ASwitchThatMovesNoTextureLeavesTheCrop()
        {
            var avatar = NewAvatar();
            var sheet = avatar.Sheet("Sheet", 512, .4f);
            var patch = LilToonPatch(avatar, sheet, "_ShadowStrengthMask", avatar.Sheet("Mask", 512, .4f, i => i.sRGBTexture = false)); // Or it is merged with the sheet, and merged textures are not cropped.
            Switch(avatar, patch, "_ShadowMaskType", 2);
            var built = Same(avatar);
            Assert.Less(built.Materials.Single().mainTexture.width, sheet.width, "Not cropped.\n" + built.Report);
        }

        // As a decal, the second layer also places itself by its tiling and offset.
        [Test]
        public void ASwitchThatEndsTheCropIsNamed()
        {
            var avatar = NewAvatar();
            var patch = LilToonPatch(avatar, avatar.Sheet("Sheet", 512, .4f), "_Main2ndTex", avatar.Sheet("Layer", 512, .4f));
            Switch(avatar, patch, "_Main2ndTexIsDecal", 1);
            var built = Same(avatar);
            built.Says("an animated setting makes the shader use the tiling and offset for more than texture lookups");
            built.DoesNotSay("animated UV transform");
        }

        [Test]
        public void ATilingThatClipsHoldStillIsNamed()
        {
            var avatar = NewAvatar();
            var patch = LilToonPatch(avatar, avatar.Sheet("Sheet", 512, .4f), "_Main2ndTex", null);
            AnimationClip Set(string name, float green) => avatar.Clip(name, new[] { ("_MainTex_ST.x", 1), ("_MainTex_ST.y", 1), ("_MainTex_ST.z", 0), ("_MainTex_ST.w", 0), ("_Color.g", green) }
                .Select(c => (patch.transform, patch.GetType(), "material." + c.Item1, TestAvatar.Still(c.Item2))).ToArray());
            avatar.Toggle("Tint", Set("Tint off", 1), Set("Tint on", .5f));
            Same(avatar).Says("an animated UV transform is not cropped (its curves would have to be rewritten)");
        }

        private static MeshRenderer LilToonPatch(TestAvatar avatar, Texture2D main, string slot, Texture2D other)
        {
            Assume.That((bool)Shader.Find("lilToon"), "Needs lilToon.");
            var material = avatar.Material("Skin", main, shader: "lilToon");
            material.SetTexture(slot, other);
            material.SetFloat("_UseShadow", 1);
            material.SetFloat("_UseMain2ndTex", 1);
            EditorUtility.SetDirty(material);
            return avatar.Plain("Patch", avatar.Panel("Patch", Left, uv: new Rect(.1f, .1f, .2f, .2f)), avatar.Root.transform, material); // Off the border, or its padding goes around it.
        }

        private static void Switch(TestAvatar avatar, Renderer renderer, string property, float on)
        {
            AnimationClip Set(string name, float value) => avatar.Clip(name, (renderer.transform, renderer.GetType(), "material." + property, TestAvatar.Still(value)));
            avatar.Toggle("Switch", Set("Switch off", 0), Set("Switch on", on));
        }
    }
}
