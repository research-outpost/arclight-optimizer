using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in: re-encodes PCM clips as Vorbis in a generated copy, roughly an order of magnitude smaller (music and voice-line avatars can carry tens
    // of MB of PCM). Source asset never changed. Copy kept only when the measured bundle shrinks, so clips too small to gain or already re-encoded by
    // an SDK or build step keep their source. Audible codec loss is recorded as an accepted difference on the component.
    internal static class AudioCompressor
    {
        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Audio/Vorbis";

        private const string Marker = "ArclightVorbis:";

        internal static Dictionary<AudioClip, AudioClip> Convert(IEnumerable<(Component Owner, AudioClip Clip)> references, float quality)
        {
            var result = new Dictionary<AudioClip, AudioClip>();
            foreach (var group in references.GroupBy(r => r.Clip))
            {
                var clip = group.Key;
                if (!clip) continue;
                var copy = VorbisCopy(clip, quality);
                if (copy) result.Add(clip, copy);
            }
            return result;
        }

        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AudioImporter>(path, Marker);

        // Null: no candidate, or the copy does not measure smaller than its source.
        private static AudioClip VorbisCopy(AudioClip clip, float quality)
        {
            string path = AssetDatabase.GetAssetPath(clip);
            if (string.IsNullOrEmpty(path) || !AssetDatabase.IsMainAsset(clip) ||
                !(AssetImporter.GetAtPath(path) is AudioImporter sourceImporter)) return null;
            if (sourceImporter.ambisonic) return null;
            var source = sourceImporter.defaultSampleSettings;
            // Clips with a PC or Android override (or a per-platform codec) are left alone: the copy's .meta would have to reproduce every block, and
            // a wrong one changes sound there. An iOS override is kept.
            if (source.compressionFormat != AudioCompressionFormat.PCM || source.loadType == AudioClipLoadType.Streaming) return null;
            if (sourceImporter.ContainsSampleSettingsOverride("Standalone") || sourceImporter.ContainsSampleSettingsOverride("Android")) return null;
            string meta = path + ".meta";
            if (!File.Exists(LongPath.For(path)) || !File.Exists(LongPath.For(meta))) return null;
            float q = Mathf.Clamp01(quality);
            // Memoized as the mono pass does.
            string hash = GeneratedFiles.SourceSignature("Arclight.Optimizer.VorbisSourceSignature.", path, meta,
                "." + q.ToString("R"), System.Text.Encoding.UTF8.GetBytes(q.ToString("R")));
            if (hash == null) return null;
            AutomaticTextureOptimizer.EnsureFolder(Folder);
            // "<name>_<hash>_vorbis<ext>", as the mono pass names its copies.
            string output = GeneratedFiles.OutputPath(Folder, GeneratedFiles.SafeName(Path.GetFileNameWithoutExtension(path)), hash, "_vorbis" + Path.GetExtension(path));
            if (output == null) return null;
            string marker = Marker + hash, refused = marker + "|" + EditorUserBuildSettings.activeBuildTarget;
            if (NotUniform.Known(refused)) return null; // Did not measure smaller before (same memo as refused textures).

            var expected = source;
            expected.compressionFormat = AudioCompressionFormat.Vorbis;
            expected.quality = q;
            // Named by signature but no marker: a copy whose import was cut off. Made again.
            if (File.Exists(LongPath.For(output)) && IsGenerated(output))
            {
                var cached = (AudioImporter)AssetImporter.GetAtPath(output);
                var reused = AssetDatabase.LoadAssetAtPath<AudioClip>(output);
                if (cached.userData == marker + ":" + FingerprintService.FileHash(output) && cached.forceToMono == sourceImporter.forceToMono &&
                    (!cached.forceToMono || Normalizes(cached) == Normalizes(sourceImporter)) &&
                    cached.loadInBackground == sourceImporter.loadInBackground && cached.ambisonic == sourceImporter.ambisonic && SameOnIos(cached, sourceImporter) &&
                    cached.defaultSampleSettings.Equals(expected) && reused &&
                    reused.channels == clip.channels && reused.frequency == clip.frequency && reused.samples == clip.samples)
                {
                    CacheUsage.MarkUsed(output);
                    return reused;
                }
            }

            // Play Mode cannot prove a new copy smaller; it uses those of earlier builds.
            if (!BundleSizeEstimator.CanEstimate) return null;
            bool added = !File.Exists(LongPath.For(output));
            GeneratedFiles.MakeWay(output);
            GeneratedFiles.CopyFile(path, output);
            AssetDatabase.ImportAsset(output, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var importer = AssetImporter.GetAtPath(output) as AudioImporter;
            if (importer == null) { AssetDatabase.DeleteAsset(output); return null; }
            using (var serialized = new SerializedObject(importer))
            {
                serialized.FindProperty("m_Normalize").boolValue = Normalizes(sourceImporter);
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            importer.forceToMono = sourceImporter.forceToMono;
            importer.loadInBackground = sourceImporter.loadInBackground;
            importer.ambisonic = sourceImporter.ambisonic;
            importer.defaultSampleSettings = expected;
            if (sourceImporter.ContainsSampleSettingsOverride(Ios)) importer.SetOverrideSampleSettings(Ios, sourceImporter.GetOverrideSampleSettings(Ios));
            // The copy is the source's bytes, so its hash keeps the cache entry honest. Set before measuring: what is measured ships, and later
            // builds find its size in the memo.
            importer.userData = marker + ":" + FingerprintService.FileHash(output);
            importer.SaveAndReimport();
            var result = AssetDatabase.LoadAssetAtPath<AudioClip>(output);
            if (!result || result.channels != clip.channels || result.frequency != clip.frequency || result.samples != clip.samples)
            {
                AssetDatabase.DeleteAsset(output);
                return null;
            }
            // Measured on the real import; kept only if it shrinks the bundle.
            bool measured = BundleSizeEstimator.TryMeasure(path, out long before) & BundleSizeEstimator.TryMeasure(output, out long after);
            if (!measured || after >= before)
            {
                if (added) AssetDatabase.DeleteAsset(output);
                else // From an earlier build: a baked avatar can use it. Without its file's hash no build takes it as it is.
                {
                    importer.userData = marker;
                    importer.SaveAndReimport();
                }
                if (measured) NotUniform.Add(refused);
                return null;
            }
            CacheUsage.MarkUsed(output);
            return result;
        }

        private const string Ios = "iOS";
        private static bool SameOnIos(AudioImporter a, AudioImporter b) => a.ContainsSampleSettingsOverride(Ios) == b.ContainsSampleSettingsOverride(Ios) &&
            (!a.ContainsSampleSettingsOverride(Ios) || a.GetOverrideSampleSettings(Ios).Equals(b.GetOverrideSampleSettings(Ios)));

        // Normalize raises a forced-to-mono clip to full volume. No scripting property.
        private static bool Normalizes(AudioImporter importer)
        {
            using (var serialized = new SerializedObject(importer)) return serialized.FindProperty("m_Normalize").boolValue;
        }
    }
}
