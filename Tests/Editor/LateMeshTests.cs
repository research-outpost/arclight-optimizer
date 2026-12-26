using System;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // What another optimizer leaves behind goes in the last step of an upload. Each test plays that optimizer: makes a mesh or layer with one kind of
    // waste after the build has begun, and runs that step alone.
    internal sealed class LateMeshTests : AvatarTests
    {
        private static readonly Vector3 Middle = new Vector3(0, 1, 0);

        // Fails unless the avatar stays the same to anyone looking. Returns what the step said.
        private string Late(TestAvatar avatar, bool danceWorlds = false, bool fails = false, bool unread = false)
        {
            Observation Look()
            {
                var seen = new Built(avatar, avatar.Root, Folder, DateTime.UtcNow).Observe();
                avatar.Root.SetActive(true); // Looking switches every other object off.
                return seen;
            }
            var before = Look();
            var said = LateStage.Run(avatar.Root, animations: true, danceWorlds: danceWorlds);
            Assert.IsNull(before.DifferenceTo(Look()));
            if (fails) Assert.IsTrue(said.Any(line => line.Contains("the late optimization stage stopped: " + Fault.Words)), string.Join("\n", said));
            else Assert.AreEqual(unread, said.Any(line => Stopped(line)), string.Join("\n", said));
            return string.Join("\n", said);
        }

        private static Mesh Wasteful(TestAvatar avatar, string waste)
        {
            var mesh = avatar.Panel("Body", Middle);
            if (waste != "stream") mesh.tangents = null;
            switch (waste)
            {
                case "slot": mesh = avatar.Join("Body", mesh, avatar.Panel("Hat", new Vector3(0, 1.5f, 0), .2f)); mesh.tangents = null; break;
                case "empty slot": mesh.subMeshCount = 2; mesh.SetTriangles(mesh.triangles, 1); mesh.SetTriangles(new int[0], 0); break;
                case "triangle": mesh.triangles = mesh.triangles.Concat(new[] { 0, 0, 1 }).ToArray(); break;
                case "vertex": mesh = VertexDataTests.Untidy(avatar, "Body", Middle); break;
                case "delta":
                    var up = mesh.vertices.Select(v => new Vector3(0, .1f, 0)).ToArray();
                    mesh.AddBlendShapeFrame("Smile", 100, up, null, up);
                    break;
                case "frame": TestAvatar.AddFrames(mesh, "Smile", null, (50, new Vector3(0, .0625f, 0)), (75, new Vector3(0, .09375f, 0)), (100, new Vector3(0, .125f, 0))); break;
            }
            EditorUtility.SetDirty(mesh);
            return mesh;
        }

        private static SkinnedMeshRenderer Body(TestAvatar avatar, Mesh mesh)
        {
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: "Unlit/Texture"); // Reads no tangents.
            var body = VertexDataTests.Packed(avatar.Skinned("Body", mesh, avatar.Hips, Enumerable.Repeat(skin, mesh.subMeshCount).ToArray()));
            if (mesh.blendShapeCount > 0) avatar.Slider("Smile", (body.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
            return body;
        }

        // When the step fails, before or after a mesh has its new form, the avatar is whole and the upload goes on. CutTests has the slots.
        [Test]
        public void AFailureLeavesTheAvatarWhole([Values("triangle", "vertex", "stream", "delta")] string waste, [Values] bool after)
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            Body(avatar, Wasteful(avatar, waste));
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
            using (Fault.AtCalls(_ => throw new InvalidOperationException(Fault.Words), after, typeof(MeshUsers).GetMethod("Rebind", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))) Late(avatar, fails: true);
        }

        private static int Waste(string kind, SkinnedMeshRenderer body)
        {
            var mesh = body.sharedMesh;
            switch (kind)
            {
                case "slot": case "empty slot": return body.sharedMaterials.Length - 1;
                case "triangle": return (int)mesh.GetIndexCount(0) / 3 - 32;
                case "vertex": return mesh.vertexCount - 25;
                case "stream": return mesh.HasVertexAttribute(VertexAttribute.Tangent) ? 1 : 0;
                case "delta": return BlendShapeDeltaTests.Stored(mesh).Count(d => d.Tangents);
                case "frame": return mesh.GetBlendShapeFrameCount(0) - 2;
                default: throw new ArgumentException(kind);
            }
        }

        [TestCase("slot", "merged 1 submesh")]
        [TestCase("empty slot", "removed 1 empty or undrawn submesh")]
        [TestCase("triangle", "removed 1 triangle")]
        [TestCase("vertex", "2 unused or duplicate vertices")]
        [TestCase("stream", "Removed vertex streams no material reads from 1 mesh")]
        [TestCase("delta", "Removed normal and tangent deltas the mesh has no channel for from 1 blend shape frame")]
        [TestCase("frame", "Removed 1 blend shape frame that only repeated")]
        public void WasteGoes(string waste, string says)
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var body = Body(avatar, Wasteful(avatar, waste));
            Assert.Greater(Waste(waste, body), 0);
            StringAssert.Contains(says, Late(avatar));
            Assert.AreEqual(0, Waste(waste, body));
            Assert.IsTrue(AssetDatabase.Contains(body.sharedMesh), "The upload would lose the mesh.");
        }

        // A mesh made before the build is the creator's file, which nothing may write into. A copy would be uploaded beside it.
        [TestCase("slot")]
        [TestCase("empty slot")]
        [TestCase("triangle")]
        [TestCase("vertex")]
        [TestCase("stream")]
        [TestCase("delta")]
        [TestCase("frame")]
        public void TheCreatorsMeshStaysAsItIs(string waste)
        {
            var avatar = NewAvatar();
            var mesh = Wasteful(avatar, waste);
            var body = Body(avatar, mesh);
            AssetDatabase.SaveAssets();
            LateStage.BeginBuild();
            string before = EditorJsonUtility.ToJson(mesh);
            Late(avatar);
            Assert.AreSame(mesh, body.sharedMesh);
            Assert.AreEqual(before, EditorJsonUtility.ToJson(mesh));
            CollectionAssert.AreEqual(new[] { mesh }, AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(mesh)));
        }

        // The other optimizer may have made one mesh of an excluded object and others, so no mesh is touched. excluded: an object unrelated to the
        // mesh, by the list or by the old component.
        [TestCase("slot", false)]
        [TestCase("triangle", false)]
        [TestCase("vertex", false)]
        [TestCase("stream", false)]
        [TestCase("delta", false)]
        [TestCase("stream", true)]
        public void WithAnExcludedObjectEveryMeshStays(string waste, bool component)
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var body = Body(avatar, Wasteful(avatar, waste));
            var mesh = body.sharedMesh;
            if (component) avatar.Head.gameObject.AddComponent<ArclightExclude>(); else avatar.Settings.exclude.Add(avatar.Head);
            StringAssert.Contains("the avatar has excluded objects", Late(avatar));
            Assert.AreSame(mesh, body.sharedMesh);
            Assert.IsTrue(mesh.isReadable);
        }

        // VRCFury has yet to build this avatar, and what it adds can need any of this.
        [Test]
        public void AnAvatarThatIsNotFinishedKeepsItsMeshes([Values("slot", "triangle", "vertex", "stream", "delta")] string waste)
        {
            var type = TypeCache.GetTypesDerivedFrom<MonoBehaviour>().FirstOrDefault(t => t.FullName == "VF.Model.VRCFury");
            if (type == null) Assert.Ignore("The test project has no VRCFury.");
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var body = Body(avatar, Wasteful(avatar, waste));
            var mesh = body.sharedMesh;
            var fury = avatar.Bone("Fury", avatar.Root.transform, Vector3.zero).gameObject.AddComponent(type);
            type.GetField("content").SetValue(fury, Activator.CreateInstance(type.Assembly.GetType("VF.Model.Feature.Gizmo")));
            StringAssert.Contains("Clip cleanup skipped: VRCFury had not built this avatar", Late(avatar));
            Assert.AreSame(mesh, body.sharedMesh);
        }

        // Nothing can move a clip to another slot in this step.
        [Test]
        public void ASlotAClipPaintsKeepsItsNumber()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var body = Body(avatar, Wasteful(avatar, "empty slot"));
            avatar.Toggle("Dye", BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[1]", body.sharedMaterials[1]), BoneMergerTests.Swap(avatar, body, "m_Materials.Array.data[1]", avatar.Material("Red", null, Color.red)));
            Late(avatar);
            Assert.AreEqual(2, body.sharedMaterials.Length);
        }

        // --- Layers ---

        private static AnimatorState Hidden(TestAvatar avatar, string name, float weight)
        {
            var state = avatar.Layer(name, weight).stateMachine.AddState(name);
            state.motion = avatar.Clip(name, (avatar.Head, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            state.writeDefaultValues = false;
            return state;
        }

        private static string[] Layers(TestAvatar avatar) => avatar.Fx.layers.Select(l => l.name).ToArray();

        [Test]
        public void ALayerNothingRaisesGoes()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            Body(avatar, Wasteful(avatar, "stream"));
            Hidden(avatar, "Left over", 0);
            Hidden(avatar, "In use", 1);
            StringAssert.Contains("Removed 1 never-raised weight-0 animator layer", Late(avatar));
            CollectionAssert.AreEqual(new[] { "Base Layer", "In use" }, Layers(avatar));
        }

        [TestCase("Dance worlds switch it")]
        [TestCase("Its states write defaults")]
        [TestCase("It moves a bone")] // Unity writes the stored pose back at weight 0 too.
        [TestCase("It has a behaviour")]
        [TestCase("It holds more machines")]
        [TestCase("A layer control may raise it")]
        [TestCase("A seat's other controller may raise it")]
        [TestCase("The controller is the creator's")]
        public void AWeightlessLayerStaysWhen(string reason)
        {
            bool creators = reason == "The controller is the creator's";
            if (!creators) LateStage.BeginBuild();
            var avatar = NewAvatar();
            Body(avatar, Wasteful(avatar, "slot"));
            var state = Hidden(avatar, "Left over", 0);
            switch (reason)
            {
                case "Dance worlds switch it": break; // Said below.
                case "Its states write defaults": state.writeDefaultValues = true; break;
                case "It moves a bone": state.motion = avatar.Clip("Lean", (avatar.Head, typeof(Transform), "m_LocalPosition.x", TestAvatar.Still(.1f))); break;
                case "It has a behaviour": state.AddStateMachineBehaviour<VRC.SDK3.Avatars.Components.VRCAnimatorTrackingControl>(); break;
                case "It holds more machines": avatar.Fx.layers[1].stateMachine.AddStateMachine("More"); break;
                case "A seat's other controller may raise it":
                    var station = avatar.Bone("Seat", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<VRC.SDK3.Avatars.Components.VRCStation>();
                    Hidden(avatar, "Lie down", 1).motion = BoneMergerTests.Swap(avatar, station, "animatorController", AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Lying.controller"));
                    break;
                case "A layer control may raise it":
                    var control = Hidden(avatar, "Control", 1).AddStateMachineBehaviour<VRC.SDK3.Avatars.Components.VRCAnimatorLayerControl>();
                    control.layer = 1; control.goalWeight = 1;
                    break;
            }
            if (creators) { AssetDatabase.SaveAssets(); LateStage.BeginBuild(); }
            Late(avatar, reason == "Dance worlds switch it", unread: reason == "A seat's other controller may raise it");
            CollectionAssert.Contains(Layers(avatar), "Left over");
        }
    }
}
