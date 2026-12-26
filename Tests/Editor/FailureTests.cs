using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Contact.Components;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Breaks a build everywhere it can break. The avatar must look, sound and move like the original, source files stay untouched, the upload goes
    // on, and NDMF's window says that something stopped.
    internal sealed class FailureTests : AvatarTests
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        // An avatar that gives most passes something to do.
        private TestAvatar Busy(bool options)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", avatar.Sheet("Skin", 512, .4f));
            var cloth = avatar.Material("Cloth", avatar.Sheet("Cloth", 256, .4f), shader: "lilToon");
            var metal = avatar.Material("Metal", avatar.Texture("Metal", 64, (x, y) => new Color32(90, 90, 110, 255)));
            var part = new Rect(0, 0, .4f, .4f);

            // Body: a shape that never moves, and two that always move together.
            var body = avatar.Panel("Body", new Vector3(0, .8f, 0), uv: part);
            foreach (var (name, move) in new[] { ("Thin", .02f), ("Smile", .05f), ("Cheeks", .03f) }) TestAvatar.AddShape(body, name, new Vector3(0, 0, move), v => v.y > .8f);
            var bodyRenderer = avatar.Skinned("Face", body, new[] { avatar.Hips, avatar.Head }, v => new BoneWeight { boneIndex0 = v.y > .8f ? 1 : 0, weight0 = 1 }, skin);
            bodyRenderer.SetBlendShapeWeight(0, 60);
            var ramp = AnimationCurve.Linear(0, 0, 1 / 60f, 100);
            avatar.Slider("Smile", (bodyRenderer.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", ramp), (bodyRenderer.transform, typeof(SkinnedMeshRenderer), "blendShape.Cheeks", ramp));
            // Two pieces of clothing that merge, one toggled with its tail, whose PhysBone ends in a bone that only marks a point.
            foreach (var (name, x) in new[] { ("Coat", -.3f), ("Hair", .3f) })
                avatar.Skinned(name, avatar.Panel(name, new Vector3(x, 1.3f, 0), .3f, uv: part), avatar.Hips, cloth);
            Transform tail = avatar.Bone("Tail", avatar.Hips, new Vector3(.3f, 0, 0)), tip = avatar.Bone("Tip", tail, new Vector3(0, -.2f, 0));
            avatar.Bone("End", tip, new Vector3(0, -.1f, 0));
            avatar.PhysBone(tail);
            var tailRenderer = avatar.Skinned("Tail mesh", avatar.Panel("Tail mesh", new Vector3(.3f, .7f, 0), .3f, uv: part), new[] { tail, tip }, v => new BoneWeight { boneIndex0 = v.y < .6f ? 1 : 0, weight0 = 1 }, cloth);
            avatar.ToggleObject("Tail", tailRenderer.gameObject);
            // Plain meshes in an empty folder object, a light, an object nothing uses.
            var folder = avatar.Bone("Buttons", avatar.Head, Vector3.zero);
            foreach (float x in new[] { -.1f, .1f }) avatar.Plain("Button " + x, avatar.Panel("Button " + x, new Vector3(x, 1.6f, .05f), .1f, 1), folder, metal);
            avatar.ToggleObject("Lamp", avatar.Bone("Lamp", avatar.Head, new Vector3(0, .4f, .2f)).gameObject.AddComponent<Light>().gameObject);
            avatar.Bone("Leftover", avatar.Hips, Vector3.zero);
            avatar.Bone("Sensor", avatar.Hips, Vector3.zero).gameObject.AddComponent<VRCContactReceiver>();
            // Two copies of one sound, the same on both sides.
            foreach (string name in new[] { "Voice", "Voice copy" })
                avatar.Speaker(name, avatar.Head, avatar.Sound(name, TestAvatar.Voice, i => i.defaultSampleSettings = new AudioImporterSampleSettings { loadType = AudioClipLoadType.DecompressOnLoad, compressionFormat = AudioCompressionFormat.PCM }));
            foreach (string name in new[] { "One", "Two" })
                avatar.Descriptor.expressionsMenu.controls.Add(new VRCExpressionsMenu.Control { name = name, type = VRCExpressionsMenu.Control.ControlType.Button, parameter = new VRCExpressionsMenu.Control.Parameter { name = "Tail" }, icon = avatar.Picture("Icon " + name.Length, 256) });
            EditorUtility.SetDirty(avatar.Descriptor.expressionsMenu);
            if (options)
            {
                var s = avatar.Settings;
                s.unifiedBounds = s.trimMeshPrecision = s.removeTransparentTriangles = s.repackTextures = s.shrinkSmoothTextures = s.compactTextures = s.narrowOpaqueTextures = s.compressAudio = s.thinDances = s.keepOscParameters = true;
                s.textureSizeCap = TextureSizeCap.Size1024; s.writeDefaults = WriteDefaults.AllOff;
            }
            return avatar;
        }

        // Builds the avatar once for every fault. The names of what went wrong are collected, so that one run shows every place.
        private void Every(TestAvatar avatar, bool options, IEnumerable<(string Name, Func<Fault> Arm)> faults, bool told = true)
        {
            LogAssert.ignoreFailingMessages = true;
            var plain = Build(avatar, arclight: false);
            var expected = plain.Observe();
            Object.DestroyImmediate(plain.Root);
            var wrong = new List<string>();
            int count = -1;
            // First unbroken: what differs then is not the fault's doing.
            foreach (var (name, arm) in faults.Prepend(("nothing", (Func<Fault>)null)))
            {
                Built built = null;
                try
                {
                    AssetDatabase.DeleteAsset(Folder + "/Cache"); // Every build does all the work.
                    using (arm?.Invoke()) built = Build(avatar, stops: arm == null ? null : "");
                    count++;
                }
                catch (Exception e) { wrong.Add(name + ": " + e.Message.Trim()); continue; }
                string difference = options ? expected.DifferenceTo(built.Observe(), 1e-3f, 40, 400, 4000, .2) : expected.DifferenceTo(built.Observe());
                if (difference != null) wrong.Add(name + ": the avatar changed. " + difference);
                foreach (string error in Reported()) if (error != "NonFatal") wrong.Add(name + ": NDMF would stop the upload (" + error + ").");
                if (arm != null && (told || name.StartsWith("cancel")) && ReportStops.Read(built.Report).Count == 0) wrong.Add(name + ": the top of the report does not say what did not run.");
                if (!told && arm != null && Reported().Any()) wrong.Add(name + ": NDMF's window says that a step stopped, and none did.");
                if (told && arm != null && !Reported().Any()) wrong.Add(name + ": NDMF's window says nothing. The report: " + string.Join(" / ", built.Report.Split('\n').Where(l => l.Contains("stopped") || l.Contains("skipped"))));
                if (ChangedSources() is string changed) wrong.Add(name + ": source assets changed: " + changed);
                Object.DestroyImmediate(built.Root);
            }
            Assert.Greater(count, 0, "Nothing was broken.");
            Assert.IsEmpty(wrong, string.Join("\n\n", wrong));
        }

        // Severity of everything Arclight put in NDMF's window for the last build.
        private static List<string> Reported() => InTheWindow().Select(e => e.Severity.ToString()).ToList();

        internal static List<IError> InTheWindow()
        {
            var reports = (System.Collections.IEnumerable)typeof(ErrorReport).GetField("Reports", Any).GetValue(null);
            var last = reports.Cast<ErrorReport>().LastOrDefault();
            if (last == null) return new List<IError>();
            var errors = (System.Collections.IEnumerable)typeof(ErrorReport).GetProperty("Errors", Any).GetValue(last); // Its type is of an assembly the tests do not see.
            return errors.Cast<ErrorContext>().Select(e => e.TheError).ToList();
        }

        private static void Break() => throw new InvalidOperationException(Fault.Words);

        // Steps a build of the avatar takes. Not the two that only name a whole pass: they start outside its catch.
        private List<string> Steps(TestAvatar avatar)
        {
            var names = new List<string>();
            using (Fault.AtSteps(n => { if (n != null && n != "Texture pass" && n != "Cropping" && !names.Contains(n)) names.Add(n); })) Object.DestroyImmediate(Build(avatar).Root);
            return names;
        }

        // Between two steps the avatar must be whole.
        [TestCase(false)]
        [TestCase(true)]
        public void AFailureAtTheStartOfAnyStep(bool options)
        {
            var avatar = Busy(options);
            Every(avatar, options, Steps(avatar).Select(step => (step, (Func<Fault>)(() => Fault.AtSteps(n => { if (n == step) Break(); })))));
        }

        // In the middle of a step, too: when a copy is recorded, a mesh goes on a renderer, a clip is written.
        [TestCase("ReplacementRegistry.Register", false)]
        [TestCase("ReplacementRegistry.Register", true)]
        [TestCase("MeshUsers.Rebind", false)]
        [TestCase("AnimationSnapshot.Inventory", false)]
        [TestCase("AnimationRewriter.Open", false)]
        [TestCase("AnimationRewriter+Clip.Set", false)]
        [TestCase("TextureSizeCapPass.Repoint", true)]
        [TestCase("MenuIconMerger.Repoint", true)]
        [TestCase("Edit+Look.On", true)]
        [TestCase("TemporaryMaterialSubstituter.ReapplyAfterControllerCommit", false)]
        public void AFailureInTheMiddle(string where, bool options) => Everywhere(where, options, told: true);

        // Nothing on the avatar depends on these, so the Console is enough.
        [TestCase("MeshReadWrite.Record")]
        [TestCase("OptimizationLog.Capture")]
        [TestCase("CacheCleanup.Schedule")]
        [TestCase("BuildTimings.Summary")]
        public void AFailureOfTheBookkeeping(string where) => Everywhere(where, false, told: false);

        private void Everywhere(string where, bool options, bool told)
        {
            string[] names = where.Split('.');
            var method = typeof(TextureOptimizerPlugin).Assembly.GetType("ResearchOutpost.AvatarTextureOptimizer.Editor." + names[0], true).GetMethods(Any).First(m => m.Name == names[1] && !m.IsAbstract);
            var avatar = Busy(options);
            int calls = 0;
            using (Fault.AtCalls(_ => calls++, true, method)) Object.DestroyImmediate(Build(avatar).Root);
            Every(avatar, options, Enumerable.Range(1, calls).Select(n => (where + " " + n, (Func<Fault>)(() => { int at = 0; return Fault.AtCalls(_ => { if (++at == n) Break(); }, true, method); }))), told);
        }

        // Without the list of what to leave alone, everything has to be left alone.
        [Test]
        public void WhenTheExclusionsCannotBeReadNothingIsTouched()
        {
            LogAssert.ignoreFailingMessages = true;
            var avatar = Busy(false);
            string Parts(GameObject root) => string.Join("\n", root.GetComponentsInChildren<Renderer>(true).Select(r => r.name + " " + MeshUsers.Of(r).name + " " + MeshUsers.Of(r).vertexCount + " " + string.Join(",", r.sharedMaterials.Select(m => m.name))));
            var plain = Build(avatar, arclight: false);
            string expected = Parts(plain.Root);
            Object.DestroyImmediate(plain.Root);
            avatar.Root.SetActive(true);
            var copy = Object.Instantiate(avatar.Root);
            using (Fault.AtCalls(_ => Break(), true, typeof(Exclusions).GetMethod("Record", Any))) AvatarProcessor.ProcessAvatar(copy);
            Assert.AreEqual(expected, Parts(copy));
            CollectionAssert.AreEqual(new[] { "NonFatal" }, Reported());
            string report = System.IO.File.ReadAllText(new System.IO.DirectoryInfo(Folder + "/Cache").GetFiles("ArclightTextureOptimizer_*.txt").Single().FullName);
            StringAssert.Contains("changed nothing on this avatar", ReportStops.Read(report).Single());
        }

        // Proof cannot compare then, and "Apply on Build" is not the reason.
        [Test]
        public void ProofSaysThatTheExclusionsCannotBeRead()
        {
            LogAssert.ignoreFailingMessages = true;
            var avatar = Busy(false);
            using (Fault.AtCalls(_ => Break(), true, typeof(Exclusions).GetMethod("Record", Any)))
                StringAssert.Contains("changed nothing on this avatar", Assert.Throws<InvalidOperationException>(() => Proof.Run(avatar.Root)).Message);
        }

        // A step that stops while it puts its copies on the avatar says that none is there.
        [TestCase("no texture was compacted", "Compact", "TextureSizeCapPass")]
        [TestCase("no texture was shrunk", "Shrunk", "TextureSizeCapPass")]
        [TestCase("textures kept their authored size", "Capped", "TextureSizeCapPass")]
        [TestCase("the menu kept its icons", "MenuIcons", "MenuIconMerger")]
        public void WhatAStoppedStepSaysIsTrue(string says, string copies, string where)
        {
            LogAssert.ignoreFailingMessages = true;
            var avatar = NewAvatar();
            avatar.Settings.optimizeTextures = false;
            avatar.Settings.compactTextures = copies == "Compact";
            avatar.Settings.shrinkSmoothTextures = copies == "Shrunk";
            if (copies == "Capped") avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            var picture = copies == "Compact" ? avatar.Texture("Skin", 512, TextureSizeTests.Grain) : copies == "Shrunk" ? TextureSizeTests.Smooth(avatar, "Skin") : avatar.Picture("Skin", copies == "Capped" ? 2048 : 64);
            avatar.ToggleObject("Hat", avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Hat", picture)).gameObject);
            // The cap also moves an icon that is a texture of the avatar.
            avatar.Descriptor.expressionsMenu.controls.Single().icon = copies == "Capped" ? picture : avatar.Picture("Icon", 128, i =>
                i.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.DXT5 }));
            EditorUtility.SetDirty(avatar.Descriptor.expressionsMenu);
            List<string> Copies(Built built) => built.Materials.Select(m => m.mainTexture).Append(built.Root.GetComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>().expressionsMenu.controls.Single().icon)
                .Select(AssetDatabase.GetAssetPath).Where(path => path.StartsWith(Folder + "/Cache/" + copies + "/", StringComparison.Ordinal)).ToList();

            var method = typeof(TextureOptimizerPlugin).Assembly.GetType("ResearchOutpost.AvatarTextureOptimizer.Editor." + where, true).GetMethods(Any).First(m => m.Name == "Repoint");
            int calls = 0, said = 0;
            using (Fault.AtCalls(_ => calls++, true, method)) Assert.IsNotEmpty(Copies(Build(avatar)), "The step has nothing to do, so this proves nothing.");
            for (int n = 1; n <= calls; n++)
            {
                int at = 0;
                Built built;
                using (Fault.AtCalls(_ => { if (++at == n) Break(); }, true, method)) built = Build(avatar, stops: "");
                if (!ReportStops.Read(built.Report).Any(line => line.Contains(says))) continue;
                said++;
                Assert.IsEmpty(Copies(built));
            }
            Assert.Greater(said, 0, "The step never stopped.");
        }

        // Proof must not praise a copy on which Arclight gave up.
        [Test]
        public void ProofSaysThatAStepStopped()
        {
            LogAssert.ignoreFailingMessages = true;
            var avatar = NewAvatar();
            avatar.Plain("Panel", avatar.Panel("Panel", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Panel")).probeAnchor = avatar.Hips;
            using (Fault.AtSteps(n => { if (n == "MenuIconMerger") Break(); })) StringAssert.Contains("did not do all its work", ProofWindow.Verdict(Proof.Run(avatar.Root)));
            StringAssert.DoesNotContain("did not do all its work", ProofWindow.Verdict(Proof.Run(avatar.Root)));
        }

        // Cancel, each time the progress window asks. Whoever cancels knows it: only the report has to say what is missing.
        [Test]
        public void ACancelAtAnyMoment()
        {
            var method = typeof(OptimizationProgress).GetMethod("Update", Any);
            var avatar = Busy(true);
            int calls = 0;
            bool Asks(object window) => (bool)typeof(OptimizationProgress).GetField("cancellable", Any).GetValue(window);
            using (Fault.AtCalls(window => { if (Asks(window)) calls++; }, false, method)) Object.DestroyImmediate(Build(avatar).Root);
            int every = Math.Max(1, calls / 25);
            Every(avatar, true, Enumerable.Range(1, calls).Where(n => n % every == 0).Select(n => ("cancel " + n, (Func<Fault>)(() => { int at = 0; return Fault.AtCalls(window => { if (Asks(window) && ++at == n) throw new OperationCanceledException("Texture optimization cancelled."); }, false, method); }))), told: false);
        }
    }
}
