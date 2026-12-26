using System;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // The passes that run again after d4rk, on this build's assets. Made after BeginBuild: the build's; before: the creator's.
    internal sealed class LateStageTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0), Top = new Vector3(0, 1.5f, 0);

        private static SkinnedMeshRenderer[] Skinned(TestAvatar avatar) => avatar.Root.GetComponentsInChildren<SkinnedMeshRenderer>(true);

        // Hair and Coat merge. A pet has its own Animator, whose clip says "Hair" and means the pet's.
        [Test]
        public void AClipOfAnotherAnimatorKeepsItsPaths()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, skin);
            avatar.Skinned("Hair", avatar.Panel("Hair", Right), avatar.Hips, skin);
            var pet = avatar.Bone("Pet", avatar.Root.transform, Vector3.zero);
            var mesh = avatar.Panel("Pet hair", Top);
            TestAvatar.AddShape(mesh, "Wag", new Vector3(0, .1f, 0));
            var hair = avatar.Skinned("Hair", mesh, avatar.Hips, skin);
            hair.transform.SetParent(pet, false);
            var clip = new AnimationClip();
            var wag = EditorCurveBinding.FloatCurve("Hair", typeof(SkinnedMeshRenderer), "blendShape.Wag");
            AnimationUtility.SetEditorCurve(clip, wag, AnimationCurve.Linear(0, 0, 1, 100));
            avatar.Asset(clip, "Wag");
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Pet.controller");
            controller.layers[0].stateMachine.AddState("Wag").motion = clip;
            pet.gameObject.AddComponent<Animator>().runtimeAnimatorController = controller;

            LateStage.Run(avatar.Root);

            Assert.AreEqual(2, Skinned(avatar).Length, "Hair and Coat did not merge, so this proves nothing.");
            CollectionAssert.AreEqual(new[] { wag }, AnimationUtility.GetCurveBindings(clip));
            Assert.AreSame(hair, AnimationUtility.GetAnimatedObject(pet.gameObject, wag));
        }

        // The same toy in both hands, each with its own Animator playing the one clip.
        [Test]
        public void TwoPropsThatPlayOneClipDoNotStopTheMerge()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, skin);
            avatar.Skinned("Hair", avatar.Panel("Hair", Right), avatar.Hips, skin);
            var clip = new AnimationClip();
            var spin = EditorCurveBinding.FloatCurve("Ears", typeof(SkinnedMeshRenderer), "blendShape.Wag");
            AnimationUtility.SetEditorCurve(clip, spin, AnimationCurve.Linear(0, 0, 1, 100));
            avatar.Asset(clip, "Wag");
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Toy.controller");
            controller.layers[0].stateMachine.AddState("Wag").motion = clip;
            foreach (string hand in new[] { "Left toy", "Right toy" })
                avatar.Bone(hand, avatar.Root.transform, Vector3.zero).gameObject.AddComponent<Animator>().runtimeAnimatorController = controller;

            LateStage.Run(avatar.Root);

            Assert.AreEqual(1, Skinned(avatar).Length);
            CollectionAssert.AreEqual(new[] { spin }, AnimationUtility.GetCurveBindings(clip));
        }

        // No other optimizer ran here, so none can have left the clips.
        [Test]
        public void DuplicateClipsAreNotBlamedOnAnotherOptimizer()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var lamp = avatar.Bone("Lamp", avatar.Root.transform, Vector3.zero);
            AnimationClip Lit(string name) => avatar.Clip(name, (lamp, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            avatar.Toggle("Lamp", Lit("One"), Lit("Two"));
            string merged = LateStage.Run(avatar.Root, duplicates: true).Single(line => line.Contains("Merged 0 duplicate materials and 1 duplicate animation clip"));
            StringAssert.DoesNotContain("d4rk", merged);
        }

        // A manual bake asks for the late stage, which never comes; the next upload has the same name.
        [Test]
        public void ARequestOfAnEarlierBuildIsForgotten()
        {
            GameObject baked = new GameObject("Avatar(Clone)"), upload = new GameObject("Avatar(Clone)");
            new Settings { MergeDuplicates = true, TrimMeshPrecision = true }.Hand(baked);
            var first = TypeCache.GetTypesDerivedFrom<IVRCSDKPreprocessAvatarCallback>().Single(t => t.Name == "OwnershipSnapshotHook");
            Assert.IsTrue(((IVRCSDKPreprocessAvatarCallback)Activator.CreateInstance(first, true)).OnPreprocessAvatar(upload));
            Assert.IsNull(Settings.Take(upload));
        }

        // A recompile between NDMF and the late stage wipes statics, and the avatar gets another instance ID.
        [Test]
        public void TheSettingsSurviveADomainReload()
        {
            GameObject before = new GameObject("Avatar(Clone)"), after = new GameObject("Avatar(Clone)");
            new Settings { MergeDuplicates = true, AudioQuality = .3f }.Hand(before);
            Assert.IsNull(Settings.Take(new GameObject("Another")));
            var taken = Settings.Take(after);
            Assert.IsTrue(taken != null && taken.MergeDuplicates && !taken.Animations && taken.AudioQuality == .3f);
            Assert.IsNull(Settings.Take(before), "They are for one build.");
        }

        // Both draw the same material and one swaps it: once they are one mesh, the two slots must stay two.
        [Test]
        public void ASlotThatChangesItsMaterialStaysApartAfterTheMerge()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            Material skin = avatar.Material("Skin", null, Color.gray), red = avatar.Material("Red", null, Color.red);
            avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, skin);
            var hair = avatar.Skinned("Hair", avatar.Panel("Hair", Right), avatar.Hips, skin);
            AnimationClip Paint(string name, Material material)
            {
                var clip = new AnimationClip();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(hair.transform), typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = material } });
                return avatar.Asset(clip, name);
            }
            AnimationClip off = Paint("Skin", skin), on = Paint("Red", red);
            avatar.Toggle("Dye", off, on);

            LateStage.Run(avatar.Root);

            var only = Skinned(avatar).Single();
            Assert.AreEqual(2, only.sharedMesh.subMeshCount);
            var binding = AnimationUtility.GetObjectReferenceCurveBindings(on).Single();
            Assert.AreSame(only, AnimationUtility.GetAnimatedObject(avatar.Root, binding));
            int slot = int.Parse(binding.propertyName.Split('[', ']')[1]);
            var painted = only.sharedMesh.GetIndices(slot).Select(i => only.sharedMesh.vertices[i].x).ToList();
            Assert.Greater(painted.Min(), 0, "The toggle paints the coat.");
        }

        // A merged mesh is saved beside its host's, so the creator's cannot host. The next one can.
        [Test]
        public void AGroupWhoseFirstMeshIsTheCreatorsStillMerges()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            var bought = avatar.Panel("Coat", Left);
            avatar.Skinned("Coat", bought, avatar.Hips, skin);
            AssetDatabase.SaveAssets();
            LateStage.BeginBuild();
            avatar.Skinned("Hair", avatar.Panel("Hair", Right), avatar.Hips, skin);
            string before = EditorJsonUtility.ToJson(bought);

            LateStage.Run(avatar.Root);

            Assert.AreEqual(1, Skinned(avatar).Length);
            Assert.AreEqual(50, Skinned(avatar)[0].sharedMesh.vertexCount);
            Assert.AreEqual(before, EditorJsonUtility.ToJson(bought));
            CollectionAssert.AreEqual(new[] { bought }, AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(bought)));
        }

        // An unsaved merge would be lost in the upload: without its file the meshes stay apart, and the user is told.
        [Test]
        public void AMergeThatCannotBeSavedIsTakenBackAndTold()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            var meshes = new[] { avatar.Panel("Coat", Left), avatar.Panel("Hair", Right) };
            avatar.Skinned("Coat", meshes[0], avatar.Hips, skin);
            avatar.Skinned("Hair", meshes[1], avatar.Hips, skin);
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
            var save = TypeCache.GetTypesDerivedFrom<IVRCSDKPreprocessAvatarCallback>().Single(t => t.Name == "PostOptimizerMerge").Assembly
                .GetType("ResearchOutpost.AvatarTextureOptimizer.Editor.LateStage", true).GetMethod("SaveBeside", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);

            System.Collections.Generic.List<string> said;
            using (Fault.AtCalls(_ => throw new InvalidOperationException(Fault.Words), false, save)) said = LateStage.Run(avatar.Root);

            CollectionAssert.AreEquivalent(meshes, Skinned(avatar).Select(r => r.sharedMesh));
            Assert.AreEqual(1, said.Count(line => line.Contains("the late optimization stage stopped: " + Fault.Words)), string.Join("\n", said));
        }

        // The root "Body" can only host, and a creator's mesh cannot. The other two still merge.
        [Test]
        public void ABodyThatIsTheCreatorsDoesNotStopTheOthers()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Body", avatar.Panel("Body", Top), avatar.Hips, skin);
            AssetDatabase.SaveAssets();
            LateStage.BeginBuild();
            avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, skin);
            avatar.Skinned("Hair", avatar.Panel("Hair", Right), avatar.Hips, skin);

            LateStage.Run(avatar.Root);

            CollectionAssert.AreEquivalent(new[] { "Body", "Coat" }, Skinned(avatar).Select(r => r.name));
        }
    }
}
