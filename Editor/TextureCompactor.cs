using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Compact Textures, PC only): makes a texture's compressed data repeat itself, which the bundle's own compression
    // then stores almost for free. Format, size, mips and texture memory stay the same; only the download shrinks. The blocks
    // are edited directly, so nothing is encoded a second time:
    //  - a block that nearly equals one shortly before it becomes that block (mean squared error at most 0.5 per channel, in
    //    levels of 255; DXT5's alpha and colour halves are matched apart). Fully opaque and fully clear alpha stay exact.
    //  - a block no lookup can reach becomes the most common such block. Reach is measured at every mip level: the sampled
    //    texels plus Band texels of that level, enough for 16x anisotropic filtering and MSAA at an island's edge.
    // Runs after the size cap, on the textures that ship. Left alone: whatever the size cap could not replace everywhere,
    // menu icons, normal maps, sizes that are not powers of two, and formats other than BC7, DXT5, DXT1 and BC4. A texture
    // whose sampling is unknown (a matcap) only gets the first step.
    internal static class TextureCompactor
    {
        internal sealed class Result { public int Textures, Materials, Unmeasured; public long Bytes; }

        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Compact";
        internal const string Marker = "ArclightCompact:";
        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        private const string Version = "compact-v1";
        private const int Band = 16, Window = 2048, MinimumSize = 128;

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
            Mathf.IsPowerOfTwo(texture.width) && Mathf.IsPowerOfTwo(texture.height) && Math.Min(texture.width, texture.height) >= MinimumSize &&
            AssetDatabase.IsMainAsset(texture) && (AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) is TextureImporter importer
                ? importer.textureType == TextureImporterType.Default : MadeFromEligible(AssetDatabase.GetAssetPath(texture)));

        // A shrunk copy, or a repacked one of a texture that was not a normal map.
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
            string hash = FingerprintService.Hash(raw, System.Text.Encoding.UTF8.GetBytes(string.Join("|", Version, reach ?? "all", source.width, source.height,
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
            var mips = Decode(source, raw);
            return mips == null ? null : Save(source, source.width, source.height, source.mipmapCount, Compact(raw, source.format, source.width, source.height, mips, sampled, wraps), output, userData);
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

        // One independently decoded part of a block: DXT5 stores alpha and colour apart, the other formats have one part.
        // Limit: the largest summed squared difference that still counts as the same.
        private readonly struct Part
        {
            internal readonly int Offset, Size, First, Channels, Limit;
            internal Part(int offset, int size, int first, int channels, int limit) { Offset = offset; Size = size; First = first; Channels = channels; Limit = limit; }
        }

        private static (int BlockSize, Part[] Parts) Layout(TextureFormat format)
        {
            switch (format)
            {
                case TextureFormat.BC7: return (16, new[] { new Part(0, 16, 0, 4, 32) });
                case TextureFormat.DXT5: return (16, new[] { new Part(0, 8, 3, 1, 8), new Part(8, 8, 0, 3, 24) });
                case TextureFormat.DXT1: return (8, new[] { new Part(0, 8, 0, 4, 24) }); // Alpha is 0 or 255 here, so it never differs in a match.
                default: return (8, new[] { new Part(0, 8, 0, 1, 8) }); // BC4
            }
        }

        // mips: the decoded texels of every level. sampled: the texels of level 0 any lookup lands on, or null for all.
        internal static byte[] Compact(byte[] raw, TextureFormat format, int width, int height, Color32[][] mips, bool[] sampled, List<(TextureWrapMode U, TextureWrapMode V)> wraps)
        {
            var output = (byte[])raw.Clone();
            var (blockSize, parts) = Layout(format);
            var jobs = new List<Action>();
            int start = 0;
            for (int level = 0; level < mips.Length; level++)
            {
                int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level), at = start;
                int blocks = (w + 3) / 4 * ((h + 3) / 4);
                start += blocks * blockSize;
                if (level > 0 && sampled != null) sampled = Halve(sampled, Math.Max(1, width >> (level - 1)), Math.Max(1, height >> (level - 1)), w, h);
                if (w < 8 || h < 8) continue; // A few bytes, read by everything far away.
                var texels = mips[level];
                var reached = sampled;
                jobs.Add(() =>
                {
                    var keep = reached == null ? null : Reached(reached, w, h, wraps);
                    if (keep != null) Clear(output, at, blockSize, keep);
                    foreach (var part in parts) Reuse(output, at, blockSize, part, texels, w, h, keep);
                });
            }
            Parallel.Invoke(jobs.ToArray());
            return output;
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

        private static ulong Code(byte[] data, int at) => BitConverter.ToUInt64(data, at);

        private static void Clear(byte[] data, int start, int size, bool[] keep)
        {
            (ulong, ulong) Block(int b) => (Code(data, start + b * size), size == 16 ? Code(data, start + b * size + 8) : 0);
            var counts = new Dictionary<(ulong, ulong), (int Count, int First)>();
            for (int b = 0; b < keep.Length; b++)
                if (!keep[b]) counts[Block(b)] = counts.TryGetValue(Block(b), out var seen) ? (seen.Count + 1, seen.First) : (1, b);
            if (counts.Count < 2) return;
            var fill = new byte[size];
            Buffer.BlockCopy(data, start + counts.Values.OrderByDescending(c => c.Count).ThenBy(c => c.First).First().First * size, fill, 0, size);
            for (int b = 0; b < keep.Length; b++)
                if (!keep[b]) Buffer.BlockCopy(fill, 0, data, start + b * size, size);
        }

        // Replaces each block by the closest of the last Window distinct ones when that is close enough. Differences are always
        // taken between the original decoded texels, so they never add up.
        private static void Reuse(byte[] data, int start, int blockSize, Part part, Color32[] texels, int width, int height, bool[] keep)
        {
            int across = width / 4, blocks = across * (height / 4), length = 16 * part.Channels;
            var values = new byte[blocks * length];
            for (int b = 0; b < blocks; b++)
                for (int i = 0, to = b * length; i < 16; i++)
                {
                    var c = texels[((b / across) * 4 + (i >> 2)) * width + (b % across) * 4 + (i & 3)];
                    for (int channel = part.First; channel < part.First + part.Channels; channel++) values[to++] = channel == 0 ? c.r : channel == 1 ? c.g : channel == 2 ? c.b : c.a;
                }
            // Two blocks within Limit have sums at most sqrt(Limit * length) apart, so a match is always in the same or the next bucket.
            int bucketSize = (int)Math.Ceiling(Math.Sqrt((double)part.Limit * length));
            var buckets = new List<(int Block, int Order)>[255 * length / bucketSize + 3];
            var known = new Dictionary<(ulong, ulong), int>();
            bool hasAlpha = part.First + part.Channels == 4;
            int AlphaSum(int block) { int sum = 0; for (int i = part.Channels - 1; i < length; i += part.Channels) sum += values[block * length + i]; return sum; }
            int order = 0;
            for (int b = 0; b < blocks; b++)
            {
                if (keep != null && !keep[b]) continue;
                int at = start + b * blockSize + part.Offset;
                var code = (Code(data, at), part.Size == 16 ? Code(data, at + 8) : 0);
                if (known.TryGetValue(code, out int last) && order - last < Window) continue; // Repeats already.
                int sum = 0;
                for (int i = b * length; i < (b + 1) * length; i++) sum += values[i];
                int alpha = hasAlpha ? AlphaSum(b) : -1, bucket = sum / bucketSize + 1, best = part.Limit + 1, match = -1;
                for (int near = bucket - 1; near <= bucket + 1; near++)
                {
                    var candidates = buckets[near];
                    for (int c = candidates == null ? -1 : candidates.Count - 1; c >= 0 && order - candidates[c].Order < Window; c--)
                    {
                        int error = 0, x = b * length, y = candidates[c].Block * length;
                        for (int i = 0; i < length && error < best; i++) { int d = values[x + i] - values[y + i]; error += d * d; }
                        if (error >= best || (alpha == 0 || alpha == 255 * 16) && AlphaSum(candidates[c].Block) != alpha) continue;
                        best = error;
                        match = candidates[c].Block;
                    }
                }
                if (match >= 0) { Buffer.BlockCopy(data, start + match * blockSize + part.Offset, data, at, part.Size); continue; }
                (buckets[bucket] ??= new List<(int, int)>()).Add((b, order));
                known[code] = order++;
            }
        }
    }
}
