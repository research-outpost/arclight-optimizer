using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class BlendShapeFreezerTests : AvatarTests
    {
        private static readonly Func<Vector3, bool> Left = v => v.x < -.05f, Top = v => v.y > .95f;
        private static readonly Vector3 Up = new Vector3(0, .08f, 0), Out = new Vector3(-.1f, 0, 0);

        private static string[] Shapes(Mesh mesh) => Enumerable.Range(0, mesh.blendShapeCount).Select(mesh.GetBlendShapeName).ToArray();

        private SkinnedMeshRenderer Body(TestAvatar avatar, params string[] shapes)
        {
            var mesh = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            foreach (string shape in shapes) TestAvatar.AddShape(mesh, shape, Up, Top);
            return avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
        }

        private static AnimationClip Shape(TestAvatar avatar, string name, params (Component Target, Type Type, string Property, float Value)[] values) =>
            avatar.Clip(name, Array.ConvertAll(values, v => (v.Target.transform, v.Type, v.Property, TestAvatar.Still(v.Value))));

        // A hat with shape keys and no armature. Unity warns that a skinned mesh with neither bones nor shapes may not be drawn.
        [Test]
        public void AMeshWithoutBonesKeepsAShape()
        {
            var avatar = NewAvatar();
            var hat = avatar.Panel("Hat", new Vector3(0, 1.4f, 0));
            TestAvatar.AddShape(hat, "Tall", Up, Top);
            TestAvatar.AddShape(hat, "Wide", Out, Left);
            var renderer = new GameObject("Hat").AddComponent<SkinnedMeshRenderer>();
            renderer.transform.SetParent(avatar.Root.transform, false);
            renderer.sharedMesh = hat;
            renderer.sharedMaterial = avatar.Material("Felt", avatar.Picture("Felt"));
            renderer.SetBlendShapeWeight(0, 100);
            Assert.AreEqual(1, Same(avatar).Skinned.Single().sharedMesh.blendShapeCount);
        }

        // VRChat moves the shapes the descriptor names; a face tracking tool wants every shape its clips name, even one that moves nothing.
        [Test]
        public void AFaceTrackingMeshKeepsTheShapesInUse()
        {
            var avatar = NewAvatar();
            var body = Body(avatar, "Jaw", "Smile", "Spare", "Loose");
            TestAvatar.AddShape(body.sharedMesh, "Empty", Vector3.zero);
            body.SetBlendShapeWeight(2, 50);
            avatar.Toggle("Smile", Shape(avatar, "Off", (body, typeof(SkinnedMeshRenderer), "blendShape.Smile", 0), (body, typeof(SkinnedMeshRenderer), "blendShape.Empty", 0)),
                Shape(avatar, "On", (body, typeof(SkinnedMeshRenderer), "blendShape.Smile", 100), (body, typeof(SkinnedMeshRenderer), "blendShape.Empty", 100)));
            avatar.Descriptor.enableFaceTracking = true;
            avatar.Descriptor.faceTrackingMeshes = new List<SkinnedMeshRenderer> { body };
            avatar.Descriptor.faceTrackingParameterBehaviors = new List<VRCAvatarDescriptor.FaceTrackingParameterBehavior>
            {
                new VRCAvatarDescriptor.FaceTrackingParameterBehavior { targetMode = VRCAvatarDescriptor.ParameterBehaviorTargetMode.ApplyToBlendshape, targetBlendshapeName = "Jaw" },
            };
            CollectionAssert.AreEqual(new[] { "Jaw", "Smile", "Empty" }, Shapes(Same(avatar).Skinned.Single().sharedMesh));
        }

        // Particles start from the body. A shape at 0 changes no point they can start from.
        [Test]
        public void AMeshThatEmitsParticlesLosesOnlyShapesAtZero()
        {
            var avatar = NewAvatar();
            var body = Body(avatar, "Rest", "Bent");
            body.SetBlendShapeWeight(1, 50);
            var system = avatar.Bone("Sparks", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<ParticleSystem>();
            system.GetComponent<ParticleSystemRenderer>().sharedMaterial = avatar.Material("Spark", null, Color.yellow);
            var shape = system.shape;
            shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
            shape.skinnedMeshRenderer = body;
            CollectionAssert.AreEqual(new[] { "Bent" }, Shapes(Same(avatar).Skinned.Single().sharedMesh));
        }

        // Mesh Compression rounds the vertices alone, so what a shape adds stays exact only as a shape.
        [Test]
        public void ACompressedMeshLosesOnlyShapesAtZero()
        {
            var avatar = NewAvatar();
            var body = Body(avatar, "Tall", "Unused");
            body.sharedMesh = VertexDataTests.Compressed(body.sharedMesh);
            body.SetBlendShapeWeight(0, 60);
            CollectionAssert.AreEqual(new[] { "Tall" }, Shapes(Same(avatar).Skinned.Single().sharedMesh));
        }

        // A weight an old tool left past the shape's end, where VRChat stops.
        [TestCase(150)]
        [TestCase(-30)]
        public void AWeightOutsideTheShapeIsNotBaked(float weight)
        {
            bool clamped = PlayerSettings.legacyClampBlendShapeWeights;
            try
            {
                var avatar = NewAvatar();
                PlayerSettings.legacyClampBlendShapeWeights = false;
                Body(avatar, "Tall").SetBlendShapeWeight(0, weight);
                PlayerSettings.legacyClampBlendShapeWeights = true; // As the SDK sets it.
                Same(avatar);
            }
            finally { PlayerSettings.legacyClampBlendShapeWeights = clamped; }
        }

        // The body's Shrink is always on, the dress has its own Shrink, and another optimizer joins the two after the build.
        [Test]
        public void AShapeThatIsAlwaysOnDoesNotMoveAnotherMeshLater()
        {
            var optimizer = TypeCache.GetTypesDerivedFrom<MonoBehaviour>().FirstOrDefault(t => t.Name == "d4rkAvatarOptimizer");
            if (optimizer == null) Assert.Ignore("No other optimizer is installed.");
            var avatar = NewAvatar();
            var body = Body(avatar, "Shrink");
            body.SetBlendShapeWeight(0, 100);
            var mesh = avatar.Panel("Dress", new Vector3(0, .4f, .1f));
            TestAvatar.AddShape(mesh, "Shrink", Out);
            var dress = avatar.Skinned("Dress", mesh, avatar.Hips, avatar.Material("Cloth", avatar.Picture("Cloth")));
            dress.sortingOrder = 1; // Unlike the body, or Arclight joins them first.
            avatar.Toggle("Slim", Shape(avatar, "Wide", (dress, typeof(SkinnedMeshRenderer), "blendShape.Shrink", 0)),
                Shape(avatar, "Slim", (dress, typeof(SkinnedMeshRenderer), "blendShape.Shrink", 100)));
            var lamp = avatar.Plain("Lamp", avatar.Panel("Lamp", new Vector3(.6f, 1, 0), .2f), avatar.Root.transform, avatar.Material("Lamp", null, Color.red));
            avatar.Toggle("Lamp", Shape(avatar, "Dark", (lamp, typeof(MeshRenderer), "m_Enabled", 0), (body, typeof(SkinnedMeshRenderer), "blendShape.Shrink", 100)),
                Shape(avatar, "Lit", (lamp, typeof(MeshRenderer), "m_Enabled", 1), (body, typeof(SkinnedMeshRenderer), "blendShape.Shrink", 100)));
            avatar.Root.AddComponent(optimizer);

            var before = Build(avatar, arclight: false);
            var expected = before.Observe();
            UnityEngine.Object.DestroyImmediate(before.Root);
            var after = Build(avatar);
            var hook = TypeCache.GetTypesDerivedFrom<IVRCSDKPreprocessAvatarCallback>().Single(t => t.Name == "AvatarBuildHook");
            Assert.IsTrue(((IVRCSDKPreprocessAvatarCallback)Activator.CreateInstance(hook)).OnPreprocessAvatar(after.Root));
            Assert.AreEqual(1, after.Skinned.Length, "The other optimizer did not join the meshes, so this proves nothing.");
            Assert.IsNull(expected.DifferenceTo(after.Observe()));
        }

        // A shape every clip only holds where it is goes with its curves, so a face tracking tool finds no name without a shape. A clip keeps the
        // curve that sets its length.
        [Test]
        public void AFaceTrackingMeshLosesAShapeWithItsCurves()
        {
            var avatar = NewAvatar();
            var body = Body(avatar, "Smile", "Held", "Longest");
            (Transform, Type, string, AnimationCurve) Curve(string shape, AnimationCurve curve) => (body.transform, typeof(SkinnedMeshRenderer), "blendShape." + shape, curve);
            avatar.Toggle("Smile", avatar.Clip("Off", Curve("Smile", TestAvatar.Still(0)), Curve("Held", TestAvatar.Still(0)), Curve("Longest", AnimationCurve.Constant(0, 2, 0))),
                avatar.Clip("On", Curve("Smile", TestAvatar.Still(100)), Curve("Held", TestAvatar.Still(0))));
            avatar.Descriptor.enableFaceTracking = true;
            avatar.Descriptor.faceTrackingMeshes = new List<SkinnedMeshRenderer> { body };
            var built = Same(avatar);
            CollectionAssert.AreEqual(new[] { "Smile", "Longest" }, Shapes(built.Skinned.Single().sharedMesh));
            var named = built.Fx.animationClips.SelectMany(AnimationUtility.GetCurveBindings).Select(b => b.propertyName).ToList();
            CollectionAssert.DoesNotContain(named, "blendShape.Held");
            Assert.AreEqual(2, built.Fx.animationClips.Max(c => c.length));
        }
    }
}
