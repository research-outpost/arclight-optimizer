using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class AudioTests : AvatarTests
    {
        private const int Rate = 44100;
        private const double Encoded = .01; // What Compress Audio may cost an uncompressed clip: as much as encoding one again (see Heard).

        // Half a second of a tone in its own uncompressed WAV file. right: loudness of the right channel.
        private AudioClip Sound(string name, float left = .25f, float right = .25f, Action<AudioImporter> settings = null)
        {
            string path = Folder + "/" + name + ".wav";
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                void Text(string text) => writer.Write(System.Text.Encoding.ASCII.GetBytes(text));
                const int frames = Rate / 2, bytes = frames * 4;
                Text("RIFF"); writer.Write(36 + bytes); Text("WAVEfmt "); writer.Write(16);
                writer.Write((short)1); writer.Write((short)2); writer.Write(Rate); writer.Write(Rate * 4); writer.Write((short)4); writer.Write((short)16);
                Text("data"); writer.Write(bytes);
                for (int i = 0; i < frames; i++)
                    foreach (float volume in new[] { left, right }) writer.Write((short)(short.MaxValue * volume * Mathf.Sin(2 * Mathf.PI * 440 * i / Rate)));
            }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (AudioImporter)AssetImporter.GetAtPath(path);
            var stored = importer.defaultSampleSettings;
            stored.compressionFormat = AudioCompressionFormat.PCM;
            importer.defaultSampleSettings = stored;
            settings?.Invoke(importer);
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<AudioClip>(path);
        }

        private static void Normalize(AudioImporter importer, bool on)
        {
            using (var serialized = new SerializedObject(importer))
            {
                serialized.FindProperty("m_Normalize").boolValue = on;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        private static AudioSource Speaker(TestAvatar avatar, AudioClip clip, string name = "Speaker")
        {
            var source = avatar.Bone(name, avatar.Head, Vector3.zero).gameObject.AddComponent<AudioSource>();
            source.clip = clip; source.spatialBlend = 1; source.loop = true;
            source.gameObject.AddComponent<VRCSpatialAudioSource>().EnableSpatialization = true;
            return source;
        }

        private static float Peak(AudioClip clip)
        {
            clip.LoadAudioData();
            var samples = new float[clip.samples * clip.channels];
            Assert.IsTrue(clip.GetData(samples, 0));
            return samples.Max(Mathf.Abs);
        }

        private static AudioClip Shipped(Built built) => built.All<AudioSource>().Single().clip;
        private static AudioCompressionFormat Format(AudioClip clip) => ((AudioImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(clip))).defaultSampleSettings.compressionFormat;

        // Force To Mono makes a clip as loud as it can be unless Normalize is off. A cached copy made without that setting is made again.
        [Test]
        public void ACompressedClipIsAsLoudAsItsSource()
        {
            BundleSizeEstimator.MeasureOverride = null;
            var avatar = NewAvatar();
            avatar.Settings.compressAudio = true;
            var clip = Sound("Voice", settings: i => { i.forceToMono = true; Normalize(i, false); });
            Assert.AreEqual(.25f, Peak(clip), .01f);
            Speaker(avatar, clip);
            var copy = Shipped(Same(avatar, sound: Encoded));
            Assert.AreEqual(AudioCompressionFormat.Vorbis, Format(copy), "Nothing was compressed, so this proves nothing.");
            Assert.AreEqual(.25f, Peak(copy), .02f);

            string path = AssetDatabase.GetAssetPath(copy);
            Normalize((AudioImporter)AssetImporter.GetAtPath(path), true);
            AssetImporter.GetAtPath(path).SaveAndReimport();
            Assert.Greater(Peak(AssetDatabase.LoadAssetAtPath<AudioClip>(path)), .8f);
            copy = Shipped(Build(avatar));
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(copy));
            Assert.AreEqual(.25f, Peak(copy), .02f);
        }

        // As in Play Mode, where an earlier build's copy is the only way to hear the chosen quality.
        [Test]
        public void AFinishedCopyIsUsedWhereNothingCanBeMeasured()
        {
            BundleSizeEstimator.MeasureOverride = null;
            var avatar = NewAvatar();
            avatar.Settings.compressAudio = true;
            var clip = Sound("Voice", right: .1f);
            Speaker(avatar, clip);
            BundleSizeEstimator.MeasureOverride = path => 0;
            Assert.AreSame(clip, Shipped(Build(avatar)), "A copy that was never measured was used.");
            BundleSizeEstimator.MeasureOverride = null;
            var copy = Shipped(Build(avatar));
            Assert.AreEqual(AudioCompressionFormat.Vorbis, Format(copy));
            BundleSizeEstimator.MeasureOverride = path => 0;
            Assert.AreSame(copy, Shipped(Build(avatar)));
        }

        // Another tool changed the copy's import, so it is made again, and an avatar baked by hand can use it.
        [TestCase(3)]
        [TestCase(0)] // It cannot be measured.
        public void ACopyOfAnEarlierBuildStaysWhenItIsNoSmaller(int size)
        {
            int copied = 1;
            BundleSizeEstimator.MeasureOverride = path => path.Contains("_vorbis") ? copied : 2;
            var avatar = NewAvatar();
            avatar.Settings.compressAudio = true;
            var clip = Sound("Voice", right: .1f);
            Speaker(avatar, clip);
            string made = AssetDatabase.GetAssetPath(Shipped(Build(avatar))), guid = AssetDatabase.AssetPathToGUID(made);
            StringAssert.Contains("_vorbis", made);
            var importer = (AudioImporter)AssetImporter.GetAtPath(made);
            importer.loadInBackground = !importer.loadInBackground;
            importer.SaveAndReimport();
            copied = size;
            Assert.AreSame(clip, Shipped(Build(avatar)));
            Assert.IsTrue(File.Exists(made), "A baked avatar loses its sound.");
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(made));
            copied = 3;
            Assert.AreSame(clip, Shipped(Build(avatar)), "A copy that was never measured smaller was used.");
        }

        // An iOS build stores the clip as its creator chose for iOS, also when a copy takes its place.
        [Test]
        public void ACompressedClipKeepsItsSettingsForIos()
        {
            BundleSizeEstimator.MeasureOverride = null;
            var avatar = NewAvatar();
            avatar.Settings.compressAudio = true;
            Speaker(avatar, Sound("Voice", right: .1f, settings: i =>
            {
                var ios = i.defaultSampleSettings;
                ios.compressionFormat = AudioCompressionFormat.ADPCM;
                Assert.IsTrue(i.SetOverrideSampleSettings("iOS", ios));
            }));
            string path = AssetDatabase.GetAssetPath(Shipped(Build(avatar)));
            AudioImporter Copy() => (AudioImporter)AssetImporter.GetAtPath(path);
            Assert.AreEqual(AudioCompressionFormat.Vorbis, Copy().defaultSampleSettings.compressionFormat, "Nothing was compressed, so this proves nothing.");
            Assert.IsTrue(Copy().ContainsSampleSettingsOverride("iOS"));
            Assert.AreEqual(AudioCompressionFormat.ADPCM, Copy().GetOverrideSampleSettings("iOS").compressionFormat);

            Copy().ClearSampleSettingOverride("iOS"); // As in a copy an earlier version made.
            Copy().SaveAndReimport();
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(Shipped(Build(avatar))));
            Assert.IsTrue(Copy().ContainsSampleSettingsOverride("iOS"));
        }

        [Test]
        public void AClipMadeMonoIsCompressedToo()
        {
            BundleSizeEstimator.MeasureOverride = null;
            var avatar = NewAvatar();
            avatar.Settings.compressAudio = true;
            Speaker(avatar, Sound("Voice"));
            var shipped = Shipped(Same(avatar, sound: Encoded));
            Assert.AreEqual(1, shipped.channels);
            Assert.AreEqual(AudioCompressionFormat.Vorbis, Format(shipped));
            Assert.AreEqual(.25f * Mathf.Sqrt(2), Peak(shipped), .02f);
        }

        // On sources, in Play Audio behaviours and in clips.
        private static HashSet<AudioClip> Sounds(Built built)
        {
            var states = built.Fx.layers.SelectMany(l => l.stateMachine.states).Select(s => s.state).ToList();
            var curves = states.Select(s => s.motion).OfType<AnimationClip>().SelectMany(c => AnimationUtility.GetObjectReferenceCurveBindings(c).SelectMany(b => AnimationUtility.GetObjectReferenceCurve(c, b)));
            return new HashSet<AudioClip>(built.All<AudioSource>().Select(s => s.clip).Concat(states.SelectMany(s => s.behaviours).OfType<VRCAnimatorPlayAudio>().SelectMany(b => b.Clips))
                .Concat(curves.Select(k => k.value).OfType<AudioClip>()));
        }

        private static void PlayFromTheAnimator(TestAvatar avatar, AudioSource source, AudioClip clip, bool curve)
        {
            var state = avatar.Layer("Voice").stateMachine.AddState("Voice");
            if (curve)
            {
                var swap = avatar.Clip("Voice", (source.transform, typeof(AudioSource), "m_Volume", TestAvatar.Still(1)));
                AnimationUtility.SetObjectReferenceCurve(swap, EditorCurveBinding.PPtrCurve(avatar.PathOf(source.transform), typeof(AudioSource), "m_audioClip"), new[] { new ObjectReferenceKeyframe { time = 0, value = clip } });
                state.motion = swap;
                return;
            }
            var play = state.AddStateMachineBehaviour<VRCAnimatorPlayAudio>();
            play.SourcePath = avatar.PathOf(source.transform);
            play.Clips = new[] { clip };
        }

        // The animator keeps the clip it names, so a smaller copy for the source would be uploaded beside it.
        [Test]
        public void AClipTheAnimatorNamesTooIsNotUploadedTwice([Values] bool curve, [Values] bool compress)
        {
            BundleSizeEstimator.MeasureOverride = null;
            var avatar = NewAvatar();
            avatar.Settings.compressAudio = compress;
            var clip = Sound("Voice", right: compress ? .1f : .25f);
            PlayFromTheAnimator(avatar, Speaker(avatar, clip), clip, curve);
            var built = Same(avatar);
            CollectionAssert.AreEqual(new[] { clip }, Sounds(built));
            built.DoesNotSay("made mono");
            built.DoesNotSay("re-encoded");
        }

        // Of two identical clips the one the animator names stays.
        [Test]
        public void ADuplicateOfAClipTheAnimatorNamesGoes([Values] bool curve)
        {
            var avatar = NewAvatar();
            AudioClip first = Sound("First", right: .1f), second = Sound("Second", right: .1f);
            Speaker(avatar, first, "First");
            PlayFromTheAnimator(avatar, Speaker(avatar, second, "Second"), second, curve);
            var built = Same(avatar);
            CollectionAssert.AreEqual(new[] { second }, Sounds(built));
            built.Says("1 duplicate merged");
        }

        // The answer for a real stereo clip is remembered; finding it takes an import and a full decode.
        [Test]
        public void ARealStereoClipIsDecodedOnce()
        {
            var clip = Sound("Music", right: .1f);
            Assert.IsNull(AudioMonoConverter.MonoCopy(clip));
            uint imports = AssetDatabase.GlobalArtifactProcessedVersion;
            Assert.IsNull(AudioMonoConverter.MonoCopy(clip));
            Assert.AreEqual(imports, AssetDatabase.GlobalArtifactProcessedVersion);
        }

        // An editor killed during the import leaves a copy without Arclight's mark.
        [Test]
        public void AMonoCopyWhoseImportWasCutOffIsMadeAgain()
        {
            var avatar = NewAvatar();
            Speaker(avatar, Sound("Voice"));
            string copy = AssetDatabase.GetAssetPath(Shipped(Build(avatar)));
            StringAssert.EndsWith("_mono.wav", copy);
            File.Delete(copy + ".meta");
            AssetDatabase.Refresh();
            var again = Shipped(Build(avatar));
            Assert.AreEqual(copy, AssetDatabase.GetAssetPath(again));
            Assert.AreEqual(1, again.channels);
            Assert.AreEqual(AudioCompressionFormat.PCM, Format(again));
        }

        // Made mono, a clip is decoded from a copy of its own, which must go again.
        [TestCase(.25f, "_mono.wav")]
        [TestCase(.1f, "")]
        public void ACopyOfAReadOnlyClipIsNotReadOnly(float right, string end)
        {
            BundleSizeEstimator.MeasureOverride = null;
            var avatar = NewAvatar();
            avatar.Settings.compressAudio = end.Length == 0;
            var clip = Sound("Voice", right: right);
            Speaker(avatar, clip);
            string source = AssetDatabase.GetAssetPath(clip);
            File.SetAttributes(source, FileAttributes.ReadOnly);
            try
            {
                string copy = AssetDatabase.GetAssetPath(Shipped(Build(avatar)));
                Assert.AreNotEqual(source, copy);
                StringAssert.EndsWith(end, copy);
                var made = Directory.GetFiles(Folder + "/Cache", "*", SearchOption.AllDirectories);
                CollectionAssert.IsEmpty(made.Where(f => (File.GetAttributes(f) & FileAttributes.ReadOnly) != 0));
                CollectionAssert.IsEmpty(made.Where(f => f.Contains("_decode")));
                Assert.AreNotEqual(0, (int)(File.GetAttributes(source) & FileAttributes.ReadOnly), "The user's own file.");
            }
            finally { foreach (string file in Directory.GetFiles(Folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); }
        }

        // Without its VRC Spatial Audio Source a sound plays in a setup whose loudness as mono was not measured.
        [TestCase(typeof(AudioSource), 1)]
        [TestCase(typeof(VRCSpatialAudioSource), 2)]
        public void AClipWhoseSpatialSourceIsSwitchedStaysStereo(Type switched, int channels)
        {
            var avatar = NewAvatar();
            var speaker = Speaker(avatar, Sound("Voice")).transform;
            avatar.Toggle("Plain", avatar.Clip("Off", (speaker, switched, "m_Enabled", TestAvatar.Still(1))), avatar.Clip("On", (speaker, switched, "m_Enabled", TestAvatar.Still(0))));
            Assert.AreEqual(channels, Shipped(Build(avatar)).channels);
        }
    }
}
