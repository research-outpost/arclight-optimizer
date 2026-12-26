using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // The observer judges every other test: it must be quiet for equal avatars and speak up for each kind of damage a build could do.
    internal sealed class ObserverTests : AvatarTests
    {
        private TestAvatar Dressed()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"));
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .9f, 0), .8f), avatar.Hips, skin);
            var hat = avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, .05f), .3f), avatar.Head, avatar.Material("Hat", null, Color.red));
            avatar.ToggleObject("Hat", hat.gameObject);
            return avatar;
        }

        // What the observer says about two copies of one avatar, one harmed.
        private static string Damage(TestAvatar avatar, Action<GameObject> harm)
        {
            GameObject good = Object.Instantiate(avatar.Root), bad = Object.Instantiate(avatar.Root);
            harm(bad);
            avatar.Root.SetActive(false); bad.SetActive(false);
            var a = Observation.Of(good, avatar.StatesTwice);
            good.SetActive(false);
            var b = Observation.Of(bad, avatar.StatesTwice);
            return a.DifferenceTo(b);
        }

        private string Damage(Action<GameObject> harm) => Damage(Dressed(), harm);

        [Test] public void EqualAvatarsHaveNoDifference() => Assert.IsNull(Damage(_ => { }));

        [Test]
        public void TheToggleShowsInTriangleCounts()
        {
            var avatar = Dressed();
            var seen = Observation.Of(avatar.Root, avatar.States);
            Assert.AreEqual(2, seen.Moments.Count);
            Assert.AreEqual(32, seen.Moments[0].Triangles.Count, "The hat starts hidden.");
            Assert.AreEqual(64, seen.Moments[1].Triangles.Count, "The hat is shown.");
        }

        [Test] public void AMissingRendererIsSeen() => StringAssert.Contains("triangles", Damage(r => Object.DestroyImmediate(r.transform.Find("Body").gameObject)));
        [Test] public void AMovedMeshIsSeen() => StringAssert.Contains("triangles", Damage(r => r.transform.Find("Hips").localPosition += new Vector3(.0002f, 0, 0)));
        [Test] public void ADeadToggleIsSeen() => StringAssert.Contains("[Hat on]", Damage(r => r.GetComponentsInChildren<MeshRenderer>(true)[0].name = "Renamed"));
        [Test] public void AWrongColourIsSeen() => StringAssert.Contains("picture", Damage(r => { var body = r.transform.Find("Body").GetComponent<Renderer>(); body.sharedMaterial = new Material(body.sharedMaterial) { color = new Color(.9f, .9f, .9f) }; }));
        [Test] public void AShiftedTextureIsSeen() => StringAssert.Contains("picture", Damage(r => { var body = r.transform.Find("Body").GetComponent<Renderer>(); body.sharedMaterial = new Material(body.sharedMaterial) { mainTextureOffset = new Vector2(.02f, 0) }; }));
        [Test] public void AFlippedTriangleIsSeen() => StringAssert.Contains("triangles", Damage(r => { var body = r.transform.Find("Body").GetComponent<SkinnedMeshRenderer>(); var m = Object.Instantiate(body.sharedMesh); var t = m.triangles; (t[0], t[1]) = (t[1], t[0]); m.triangles = t; body.sharedMesh = m; }));

        // Plays the bad copy's animator with another clip in place of one of its own.
        private static void Swap(GameObject avatar, string start, AnimationClip other)
        {
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            var layers = descriptor.baseAnimationLayers;
            int fx = Array.FindIndex(layers, l => l.type == VRCAvatarDescriptor.AnimLayerType.FX);
            var played = new AnimatorOverrideController(layers[fx].animatorController);
            played[played.animationClips.Single(c => c.name.StartsWith(start))] = other;
            layers[fx].animatorController = played;
            descriptor.baseAnimationLayers = layers;
        }

        // Emptied, a clip changes nothing on its own, and the hat keeps what the other one did last.
        [TestCase("Hat off", "[start again]")]
        [TestCase("Hat on", "[Hat on]")]
        public void AToggleThatWorksOneWayIsSeen(string dead, string when) =>
            StringAssert.StartsWith(when, Damage(r => Swap(r, dead, new AnimationClip())));

        // A cat that does everything an avatar does besides being drawn.
        private TestAvatar Living()
        {
            var avatar = NewAvatar();
            var tail = avatar.Bone("Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            var tip = avatar.Bone("Tail tip", tail, new Vector3(0, .1f, 0));
            avatar.Skinned("Fur", avatar.Panel("Fur", new Vector3(0, .9f, 0)), tip, avatar.Material("Fur", null, Color.white));
            var swing = avatar.PhysBone(tail);
            var leg = avatar.Bone("Leg", avatar.Hips, new Vector3(.1f, 0, 0)).gameObject.AddComponent<VRCPhysBoneCollider>();
            leg.radius = .1f;
            swing.colliders = new List<VRCPhysBoneColliderBase> { leg };
            Hold(leg.transform, avatar.Hips, new Vector3(.1f, 0, 0)); // Moves only what the tail bumps into.
            avatar.PhysBone(avatar.Bone("Loose", avatar.Hips, Vector3.zero)); // Moves nothing: not worth a line.

            var nose = avatar.Bone("Nose", avatar.Head, new Vector3(0, 0, .1f)).gameObject.AddComponent<VRCContactReceiver>();
            avatar.Settings.keepOscParameters = true; // Nothing here reads the nose.
            nose.parameter = "Boop"; nose.radius = .05f; nose.collisionTags = new List<string> { "Finger" };
            var paw = avatar.Bone("Paw", avatar.Head, new Vector3(.2f, 0, 0)).gameObject.AddComponent<VRCContactSender>();
            paw.radius = .05f; paw.collisionTags = new List<string> { "Paw" };

            // The collar moves only what the bell follows, and the spring only what the ribbon follows.
            var collar = avatar.Bone("Collar", avatar.Root.transform, avatar.Root.transform.InverseTransformPoint(avatar.Head.position));
            Hold(collar, avatar.Head, Vector3.zero);
            var spring = avatar.Bone("Spring", avatar.Head, Vector3.zero);
            avatar.Bone("Spring tip", spring, new Vector3(0, .1f, 0));
            avatar.PhysBone(spring);
            var bell = avatar.Plain("Bell", avatar.Panel("Bell", new Vector3(0, 1.3f, .02f), .1f), avatar.Root.transform, avatar.Material("Bell", null, Color.yellow));
            Hold(bell.transform, collar, new Vector3(0, -.1f, .02f));
            var ribbon = avatar.Plain("Ribbon", avatar.Panel("Ribbon", new Vector3(.2f, 1.3f, .02f), .1f), avatar.Root.transform, avatar.Material("Ribbon", null, Color.blue)).gameObject.AddComponent<PositionConstraint>();
            ribbon.AddSource(new ConstraintSource { sourceTransform = spring, weight = 1 });
            ribbon.translationOffset = new Vector3(.2f, -.1f, 0); ribbon.constraintActive = true;

            avatar.Speaker("Purr", avatar.Head, avatar.Sound("Purr", TestAvatar.Voice));
            var quiet = avatar.Speaker("Quiet", avatar.Head, avatar.Sound("Quiet", TestAvatar.Voice)); // Nothing ever starts it: not worth a line.
            quiet.playOnAwake = false;

            var sparks = avatar.Bone("Sparks", avatar.Head, new Vector3(-.3f, 0, 0)).gameObject.AddComponent<ParticleSystem>();
            var main = sparks.main;
            main.startLifetime = 3; main.startSpeed = .1f; main.startSize = .05f; main.startColor = Color.green;
            sparks.GetComponent<ParticleSystemRenderer>().sharedMaterial = avatar.Material("Sparks", null, Color.white, "Sprites/Default");

            avatar.Bone("Lamp", avatar.Head, Vector3.zero).gameObject.AddComponent<Light>();
            avatar.Bone("Ball", avatar.Head, Vector3.zero).gameObject.AddComponent<Rigidbody>();
            avatar.Bone("Streak", avatar.Head, Vector3.zero).gameObject.AddComponent<TrailRenderer>().sharedMaterial = avatar.Material("Streak", null, Color.red);
            return avatar;
        }

        private static void Hold(Transform moved, Transform by, Vector3 offset)
        {
            var held = moved.gameObject.AddComponent<VRCParentConstraint>();
            held.Sources.Add(new VRCConstraintSource(by, 1, offset, Vector3.zero));
            held.IsActive = true; held.Locked = true;
        }

        private static T On<T>(GameObject avatar, string name) => avatar.GetComponentsInChildren<Transform>(true).First(t => t.name == name).GetComponent<T>();

        private static readonly (string Seen, string What, Action<GameObject> Harm)[] Harms =
        {
            ("lost physbone", "a PhysBone that is off", r => On<VRCPhysBone>(r, "Tail").enabled = false),
            ("stiffness", "a PhysBone setting", r => On<VRCPhysBone>(r, "Tail").stiffness = .9f),
            ("limitType", "a PhysBone limit", r => On<VRCPhysBone>(r, "Tail").limitType = VRCPhysBoneBase.LimitType.Angle),
            ("chain", "a shorter PhysBone chain", r => On<VRCPhysBone>(r, "Tail").ignoreTransforms.Add(On<Transform>(r, "Tail tip"))),
            ("collider 0", "a collider a PhysBone lost", r => On<VRCPhysBone>(r, "Tail").colliders.Clear()),
            ("collider 0 radius", "a smaller collider", r => On<VRCPhysBoneCollider>(r, "Leg").radius = .05f),
            ("collider 0 place", "a moved collider", r => On<Transform>(r, "Leg").localPosition += new Vector3(.01f, 0, 0)),
            ("collider 1", "a collider that pushes twice", r => On<VRCPhysBone>(r, "Tail").colliders.Add(On<VRCPhysBoneCollider>(r, "Leg"))),
            ("new global collider", "a collider that pushes others", r => On<VRCPhysBoneCollider>(r, "Leg").globalCollision = VRCPhysBoneBase.AdvancedBool.True),
            ("lost contact receiver", "a contact receiver that is gone", r => Object.DestroyImmediate(On<VRCContactReceiver>(r, "Nose"))),
            ("parameter Boop -> Bop", "a contact that writes elsewhere", r => On<VRCContactReceiver>(r, "Nose").parameter = "Bop"),
            ("collisionTags", "a contact that senses something else", r => On<VRCContactReceiver>(r, "Nose").collisionTags[0] = "Head"),
            ("lost contact sender", "a contact sender that is off", r => On<Transform>(r, "Paw").gameObject.SetActive(false)),
            ("lost VRCParentConstraint", "a constraint that is gone", r => Object.DestroyImmediate(On<VRCParentConstraint>(r, "Bell"))),
            ("lost VRCParentConstraint", "a constraint that moves what another follows", r => Object.DestroyImmediate(On<VRCParentConstraint>(r, "Collar"))),
            ("lost VRCParentConstraint", "a constraint that moves a collider", r => Object.DestroyImmediate(On<VRCParentConstraint>(r, "Leg"))),
            ("lost physbone", "a PhysBone that moves what a constraint follows", r => Object.DestroyImmediate(On<VRCPhysBone>(r, "Spring"))),
            ("source 0", "a constraint that follows something else", r => { var c = On<VRCParentConstraint>(r, "Bell"); var s = c.Sources[0]; s.SourceTransform = On<Transform>(r, "Hips"); c.Sources[0] = s; }),
            ("GlobalWeight", "a constraint that holds less", r => On<PositionConstraint>(r, "Ribbon").weight = .5f),
            ("PositionOffset", "a constraint that holds elsewhere", r => On<PositionConstraint>(r, "Ribbon").translationOffset = Vector3.zero),
            ("clip off by", "a quieter sound", r => { var s = On<AudioSource>(r, "Purr"); s.clip = Changed(s.clip, (x, i, n) => x * .9f); }),
            ("clip off by", "silence", r => { var s = On<AudioSource>(r, "Purr"); s.clip = Changed(s.clip, (x, i, n) => 0); }),
            ("clip off by", "another sound of the same strength", r => { var s = On<AudioSource>(r, "Purr"); s.clip = Changed(s.clip, (x, i, n) => -x); }),
            ("clip 22050 samples", "a cut sound", r => { var s = On<AudioSource>(r, "Purr"); s.clip = Changed(s.clip, (x, i, n) => x, .5f); }),
            ("m_Volume", "the volume of a source", r => On<AudioSource>(r, "Purr").volume = .5f),
            ("m_Pitch", "the pitch of a source", r => On<AudioSource>(r, "Purr").pitch = 1.1f),
            ("Curve", "how a source fades with distance", r => On<AudioSource>(r, "Purr").spatialBlend = 0),
            ("MaxDistance", "how far a source reaches", r => On<AudioSource>(r, "Purr").maxDistance = 5),
            ("spatial.Gain", "the gain of a source", r => On<VRCSpatialAudioSource>(r, "Purr").Gain = 0),
            ("lost particles", "particles that are gone", r => On<Transform>(r, "Sparks").gameObject.SetActive(false)),
            ("in the air", "fewer particles", r => { var m = On<ParticleSystem>(r, "Sparks").main; m.maxParticles = 25; }),
            ("in the air", "particles that live shorter", r => { var m = On<ParticleSystem>(r, "Sparks").main; m.startLifetime = 2.9f; }),
            ("picture", "particles of another material", r => { var s = On<ParticleSystemRenderer>(r, "Sparks"); s.sharedMaterial = new Material(s.sharedMaterial) { color = Color.red }; }),
            ("m_Intensity", "a dimmer light", r => On<Light>(r, "Lamp").intensity = .5f),
            ("m_Mass", "a lighter body", r => On<Rigidbody>(r, "Ball").mass = .5f),
            ("m_Time", "a shorter trail", r => On<TrailRenderer>(r, "Streak").time = .5f),
        };

        private static IEnumerable<TestCaseData> EveryHarm() => Harms.Select((h, i) => new TestCaseData(i).SetName("HarmIsSeen(" + h.What + ")"));

        [TestCaseSource(nameof(EveryHarm))]
        public void HarmIsSeen(int harm) => StringAssert.Contains(Harms[harm].Seen, Damage(Living(), Harms[harm].Harm));

        private static AudioClip Changed(AudioClip clip, Func<float, int, int, float> change, float length = 1)
        {
            var samples = new float[clip.samples * clip.channels];
            clip.LoadAudioData(); clip.GetData(samples, 0);
            int left = (int)(clip.samples * length);
            var changed = AudioClip.Create(clip.name, left, clip.channels, clip.frequency, false);
            changed.SetData(samples.Take(left * clip.channels).Select((x, i) => change(x, i, samples.Length)).ToArray(), 0);
            return changed;
        }

        // What the build losslessly does to all these parts is no difference.
        [Test]
        public void ALivingAvatarStaysTheSame()
        {
            var built = Same(Living());
            Assert.AreEqual(1, built.Find("Purr").GetComponent<AudioSource>().clip.channels, "The sound was not made mono, so this proves less.");
            Assert.IsEmpty(built.All<PositionConstraint>(), "The constraint was not converted, so this proves less.");
        }

        [Test]
        public void OnlyWhatMattersIsListed()
        {
            var avatar = Living();
            var parts = Observation.Of(avatar.Root, avatar.States).Moments[0].Running.Select(p => p.ToString().Split(new[] { " at " }, 0)[0]).ToList();
            CollectionAssert.AreEquivalent(new[] { "physbone", "physbone", "contact receiver", "contact sender", "VRCParentConstraint", "VRCParentConstraint", "VRCParentConstraint", "VRCPositionConstraint", "sound", "particles", "light", "Rigidbody", "trail" }, parts);
        }

        [Test]
        public void MenuEntriesAreCompared()
        {
            StringAssert.Contains("menu", Damage(r =>
            {
                var descriptor = r.GetComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>();
                descriptor.expressionsMenu = Object.Instantiate(descriptor.expressionsMenu);
                descriptor.expressionsMenu.controls.Clear();
            }));
        }
    }

    // What the settings call a loss must never pass as the same avatar, or a pass doing it by default would.
    internal sealed class LossTests : AvatarTests
    {
        // Without Thin Dances, whose loss is too small to see (ThinDanceTests measures it), and options that only keep more.
        private static readonly (string Seen, string What, Action<AvatarTextureOptimizer> Set)[] Losses =
        {
            ("pixels", "Compact Textures", s => s.compactTextures = true),
            ("pixels", "Shrink Smooth Textures", s => s.shrinkSmoothTextures = true),
            ("pixels", "Narrow Opaque Textures", s => s.narrowOpaqueTextures = true),
            ("pixels", "Texture Size Cap", s => s.textureSizeCap = TextureSizeCap.Size1024),
            ("pixels", "Repack Textures", s => s.repackTextures = true),
            ("the menu changed", "Menu Icon Cap", s => s.menuIconCap = MenuIconCap.Size64),
            ("clip off by", "Compress Audio", s => { s.compressAudio = true; BundleSizeEstimator.MeasureOverride = null; }),
            ("triangles are gone", "Remove Transparent Triangles", s => s.removeTransparentTriangles = true),
            ("triangles are gone or moved", "Trim Mesh Precision", s => s.trimMeshPrecision = true),
        };

        private static IEnumerable<TestCaseData> EveryLoss() => Losses.Select((l, i) => new TestCaseData(i).SetName("LossIsSeen(" + l.What + ")"));

        // Work for every option. Textures are imported in the best quality, so only the option costs any.
        private TestAvatar Rich()
        {
            var avatar = NewAvatar();
            void Best(TextureImporter i) => i.textureCompression = TextureImporterCompression.CompressedHQ;
            var skin = avatar.Material("Skin", avatar.Sheet("Skin", 2048, .45f, Best), shader: "lilToon");
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .9f, 0), .8f, 8, new Rect(0, 0, .45f, .45f)), avatar.Hips, skin);
            // Grain just fine enough for Shrink Smooth Textures to take it for smooth.
            var grain = new System.Random(3);
            var smooth = avatar.Texture("Smooth", 512, (x, y) => { float v = .5f + .15f * Mathf.Sin(x / 9f) * Mathf.Cos(y / 11f) + (float)grain.NextDouble() * .03f; return new Color(v, v * .9f, v * .8f); }, Best);
            avatar.Skinned("Shirt", avatar.Panel("Shirt", new Vector3(-.25f, .5f, .1f), .4f, 6), avatar.Hips, avatar.Material("Shirt", smooth, shader: "lilToon"));
            // The left half of the lace is transparent.
            var holes = avatar.Texture("Lace", 256, (x, y) => { var c = (Color)TestAvatar.Picture(x, y, 256); c.a = x < 128 ? 0 : 1; return c; }, i => { Best(i); i.alphaIsTransparency = false; });
            avatar.Skinned("Lace", avatar.Panel("Lace", new Vector3(.3f, .4f, .1f), .3f, 8), avatar.Hips, avatar.Material("Lace", holes, shader: "Hidden/lilToonCutout"));
            avatar.Speaker("Song", avatar.Head, avatar.Sound("Song", t => (TestAvatar.Voice(t).Left, -.5f * TestAvatar.Voice(t).Left),
                i => { var s = i.defaultSampleSettings; s.compressionFormat = AudioCompressionFormat.PCM; i.defaultSampleSettings = s; }));
            var hat = avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(.25f, 1.4f, .05f), .4f), avatar.Head, avatar.Material("Hat", null, Color.red));
            avatar.ToggleObject("Hat", hat.gameObject);
            avatar.Descriptor.expressionsMenu.controls[0].icon = avatar.Picture("Icon", 256);
            EditorUtility.SetDirty(avatar.Descriptor.expressionsMenu);
            return avatar;
        }

        [Test] public void WithoutAnyNothingIsLost() => Same(Rich());

        [TestCaseSource(nameof(EveryLoss))]
        public void LossIsSeen(int loss)
        {
            var avatar = Rich();
            Losses[loss].Set(avatar.Settings);
            var before = Build(avatar, arclight: false);
            var expected = before.Observe();
            Object.DestroyImmediate(before.Root);
            var after = Build(avatar);
            StringAssert.Contains(Losses[loss].Seen, expected.DifferenceTo(after.Observe()) ?? "", after.Report);
        }
    }

    // A step that gives up leaves a perfect avatar, so the build has to be asked.
    internal sealed class StoppedStepTests : AvatarTests
    {
        // Wears a part of its texture that a crop can keep.
        private TestAvatar Painted()
        {
            var avatar = NewAvatar();
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(.1f, .1f, .25f, .25f)), avatar.Root.transform, avatar.Material("Skin", avatar.Picture("Skin", 512)));
            AssetDatabase.CreateFolder(Folder, "Cache");
            return avatar;
        }

        [Test]
        public void ATextureKeptBecauseOfABugIsSeen()
        {
            BundleSizeEstimator.MeasureOverride = _ => throw new NullReferenceException();
            Build(Painted(), stops: "Object reference not set");
        }

        [Test]
        public void ACacheThatCannotBeUsedIsSeen()
        {
            var avatar = Painted();
            File.WriteAllText(Folder + "/Cache/" + AutomaticTextureOptimizer.CacheFileName, "<<<<<<< HEAD");
            Build(avatar, stops: "could not use its texture cache");
        }

        [Test]
        public void ACropThatWasSkippedIsSeen()
        {
            var avatar = Painted();
            File.WriteAllText(Folder + "/Cache/Crops", "");
            Build(avatar, stops: "occupied by a file");
        }

        [TestCase("- Cleaning textures stopped: OutOfMemoryException: Out of memory")]
        [TestCase("- The cleaned textures could not be put on the avatar (OutOfMemoryException: Out of memory); it keeps its original textures.")]
        [TestCase("- Build: Texture cropping stopped (IOException: Disk full). The Console has the details.")]
        [TestCase("- Build: Avatar-wide optimization stopped part-way in BoneCleaner (IOException: Disk full); the passes after it were skipped. The Console has the details.")]
        [TestCase("- Texture repacking was cancelled; the remaining textures stay as they are.")]
        [TestCase("- Build: Arclight could not read all of this avatar's animation or components, so every optimization that depends on them was skipped.")]
        [TestCase("- Arclight could not read the avatar's animations, so no texture was cleaned. (Details: IOException: Disk full)")]
        [TestCase("- 1 texture could not be cleaned because of an error in Arclight. Please report this: Skin, IOException: Disk full")]
        [TestCase("- Skin: The source importer settings could not be copied.")]
        [TestCase("- Skin: Source importer metadata could not be reused to flatten the image; original retained.")]
        [TestCase("- Skin: The source image could not be flattened; original retained.")]
        public void TheReportSaysThatAStepStopped(string line) => Assert.IsTrue(Stopped(line));

        [Test]
        public void EveryWarningOfArclightIsAStopAndNoneOfOthers()
        {
            Assert.IsTrue(Stopped("Arclight Optimizer: Arclight could not use its texture cache", LogType.Warning));
            Assert.IsTrue(Stopped("Arclight Optimizer: texture crop skipped for Skin: Disk full", LogType.Log));
            Assert.IsFalse(Stopped("Arclight Optimizer: 3 textures", LogType.Log));
            Assert.IsFalse(Stopped("Another tool was cancelled", LogType.Warning));
        }

        [TestCase("Skipped: 1")]
        [TestCase("- Skin: Fewer than 256 unused texels remain after padding; no useful output.")]
        [TestCase("- Build: Why not: 1 skinned mesh not merged. 1 because it is switched on and off by itself (Hat).")]
        public void AnOrdinaryLineIsNotAStop(string line) => Assert.IsFalse(Stopped(line));
    }

    // One ordinary avatar through the whole build: look here first when many tests fail at once.
    internal sealed class SmokeTests : AvatarTests
    {
        [Test]
        public void AnOrdinaryAvatarStaysTheSame()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"));
            var body = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            TestAvatar.AddShape(body, "Smile", new Vector3(0, .02f, 0), v => v.y > 1.1f);
            TestAvatar.AddShape(body, "Unused", new Vector3(.1f, 0, 0));
            var renderer = avatar.Skinned("Body", body, avatar.Hips, skin);
            avatar.Slider("Smile", (renderer.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100)));
            var hat = avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, .05f), .3f), avatar.Head, avatar.Material("Hat", null, Color.red));
            avatar.ToggleObject("Hat", hat.gameObject);

            var built = Same(avatar);
            Assert.AreEqual(1, built.Skinned[0].sharedMesh.blendShapeCount, "The shape nothing uses is gone, the animated one stays.");
        }

        // An avatar switched off in the scene uploads switched on.
        [Test]
        public void AnAvatarSwitchedOffInTheSceneIsNotEmptied()
        {
            var avatar = NewAvatar();
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .9f, 0), .8f), avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            Same(avatar, active: false);
        }
    }
}
