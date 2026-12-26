using System;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Shapes that always move together become one shape, and only then.
    internal sealed class BlendShapeMergerTests : AvatarTests
    {
        private static readonly Func<Vector3, bool> Left = v => v.x < -.05f, Top = v => v.y > .95f;

        // Two shapes moved by one slider, up to the given weights.
        private int ShapesLeft(float first, float second, Action<Mesh> addSecond, Action<Mesh> addFirst = null)
        {
            var avatar = NewAvatar();
            var body = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            if (addFirst != null) addFirst(body); else TestAvatar.AddShape(body, "First", new Vector3(0, .08f, 0), Top);
            addSecond(body);
            var renderer = avatar.Skinned("Body", body, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            avatar.Slider("Both", (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.First", AnimationCurve.Linear(0, 0, 1, first)),
                (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.Second", AnimationCurve.Linear(0, 0, 1, second)));
            return Same(avatar).Skinned[0].sharedMesh.blendShapeCount;
        }

        private static void Second(Mesh mesh) => TestAvatar.AddShape(mesh, "Second", new Vector3(-.1f, 0, 0), Left);

        [Test]
        public void ShapesAtTheSameStrengthBecomeOne() => Assert.AreEqual(1, ShapesLeft(100, 100, Second));

        [Test]
        public void ShapesAtAFixedRatioBecomeOne() => Assert.AreEqual(1, ShapesLeft(100, 50, Second));

        // Clips of the old Animation component stay as they are, so shapes they name do too.
        [Test]
        public void ShapesAnOldAnimationNamesStayApart()
        {
            var avatar = NewAvatar();
            var body = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            TestAvatar.AddShape(body, "First", new Vector3(0, .08f, 0), Top);
            Second(body);
            var renderer = avatar.Skinned("Body", body, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            var up = AnimationCurve.Linear(0, 0, 1, 100);
            var both = new[] { "First", "Second" }.Select(shape => (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape." + shape, up)).ToArray();
            avatar.Slider("Both", both);
            var old = avatar.Clip("Old", both);
            old.legacy = true;
            var player = avatar.Root.AddComponent<Animation>();
            player.playAutomatically = false;
            player.clip = old;
            var built = Same(avatar);
            Assert.AreEqual(2, built.Skinned[0].sharedMesh.blendShapeCount);
            built.Says("a blend shape animation on it is legacy");
        }

        // At half strength the second shape stops at its first frame, which does not equal half of its last.
        [Test]
        public void ShapesWithSeveralFramesAtARatioStayApart()
        {
            void First(Mesh mesh) => TestAvatar.AddFrames(mesh, "First", Top, (50, new Vector3(0, .02f, 0)), (100, new Vector3(0, .08f, 0)));
            void Other(Mesh mesh) => TestAvatar.AddFrames(mesh, "Second", Left, (50, new Vector3(-.1f, 0, 0)), (100, new Vector3(0, .1f, 0)));
            Assert.AreEqual(2, ShapesLeft(100, 50, Other, First));
        }

        // Both reach 100 at the slider's end, one gradually and one all at once.
        [Test]
        public void AShapeThatSnapsStaysApartFromOneThatFades()
        {
            var snaps = new AnimationCurve(new Keyframe(0, 0, 0, float.PositiveInfinity), new Keyframe(1, 100, float.PositiveInfinity, 0));
            Assert.AreEqual(2, ShapesOnOneSlider(AnimationCurve.Linear(0, 0, 1, 100), snaps));
        }

        // A key that holds its value does so whether it is stepped or flat.
        [TestCase(0, float.PositiveInfinity)]
        [TestCase(float.PositiveInfinity, 0)]
        public void SteppedAndFlatKeysThatHoldBecomeOne(float first, float second)
        {
            AnimationCurve Up(float tangent) => new AnimationCurve(new Keyframe(0, 0, tangent, 200), new Keyframe(.5f, 100, 200, tangent), new Keyframe(1, 100, tangent, tangent));
            Assert.AreEqual(1, ShapesOnOneSlider(Up(first), Up(second)));
        }

        private int ShapesOnOneSlider(AnimationCurve first, AnimationCurve second)
        {
            var avatar = NewAvatar();
            var body = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            TestAvatar.AddShape(body, "First", new Vector3(0, .08f, 0), Top);
            Second(body);
            var renderer = avatar.Skinned("Body", body, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            avatar.Slider("Both", (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.First", first), (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.Second", second));
            return Same(avatar).Skinned[0].sharedMesh.blendShapeCount;
        }

        // Stored at 1/100, drawn at 100. A tenth of the second shape's movement is less than Unity stores, but 0.5 mm to see. Hidden: the slider also
        // takes the outfit from almost no size to full.
        [TestCase(.00005f, false, 2)]
        [TestCase(.0005f, false, 1)]
        [TestCase(.00005f, true, 2)]
        [TestCase(.0005f, true, 1)]
        public void AMovementTooSmallToStoreIsNotLost(float move, bool hidden, int shapes)
        {
            var avatar = NewAvatar();
            var outfit = avatar.Bone("Outfit", avatar.Hips, Vector3.zero);
            var body = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            body.vertices = Array.ConvertAll(body.vertices, v => v / 100);
            body.RecalculateBounds();
            TestAvatar.AddShape(body, "First", new Vector3(0, .0008f, 0), v => v.y > .0095f);
            TestAvatar.AddShape(body, "Second", new Vector3(-move, 0, 0), v => v.x < -.0005f);
            var renderer = avatar.Skinned("Body", body, outfit, avatar.Material("Skin", avatar.Picture("Skin")));
            body.bindposes = new[] { outfit.worldToLocalMatrix * Matrix4x4.Scale(Vector3.one * 100) };
            float start = hidden ? .001f : 1;
            outfit.localScale = Vector3.one * start;
            (Transform, Type, string, AnimationCurve) Size(string axis) => (outfit, typeof(Transform), "m_LocalScale." + axis, AnimationCurve.Linear(0, start, 1, 1));
            avatar.Slider("Both", (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.First", AnimationCurve.Linear(0, 0, 1, 100)),
                (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.Second", AnimationCurve.Linear(0, 0, 1, 10)), Size("x"), Size("y"), Size("z"));
            Assert.AreEqual(shapes, Same(avatar).Skinned[0].sharedMesh.blendShapeCount);
        }

        // Sliders in one Direct tree, each always on. A shape only one moves keeps the range that slider gives it.
        [Test]
        public void AStackOfSlidersIsReadLikeSliders() => Assert.AreEqual(1, StackedShapesLeft(_ => { }));

        // Both sliders move both shapes at the same ratio. Together they push the first past its range, where VRChat stops it, while the second still
        // moves.
        [Test]
        public void ShapesTwoSlidersOfAStackAddToStayApart()
        {
            bool clamped = UnityEditor.PlayerSettings.legacyClampBlendShapeWeights;
            UnityEditor.PlayerSettings.legacyClampBlendShapeWeights = true; // As the SDK sets it.
            try { Assert.AreEqual(2, StackedShapesLeft(_ => { }, bothMoveBoth: true)); }
            finally { UnityEditor.PlayerSettings.legacyClampBlendShapeWeights = clamped; }
        }

        // The menu can change the weight that keeps the stack on.
        [Test]
        public void AStackWithAWeightTheMenuChangesIsASum() =>
            Assert.AreEqual(2, StackedShapesLeft(avatar => avatar.Parameter("Weight", AnimatorControllerParameterType.Float, 1)));

        private int StackedShapesLeft(Action<TestAvatar> prepare, bool bothMoveBoth = false)
        {
            var avatar = NewAvatar();
            prepare(avatar);
            var body = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            TestAvatar.AddShape(body, "First", new Vector3(0, .08f, 0), Top);
            Second(body);
            TestAvatar.AddShape(body, "Third", new Vector3(.05f, 0, 0), v => v.x > .3f);
            var shape = avatar.Skinned("Body", body, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"))).transform;
            AnimationClip Pose(string name, params (string Shape, float Weight)[] values) =>
                avatar.Clip(name, Array.ConvertAll(values, v => (shape, typeof(SkinnedMeshRenderer), "blendShape." + v.Shape, TestAvatar.Still(v.Weight))));
            avatar.SliderStack("Weight", ("Cry", Pose("Cry 0", ("First", 0), ("Second", 0)), Pose("Cry 1", ("First", 100), ("Second", 50))),
                bothMoveBoth ? ("Grin", Pose("Grin 0", ("First", 0), ("Second", 0)), Pose("Grin 1", ("First", 100), ("Second", 50)))
                    : ("Grin", Pose("Grin 0", ("Third", 0)), Pose("Grin 1", ("Third", 50))));
            int left = Same(avatar).Skinned[0].sharedMesh.blendShapeCount;
            return bothMoveBoth ? left : left - 1; // The third shape stays by itself, or goes when nothing moves it.
        }

        // VRChat clamps the first shape at 100 while the second still moves.
        [Test]
        public void ShapesDrivenPastTheirRangeAtARatioStayApart()
        {
            bool clamped = UnityEditor.PlayerSettings.legacyClampBlendShapeWeights;
            UnityEditor.PlayerSettings.legacyClampBlendShapeWeights = true; // As the SDK sets it.
            try { Assert.AreEqual(2, ShapesLeft(200, 100, Second)); }
            finally { UnityEditor.PlayerSettings.legacyClampBlendShapeWeights = clamped; }
        }
    }
}
