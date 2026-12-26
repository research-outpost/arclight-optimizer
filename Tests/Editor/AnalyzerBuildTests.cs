using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Stand-ins for a tool that runs at upload before every other one, and for its cleanup. No-ops unless a test sets them.
    public sealed class UploadTool : IVRCSDKPreprocessAvatarCallback, IVRCSDKPostprocessAvatarCallback
    {
        internal static Action<GameObject> Build;
        internal static Action Cleanup;
        public int callbackOrder => -50000;
        public bool OnPreprocessAvatar(GameObject avatar) { Build?.Invoke(avatar); return true; }
        public void OnPostprocessAvatar() => Cleanup?.Invoke();
    }

    // The same, after every other tool.
    public sealed class LateUploadTool : IVRCSDKPreprocessAvatarCallback
    {
        internal static Action<GameObject> Build;
        public int callbackOrder => 50000;
        public bool OnPreprocessAvatar(GameObject avatar) { Build?.Invoke(avatar); return true; }
    }

    // The hidden build behind Check and Proof: stands for an upload and leaves the project as it was.
    internal sealed class AnalyzerBuildTests : AvatarTests
    {
        [TearDown]
        public void ResetTool() { UploadTool.Build = null; UploadTool.Cleanup = null; }

        // lilToon's hook (VRChatModule) rewrites the project's shaders for the uploading avatar.
        [Test]
        public void HooksThatRewriteProjectFilesAreLeftOutAndPutBack()
        {
            List<string> Hooks() => D4rkOrdering.PreprocessCallbacks().Cast<object>().Select(h => h.GetType().Name).ToList();
            var before = Hooks();
            CollectionAssert.Contains(before, "VRChatModule", "lilToon's hook is not registered, so this proves nothing.");
            List<string> during = null;
            UploadTool.Build = _ => during = Hooks();

            AvatarAnalyzer.WithBuilt(NewAvatar().Root, null, clone => 0);

            CollectionAssert.AreEqual(before.Where(n => n != "VRChatModule" && n != "LockMaterialsOnUpload").ToList(), during);
            CollectionAssert.AreEqual(before, Hooks());
        }

        [TestCase(false)]
        [TestCase(true)] // Reading the copy fails.
        public void TheUploadCleanupRunsOnceTheCopyIsRead(bool fails)
        {
            var order = new List<string>();
            UploadTool.Cleanup = () => order.Add("cleanup");
            int Read(GameObject clone) { order.Add("read"); return fails ? throw new InvalidOperationException("read") : 0; }
            var avatar = NewAvatar();

            if (fails) Assert.Throws<InvalidOperationException>(() => AvatarAnalyzer.WithBuilt(avatar.Root, null, Read));
            else AvatarAnalyzer.WithBuilt(avatar.Root, null, Read);

            CollectionAssert.AreEqual(new[] { "read", "cleanup" }, order);
        }

        // VRCFury's menu can leave it out of uploads; the check must follow.
        [Test]
        public void VrcfuryIsLeftOutWhenItsMenuLeavesItOutOfUploads()
        {
            const string Key = "com.vrcfury.useInUpload";
            bool Listed() => D4rkOrdering.PreprocessCallbacks().Cast<object>().Any(h => h.GetType().FullName == "VF.Hooks.VrcPreuploadHook");
            Assert.IsTrue(Listed(), "VRCFury's hook is not registered, so this proves nothing.");
            bool? during = null, willBuild = null;
            UploadTool.Build = _ => { during = Listed(); willBuild = VrcfuryInterop.WillBuildThisRun(); };
            var avatar = NewAvatar();
            try
            {
                AvatarAnalyzer.WithBuilt(avatar.Root, null, clone => 0);
                Assert.IsTrue(during == true && willBuild == true);
                SessionState.SetBool(Key, false);
                AvatarAnalyzer.WithBuilt(avatar.Root, null, clone => 0);
                Assert.IsTrue(during == false && willBuild == false);
            }
            finally { SessionState.EraseBool(Key); }
            Assert.IsTrue(Listed());
        }

        private static Finding Card(GameObject root, string key) =>
            AvatarAnalyzer.Run(root, true, out string error, out _).SingleOrDefault(f => f.Key.StartsWith(key, StringComparison.Ordinal)) is var card && error == null ? card : throw new InvalidOperationException(error);

        // The build deletes a curve or driver entry that reaches nothing, which mends neither.
        [TestCase(false)]
        [TestCase(true)] // A tool adds the object and the parameter at upload.
        public void WhatAnOptimizerDeletesStaysReported(bool added)
        {
            var avatar = NewAvatar();
            Transform hat = avatar.Bone("Hat", avatar.Root.transform, Vector3.zero), gone = avatar.Bone("Gone", avatar.Root.transform, Vector3.zero);
            AnimationClip Set(float on) => avatar.Clip("Hat " + on, (hat, typeof(GameObject), "m_IsActive", TestAvatar.Still(on)), (gone, typeof(GameObject), "m_IsActive", TestAvatar.Still(on)));
            var layer = avatar.Toggle("Hat", Set(0), Set(1));
            var driver = layer.stateMachine.states[0].state.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
            driver.parameters.Add(new VRC.SDKBase.VRC_AvatarParameterDriver.Parameter { name = "Nowhere", value = 1 });
            UnityEngine.Object.DestroyImmediate(gone.gameObject);
            if (added) UploadTool.Build = clone =>
            {
                new GameObject("Gone").transform.SetParent(clone.transform, false);
                var fx = Copied(clone, avatar);
                fx.AddParameter("Nowhere", AnimatorControllerParameterType.Float);
            };

            Assert.AreEqual(!added, Card(avatar.Root, "path|FX") != null);
            Assert.AreEqual(!added, Card(avatar.Root, "driver") != null);
        }

        // A tool can set every state to the same Write Defaults at upload.
        [TestCase(false)]
        [TestCase(true)]
        public void MixedWriteDefaultsAToolEvensOutAreNotReported(bool evened)
        {
            var avatar = NewAvatar();
            avatar.ToggleObject("Hat", avatar.Bone("Hat", avatar.Root.transform, Vector3.zero).gameObject);
            var layer = avatar.Layer("Odd");
            foreach (bool on in new[] { true, false }) layer.stateMachine.AddState("Defaults " + on).writeDefaultValues = on;
            if (evened) UploadTool.Build = clone =>
            {
                foreach (var state in Copied(clone, avatar).layers.SelectMany(l => l.stateMachine.states)) state.state.writeDefaultValues = true;
            };

            Assert.AreEqual(!evened, Card(avatar.Root, "wd|FX") != null);
            Assert.AreEqual(!evened, Card(avatar.Root, "emptywd|FX") != null);
        }

        // The off state sets nothing, so the toggle stays on. With a VRCFury mode the avatar carries its Fix Write Defaults component.
        private TestAvatar Stuck(string mode)
        {
            var avatar = NewAvatar();
            var hat = avatar.Bone("Hat", avatar.Root.transform, Vector3.zero);
            avatar.Plain("Hat mesh", avatar.Panel("Hat", Vector3.up), hat, avatar.Material("Hat"));
            avatar.Toggle("Hat", null, avatar.Clip("Hat on", (hat, typeof(GameObject), "m_IsActive", TestAvatar.Still(1))));
            if (mode == null) return avatar;
            var setting = Activator.CreateInstance(VrcfuryType("VF.Model.Feature.FixWriteDefaults"), true);
            var field = setting.GetType().GetField("mode");
            field.SetValue(setting, Enum.Parse(field.FieldType, mode));
            AddVrcfury(avatar, setting);
            return avatar;
        }

        private static Type VrcfuryType(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name)).First(t => t != null);

        private static void AddVrcfury(TestAvatar avatar, object feature)
        {
            var component = avatar.Root.AddComponent(VrcfuryType("VF.Model.VRCFury"));
            component.GetType().GetField("content").SetValue(component, feature);
        }

        // VRCFury puts a clip that sets nothing into the off state, which mends nothing. Only Write Defaults on does.
        [TestCase(null, true)]
        [TestCase("Disabled", true)]
        [TestCase("Auto", true)]
        [TestCase("ForceOff", true)]
        [TestCase("ForceOn", false)]
        public void AStuckToggleStaysReportedUntilItIsMended(string mode, bool reported) =>
            Assert.AreEqual(reported, Card(Stuck(mode).Root, "emptywd|FX") != null);

        [TestCase(null, true)]
        [TestCase("Disabled", true)]
        [TestCase("Auto", true)]
        [TestCase("ForceOff", true)]
        [TestCase("ForceOn", false)]
        public void TheUploadListNamesAStuckToggleVrcfuryLeaves(string mode, bool reported)
        {
            var avatar = Stuck(mode);
            if (mode == null) // VRCFury is there for something else; it leaves Write Defaults that agree alone.
                avatar.Root.AddComponent(VrcfuryType("VF.Model.VRCFury"));
            string list = UploadList(avatar);
            Assert.AreEqual(reported, list.Contains(StuckLine), list);
        }

        // VRCFury's MMD Compatibility turns Write Defaults on whatever Fix Write Defaults says.
        [TestCase(null)]
        [TestCase("Disabled")]
        [TestCase("ForceOff")]
        public void MmdCompatibilityMendsAStuckToggle(string mode)
        {
            var avatar = Stuck(mode);
            AddVrcfury(avatar, Activator.CreateInstance(VrcfuryType("VF.Model.Feature.MmdCompatibility"), true));
            string list = UploadList(avatar);
            StringAssert.DoesNotContain(StuckLine, list);
            Assert.IsNull(Card(avatar.Root, "emptywd|FX"), "VRCFury's own build does not mend it.");
        }

        private const string StuckLine = "Write Defaults off and no animation";

        // What an upload of this avatar writes to the console.
        private static string UploadList(TestAvatar avatar)
        {
            var lines = new List<string>();
            void Listen(string text, string stack, LogType type) => lines.Add(text);
            bool before = AnalyzerWindow.ReportOnUpload;
            Application.logMessageReceived += Listen;
            try { AnalyzerWindow.ReportOnUpload = true; D4rkOrdering.PreprocessCallbacks().OfType<IVRCSDKPreprocessAvatarCallback>().Single(h => h.GetType().Name == "AnalyzerUploadReport").OnPreprocessAvatar(avatar.Root); }
            finally { Application.logMessageReceived -= Listen; AnalyzerWindow.ReportOnUpload = before; }
            return string.Join("\n", lines);
        }

        // The copy's own FX controller, so a tool's change leaves the avatar's file alone.
        private static AnimatorController Copied(GameObject clone, TestAvatar avatar)
        {
            string path = avatar.Folder + "/Uploaded.controller";
            AssetDatabase.SaveAssets();
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(avatar.Fx), path);
            var copy = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            var descriptor = clone.GetComponent<VRCAvatarDescriptor>();
            for (int i = 0; i < descriptor.baseAnimationLayers.Length; i++)
                if (descriptor.baseAnimationLayers[i].animatorController == avatar.Fx) descriptor.baseAnimationLayers[i].animatorController = copy;
            return copy;
        }

        // Add writes to the avatar's own controller, unrelated to what a merged one lacks.
        [TestCase(true)]
        [TestCase(false)]
        public void OnlyNamesTheAvatarsOwnControllerLacksAreAdded(bool ownToo)
        {
            var avatar = NewAvatar();
            var hat = avatar.Bone("Hat", avatar.Root.transform, Vector3.zero);
            avatar.Plain("Hat", avatar.Panel("Hat", Vector3.up), hat, avatar.Material("Hat"));
            AnimationClip Set(float on) => avatar.Clip("Hat " + on, (hat, typeof(GameObject), "m_IsActive", TestAvatar.Still(on)));
            AnimationClip shown = Set(1), hidden = Set(0);
            void Reads(AnimatorController fx, string name)
            {
                fx.AddLayer(name);
                var layers = fx.layers;
                layers.Last().defaultWeight = 1; // The build removes a layer that can change nothing, and with it what it reads.
                fx.layers = layers;
                var machine = fx.layers.Last().stateMachine;
                AnimatorState a = machine.AddState("A"), b = machine.AddState("B");
                (a.motion, b.motion) = (shown, hidden);
                a.AddTransition(b).AddCondition(AnimatorConditionMode.If, 0, name);
            }
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true; // Unity logs an error whenever a tool asks such a controller for its clips.
            if (ownToo) Reads(avatar.Fx, "Own");
            UploadTool.Build = clone => Reads(Copied(clone, avatar), "Outfit");

            var card = Card(avatar.Root, "missing|FX");

            CollectionAssert.AreEqual(ownToo ? new[] { "Own" } : null, (card.Data as Fixes.Parameters)?.Names.Select(n => n.Name).ToList());
            StringAssert.Contains(ownToo ? "1 of these belong" : "All of these belong", card.Fix);
        }

        [Test]
        public void MeshesAnotherOptimizerMergedAreNotCalledSeparate()
        {
            var avatar = NewAvatar();
            avatar.Skinned("Body", avatar.Panel("Body", Vector3.up), avatar.Hips, avatar.Material("Body"));
            var whyNot = new Dictionary<string, List<string>> { ["mesh data"] = new List<string> { "Body", "Hair" }, ["lighting point"] = new List<string> { "Shoes" } };
            var apart = AvatarAnalyzer.StillApart(avatar.Root, whyNot);
            CollectionAssert.AreEqual(new[] { "mesh data" }, apart.Keys);
            CollectionAssert.AreEqual(new[] { "Body" }, apart["mesh data"]);
        }

        [Test]
        public void AFolderACrashLeftBehindIsDeletedAndNothingElse()
        {
            string id = Guid.NewGuid().ToString("N"), left = "Assets/__ArclightAnalyzer_" + id, own = "Assets/__ArclightAnalyzer_notes" + id;
            AssetDatabase.CreateFolder("Assets", System.IO.Path.GetFileName(left));
            AssetDatabase.CreateFolder("Assets", System.IO.Path.GetFileName(own));
            try
            {
                AvatarAnalyzer.DeleteLeftovers();
                Assert.IsFalse(AssetDatabase.IsValidFolder(left));
                Assert.IsTrue(AssetDatabase.IsValidFolder(own));
            }
            finally { AssetDatabase.DeleteAsset(left); AssetDatabase.DeleteAsset(own); }
        }
    }
}
