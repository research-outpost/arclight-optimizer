using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // While part of the animation is unknown, it may still show, move or shape anything, so everything has to be there.
    internal sealed class StandDownTests : AvatarTests
    {
        // Nothing on the avatar uses the hat, the shape or the ear; what Arclight cannot see does.
        private static TestAvatar Unused(TestAvatar avatar)
        {
            var skin = avatar.Material("Skin", avatar.Picture("Skin"));
            var ear = avatar.Bone("Ear", avatar.Head, Vector3.zero);
            var body = avatar.Panel("Body", new Vector3(0, 1, 0));
            TestAvatar.AddShape(body, "Grow", new Vector3(0, .1f, 0), v => v.x > 0);
            avatar.Skinned("Body", body, new[] { avatar.Hips, ear }, v => new BoneWeight { boneIndex0 = v.y > 1 ? 1 : 0, weight0 = 1 }, skin);
            avatar.Skinned("Coat", avatar.Panel("Coat", new Vector3(.3f, .6f, 0), .2f), new[] { avatar.Hips, ear }, v => new BoneWeight { boneIndex0 = v.y > .6f ? 1 : 0, weight0 = 1 }, skin);
            avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, 0), .2f), avatar.Head, skin).gameObject.SetActive(false);
            return avatar;
        }

        // What it does later.
        private static Observation Used(Built built)
        {
            foreach (string name in new[] { "Hat", "Body", "Coat", "Ear" }) Assert.IsNotNull(built.Find(name), name + " is gone.");
            built.Find("Hat").gameObject.SetActive(true);
            built.Find("Coat").localPosition = new Vector3(0, .05f, 0);
            built.Find("Ear").localPosition = new Vector3(0, .1f, 0);
            var body = built.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Assert.AreEqual(1, body.sharedMesh.blendShapeCount, "The shape is gone.");
            body.SetBlendShapeWeight(0, 100);
            return built.Observe();
        }

        private void EverythingIsStillThere(TestAvatar avatar, string says)
        {
            var before = Build(avatar, arclight: false);
            var expected = Used(before);
            UnityEngine.Object.DestroyImmediate(before.Root);
            var after = Build(avatar, stops: says);
            after.Says(says);
            Assert.IsNull(expected.DifferenceTo(Used(after)));
        }

        // Without this the two tests below prove nothing.
        [Test]
        public void WhatNothingUsesGoesOtherwise()
        {
            var built = Same(Unused(NewAvatar()));
            Assert.IsNull(built.Find("Hat"));
            Assert.IsNull(built.Find("Ear"));
            Assert.AreEqual(0, built.Meshes.Sum(m => m.blendShapeCount));
        }

        // A manual bake runs NDMF alone; VRCFury builds in the upload around it.
        [Test]
        public void WhatVrcfuryHasYetToUseStays()
        {
            var type = TypeCache.GetTypesDerivedFrom<MonoBehaviour>().FirstOrDefault(t => t.FullName == "VF.Model.VRCFury");
            if (type == null) Assert.Ignore("The test project has no VRCFury.");
            var avatar = Unused(NewAvatar());
            type.GetField("content").SetValue(avatar.Root.AddComponent(type), Activator.CreateInstance(type.Assembly.GetType("VF.Model.Feature.Gizmo")));
            EverythingIsStillThere(avatar, "VRCFury did not build this avatar before Arclight ran");
        }

        [Test]
        public void WhatAnimationThatCannotBeReadMayUseStays()
        {
            LogAssert.ignoreFailingMessages = true; // Arclight logs the exception each time it tries.
            var avatar = Unused(NewAvatar());
            avatar.Root.AddComponent<Unreadable.VRCAvatarDescriptor>();
            EverythingIsStillThere(avatar, "Arclight could not read all of this avatar's animation");
        }

        // Another tool can leave such a thing after Arclight's own build.
        [Test]
        public void TheLastStepSaysOnceThatItCouldNotReadTheAnimation()
        {
            LogAssert.ignoreFailingMessages = true;
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            foreach (string name in new[] { "Coat", "Hair" }) avatar.Skinned(name, avatar.Panel(name, Vector3.up), avatar.Hips, skin);
            avatar.Root.AddComponent<Unreadable.VRCAvatarDescriptor>();
            var said = LateStage.Run(avatar.Root, animations: true);
            Assert.AreEqual(2, avatar.Root.GetComponentsInChildren<SkinnedMeshRenderer>().Length);
            Assert.AreEqual(1, said.Count(line => line.Contains(BuildWarnings.Unread)), string.Join("\n", said));
        }

        private static class Unreadable
        {
            // A later SDK's descriptor, known by its name, that keeps the meshes it drives in a form nobody can read yet.
            internal sealed class VRCAvatarDescriptor : MonoBehaviour
            {
                public readonly bool enableFaceTracking = true;
                public readonly IEnumerable faceTrackingBlendshapesSetList = new Sealed();
            }

            private sealed class Sealed : IEnumerable
            {
                public IEnumerator GetEnumerator() => throw new NotSupportedException("Sealed on purpose.");
            }
        }
    }
}
