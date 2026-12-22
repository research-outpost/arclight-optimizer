using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Compact Textures, PC only): makes a texture's compressed data repeat itself, which the bundle's own compression
    // then stores almost for free. Format, size, mips and texture memory stay the same; only the download shrinks. The blocks
    // are edited directly, so nothing is encoded a second time:
    //  - a block becomes an earlier one, or takes part of an earlier one, where that is about as near the source image as the
    //    importer's own block was (see BlockReuse for how near). Fully opaque and fully clear alpha stay exact.
    //  - a block no lookup can reach becomes the most common such block. Reach is measured at every mip level: the sampled
    //    texels plus Band texels of that level, enough for 16x anisotropic filtering and MSAA at an island's edge.
    // Runs after the size cap, on the textures that ship. Left alone: whatever the size cap could not replace everywhere,
    // menu icons, normal maps, imported sizes that are not powers of two, and formats other than BC7, DXT5, DXT1 and BC4. A texture
    // whose sampling is unknown (a matcap) only gets the first step.
    internal static class TextureCompactor
    {
        internal sealed class Result { public int Textures, Materials, Unmeasured; public long Bytes; }

        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Compact";
        internal const string Marker = "ArclightCompact:";
        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        private const string Version = "compact-v2";
        private const int Band = 16, MinimumSize = 128;

        internal static Result Run(GameObject root, ScanResult scan, AvatarAnalysis analysis, Action<Object, Object> register, OptimizationProgress progress = null)
        {
            var result = new Result();
            if (!GeneratedTargetValidator.IsStandalone || !analysis.Complete) return result;
            var icons = MenuIconMerger.Textures(root);
            if (icons == null) return result; // The menu cannot be read, so an icon could be among the textures.
            var groups = scan.Groups.Where(g => g.Source).ToDictionary(g => g.Source);
            var coverage = new UvCoverageCache();
            var copies = new Dictionary<Texture2D, Texture2D>();
            var textures = TextureSizeCapPass.Replaceable(root, analysis, out var audited);
            foreach (var texture in textures)
            {
                progress?.CheckCancelled();
                if (icons.Contains(texture) || !Eligible(texture)) continue;
                // A texture that also stands for merged duplicates has uses its group may not list by this name; reach is unknown.
                groups.TryGetValue(texture, out var group);
                var copy = Make(texture, group != null && !scan.Duplicates.ContainsValue(texture) ? group : null, coverage, out long before, out long after);
                if (!copy) continue;
                copies[texture] = copy;
                register(texture, copy);
                result.Textures++;
                if (before > 0 && after > 0) result.Bytes += before - after; else result.Unmeasured++;
            }
            if (copies.Count > 0) result.Materials = TextureSizeCapPass.Repoint(root, audited, copies, register);
            return result;
        }

        internal static bool Eligible(Texture2D texture) =>
            (texture.format == TextureFormat.BC7 || texture.format == TextureFormat.DXT5 || texture.format == TextureFormat.DXT1 || texture.format == TextureFormat.BC4) &&
            Math.Min(texture.width, texture.height) >= MinimumSize &&
            AssetDatabase.IsMainAsset(texture) && (AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) is TextureImporter importer
                ? importer.textureType == TextureImporterType.Default && Mathf.IsPowerOfTwo(texture.width) && Mathf.IsPowerOfTwo(texture.height)
                : MadeFromEligible(AssetDatabase.GetAssetPath(texture)));

        // A shrunk copy, or a repacked one of a texture that was not a normal map. A repacked side can be any eighth of a power of two.
        private static bool MadeFromEligible(string path) => TextureShrinker.IsGenerated(path) || GeneratedFiles.HasMarker<AssetImporter>(path, TextureRepacker.ColourMarker);

        // The compacted copy, or null when the texture cannot be read or the copy does not measure smaller. The copy is named by
        // the hash of everything it is made from, so a later build with the same texture and UVs only looks it up.
        private static Texture2D Make(Texture2D source, TextureGroup group, UvCoverageCache coverage, out long before, out long after)
        {
            before = after = 0;
            var raw = source.GetRawTextureData();
            if (raw.Length == 0) return null;
            string reach = null;
            // An unknown lookup, or UVs past the analysis budget: every block counts as reachable.
            try { if (group != null && group.Warning == null && group.ActiveUses.Any()) reach = UvCoverageCache.CreateKey(group, source.width, source.height, 0, false, null); }
            catch (InvalidOperationException) { }
            string hash = FingerprintService.Hash(raw, System.Text.Encoding.UTF8.GetBytes(string.Join("|", Version, SourceTexels.Key(source), reach ?? "all", source.width, source.height,
                source.graphicsFormat, source.mipmapCount, source.wrapModeU, source.wrapModeV, source.filterMode, source.anisoLevel, source.mipMapBias, source.streamingMipmaps, source.streamingMipmapsPriority)));
            string kept = Version + ":" + hash;
            if (NotUniform.Known(kept)) return null; // Did not measure smaller before (the same memo as other refused textures).
            string output = GeneratedFiles.OutputPath(Folder, GeneratedFiles.SafeName(source.name), hash, "_compact.asset");
            if (output == null) return null;
            AutomaticTextureOptimizer.EnsureFolder(Folder);
            var copy = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
            if (!copy || AssetImporter.GetAtPath(output).userData != Marker + hash)
            {
                if (File.Exists(LongPath.For(output)) && !AssetDatabase.DeleteAsset(output)) return null;
                bool[] sampled = null;
                if (reach != null)
                    try { UvCoverageRasterizer.Build(group, source.width, source.height, out sampled, coverage, null, pad: false); }
                    catch (InvalidOperationException) { sampled = null; }
                copy = Write(source, raw, sampled, sampled == null ? null : Wraps(group), output, Marker + hash);
                if (!copy) return null;
            }
            string path = AssetDatabase.GetAssetPath(source);
            if (!BundleSizeEstimator.TryMeasure(path, out before) || !BundleSizeEstimator.TryMeasure(output, out after)) before = after = 0;
            else if (after >= before)
            {
                AssetDatabase.DeleteAsset(output);
                NotUniform.Add(kept);
                return null;
            }
            CacheUsage.MarkUsed(output);
            return copy;
        }

        private static List<(TextureWrapMode U, TextureWrapMode V)> Wraps(TextureGroup group) =>
            group.ActiveUses.SelectMany(use => use.Sampling.GetPaths()).Select(path => (path.WrapU(group.Source), path.WrapV(group.Source))).Distinct().ToList();

        // Every setting the importer gave the source that is not part of the pixel data.
        private static readonly string[] Settings = { "m_StreamingMipmaps", "m_StreamingMipmapsPriority", "m_IgnoreMipmapLimit", "m_MipmapLimitGroupName",
            "m_IsAlphaChannelOptional", "m_AlphaIsTransparency", "m_LightmapFormat", "m_TextureSettings" };

        private static Texture2D Write(Texture2D source, byte[] raw, bool[] sampled, List<(TextureWrapMode U, TextureWrapMode V)> wraps, string output, string userData)
        {
            var data = Compact(raw, source.format, source.width, source.height, source.mipmapCount, SourceTexels.Of(source), sampled, wraps);
            return Save(source, source.width, source.height, source.mipmapCount, data, output, userData);
        }

        // Every mip level's texels, or null when the data does not fill the texture's own layout.
        internal static Color32[][] Decode(Texture2D source, byte[] raw)
        {
            var work = new Texture2D(source.width, source.height, source.format, source.mipmapCount, !source.isDataSRGB);
            try
            {
                if (work.GetRawTextureData<byte>().Length != raw.Length) return null;
                work.LoadRawTextureData(raw);
                return Enumerable.Range(0, source.mipmapCount).Select(work.GetPixels32).ToArray();
            }
            finally { Object.DestroyImmediate(work); }
        }

        // Writes compressed data of the given size as a texture asset with the source's format and settings, and returns it once it
        // reloads with the same bytes and settings (null otherwise).
        internal static Texture2D Save(Texture2D source, int width, int height, int mips, byte[] data, string output, string userData)
        {
            var work = new Texture2D(width, height, source.format, mips, !source.isDataSRGB) { name = source.name };
            try
            {
                if (work.GetRawTextureData<byte>().Length != data.Length) return null;
                work.LoadRawTextureData(data);
                using (var from = new SerializedObject(source))
                using (var to = new SerializedObject(work))
                {
                    foreach (string setting in Settings)
                        if (from.FindProperty(setting) is SerializedProperty value) to.CopyFromSerializedProperty(value);
                    to.FindProperty("m_IsReadable").boolValue = false;
                    to.ApplyModifiedPropertiesWithoutUndo();
                }
                // Binary: as text the data would take twice the space.
                InternalEditorUtility.SaveToSerializedFileAndForget(new Object[] { work }, output, false);
                AssetDatabase.ImportAsset(output, ImportAssetOptions.ForceSynchronousImport);
                var made = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
                var importer = AssetImporter.GetAtPath(output);
                if (!made || importer == null || made.graphicsFormat != source.graphicsFormat || made.mipmapCount != mips || made.isReadable ||
                    made.streamingMipmaps != source.streamingMipmaps || made.wrapModeU != source.wrapModeU || made.wrapModeV != source.wrapModeV ||
                    made.filterMode != source.filterMode || made.anisoLevel != source.anisoLevel || !made.GetRawTextureData().SequenceEqual(data))
                {
                    AssetDatabase.DeleteAsset(output);
                    return null;
                }
                importer.userData = userData;
                importer.SaveAndReimport();
                return AssetDatabase.LoadAssetAtPath<Texture2D>(output);
            }
            finally { if (work) Object.DestroyImmediate(work); }
        }

        // texels: the source's texels of each level (null for none). sampled: the texels of level 0 any lookup lands on, or null for all.
        internal static byte[] Compact(byte[] raw, TextureFormat format, int width, int height, int mips, byte[][] texels, bool[] sampled, List<(TextureWrapMode U, TextureWrapMode V)> wraps)
        {
            int blockSize = format == TextureFormat.DXT1 || format == TextureFormat.BC4 ? 8 : 16, start = 0;
            using (var output = new NativeArray<byte>(raw, Allocator.TempJob))
            {
                for (int level = 0; level < mips; level++)
                {
                    int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level), size = (w + 3) / 4 * ((h + 3) / 4) * blockSize;
                    if (level > 0 && sampled != null) sampled = Halve(sampled, Math.Max(1, width >> (level - 1)), Math.Max(1, height >> (level - 1)), w, h);
                    if (w >= 8 && h >= 8 && w % 4 == 0 && h % 4 == 0) // Else a few bytes, read by everything far away.
                    {
                        var blocks = output.GetSubArray(start, size);
                        var keep = sampled == null ? null : Reached(sampled, w, h, wraps);
                        if (keep != null) Clear(blocks, blockSize, keep);
                        BlockReuse.Run(blocks, format, w / 4, h / 4, texels?[level], keep);
                    }
                    start += size;
                }
                return output.ToArray();
            }
        }

        private static bool[] Halve(bool[] mask, int fromWidth, int fromHeight, int width, int height)
        {
            var half = new bool[width * height];
            for (int y = 0; y < fromHeight; y++)
                for (int x = 0; x < fromWidth; x++)
                    if (mask[y * fromWidth + x]) half[Math.Min(y >> 1, height - 1) * width + Math.Min(x >> 1, width - 1)] = true;
            return half;
        }

        private static bool[] Reached(bool[] sampled, int width, int height, List<(TextureWrapMode U, TextureWrapMode V)> wraps)
        {
            var keep = new bool[width / 4 * (height / 4)];
            foreach (var (u, v) in wraps)
            {
                var near = UvCoverageRasterizer.Pad(sampled, width, height, Band, u, v);
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                        if (near[y * width + x]) keep[(y >> 2) * (width >> 2) + (x >> 2)] = true;
            }
            return keep;
        }

        // Every block no lookup reaches becomes the most common of them.
        private static void Clear(NativeArray<byte> blocks, int size, bool[] keep)
        {
            var codes = blocks.Reinterpret<ulong>(1);
            int parts = size / 8;
            (ulong, ulong) Block(int b) => (codes[b * parts], codes[b * parts + parts - 1]);
            var unread = Enumerable.Range(0, keep.Length).Where(b => !keep[b]).ToList();
            if (unread.Count == 0) return;
            var fill = unread.GroupBy(Block).OrderByDescending(g => g.Count()).First().Key; // The first of equals: groups keep their order.
            foreach (int b in unread) (codes[b * parts], codes[b * parts + parts - 1]) = fill;
        }
    }
}
