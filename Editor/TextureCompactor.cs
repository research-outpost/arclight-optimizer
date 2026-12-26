using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using nadena.dev.ndmf;
using Unity.Collections;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // PC only: makes a texture's compressed data repeat itself, which the bundle's compression stores almost for free. Format, size, mips and texture
    // memory stay; only the download shrinks. Blocks are edited directly, nothing is encoded a second time:
    // - in every upload, a block no lookup can reach becomes the most common such block. Reach, per mip level: the sampled texels plus Band texels,
    //   which covers 16x anisotropic filtering. With MSAA a pixel at an island's edge is sampled at its centre, which can lie outside the triangle,
    //   so a few still read a replaced block. Drawn with their own shaders, from all around and up to 89.7 degrees off a surface, three avatars had
    //   at most 5.9 differing pixels in a million at 4x MSAA, 0.09 of them by more than 8 of 255, and at most 0.03 without MSAA. Limits: 6 and 0.1.
    // - opt-in (Compact Textures), a block becomes an earlier one, or takes part of one, where that is about as near the source image as the
    //   importer's block (see BlockReuse for how near). A block opaque or clear throughout stays so. With a bound (Gentle) no texel's channel moves
    //   by more than that from the importer's block, and the source is not read. Not for normal maps.
    // Runs after the size cap, on the textures that ship. Left alone: what the size cap could not replace everywhere, menu icons, imported sizes that
    // are not powers of two, formats other than BC7, DXT5, DXT1, BC4 and BC5. Unknown sampling (a matcap): only the second step.
    internal static class TextureCompactor
    {
        // Not in Play Mode: only the download shrinks. With Compact Textures on, that pass clears as well.
        internal static Pass Clearing(BuildContext ctx, Action<Object, Object> register) => TexturePass.Copies(ctx, register, "UnreadBlocks", "Clearing unread texture areas",
            "every texture stays whole", .95f, null, null, s => s.Textures && !s.CompactTextures && GeneratedTargetValidator.IsStandalone && !EditorApplication.isPlayingOrWillChangePlaymode, Copy, done =>
                "Cleared what no triangle shows in " + OptimizationLog.Plural(done.Textures, "texture") + " (" + OptimizationLog.Plural(done.Materials, "material") + " repointed).", normalMaps: true);

        internal static Pass Step(BuildContext ctx, Action<Object, Object> register) => TexturePass.Copies(ctx, register, nameof(TextureCompactor), "Compacting textures",
            "no texture was compacted", .95f, "Compact Textures", "Compacted textures", s => s.CompactTextures, Copy, done =>
                "Compacted " + OptimizationLog.Plural(done.Textures, "texture") + " (" + OptimizationLog.Plural(done.Materials, "material") + " repointed).", normalMaps: true);

        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Compact";
        internal const string Marker = "ArclightCompact:";
        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        // Up to 1.9.1 a clear or opaque block of DXT5's alpha or of BC4 could end up a level off at the standard strength: only those
        // copies are made again.
        private static string Version(TextureFormat format, int bound) => bound == 0 && (format == TextureFormat.DXT5 || format == TextureFormat.BC4) ? "compact-v3" : "compact-v2";
        private const string ClearVersion = "clear-v1";
        private const int Band = 16, MinimumSize = 128;

        internal static bool Eligible(Texture2D texture) =>
            (texture.format == TextureFormat.BC7 || texture.format == TextureFormat.DXT5 || texture.format == TextureFormat.DXT1 || texture.format == TextureFormat.BC4) &&
            Math.Min(texture.width, texture.height) >= MinimumSize &&
            AssetDatabase.IsMainAsset(texture) && (AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) is TextureImporter importer
                ? importer.textureType == TextureImporterType.Default && Mathf.IsPowerOfTwo(texture.width) && Mathf.IsPowerOfTwo(texture.height)
                : MadeFromEligible(AssetDatabase.GetAssetPath(texture)));

        // Eligible ones and normal maps: a block nothing reads can hold anything. Not other passes' copies: their unread parts are small.
        private static bool Clearable(Texture2D texture) => Eligible(texture) ||
            (texture.format == TextureFormat.BC5 || texture.format == TextureFormat.DXT5 || texture.format == TextureFormat.BC7) &&
            Math.Min(texture.width, texture.height) >= MinimumSize && AssetDatabase.IsMainAsset(texture) &&
            AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) is TextureImporter importer &&
            importer.textureType == TextureImporterType.NormalMap && Mathf.IsPowerOfTwo(texture.width) && Mathf.IsPowerOfTwo(texture.height);

        // Read by a shader as a normal map, whatever its import settings say.
        internal static bool IsNormalMap(IEnumerable<TextureUsageRecord> uses) => uses.Any(u => u.Sampling.Semantics == TextureSemantics.Normal ||
            u.Material.shader.FindPropertyIndex(u.Property) is int index && index >= 0 && (u.Material.shader.GetPropertyFlags(index) & ShaderPropertyFlags.Normal) != 0);

        // The scan knows every texel the lookups reach. A setting that only forbids making the texture again does not matter here.
        internal static bool ReachKnown(TextureGroup group) =>
            group != null && (group.Warning == null || group.Warning == TextureSafety.PreservesCoverage) && group.ActiveUses.Any();

        // A shrunk copy, or a repacked or cut-out one of a texture that was not a normal map. A repacked side can be any eighth of a power of two.
        private static bool MadeFromEligible(string path) => TextureShrinker.IsGenerated(path) || GeneratedFiles.HasMarker<AssetImporter>(path, TextureCropper.ColourBlockMarker) || GeneratedFiles.HasMarker<AssetImporter>(path, TextureRepacker.ColourMarker);

        // Null: unreadable, nothing to change, or not measured smaller. Clearing alone is not measured: it only makes blocks equal, so a copy can be
        // larger only by what its file adds, some bytes.
        private static Texture2D Copy(TexturePass.Candidate from)
        {
            var source = from.Texture;
            bool compact = from.Edit.Settings.CompactTextures, reuse = compact && Eligible(source) && !IsNormalMap(from.Uses);
            if (!reuse && !(Clearable(source) && ReachKnown(from.Group))) return from.Keep(TexturePass.Unsuited);
            int bound = from.Edit.Settings.CompactWithin;
            string version = reuse ? Version(source.format, bound) : ClearVersion;
            bool added = false;
            var copy = TexturePass.Make(from, Folder, Marker, "_compact.asset", version, reach => string.Join("|", !reuse ? "" : bound > 0 ? "keeps ends, at most " + bound : SourceTexels.Key(source), reach, source.width, source.height), (raw, sampled, refused, path, mark) =>
            {
                if (!reuse && sampled == null) return null;
                var data = Compact(raw, source.format, source.width, source.height, source.mipmapCount, bound > 0 || !reuse ? null : SourceTexels.Of(source), sampled,
                    sampled == null ? null : Wraps(from.Group), bound, reuse);
                if (!reuse && data.SequenceEqual(raw)) { NotUniform.Add(refused); return null; } // Every such block is the same already.
                added = !File.Exists(LongPath.For(path));
                return Save(source, source.width, source.height, source.mipmapCount, data, path, mark);
            }, NotUniform.NotSmaller);
            if (!copy) return from.Keep(TextureSizeCapPass.NotSmaller);
            string output = AssetDatabase.GetAssetPath(copy);
            if (compact && BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(source), out long before) && BundleSizeEstimator.TryMeasure(output, out long after) && !BundleSizeEstimator.IsSmaller(source, copy, ref before, ref after))
            {
                NotUniform.Add(version + ":" + AssetImporter.GetAtPath(output).userData.Split(':')[1] + NotUniform.NotSmaller);
                if (added) AssetDatabase.DeleteAsset(output); // Not one an earlier build kept: a baked avatar can use it.
                return from.Keep(TextureSizeCapPass.NotSmaller);
            }
            CacheUsage.MarkUsed(output);
            return copy;
        }

        private static List<(TextureWrapMode U, TextureWrapMode V)> Wraps(TextureGroup group) =>
            group.ActiveUses.SelectMany(use => use.Sampling.GetPaths()).Select(path => (path.WrapU(group.Source), path.WrapV(group.Source))).Distinct().ToList();

        // Importer settings that are not part of the pixel data.
        private static readonly string[] Settings = { "m_StreamingMipmaps", "m_StreamingMipmapsPriority", "m_IgnoreMipmapLimit", "m_MipmapLimitGroupName",
            "m_IsAlphaChannelOptional", "m_AlphaIsTransparency", "m_LightmapFormat", "m_TextureSettings" };

        // Settings Save takes over that the copy's name would otherwise miss: mipmap limit and group, HDR packing, colour space of a format that does
        // not tell it (BC4). Empty for the usual values, so existing names stay. Not Alpha Is Transparency: past the import only the editor knows it.
        internal static string Unusual(Texture2D source)
        {
            using (var serialized = new SerializedObject(source))
            {
                string group = serialized.FindProperty("m_MipmapLimitGroupName")?.stringValue;
                int packing = serialized.FindProperty("m_LightmapFormat")?.intValue ?? 0;
                return (source.ignoreMipmapLimit ? "|nolimit" : "") + (string.IsNullOrEmpty(group) ? "" : "|group " + group) + (packing == 0 ? "" : "|packing " + packing) +
                    (source.isDataSRGB && !UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSRGBFormat(source.graphicsFormat) ? "|srgb" : "");
            }
        }

        // Every mip level's texels; null when the data does not fill the texture's own layout.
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

        // Compressed data as a texture asset with the source's format and settings; null unless it reloads with the same bytes and settings.
        internal static Texture2D Save(Texture2D source, int width, int height, int mips, byte[] data, string output, string userData, string name = null)
        {
            var work = new Texture2D(width, height, source.format, mips, !source.isDataSRGB) { name = name ?? source.name };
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
                // Binary: text would take twice the space.
                InternalEditorUtility.SaveToSerializedFileAndForget(new Object[] { work }, output, false);
                AssetDatabase.ImportAsset(output, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var made = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
                var importer = AssetImporter.GetAtPath(output);
                if (!made || importer == null || made.graphicsFormat != source.graphicsFormat || made.mipmapCount != mips || made.isReadable ||
                    made.streamingMipmaps != source.streamingMipmaps || made.wrapModeU != source.wrapModeU || made.wrapModeV != source.wrapModeV ||
                    made.filterMode != source.filterMode || made.anisoLevel != source.anisoLevel || !made.GetRawTextureData().SequenceEqual(data))
                {
                    AssetDatabase.DeleteAsset(output);
                    return null;
                }
                if (userData.Length == 0) return made;
                importer.userData = userData + ":" + FingerprintService.FileHash(output);
                importer.SaveAndReimport();
                return AssetDatabase.LoadAssetAtPath<Texture2D>(output);
            }
            finally { if (work) Object.DestroyImmediate(work); }
        }

        // texels: the source's per level (null for none). sampled: level 0 texels any lookup lands on, null for all. reuse: false only clears what is
        // not reached.
        internal static byte[] Compact(byte[] raw, TextureFormat format, int width, int height, int mips, byte[][] texels, bool[] sampled, List<(TextureWrapMode U, TextureWrapMode V)> wraps, int bound = 0, bool reuse = true)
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
                        if (reuse) BlockReuse.Run(blocks, format, w / 4, h / 4, texels?[level], keep, bound);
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
