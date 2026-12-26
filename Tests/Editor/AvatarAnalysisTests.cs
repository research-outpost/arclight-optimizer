using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // What the passes believe about the avatar: which object a curve names, what can move.
    internal sealed class AvatarAnalysisTests : AvatarTests
    {
        private static AvatarAnalysis Analyze(TestAvatar avatar) =>
            AvatarAnalysis.Build(avatar.Root, Enumerable.Empty<KeyValuePair<object, VirtualAnimatorController>>());

        [Test]
        public void APathFindsEveryObjectItCanName()
        {
            var avatar = NewAvatar();
            var outfit = avatar.Bone("Outfit", avatar.Root.transform, Vector3.zero);
            var first = avatar.Bone("Top", outfit, Vector3.zero);
            var second = avatar.Bone("Top", outfit, Vector3.zero);
            var slash = avatar.Bone("Top/Bottom", outfit, Vector3.zero);
            var nested = avatar.Bone("Bottom", first, Vector3.zero);
            Transform[] At(string path) => AvatarAnalysis.Resolve(avatar.Root.transform, path).ToArray();
            CollectionAssert.AreEqual(new[] { avatar.Root.transform }, At(""));
            CollectionAssert.AreEqual(new[] { first, second }, At("Outfit/Top"));
            CollectionAssert.AreEquivalent(new[] { nested, slash }, At("Outfit/Top/Bottom"));
            CollectionAssert.IsEmpty(At("Outfit/To"));
            CollectionAssert.IsEmpty(At("Outfit/Top/"));
        }

        // Two props share one animator. Each path in its clip names an object of either prop, so no one path can be written for both.
        [Test]
        public void AClipTwoObjectsPlayStaysAsItIs()
        {
            var avatar = NewAvatar();
            VirtualAnimatorController Playing(VirtualClip clip)
            {
                var controller = VirtualAnimatorController.Create(new CloneContext(GenericPlatformAnimatorBindings.Instance), "Prop");
                controller.AddLayer(LayerPriority.Default, "Spin").StateMachine.AddState("Spin", clip);
                return controller;
            }
            VirtualClip Spin()
            {
                var clip = VirtualClip.Create("Spin");
                clip.SetFloatCurve(EditorCurveBinding.FloatCurve("Blade", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 1));
                return clip;
            }
            object Prop(string name)
            {
                var prop = avatar.Bone(name, avatar.Root.transform, Vector3.zero);
                avatar.Bone("Blade", prop, Vector3.zero);
                return prop.gameObject.AddComponent<Animator>();
            }
            var shared = Playing(Spin());
            var analysis = AvatarAnalysis.Build(avatar.Root, new Dictionary<object, VirtualAnimatorController>
                { { Prop("Left"), shared }, { Prop("Right"), shared }, { Prop("Own"), Playing(Spin()) } });
            CollectionAssert.AreEquivalent(new[] { "Left True", "Right True", "Own False" }, analysis.Bindings.Select(b => b.Owner.name + " " + b.Fixed));
        }

        [Test]
        public void AToggledObjectWithASlashInItsNameStays()
        {
            var avatar = NewAvatar();
            var top = avatar.Plain("Top/Bottom", avatar.Panel("Top", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Cloth", avatar.Picture("Cloth")));
            avatar.ToggleObject("Outfit", top.gameObject);
            Same(avatar);
        }

        // The empty "Outfits" object above the jacket is flattened away, which rewrites every path through it. Unity reads a missing script's curve
        // as one of MonoBehaviour, and that of a script file that now holds another class as one of that class, which NDMF refuses to write unless it
        // is a UnityEngine.Object.
        [TestCase(false)]
        [TestCase(true)]
        public void ACurveOfAMissingScriptDoesNotStopTheRewrite(bool anotherClass)
        {
            var avatar = NewAvatar();
            var outfits = avatar.Bone("Outfits", avatar.Root.transform, Vector3.zero);
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, 1, 0)), outfits, avatar.Material("Cloth", avatar.Picture("Cloth")));
            avatar.ToggleObject("Jacket", jacket.gameObject);
            foreach (var clip in avatar.Fx.animationClips)
            {
                if (anotherClass) avatar.AddMissingScriptCurve(clip, jacket.transform, AssetDatabase.FindAssets(nameof(TestAvatar) + " t:MonoScript").Single());
                else avatar.AddMissingScriptCurve(clip, jacket.transform);
                CollectionAssert.Contains(AnimationUtility.GetCurveBindings(clip).Select(b => b.type), anotherClass ? typeof(TestAvatar) : typeof(MonoBehaviour), "Unity reads the curve otherwise, so this proves nothing.");
            }
            var built = Same(avatar);
            Assert.IsNull(built.Find("Outfits"), "The container is still flattened.");
        }

        [Test]
        public void WhereARaycastPutsItsResultMoves()
        {
            var avatar = NewAvatar();
            var dot = avatar.Bone("Dot", avatar.Root.transform, Vector3.zero);
            var still = avatar.Bone("Still", avatar.Root.transform, Vector3.zero);
            avatar.Hips.gameObject.AddComponent<VRCRaycast>().ResultTransform = dot;
            var analysis = Analyze(avatar);
            Assert.IsTrue(analysis.MovesRelative(dot, still));
            Assert.IsFalse(analysis.MovesLocally(still));
        }

        [Test]
        public void EyelidBonesMove()
        {
            var avatar = NewAvatar();
            var look = avatar.Descriptor.customEyeLookSettings;
            var lids = new[] { "UpperLeft", "UpperRight", "LowerLeft", "LowerRight" }.Select(n => avatar.Bone(n, avatar.Head, Vector3.zero)).ToArray();
            look.eyelidType = VRCAvatarDescriptor.EyelidType.Bones;
            look.upperLeftEyelid = lids[0]; look.upperRightEyelid = lids[1]; look.lowerLeftEyelid = lids[2]; look.lowerRightEyelid = lids[3];
            avatar.Descriptor.customEyeLookSettings = look;
            var analysis = Analyze(avatar);
            foreach (var lid in lids) Assert.IsTrue(analysis.MovesRelative(lid, avatar.Head), lid.name);
        }

        [Test]
        public void WhatAnIkSolverRefersToMoves()
        {
            var avatar = NewAvatar();
            var hand = avatar.Bone("Hand", avatar.Root.transform, Vector3.zero);
            var solver = avatar.Bone("Solver", avatar.Root.transform, Vector3.zero);
            solver.gameObject.AddComponent<RootMotion.FinalIK.TestSolver>().bone = hand;
            var analysis = Analyze(avatar);
            Assert.IsTrue(analysis.MovesLocally(hand));
            Assert.IsTrue(analysis.MovesLocally(solver));
            Assert.IsFalse(analysis.MovesLocally(avatar.Hips));
        }

        // The default FX layer plays VRChat's proxy clips, which set mood_happy and others on a mesh named Body.
        [Test]
        public void AShapeOfTheDefaultFaceLayerStays()
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", new Vector3(0, 1, 0));
            TestAvatar.AddShape(mesh, "mood_happy", new Vector3(0, .1f, 0));
            TestAvatar.AddShape(mesh, "Unused", new Vector3(.1f, 0, 0));
            avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            var layers = avatar.Descriptor.baseAnimationLayers;
            layers[4].isDefault = true;
            layers[4].animatorController = null;
            avatar.Descriptor.baseAnimationLayers = layers;
            var body = Same(avatar).Skinned.Single().sharedMesh;
            Assert.AreEqual(1, body.blendShapeCount);
            Assert.AreEqual("mood_happy", body.GetBlendShapeName(0));
        }

        // The script file of a curve's component can hold another class by now, here one that is no component.
        [Test]
        public void ACurveOfAClassThatIsNoComponentStopsNothing()
        {
            var avatar = NewAvatar();
            var outfits = avatar.Bone("Outfits", avatar.Root.transform, Vector3.zero);
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, 1, 0)), outfits, avatar.Material("Cloth", avatar.Picture("Cloth")));
            avatar.ToggleObject("Jacket", jacket.gameObject);
            foreach (var clip in avatar.Fx.animationClips) avatar.AddMissingScriptCurve(clip, jacket.transform, NoComponent);
            Assert.IsNull(Same(avatar).Find("Outfits"), "The container is still flattened.");
        }

        private static string NoComponent => AssetDatabase.FindAssets(nameof(TestAvatar) + " t:MonoScript").Single();

        [TestCase(false)] // The layer holds nothing else.
        [TestCase(true)] // The other state leaves the curve to its default.
        public void ALayerWithACurveOfNoComponentStopsNothing(bool shows)
        {
            var avatar = NewAvatar();
            avatar.Settings.keepMmdShapes = false; // It would keep the first three FX layers as they are.
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Cloth", avatar.Picture("Cloth")));
            jacket.gameObject.SetActive(!shows);
            AnimationClip off = avatar.Clip("Off"), on = shows ? avatar.Clip("On", (jacket.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1))) : avatar.Clip("On");
            avatar.AddMissingScriptCurve(on, jacket.transform, NoComponent);
            if (!shows) avatar.AddMissingScriptCurve(off, jacket.transform, NoComponent);
            avatar.Toggle("Jacket", off, on, writeDefaults: shows);
            Assert.AreEqual(shows, Same(avatar).Fx.layers.Any(l => l.name == "Jacket"));
        }

        // Two layers of one constant clip each become one clip, without the curve that animates nothing.
        [TestCase(false)]
        [TestCase(true)]
        public void ConstantLayersWithACurveOfNoComponentFold(bool odd)
        {
            var avatar = NewAvatar();
            avatar.Settings.keepMmdShapes = false; // It would keep the first three FX layers as they are.
            foreach (string name in new[] { "Jacket", "Hat" })
            {
                var part = avatar.Plain(name, avatar.Panel(name, new Vector3(name == "Hat" ? .5f : 0, 1, 0)), avatar.Root.transform, avatar.Material(name, avatar.Picture(name)));
                part.gameObject.SetActive(false);
                var clip = avatar.Clip(name + " on", (part.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
                if (odd) avatar.AddMissingScriptCurve(clip, part.transform, NoComponent);
                avatar.Layer(name).stateMachine.AddState(name).motion = clip;
            }
            var layers = Same(avatar).Fx.layers.Select(l => l.name).ToList();
            CollectionAssert.Contains(layers, "Arclight merged layers");
            CollectionAssert.DoesNotContain(layers, "Jacket");
            CollectionAssert.DoesNotContain(layers, "Hat");
        }

        // Nothing writes the motion time, so the state always shows the clip's first moment.
        [TestCase(false)]
        [TestCase(true)]
        public void AStillMotionTimeWithACurveOfNoComponentFreezes(bool odd)
        {
            var avatar = NewAvatar();
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Cloth", avatar.Picture("Cloth")));
            jacket.gameObject.SetActive(false);
            var clip = avatar.Clip("On", (jacket.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            if (odd) avatar.AddMissingScriptCurve(clip, jacket.transform, NoComponent);
            avatar.Parameter("Time", AnimatorControllerParameterType.Float, 0, expression: false);
            var state = avatar.Layer("Jacket").stateMachine.AddState("Jacket");
            state.motion = clip;
            state.timeParameterActive = true;
            state.timeParameter = "Time";
            Assert.IsFalse(Same(avatar).Fx.layers.SelectMany(l => l.stateMachine.states).Any(s => s.state.timeParameterActive));
        }

        // An additive layer adds the difference to the pose the clip names, which a still copy would lose.
        [TestCase(true, 0)]
        [TestCase(false, .5f)]
        public void AStillMotionTimeWithAReferencePoseStays(bool otherClip, float time)
        {
            var avatar = NewAvatar();
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Cloth", avatar.Picture("Cloth")));
            AnimationClip Moved(string name, float from) => avatar.Clip(name, (jacket.transform, typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0, from, 1, 0)));
            var clip = Moved("Lean", .1f);
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.hasAdditiveReferencePose = true;
            settings.additiveReferencePoseClip = otherClip ? Moved("Rest", 0) : null;
            settings.additiveReferencePoseTime = time;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            avatar.Parameter("Time", AnimatorControllerParameterType.Float, 0, expression: false);
            var state = avatar.Layer("Jacket").stateMachine.AddState("Jacket");
            state.motion = clip;
            state.timeParameterActive = true;
            state.timeParameter = "Time";
            Assert.IsTrue(Build(avatar).Fx.layers.SelectMany(l => l.stateMachine.states).Any(s => s.state.timeParameterActive));
        }

        // After every other tool has built the avatar.
        [Test]
        public void ADeadCurveOfNoComponentGoes()
        {
            var avatar = NewAvatar();
            var jacket = avatar.Bone("Jacket", avatar.Root.transform, Vector3.zero);
            var clip = avatar.Clip("Clip", (jacket, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            avatar.AddMissingScriptCurve(clip, jacket, NoComponent);
            Assert.AreEqual(1, AnimationKeyReducer.RemoveDead(new[] { clip }, avatar.Root.transform, new HashSet<AnimationClip>(), new HashSet<Transform>()));
            Assert.AreEqual("m_IsActive", AnimationUtility.GetCurveBindings(clip).Single().propertyName);
        }

        // The speaker is switched off for good, so it goes; the pass that flattens "Outfits" asks where it is.
        [Test]
        public void ARemovedPlayAudioTargetStopsNothing()
        {
            var avatar = NewAvatar();
            avatar.Bone("Speaker", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<AudioSource>().enabled = false;
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, 1, 0)), avatar.Bone("Outfits", avatar.Root.transform, Vector3.zero), avatar.Material("Cloth", avatar.Picture("Cloth")));
            avatar.ToggleObject("Jacket", jacket.gameObject).stateMachine.states[1].state.AddStateMachineBehaviour<VRCAnimatorPlayAudio>().SourcePath = "Speaker";
            Assert.IsNull(Same(avatar).Find("Speaker"), "The speaker is still there, so this proves nothing.");
        }

        // VRCFury's components stay on the avatar until the upload strips them, after it has made what they ask for.
        [TestCase(false, 1)]
        [TestCase(true, 0)]
        public void WhatAToolThatHasBuiltStillNamesIsNotInUse(bool built, int users)
        {
            var avatar = NewAvatar();
            var plug = avatar.Plain("Plug", avatar.Panel("Plug", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Plug"));
            avatar.Hips.gameObject.AddComponent<VF.Tests.Leftover>().mesh = plug;
            if (built) avatar.Root.AddComponent<VRCFuryTest>();
            Assert.AreEqual(users, Analyze(avatar).ReferencesTo(plug).Count);
        }

        [Test]
        public void AFilterBesideASkinnedMeshHoldsItsMesh()
        {
            var avatar = NewAvatar();
            var body = avatar.Skinned("Body", avatar.Panel("Body", Vector3.up), avatar.Hips, avatar.Material("Skin", null, Color.gray));
            string Why() { var analysis = Analyze(avatar); return MeshUsers.WhyKept(MeshUsers.All(avatar.Root).Single(), analysis, mesh => true, Tie.None); }
            Assert.IsNull(Why());
            body.gameObject.AddComponent<MeshFilter>().sharedMesh = body.sharedMesh;
            Assert.AreEqual("another component uses it", Why());
        }

        // It writes no parameter, so it goes.
        [Test]
        public void ADeletedReceiverRefersToNothing()
        {
            var avatar = NewAvatar();
            var anchor = avatar.Bone("Anchor", avatar.Root.transform, Vector3.zero);
            var receiver = avatar.Hips.gameObject.AddComponent<VRCContactReceiver>();
            receiver.rootTransform = anchor;
            var analysis = Analyze(avatar);
            Assert.AreEqual(1, analysis.ReferencesTo(anchor).Count);
            PhysicsCleaner.Run(analysis, null);
            Assert.IsFalse(receiver);
            Assert.IsEmpty(Analyze(avatar).ReferencesTo(anchor));
        }

        // Poiyomi names a Rename Animated property after its material when it locks it, after this build step.
        [Test]
        public void AMaterialThatGetsANewTextureKeepsItsName()
        {
            var avatar = NewAvatar();
            var texture = avatar.Sheet("Skin", 512, .4f);
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material("Skin", texture));
            var built = Same(avatar);
            var material = built.Materials.Single();
            Assert.AreNotEqual(AssetDatabase.GetAssetPath(texture), AssetDatabase.GetAssetPath(material.mainTexture), "The texture was not replaced, so this proves nothing.");
            Assert.AreEqual(avatar.Root.GetComponentsInChildren<Renderer>(true)[0].sharedMaterial.name, material.name);
        }
    }

    // The mark VRCFury leaves on an avatar it has built. Tools are known by the names of their types.
    internal sealed class VRCFuryTest : MonoBehaviour { }
}

namespace VF.Tests
{
    internal sealed class Leftover : UnityEngine.MonoBehaviour { public UnityEngine.Renderer mesh; }
}

namespace RootMotion.FinalIK
{
    internal sealed class TestSolver : UnityEngine.MonoBehaviour { public UnityEngine.Transform bone; }
}
