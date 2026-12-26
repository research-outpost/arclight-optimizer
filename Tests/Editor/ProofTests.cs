using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEngine;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // What Proof compares, and when it may not give a verdict.
    internal sealed class ProofTests : AvatarTests
    {
        [TearDown]
        public void ResetTool() => LateUploadTool.Build = null;

        private TestAvatar WithPanel()
        {
            var avatar = NewAvatar();
            // With an anchor: Poiyomi's upload hook asks once per project what to do about renderers without one.
            avatar.Plain("Panel", avatar.Panel("Panel", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Panel")).probeAnchor = avatar.Hips;
            return avatar;
        }

        // The build's progress bar is Arclight's own, and its passes keep a cancel to themselves.
        [Test]
        public void ACancelDuringTheBuildGivesNoVerdict()
        {
            int builds = 0;
            LateUploadTool.Build = _ =>
            {
                if (++builds == 2) Assert.Throws<OperationCanceledException>(() => new OptimizationProgress((detail, done, cancellable) => true, () => { }).Overall("Cropping textures", .5f));
            };
            Assert.Throws<OperationCanceledException>(() => Proof.Run(WithPanel().Root));
            Assert.AreEqual(2, builds);
        }

        [Test]
        public void ABuildWithoutArclightGivesNoVerdict()
        {
            var avatar = WithPanel();
            avatar.Settings.enabled = false;
            Assert.Throws<InvalidOperationException>(() => Proof.Run(avatar.Root));
        }

        [Test]
        public void AFinishedBuildGivesAVerdict() => StringAssert.Contains("Every pixel is identical", ProofWindow.Verdict(Proof.Run(WithPanel().Root)));

        // Equal pictures say little when Arclight did only part of its work.
        [Test]
        public void ABuildArclightStoodDownInSaysSoFirst()
        {
            int builds = 0;
            LateUploadTool.Build = _ => { if (++builds == 2) AnalyzerBuildNotes.VrcfuryStoodDown = true; };
            StringAssert.StartsWith(VrcfuryInterop.StoodDown, ProofWindow.Verdict(Proof.Run(WithPanel().Root)));
        }

        private static List<(string Name, float Value)> Tested(TestAvatar avatar, string parameter) =>
            Proof.States(avatar.Root).States.Skip(1).Where(s => s.Name.Contains("(" + parameter + " =")).Select(s => (s.Name, s.Values[parameter])).ToList();

        // A slider that starts at one end says nothing until moved.
        [TestCase(0f, false, new[] { 1f, .5f })]
        [TestCase(.5f, false, new[] { 1f, 0f })]
        [TestCase(0f, true, new[] { 1f, -1f, .5f })] // A stick moves both ways.
        public void EverySliderIsMoved(float start, bool stick, float[] values)
        {
            var avatar = NewAvatar();
            avatar.Parameter("Size", AnimatorControllerParameterType.Float, start);
            if (stick) avatar.Descriptor.expressionsMenu.controls[0].type = VRCExpressionsMenu.Control.ControlType.TwoAxisPuppet;
            CollectionAssert.AreEqual(values, Tested(avatar, "Size").Select(t => t.Value).ToList());
        }

        [Test]
        public void AToggleIsTestedAwayFromItsStart()
        {
            var avatar = NewAvatar();
            avatar.Parameter("Hat");
            avatar.Parameter("Coat", start: 1);
            Assert.AreEqual(1, Tested(avatar, "Hat").Single().Value);
            Assert.AreEqual(0, Tested(avatar, "Coat").Single().Value);
        }

        // Hand gestures always fit; the verdict owns up to what did not.
        [Test]
        public void ALargeMenuLosesItsLastStatesAndSaysSo()
        {
            var avatar = NewAvatar();
            for (int i = 0; i < Proof.MaxStates; i++) avatar.Parameter("Toggle " + i);
            var (states, skipped) = Proof.States(avatar.Root);
            Assert.AreEqual(Proof.MaxStates, states.Count);
            Assert.AreEqual(14, states.Count(s => s.Name.Contains(" hand: ")));
            Assert.AreEqual(15, skipped);
            StringAssert.Contains("15 more menu states were not compared", ProofWindow.Verdict(new Proof.Result { States = states.Count, Skipped = skipped }));
        }

        // Difference pictures are exempt from Unity's cleanup: whoever stops the comparison must free them.
        [Test]
        public void ACancelledComparisonLeavesNoPictures()
        {
            var avatar = WithPanel();
            avatar.ToggleObject("Hat", avatar.Bone("Hat", avatar.Root.transform, Vector3.zero).gameObject);
            int Pictures() => Resources.FindObjectsOfTypeAll<Texture2D>().Count(t => t.width == Proof.Size * 3 && t.height == Proof.Size);
            int before = Pictures(), most = 0;
            var recording = AvatarAnalyzer.WithBuilt(avatar.Root, null, clone => Proof.Record(clone));

            Assert.Throws<OperationCanceledException>(() => AvatarAnalyzer.WithBuilt(avatar.Root, clone => clone.transform.Find("Panel").localScale = Vector3.one * .5f, clone => Proof.Compare(recording, clone, (state, done) => (most = Pictures()) > before)));

            Assert.Greater(most, before, "No difference was found, so this proves nothing.");
            Assert.AreEqual(before, Pictures());
        }
    }
}
