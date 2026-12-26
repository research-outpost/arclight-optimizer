using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Build copy of a texture whose *importer* changes, not its pixels: optional size cap (Unity's resampling), mipmaps dropped for a menu icon,
    // opaque DXT5 narrowed to DXT1 on PC. A byte copy with the source's import settings, so every authored option survives; source file and importer
    // never change. Kept only when its measured bundle is strictly smaller. For menu icons (MenuIconOptimizer) and the opt-in "Texture Size" cap.
    internal static class CappedCopy
    {
        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Capped";
        internal const string Marker = "ArclightCapped:";

        internal static bool IsGenerated(string path, string marker) => GeneratedFiles.HasMarker<TextureImporter>(path, marker);

        // Null: not a main-asset 2D texture, already fits with no other change, or not measured smaller. before/after: measured bundle bytes.
        internal static Texture2D Make(Texture2D source, int maxSize, bool dropMips, bool narrowOpaque, string folder, string marker,
            string suffix, bool allowCacheSource, out long before, out long after)
        {
            before = after = 0;
            if (!source || maxSize < 0) return null;
            bool cap = maxSize > 0 && (source.width > maxSize || source.height > maxSize);
            // On the component's Exclude Textures From Narrowing list: keeps BC7, still takes the exact DXT5 to BC1 step.
            bool narrowExcluded = ChannelFormats.NarrowExcluded(source);
            string path = AssetDatabase.GetAssetPath(source);
            if (string.IsNullOrEmpty(path) || !AssetDatabase.IsMainAsset(source) ||
                (!allowCacheSource && path.StartsWith(AutomaticTextureOptimizer.CacheFolder, StringComparison.Ordinal)) ||
                !(AssetImporter.GetAtPath(path) is TextureImporter importer) ||
                importer.textureShape != TextureImporterShape.Texture2D) return null;
            if (!File.Exists(LongPath.For(path))) return null;
            int effectiveMax = cap ? maxSize : 0;
            bool mips = dropMips && importer.mipmapEnabled;
            // Exact only when every texel's alpha is 1, which the GPU's decode confirms.
            TextureImporterFormat? Narrower(TextureImporter from) => narrowOpaque && GeneratedTargetValidator.IsStandalone &&
                ChannelFormats.Choose(from, TextureChannels.RGB, narrowExcluded) is TextureImporterFormat format && TextureCropper.OpaqueOnGpu(source) ? format : (TextureImporterFormat?)null;
            // Every change here is smaller by construction: a cap drops texels, no mips removes the chain, BC1 is half of BC3/BC7. With none, a copy
            // could only measure smaller by accident.
            if (!cap && !mips && Narrower(importer) == null) return null;
            string hash = FingerprintService.Hash(System.Text.Encoding.UTF8.GetBytes(
                FingerprintService.FileHash(path) + "|" + TextureSafety.SettingsFingerprint(importer) + TextureSafety.Matte(importer) + "|" + effectiveMax + "|" +
                (mips ? "nomips" : "mips") + "|" + (narrowOpaque ? "narrow" : "keep") + "|" +
                (ChannelFormats.NarrowBc7 ? (narrowExcluded ? "bc7narrow-skip" : "bc7narrow") : "bc7keep") + "|" + marker));
            AutomaticTextureOptimizer.EnsureFolder(folder);
            // "<name>_<hash>_<suffix><ext>", as the audio passes name their copies.
            string output = GeneratedFiles.OutputPath(folder, GeneratedFiles.SafeName(Path.GetFileNameWithoutExtension(path)), hash, "_" + suffix + Path.GetExtension(path));
            if (output == null) return null;
            string tag = marker + hash, refused = tag + "|" + EditorUserBuildSettings.activeBuildTarget + FingerprintService.ImportOverride + NotUniform.NotSmaller;
            if (NotUniform.Known(refused)) return null; // Did not measure smaller before (same memo as other refused textures).
            // Without a cap: the source's size. Also refuses the 32 px copies 1.7.0-1.7.8 cached for uncapped textures with a platform override, so
            // they are made again.
            bool RightSize(Texture2D copy) => cap ? copy.width <= maxSize && copy.height <= maxSize
                : copy.width == source.width && copy.height == source.height;
            void Configure(TextureImporter copy, TextureImporterFormat? narrowed)
            {
                TextureSafety.CopyImporter(importer, copy);
                // Without a cap every authored size stays, platform overrides included.
                if (cap)
                {
                    copy.maxTextureSize = maxSize;
                    foreach (string platform in new[] { "Standalone", "Android" })
                    {
                        var settings = copy.GetPlatformTextureSettings(platform);
                        if (!settings.overridden || settings.maxTextureSize <= maxSize) continue;
                        settings.maxTextureSize = maxSize;
                        copy.SetPlatformTextureSettings(settings);
                    }
                }
                if (dropMips) copy.mipmapEnabled = false;
                if (narrowed != null) copy.SetPlatformTextureSettings(ChannelFormats.Standalone(copy, narrowed.Value));
                copy.isReadable = false; // See TextureSafety.DropReadable.
            }
            Texture2D result = null;
            // The name carries the signature: a file here without the marker had its import cut off and is made again.
            if (File.Exists(LongPath.For(output)) && IsGenerated(output, marker))
            {
                var cached = (TextureImporter)AssetImporter.GetAtPath(output);
                var reused = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
                if (cached.userData == tag + ":" + FingerprintService.FileHash(output) && reused)
                {
                    // Made for another platform, edited by another tool, or older than one of these settings. Same file, so a baked avatar keeps its
                    // texture.
                    var narrower = Narrower(importer);
                    string had = EditorJsonUtility.ToJson(cached);
                    Configure(cached, narrower);
                    if (EditorJsonUtility.ToJson(cached) != had)
                    {
                        cached.SaveAndReimport();
                        reused = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
                        if (reused && narrower != null && !TextureCropper.OpaqueOnGpu(reused)) reused = null;
                    }
                    else EditorUtility.ClearDirty(cached); // Setting a value to what it is counts as a change.
                    if (reused && RightSize(reused)) result = reused;
                }
            }
            bool made = !result;
            if (made)
            {
                GeneratedFiles.MakeWay(output);
                GeneratedFiles.CopyFile(path, output);
                AssetDatabase.ImportAsset(output, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var copy = AssetImporter.GetAtPath(output) as TextureImporter;
                if (copy == null) { AssetDatabase.DeleteAsset(output); return null; }
                var narrowed = Narrower(importer);
                Configure(copy, narrowed);
                // One import: the measured copy is the one that ships, and later builds find its size in the memo.
                copy.userData = tag + ":" + FingerprintService.FileHash(output);
                copy.SaveAndReimport();
                result = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
                if (!result || !RightSize(result) || narrowed != null && !TextureCropper.OpaqueOnGpu(result))
                {
                    AssetDatabase.DeleteAsset(output);
                    return null;
                }
            }
            // No bundle estimate (Play Mode, a failed estimate): copy kept unmeasured, before/after 0, which the report shows as unmeasured bytes.
            // With one the measured saving decides, also for a copy kept unmeasured before.
            if (!BundleSizeEstimator.TryMeasure(path, out before) || !BundleSizeEstimator.TryMeasure(output, out after)) before = after = 0;
            else if (!BundleSizeEstimator.IsSmaller(source, result, ref before, ref after))
            {
                if (made) AssetDatabase.DeleteAsset(output); // Not one an earlier build kept: a baked avatar can use it.
                NotUniform.Add(refused);
                return null;
            }
            CacheUsage.MarkUsed(output);
            return result;
        }
    }
}
