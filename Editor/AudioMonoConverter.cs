using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A stereo clip with sample-for-sample identical channels carries its sound twice. As mono it plays exactly 3 dB quieter (measured: Unity's 2D
    // mixer with no pan; Oculus and Steam Audio spatializers at every distance), so the mono copy has +3 dB (x sqrt 2) baked in. Elsewhere the
    // difference is not a constant 3 dB (panned 2D, 3D without a spatializer, spread, mixer groups), so every component referencing the clip must be
    // an AudioSource in a measured setup:
    // - spatialized: VRC Spatial Audio Source with spatialization on, spatial blend 1, no pan, no spread;
    // - plain 2D: VRC Spatial Audio Source with spatialization off, spatial blend 0, no pan, no spread.
    // No VRC Spatial Audio Source: skipped, as how VRChat plays those was not measured. Boosted samples must not clip (source peak at or below -3
    // dBFS). The copy is 32-bit float WAV with the source's import settings, so only the source's own compression differs.
    internal static class AudioMonoConverter
    {
        // Tests redirect the texture cache into their fixture folder.
        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Audio";
        private const float Boost = 1.41421356f;

        // Clip to mono +3 dB replacement, where every referencing component allows it. vetoed: objects whose audio settings an animation changes;
        // clips any source on them holds stay.
        internal static Dictionary<AudioClip, AudioClip> Convert(IEnumerable<(Component Owner, AudioClip Clip)> references, ICollection<GameObject> vetoed = null)
        {
            var result = new Dictionary<AudioClip, AudioClip>();
            foreach (var group in references.GroupBy(r => r.Clip))
            {
                if (!group.All(r => Qualifies(r.Owner, r.Clip) && (vetoed == null || !vetoed.Contains(r.Owner.gameObject)))) continue;
                var mono = MonoCopy(group.Key);
                if (mono) result.Add(group.Key, mono);
            }
            return result;
        }

        internal static bool Qualifies(Component owner, AudioClip clip)
        {
            if (!(owner is AudioSource source) || source.clip != clip) return false;
            if (source.outputAudioMixerGroup || source.spread != 0 || source.panStereo != 0) return false;
            // Custom spatial-blend or spread curves drive these values by distance.
            if (source.GetCustomCurve(AudioSourceCurveType.SpatialBlend).length > 1 ||
                source.GetCustomCurve(AudioSourceCurveType.Spread).length > 1) return false;
            bool? spatialized = VrcSpatialization(source.gameObject);
            if (spatialized == true) return source.spatialBlend == 1;
            if (spatialized == false) return source.spatialBlend == 0 && !source.spatialize;
            return false;
        }

        // EnableSpatialization of the object's enabled VRC Spatial Audio Source; null: there is none.
        private static bool? VrcSpatialization(GameObject gameObject)
        {
            foreach (var component in gameObject.GetComponents<Behaviour>())
            {
                if (!component || !IsVrcSpatialSource(component.GetType()) || !component.enabled) continue;
                var type = component.GetType();
                var field = type.GetField("EnableSpatialization");
                if (field != null && field.FieldType == typeof(bool)) return (bool)field.GetValue(component);
                var property = type.GetProperty("EnableSpatialization");
                if (property != null && property.PropertyType == typeof(bool)) return (bool)property.GetValue(component);
                return null;
            }
            return null;
        }

        internal static bool IsVrcSpatialSource(Type type)
        {
            for (; type != null; type = type.BaseType)
                if (type.Name == "VRC_SpatialAudioSource" || type.Name == "VRCSpatialAudioSource") return true;
            return false;
        }

        // Null: not an imported stereo file with identical channels and enough headroom for +3 dB.
        internal static AudioClip MonoCopy(AudioClip clip)
        {
            string path = AssetDatabase.GetAssetPath(clip);
            if (!clip || clip.channels != 2 || string.IsNullOrEmpty(path) || !AssetDatabase.IsMainAsset(clip) ||
                !(AssetImporter.GetAtPath(path) is AudioImporter importer) || importer.ambisonic || importer.forceToMono) return null;
            string meta = path + ".meta";
            if (!File.Exists(LongPath.For(path)) || !File.Exists(LongPath.For(meta))) return null;
            string hash = GeneratedFiles.SourceSignature("Arclight.Optimizer.MonoSourceSignature.", path, meta);
            if (hash == null) return null;
            string unfit = "mono-v1:" + hash;
            if (NotUniform.Known(unfit)) return null; // Decoded before: real stereo, or would clip.
            AutomaticTextureOptimizer.EnsureFolder(Folder);
            string output = GeneratedFiles.OutputPath(Folder, GeneratedFiles.SafeName(Path.GetFileNameWithoutExtension(path)), hash, "_mono.wav");
            if (output == null) return null; // Cache folder too deep for a generated name within MAX_PATH.
            string marker = "ArclightMono:" + hash;
            // Named by signature but no marker: a copy whose import was cut off. Made again.
            if (File.Exists(LongPath.For(output)) && IsGenerated(output))
            {
                // Reused only if its audio is the bytes written (hash in the marker), settings still match the source's, and it decodes to the
                // source's rate and length.
                var cached = (AudioImporter)AssetImporter.GetAtPath(output);
                var reused = AssetDatabase.LoadAssetAtPath<AudioClip>(output);
                if (cached.userData == marker + ":" + FingerprintService.FileHash(output) && SameSettings(cached, importer) &&
                    reused && reused.channels == 1 && reused.frequency == clip.frequency && reused.samples == clip.samples)
                {
                    CacheUsage.MarkUsed(output);
                    return reused;
                }
            }

            var samples = DecodedSamples(path, out int frequency);
            if (samples == null) return null;
            int frames = samples.Length / 2;
            var mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float left = samples[2 * i], right = samples[2 * i + 1];
                float boosted = left * Boost;
                // Real stereo, or it would clip.
                if (left != right || boosted > 1f || boosted < -1f) { NotUniform.Add(unfit); return null; }
                mono[i] = boosted;
            }

            var wav = FloatWav(mono, frequency);
            string copiedMeta = CopiedAudioMeta(meta, marker + ":" + FingerprintService.Hash(wav));
            if (copiedMeta == null) return null;
            copiedMeta = GeneratedFiles.KeepGuid(copiedMeta, output);
            File.WriteAllText(LongPath.For(output + ".meta"), copiedMeta); // Before the audio, so it is never imported with defaults.
            File.WriteAllBytes(LongPath.For(output), wav);
            AssetDatabase.ImportAsset(output, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var result = AssetDatabase.LoadAssetAtPath<AudioClip>(output);
            if (!result || result.channels != 1 || result.frequency != clip.frequency || result.samples != clip.samples)
            {
                AssetDatabase.DeleteAsset(output);
                return null;
            }
            CacheUsage.MarkUsed(output);
            return result;
        }

        // As Unity decodes them, from a temporary uncompressed copy; source and importer are never changed.
        private static float[] DecodedSamples(string path, out int frequency)
        {
            frequency = 0;
            // Fresh name, so the cleanup below only deletes this call's own copy.
            string temp = Folder + "/" + Guid.NewGuid().ToString("N") + "_decode" + Path.GetExtension(path);
            try
            {
                GeneratedFiles.CopyFile(path, temp);
                AssetDatabase.ImportAsset(temp, ImportAssetOptions.ForceSynchronousImport);
                var importer = (AudioImporter)AssetImporter.GetAtPath(temp);
                var settings = importer.defaultSampleSettings;
                settings.loadType = AudioClipLoadType.DecompressOnLoad;
                settings.compressionFormat = AudioCompressionFormat.PCM;
                settings.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
                importer.defaultSampleSettings = settings;
                importer.forceToMono = false;
                importer.loadInBackground = false;
                foreach (string platform in new[] { "Standalone", "Android" }) importer.ClearSampleSettingOverride(platform);
                importer.SaveAndReimport();
                var decoded = AssetDatabase.LoadAssetAtPath<AudioClip>(temp);
                if (!decoded || decoded.channels != 2 || !decoded.LoadAudioData()) return null;
                var data = new float[decoded.samples * 2];
                if (!decoded.GetData(data, 0)) return null;
                frequency = decoded.frequency;
                return data;
            }
            finally { AssetDatabase.DeleteAsset(temp); }
        }

        // The source's .meta with a new GUID, our user data and no asset-bundle assignment: same audio settings. Null for any layout other than one
        // AudioImporter block.
        private static string CopiedAudioMeta(string sourceMeta, string userData)
        {
            string text = File.ReadAllText(LongPath.For(sourceMeta));
            string newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Split(new[] { newline }, StringSplitOptions.None);
            int guid = 0, importer = 0, user = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].StartsWith("guid: ", StringComparison.Ordinal)) { lines[i] = "guid: " + Guid.NewGuid().ToString("N"); guid++; }
                else if (lines[i] == "AudioImporter:") importer++;
                else if (lines[i].StartsWith("  userData:", StringComparison.Ordinal)) { lines[i] = "  userData: " + userData; user++; }
                else if (lines[i].StartsWith("  assetBundleName:", StringComparison.Ordinal)) lines[i] = "  assetBundleName: ";
                else if (lines[i].StartsWith("  assetBundleVariant:", StringComparison.Ordinal)) lines[i] = "  assetBundleVariant: ";
            }
            return guid == 1 && importer == 1 && user == 1 ? string.Join(newline, lines) : null;
        }

        // The copy imports with the source's .meta: they match until someone edits either.
        private static bool SameSettings(AudioImporter a, AudioImporter b)
        {
            if (a.forceToMono != b.forceToMono || a.loadInBackground != b.loadInBackground || a.ambisonic != b.ambisonic ||
                !a.defaultSampleSettings.Equals(b.defaultSampleSettings)) return false;
            foreach (string platform in new[] { "Standalone", "Android" })
                if (a.ContainsSampleSettingsOverride(platform) != b.ContainsSampleSettingsOverride(platform) ||
                    !a.GetOverrideSampleSettings(platform).Equals(b.GetOverrideSampleSettings(platform))) return false;
            return true;
        }

        internal static bool IsGenerated(string path) =>
            path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && GeneratedFiles.HasMarker<AudioImporter>(path, "ArclightMono:");

        // IEEE float: no precision lost before the source's own compression.
        private static byte[] FloatWav(float[] samples, int frequency)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + samples.Length * 4);
                writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16);
                writer.Write((short)3); writer.Write((short)1); writer.Write(frequency); writer.Write(frequency * 4);
                writer.Write((short)4); writer.Write((short)32);
                writer.Write(System.Text.Encoding.ASCII.GetBytes("data")); writer.Write(samples.Length * 4);
                foreach (float sample in samples) writer.Write(sample);
                writer.Flush();
                return stream.ToArray();
            }
        }
    }
}
