using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.TestTools;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Report and Console must say what the build did.
    internal sealed class ReportTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0), Top = new Vector3(0, 1.5f, 0);

        [Test]
        public void AComponentBelowTheRootIsPointedOut()
        {
            var avatar = NewAvatar();
            UnityEngine.Object.DestroyImmediate(avatar.Settings);
            avatar.Hips.gameObject.AddComponent<AvatarTextureOptimizer>();
            LogAssert.Expect(LogType.Warning, new Regex("on the wrong object.*" + avatar.Hips.name));
            AvatarProcessor.ProcessAvatar(avatar.Root);
        }

        // NDMF alone runs none of the SDK's later steps, where Arclight's last stage waits.
        [Test]
        public void AManualBakeSaysWhatOnlyAnUploadDoes()
        {
            var avatar = NewAvatar();
            avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, avatar.Material("Coat", null, Color.gray));
            Build(avatar).Says("This was not an upload");
        }

        [Test]
        public void PlainMeshesInAMergeAreCounted()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            SkinnedMeshRenderer Cloth(string name, Vector3 at) => avatar.Skinned(name, avatar.Panel(name, at), new[] { avatar.Hips, avatar.Head },
                v => new BoneWeight { boneIndex0 = v.y > at.y ? 1 : 0, weight0 = 1 }, cloth);
            Cloth("Dress", Left);
            Cloth("Shoes", Right);
            avatar.Plain("Hat", avatar.Panel("Hat", Top), avatar.Head, cloth);
            Build(avatar).Says("2 skinned meshes and 1 static mesh merged into 1");
        }

        // A pass that fails late must not hide what the ones before it did.
        [Test]
        public void AFailedBuildStillTellsWhatWasDone()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Left", avatar.Panel("Left", Left), avatar.Hips, skin);
            avatar.Skinned("Right", avatar.Panel("Right", Right), avatar.Hips, skin);
            foreach (string name in new[] { "One", "Two" })
                avatar.Bone(name, avatar.Head, Vector3.zero).gameObject.AddComponent<AudioSource>().clip = Beep(name);
            var measure = BundleSizeEstimator.MeasureOverride;
            BundleSizeEstimator.MeasureOverride = path => path.EndsWith(".wav") ? throw new IOException("Broken on purpose.") : measure(path);
            LogAssert.Expect(LogType.Exception, new Regex("Broken on purpose"));
            var built = Build(avatar, stops: "stopped part-way");
            built.Says("stopped part-way");
            built.Says("merged 2 skinned meshes into 1");
            Assert.Less(built.Report.IndexOf(ReportStops.Heading), built.Report.IndexOf("Saved this build"), "The stop is not at the top.");
            StringAssert.Contains("stopped part-way", ReportStops.Read(built.Report).Single());
        }

        private static string Section(string report, string heading) =>
            Regex.Match(report.Replace("\r", ""), "^" + heading + "\n(.+\n?)*", RegexOptions.Multiline).Value;

        // Order a reader needs: what it saved, what to do, why not, what was done; each texture once.
        [Test]
        public void TheReportIsInOrderAndNamesATextureOnce()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 64), null, "Unlit/Transparent Cutout");
            avatar.Skinned("Patch", avatar.Panel("Patch", Left), avatar.Hips, skin);
            avatar.Settings.compactTextures = true;
            string report = Build(avatar).Report;

            var order = new[] { "Saved this build", ReportSections.Hints, ReportSections.Reasons, ReportSections.Textures, ReportSections.BugReport }
                .Select(h => Regex.Match(report, "^" + h, RegexOptions.Multiline)).ToList();
            Assert.IsTrue(order.All(m => m.Success), report);
            CollectionAssert.IsOrdered(order.Select(m => m.Index));
            Assert.AreEqual(1, Regex.Matches(report, Regex.Escape(skin.mainTexture.name) + @"\b.*\.png").Count, report);
            StringAssert.Contains("does not know the shader Unlit/Transparent Cutout (1 material: " + skin.name + ")", Section(report, ReportSections.Hints));
            StringAssert.Contains("Compact Textures is on and changed nothing", Section(report, ReportSections.Reasons));
            StringAssert.Contains("Timings:", Section(report, ReportSections.BugReport));
        }

        // Unsupported Shaders is worth naming only where it would let Arclight clean the texture.
        [TestCase("", true)]
        [TestCase("excluded", false)]
        [TestCase("particles", false)]
        [TestCase("cubemap, option on", false)]
        public void AnUnknownShaderIsNamedOnlyWhereTheOptionHelps(string why, bool named)
        {
            var avatar = NewAvatar();
            bool cubemap = why.StartsWith("cubemap");
            var skin = avatar.Material("Skin", cubemap ? null : avatar.Picture("Skin", 64), null, cubemap ? "Legacy Shaders/Reflective/Diffuse" : "Unlit/Transparent Cutout");
            var patch = avatar.Skinned("Patch", avatar.Panel("Patch", Left), avatar.Hips, skin);
            if (why == "excluded") avatar.Settings.exclude.Add(patch.transform);
            if (why == "particles") avatar.Bone("Sparks", avatar.Head, Vector3.zero).gameObject.AddComponent<ParticleSystem>().GetComponent<ParticleSystemRenderer>().sharedMaterial = skin;
            if (cubemap)
            {
                skin.SetTexture("_Cube", avatar.Asset(new Cubemap(16, TextureFormat.RGBA32, true), "Sky"));
                avatar.Settings.allowUnsupportedShaders = true;
            }
            Assert.AreEqual(named, Section(Build(avatar).Report, ReportSections.Hints).Contains("does not know the shader " + skin.shader.name));
        }

        // What another optimizer kept Arclight from is a reason, not something done.
        [Test]
        public void WhatAnotherOptimizerKeepsIsAReason()
        {
            Assert.AreEqual(ReportSections.Reasons, ReportSections.Of(D4rkOrdering.RanBefore));
            Assert.AreEqual(ReportSections.Reasons, ReportSections.Of(AfterOthers.MeshesKept));
        }

        // Counts are no estimate, and nothing below is worth a look when nothing was done.
        [Test]
        public void WithoutAByteFigureTheReportPromisesNone()
        {
            var log = new OptimizationLog();
            StringAssert.Contains("Saved this build: nothing that can be measured in bytes.", log.Format(null, null));
            log.AddSavings(OptimizationLog.AnimatorCategory, 0, "3 unread parameters removed");
            StringAssert.DoesNotContain("estimates", log.Format(null, null));
            log.Add(null, "Merged 3 bones.");
            StringAssert.Contains("in bytes, but see what was done below.", log.Format(null, null));
        }

        // A later optimizer drops the same shapes itself, so the upload is no smaller for it.
        [TestCase(true)]
        [TestCase(false)]
        public void MeshesAnotherOptimizerCutsGetNoFigure(bool other)
        {
            var optimizer = TypeCache.GetTypesDerivedFrom<UnityEngine.MonoBehaviour>().FirstOrDefault(t => t.Name == "d4rkAvatarOptimizer");
            if (optimizer == null) Assert.Ignore("No other optimizer is installed.");
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Body", UnityEngine.Vector3.up);
            TestAvatar.AddShape(mesh, "Unused", UnityEngine.Vector3.up);
            avatar.Skinned("Body", mesh, avatar.Hips, avatar.Material("Skin"));
            if (other) avatar.Root.AddComponent(optimizer);
            var built = Build(avatar);
            built.Says("1 blend shape baked or removed");
            if (!other) { built.Says("of mesh data, before compression."); return; }
            built.Says("Saved this build: nothing that can be measured in bytes");
            built.Says("The other optimizer on this avatar also removes unused mesh data, so what this saves can't be told.");
            built.DoesNotSay("before compression");
        }

        // Stored reasons stay as they are: users have them in their caches.
        [TestCase("Clearing unused pixels and adding the edge-extension band would not change any RGBA pixels. Original retained; no duplicate needed.", "Already clean, nothing to change", null)]
        [TestCase("No compressed-size saving: estimated candidate 45,006 bytes, original 26,121 bytes (compressed texture data). Original retained.", "By our estimate, cleaning it would not make the download smaller", "Cleaned: about 45,006 bytes. Now: 26,121 bytes.")]
        [TestCase("Fewer than 256 unused texels remain after padding; no useful output.", "The used parts and the edges around them fill almost all of it", null)]
        [TestCase("Animation references could not be inspected. Skipped; original texture retained.", "Arclight could not read all of the avatar's animations", null)]
        [TestCase("lilToon is in Assets without its package.json, so Arclight cannot tell its version. Install lilToon through the Creator Companion or ALCOM. | Material: Skin | Shader: lilToon | Shader asset: lts.shader | Texture properties: _MainTex",
            "lilToon is in Assets without its package.json, so Arclight cannot tell its version. Install lilToon through the Creator Companion or ALCOM", "Used by material Skin, slot _MainTex.")]
        [TestCase("Matcap images use view/normal-dependent sampling rather than static mesh UV coverage; original retained. | Material: Skin | Shader: lilToon | Shader asset: lts.shader | Texture properties: _MatCapTex",
            "A matcap, which can show any part of the picture", "Used by material Skin, slot _MatCapTex.")]
        [TestCase("NullReferenceException: Object reference not set to an instance of an object", "NullReferenceException: Object reference not set to an instance of an object", null)]
        public void AReasonIsToldInPlainWords(string stored, string heading, string details)
        {
            Assert.AreEqual(heading, TextureReasons.Plain(stored));
            Assert.AreEqual(details, TextureReasons.Details(stored, heading));
        }

        // The last stage writes into a finished report.
        [Test]
        public void ALateLineGoesWhereItBelongs()
        {
            string report = "Arclight Optimizer report\r\n\r\nSaved this build: 1 MiB\r\n\r\nWhat was done\r\n- One.\r\n\r\nTextures\r\n  None found.\r\n\r\nFor a bug report\r\n- Timings: 1 s\r\n";
            report = ReportSections.Insert(report, ReportSections.Late, new[] { "Two." });
            report = ReportSections.Insert(report, ReportSections.Done, new[] { "Three." });
            report = ReportSections.Insert(report, ReportSections.Reasons, new[] { "Four." });
            StringAssert.Contains("Four.\n\nWhat was done\r\n- One.\r\n- Three.\n\r\nWhat was done after every other tool\n- Two.\n\nTextures", report);
        }

        // The component warns about a stop until a build has none.
        [Test]
        public void TheLastStageAddsItsStopAtTheTop()
        {
            const string stop = "The steps after every other tool stopped: Disk full.", bake = "This was not an upload, so the steps after it were skipped (merging duplicate materials).";
            string clean = "Arclight Optimizer report\r\nAvatar: Fox\r\n\r\nSaved this build: 1 MiB\r\n";
            Assert.IsEmpty(ReportStops.Read(clean));
            string late = ReportStops.Insert(clean, new[] { stop });
            CollectionAssert.AreEqual(new[] { stop }, ReportStops.Read(late));
            Assert.Less(late.IndexOf(stop), late.IndexOf("Saved this build"));
            CollectionAssert.AreEqual(new[] { stop, stop }, ReportStops.Read(ReportStops.Insert(late, new[] { stop })));
            Assert.IsEmpty(ReportStops.Read(ReportStops.Insert(clean, new[] { bake })), "A manual bake is no reason to warn.");

            string path = Folder + "/Report.txt";
            File.WriteAllText(path, late);
            StringAssert.Contains(stop, ReportStops.Warning(path));
            File.WriteAllText(path, clean);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            Assert.IsNull(ReportStops.Warning(path));
            // An avatar of the same name in another scene.
            File.WriteAllText(path, late.Replace("Avatar: Fox", "Avatar: Fox\nScene: " + Folder + "/Another place.unity"));
            File.WriteAllText(Folder + "/Another place.unity", "");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
            Assert.IsNull(ReportStops.Warning(path));
        }

        // The build's copy goes into the active scene, whichever scene the avatar is in.
        [Test]
        public void TheReportIsAboutAnySceneThatWasOpen()
        {
            string a = Folder + "/A.unity", b = Folder + "/B.unity", c = Folder + "/C.unity";
            foreach (string scene in new[] { a, b, c }) File.WriteAllText(scene, "");
            string report = "Avatar: Fox\n" + ReportStops.SceneLines(new List<string> { a, b }) + "\n";
            Assert.IsTrue(ReportStops.FromAnOpenScene(report, new List<string> { a }));
            Assert.IsTrue(ReportStops.FromAnOpenScene(report, new List<string> { c, b }));
            Assert.IsFalse(ReportStops.FromAnOpenScene(report, new List<string> { c }));
            File.Delete(b); // Renamed or moved.
            Assert.IsTrue(ReportStops.FromAnOpenScene(report, new List<string> { c }));
            Assert.IsEmpty(ReportStops.SceneLines(new List<string> { a, "" }), "The avatar can be in the scene without a file.");
        }

        [Test]
        public void ALibrarysRefusalIsAFault()
        {
            Exception Thrown(Action act) { try { act(); } catch (Exception e) { return e; } return null; }
            Assert.IsTrue(ReportStops.Unexpected(Thrown(() => Array.Empty<int>().First())));
            Assert.IsFalse(ReportStops.Unexpected(Thrown(() => TextureSafety.ValidateFolder("Nowhere"))));
            Assert.IsFalse(ReportStops.Unexpected(new OperationCanceledException()));
        }

        // Every texture is given up on: no ordinary line.
        [Test]
        public void AnAnimationThatCannotBeFollowedIsAStop()
        {
            var avatar = WithSkin();
            var clip = new AnimationClip();
            AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Patch", typeof(MeshRenderer), "m_Materials.Array.data[5000]"),
                new[] { new ObjectReferenceKeyframe { time = 0, value = avatar.Material("Dyed", null, Color.red) } });
            avatar.Layer("Dye").stateMachine.AddState("Dye").motion = avatar.Asset(clip, "Dye");
            StringAssert.Contains("5000", ReportStops.Read(Build(avatar, stops: "no texture was cleaned").Report).Single());
        }

        // A user's object name must not turn an ordinary line into a stop.
        [TestCase("Did not run: Texture cropping stopped (IOException: Disk full). The Console has the details.", true)]
        [TestCase("Armature/Clock stopped (1): renderer has no mesh.", false)]
        [TestCase("Props/Stopped (1): excluded from Arclight; its textures are retained.", false)]
        [TestCase("Removed 2 animator parameters that nothing reads: Music/Stopped (old), Foo.", false)]
        [TestCase("Why not: 2 skinned meshes not merged. 2 because missing bones (Coat, Hat).", false)]
        public void AStopIsToldFromTheRest(string line, bool stop) => Assert.AreEqual(stop, ReportStops.Is(line));

        // An exception's message can have several lines.
        [Test]
        public void AStopOfSeveralLinesStaysOneEntry()
        {
            string report = ReportStops.Insert("Arclight Optimizer report\r\n\r\nSaved this build: 1 MiB\r\n", new[] { "Did not run: It stopped: Value cannot be null.\r\nParameter name: source", "Did not run: Another stopped: Disk full." });
            CollectionAssert.AreEqual(new[] { "It stopped: Value cannot be null. Parameter name: source", "Another stopped: Disk full." }, ReportStops.Read(report));
        }

        private TestAvatar WithSkin()
        {
            var avatar = NewAvatar();
            avatar.Plain("Patch", avatar.Panel("Patch", Left), avatar.Root.transform, avatar.Material("Skin", avatar.Picture("Skin", 512)));
            AssetDatabase.CreateFolder(Folder, "Cache");
            return avatar;
        }

        [Test]
        public void ACacheThatCannotBeUsedIsAStop()
        {
            var avatar = WithSkin();
            File.WriteAllText(Folder + "/Cache/" + AutomaticTextureOptimizer.CacheFileName, "<<<<<<< HEAD");
            var stop = ReportStops.Read(Build(avatar, stops: "could not use its texture cache").Report).Single();
            StringAssert.Contains("Delete " + Folder, stop);
        }

        [Test]
        public void AFaultOnATextureIsAStopAndNamesItsType()
        {
            var avatar = WithSkin();
            BundleSizeEstimator.MeasureOverride = _ => throw new NullReferenceException();
            var stop = ReportStops.Read(Build(avatar, stops: "Object reference not set").Report).Single();
            StringAssert.Contains("NullReferenceException", stop);
        }

        // Check and Proof build a hidden copy with the avatar's own name.
        [Test]
        public void AHiddenBuildLeavesTheReportAlone()
        {
            var avatar = NewAvatar("Hidden build " + Guid.NewGuid().ToString("N"));
            avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, avatar.Material("Coat", null, Color.gray)).probeAnchor = avatar.Hips;
            string folder = AvatarTextureOptimizer.OutputFolder, path = folder.TrimEnd('/') + "/" + OptimizationLog.ReportFileName(avatar.Root.name, false, folder);
            bool ran = false;
            try
            {
                ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer.AvatarAnalyzer.WithBuilt(avatar.Root, null, _ => ran = AnalyzerBuildNotes.Ran);
                Assert.IsTrue(ran);
                Assert.IsFalse(File.Exists(path));
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        private AudioClip Beep(string name)
        {
            string path = Folder + "/" + name + ".wav";
            const int samples = 2000;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + samples * 2); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(44100); writer.Write(88200); writer.Write((short)2); writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples * 2);
                for (int i = 0; i < samples; i++) writer.Write((short)(8000 * Math.Sin(i * .1)));
            }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return AssetDatabase.LoadAssetAtPath<AudioClip>(path);
        }

        [Test]
        public void OptionsThatDidNothingSaySo()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 64), null, "lilToon");
            skin.SetFloat("_UseAudioLink", 1);
            avatar.Plain("Patch", avatar.Panel("Patch", Left), avatar.Root.transform, skin);
            avatar.Settings.textureSizeCap = TextureSizeCap.Size4096;
            avatar.Settings.repackTextures = avatar.Settings.shrinkSmoothTextures = avatar.Settings.compactTextures = avatar.Settings.removeTransparentTriangles = true;
            var built = Build(avatar);
            foreach (string option in new[] { "Texture Size Cap (4096 px)", "Repack Textures", "Shrink Smooth Textures", "Compact Textures", "Remove Transparent Triangles" })
                built.Says(option + " is on and changed nothing.");
            built.Says("Texture Size Cap (4096 px) is on and changed nothing. 1 texture stays as it is. 1 because it already fits (");
            built.Says("Shrink Smooth Textures is on and changed nothing. 1 texture stays as it is. 1 because");
            built.Says("Compact Textures is on and changed nothing. 1 texture stays as it is. 1 because");
            built.Says("1 material whose textures were not repacked. 1 because the shader is not plain lilToon, lilSSAO or Standard, or one of its effects reads the UVs too (" + skin.name + ")");
        }

        // Late drawing alone does not make a material see-through, and a known one can still lack its texture.
        [TestCase("lilToon")]
        [TestCase("Hidden/lilToonTransparent")]
        public void TheReasonForKeepingLateTrianglesIsTrue(string shader)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, null, shader);
            skin.renderQueue = 2460;
            avatar.Plain("Patch", avatar.Panel("Patch", Left), avatar.Root.transform, skin);
            avatar.Settings.removeTransparentTriangles = true;
            Build(avatar).Says("1 mesh not checked for transparent triangles. 1 because a part of it that draws late does not use just one material Arclight can judge " +
                "(plain lilToon cutout or transparent, its textures set, that nothing changes) (Patch)");
        }

        [Test]
        public void TheCapSaysWhenATextureIsNoImageFile()
        {
            var avatar = NewAvatar();
            var made = avatar.Asset(new Texture2D(2048, 2048, TextureFormat.RGBA32, true), "Made");
            avatar.Plain("Patch", avatar.Panel("Patch", Left), avatar.Root.transform, avatar.Material("Skin", made));
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            Build(avatar).Says("1 because it is not an image file, so Arclight cannot make a smaller copy (" + made.name + ")");
        }

        [Test]
        public void ATextureThatIsNotCroppedHasAReason()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), null, "lilToon");
            avatar.Plain("Patch", avatar.Panel("Patch", Left), avatar.Root.transform, skin);
            Build(avatar).Says("not cropped. 1 because the mesh uses too much of a texture, or it is already small (" + skin.name + ")");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AStreamingSettingThatIsOffIsNamedByItsFile(bool on)
        {
            var avatar = NewAvatar();
            var picture = avatar.Picture("Skin", settings: i => i.streamingMipmaps = on);
            avatar.Plain("Patch", avatar.Panel("Patch", Left), avatar.Root.transform, avatar.Material("Skin", picture, null, "lilToon"));
            string hint = "urn on Streaming Mipmaps in the import settings of 1 texture (" + Path.GetFileNameWithoutExtension(AssetDatabase.GetAssetPath(picture)) + ")";
            var built = Build(avatar);
            if (on) built.DoesNotSay(hint); else built.Says(hint);
            built.DoesNotSay("Auto Fix"); // The SDK's own changes the original.
        }

        // Only an update the user can make is worth a line.
        [TestCase("2.3.4", false)]
        [TestCase("2.3.3", true)]
        [TestCase("2.1.0", true)]
        [TestCase("2.99.0", false)]
        [TestCase("1.8.5", false)]
        [TestCase("1.10.3", false)]
        [TestCase("1.7.3", false)]
        [TestCase(null, false)]
        public void AnOlderLilToonArclightDoesNotKnowIsPointedOut(string version, bool said) => Assert.AreEqual(said, MaterialHints.LilToonUpdate(version) != null);

        // Cropping and repacking look for textures the same way, but why one was not cropped is no reason for the other.
        [Test]
        public void RepackDoesNotGiveTheCropsReasons()
        {
            var avatar = NewAvatar();
            var patch = avatar.Skinned("Patch", avatar.Panel("Patch", Left), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin"), null, "lilToon"));
            avatar.Slider("Slide", (patch.transform, typeof(SkinnedMeshRenderer), "material._MainTex_ST.z", AnimationCurve.Linear(0, 0, 1, .5f)));
            avatar.Settings.repackTextures = true;
            var built = Build(avatar);
            built.Says("not cropped. 1 because an animated UV transform");
            built.DoesNotSay("not repacked");
        }

        [Test]
        public void SharedBlendShapesCountAsSavedMeshData()
        {
            var avatar = NewAvatar();
            var mesh = avatar.Panel("Face", Left, cells: 50);
            TestAvatar.AddShape(mesh, "Smile", new Vector3(0, 0, -.05f));
            TestAvatar.AddShape(mesh, "Grin", new Vector3(0, 0, -.05f));
            var face = avatar.Skinned("Face", mesh, avatar.Hips, avatar.Material("Face", null, Color.gray));
            foreach (string shape in new[] { "Smile", "Grin" })
                avatar.Slider(shape, (face.transform, typeof(SkinnedMeshRenderer), "blendShape." + shape, AnimationCurve.Linear(0, 0, 1, 100)));
            StringAssert.IsMatch(@"  Meshes: \d.*\(1 repeated blend shape stored once\)", Build(avatar).Report);
        }

        // Another render pipeline's slot names the picture that _MainTex goes on using.
        [Test]
        public void ClearedSlotsAreNotCalledTextures()
        {
            var avatar = NewAvatar();
            var picture = avatar.Picture("Skin", 64);
            var skin = avatar.Material("Skin", picture, null, "lilToon");
            skin.SetTexture("_BaseMap", picture);
            avatar.Plain("Patch", avatar.Panel("Patch", Left), avatar.Root.transform, skin);
            var built = Build(avatar);
            built.Says("Cleared 1 texture slot,");
            built.DoesNotSay("no longer uploaded");
        }

        [Test]
        public void ASwappedInMaterialWithoutAShaderIsPointedOut()
        {
            var avatar = NewAvatar();
            Material skin = avatar.Material("Skin", null, Color.gray), pink = avatar.Material("Lost", null, null, "Hidden/InternalErrorShader");
            var coat = avatar.Skinned("Coat", avatar.Panel("Coat", Left), avatar.Hips, skin);
            AnimationClip Wear(string name, Material material)
            {
                var clip = new AnimationClip();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(coat.transform), typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = material } });
                return avatar.Asset(clip, name);
            }
            avatar.Toggle("Dye", Wear("Skin on", skin), Wear("Lost on", pink));
            Build(avatar).Says("Material " + pink.name + " has no shader installed");
        }

        // One legacy Animation component keeps every Unity constraint as it is.
        [Test]
        public void ConstraintsLeftToVrchatAreNamed()
        {
            var avatar = NewAvatar();
            var tail = avatar.Bone("Tail", avatar.Root.transform, Vector3.up);
            avatar.Skinned("Tail", avatar.Panel("Tail", Left), tail, avatar.Material("Tail", null, Color.gray));
            var constraint = tail.gameObject.AddComponent<ParentConstraint>();
            constraint.AddSource(new ConstraintSource { sourceTransform = avatar.Head, weight = 1 });
            constraint.constraintActive = true;
            avatar.Bone("Old", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<Animation>().clip = avatar.Clip("Old");
            Build(avatar).Says("Left 1 Unity constraint for VRChat to convert when the avatar loads, because the avatar has a legacy Animation component: Tail (ParentConstraint).");
        }

        // The new constraint's settings have other names, which a clip playing on two objects cannot get.
        [Test]
        public void AConstraintAClipOfTwoPropsDrivesIsLeftToVrchat()
        {
            var avatar = NewAvatar();
            avatar.Toys(toy =>
            {
                var tail = avatar.Bone("Tail", toy, Vector3.up);
                var constraint = tail.gameObject.AddComponent<PositionConstraint>();
                constraint.AddSource(new ConstraintSource { sourceTransform = avatar.Head, weight = 1 });
                constraint.constraintActive = true;
            }, EditorCurveBinding.FloatCurve("Tail", typeof(PositionConstraint), "m_Weight"), .5f);
            RunShared(avatar, ConstraintConverter.Step());
            Assert.AreEqual(2, avatar.Root.GetComponentsInChildren<PositionConstraint>().Length);
        }

        // The Analyzer's card about meshes that stayed apart is about what is uploaded, which the last merge settles.
        [Test]
        public void TheLastMergeSettlesWhichMeshesStayedApart()
        {
            LateStage.BeginBuild();
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            avatar.Skinned("Left", avatar.Panel("Left", Left), avatar.Hips, skin);
            avatar.Skinned("Right", avatar.Panel("Right", Right), avatar.Hips, skin);
            AnalyzerBuildNotes.SkinnedWhyNot = new Dictionary<string, List<string>> { ["of its bounds"] = new List<string> { "Left", "Right" } };
            LateStage.Run(avatar.Root);
            Assert.AreEqual(1, avatar.Root.GetComponentsInChildren<SkinnedMeshRenderer>().Length, "The two did not merge, so this proves nothing.");
            Assert.IsEmpty(AnalyzerBuildNotes.SkinnedWhyNot);
        }
    }
}
