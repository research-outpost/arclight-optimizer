using System.Collections.Generic;
using System.IO;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

[assembly: ExportsPlugin(typeof(ResearchOutpost.AvatarTextureOptimizer.Tests.MeshReadWriteTests.LaterTool))]

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // The avatar ships no second copy of its meshes, and no tool finds a mesh it can no longer read.
    internal sealed class MeshReadWriteTests : AvatarTests
    {
        // Another mesh optimizer that NDMF happens to run after Arclight.
        internal sealed class LaterTool : Plugin<LaterTool>
        {
            internal static List<bool> Readable;
            public override string QualifiedName => "arclight-tests.later-tool";
            public override string DisplayName => "A later tool";
            protected override void Configure() => InPhase(BuildPhase.Optimizing).AfterPlugin("dev.okarin.avatar-texture-optimizer").Run("Look at the meshes", ctx =>
                Readable?.AddRange(ctx.AvatarRootObject.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(s => s.sharedMesh.isReadable)));
        }

        [Test]
        public void AToolThatRunsLaterCanReadTheMeshes()
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            TestAvatar.AddShape(mesh, "Unused", new Vector3(0, .1f, 0)); // So the build makes a mesh of its own.
            TestAvatar.AddShape(mesh, "Smile", new Vector3(0, .1f, 0)); // Without a blend shape it would stay readable.
            var body = avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", null, Color.gray));
            avatar.Slider("Smile", (body.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
            LaterTool.Readable = new List<bool>();
            try
            {
                var built = Build(avatar);
                CollectionAssert.AreEqual(new[] { true }, LaterTool.Readable);
                Assert.IsFalse(built.Skinned.Single().sharedMesh.isReadable);
                built.Says("Turned off Read/Write on 1 mesh");
            }
            finally { LaterTool.Readable = null; }
        }

        // A non-asset mesh can be the build's, or the scene's, which the avatar only borrows.
        [Test]
        public void WhenTheMeshesOfTheSceneAreNotKnownEveryMeshStaysReadable()
        {
            var avatar = NewAvatar();
            var body = avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .9f, 0), .8f), avatar.Hips, avatar.Material("Skin", null, Color.gray));
            var mesh = body.sharedMesh = Object.Instantiate(body.sharedMesh);
            try
            {
                var record = typeof(MeshReadWrite).GetMethod("Record", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                using (Fault.AtCalls(_ => throw new System.InvalidOperationException(Fault.Words), true, record)) Build(avatar, stops: "");
                Assert.IsTrue(mesh.isReadable);
            }
            finally { Object.DestroyImmediate(mesh, true); } // NDMF saves what the build still uses.
        }

        // Unity stores a plain mesh's UVs, normals and tangents as half floats once its Read/Write is off, so its texture shifts.
        [TestCase("bell")] // Skinned to one bone, and made a plain mesh by the build.
        [TestCase("hat")]
        [TestCase("hidden hat")]
        public void APlainMeshOfTheBuildShipsExactNumbers(string what)
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Hat", new Vector3(0, 1.1f, 0), .3f, 24); // Too large for dynamic batching, which spares a mesh from it.
            var lil = avatar.Material("Hat", avatar.Picture("Hat"), shader: "lilToon"); // Reads no tangents here.
            if (what == "bell") avatar.Skinned("Hat", mesh, avatar.Head, lil); else avatar.Plain("Hat", mesh, avatar.Head, lil);
            if (what == "hidden hat")
            {
                var hat = avatar.Head.GetComponentInChildren<MeshRenderer>().gameObject;
                hat.SetActive(false);
                avatar.ToggleObject("Hat", hat);
            }
            var built = Build(avatar);
            var made = built.All<MeshFilter>().Single().sharedMesh;
            Assert.AreNotSame(mesh, made);
            Assert.AreEqual("readable, Float32, Float32", Shipped(built.Root, made.name));
        }

        // The last upload step has the same rule. Of a skinned mesh Unity rounds the UVs, unless it has blend shapes.
        [TestCase("plain", "readable, Float32, Float32")]
        [TestCase("skinned and plain", "readable, Float32, Float32")]
        [TestCase("no weights", "readable, Float32, Float32")]
        [TestCase("weights alone", "readable, Float32, Float32")]
        [TestCase("shapes alone", "Float32, Float32")]
        [TestCase("weights and shapes", "Float32, Float32")]
        public void AMeshOfAnotherOptimizerShipsExactNumbers(string what, string expected)
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", new Vector3(0, 1, 0), .4f, 24);
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: "Unlit/Texture");
            bool shapes = what.Contains("shapes");
            if (shapes) TestAvatar.AddShape(mesh, "Smile", new Vector3(0, .1f, 0));
            if (what == "plain") avatar.Plain("Body", mesh, avatar.Head, skin);
            else
            {
                var body = avatar.Skinned("Body", mesh, avatar.Hips, skin);
                if (what == "no weights" || what == "shapes alone") { mesh.boneWeights = null; mesh.bindposes = new Matrix4x4[0]; body.bones = new Transform[0]; }
                if (shapes) avatar.Slider("Smile", (body.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
                if (what == "skinned and plain") avatar.Plain("Copy", mesh, avatar.Head, skin);
            }
            EditorUtility.SetDirty(mesh);
            LateStage.Run(avatar.Root, animations: true);
            Assert.AreEqual(expected, Shipped(avatar.Root, MeshUsers.Of(avatar.Root.GetComponentsInChildren<Renderer>().First()).name));
        }

        // As stored in a bundle: whether readable, and the formats of its UVs and normals.
        private string Shipped(GameObject root, string mesh)
        {
            // A plain mesh with Read/Write off shows that this project lets Unity store half floats.
            var control = Object.Instantiate(root.GetComponentsInChildren<Renderer>(true).Select(MeshUsers.Of).First(m => m && m.name == mesh));
            control.name = "Control";
            control.ClearBlendShapes();
            control.boneWeights = null;
            using (var serialized = new SerializedObject(control))
            {
                serialized.FindProperty("m_IsReadable").boolValue = false;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            AssetDatabase.CreateAsset(control, Folder + "/Control.asset");
            var copy = Object.Instantiate(root);
            var other = new GameObject("Control", typeof(MeshFilter), typeof(MeshRenderer));
            other.transform.SetParent(copy.transform, false);
            other.GetComponent<MeshFilter>().sharedMesh = control;
            string prefab = Folder + "/Shipped.prefab", folder = "Temp/ArclightMeshes-" + System.Guid.NewGuid().ToString("N");
            PrefabUtility.SaveAsPrefabAsset(copy, prefab);
            Object.DestroyImmediate(copy);
            Directory.CreateDirectory(folder);
            AssetBundle bundle = null;
            try
            {
                Assert.IsTrue(BuildPipeline.BuildAssetBundles(folder, new[] { new AssetBundleBuild { assetBundleName = "meshes", assetNames = new[] { prefab } } }, BuildAssetBundleOptions.None, BuildTarget.StandaloneWindows64));
                bundle = AssetBundle.LoadFromFile(folder + "/meshes");
                var meshes = bundle.LoadAllAssets<GameObject>().Single().GetComponentsInChildren<Renderer>(true).Select(MeshUsers.Of).Where(m => m).Distinct().ToList();
                string Stored(string name)
                {
                    var found = meshes.Single(m => m.name == name);
                    return (found.isReadable ? "readable, " : "") + found.GetVertexAttributeFormat(VertexAttribute.TexCoord0) + ", " + found.GetVertexAttributeFormat(VertexAttribute.Normal);
                }
                Assume.That(Stored("Control"), Is.EqualTo("Float16, Float16"), "Vertex Compression is off in this project.");
                return Stored(mesh);
            }
            finally
            {
                if (bundle) bundle.Unload(true);
                Directory.Delete(folder, true);
            }
        }
    }
}
