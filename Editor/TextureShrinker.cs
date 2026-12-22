using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Shrink Smooth Textures, PC only): halves a texture whose full resolution shows next to nothing its half resolution
    // does not. The full-size mip level is dropped and the rest is kept byte for byte, so nothing is encoded again and the
    // GPU picks the same level as before wherever it did not use the dropped one: only a close look can differ.
    //  - The half-size level is scaled back up the way the GPU magnifies it (bilinear, in linear light for colour textures) and
    //    compared with the full-size one. In every Patch x Patch part the mesh reads, the root mean square difference, taken
    //    on the channel that differs most, must stay within Limit levels of 255: an average over the texture would hide one
    //    soft edge. A texture whose lookups are unknown is compared everywhere.
    //  - Repeated while the smaller level still passes against the original.
    // Runs after the size cap, on the textures that ship. Left alone: whatever the size cap could not replace everywhere, the
    // cap's exclusion list, menu icons, normal maps, point-filtered textures and formats TextureCompactor does not edit.
    internal static class TextureShrinker
    {
        internal sealed class Result { public int Textures, Materials, Unmeasured; public long Bytes, PixelsBefore, PixelsAfter; }

        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Shrunk";
        internal const string Marker = "ArclightShrunk:";
        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        private const string Version = "shrink-v1";
        private const int Patch = 32, Smallest = 128;
        private const float Limit = 4;

        internal static Result Run(GameObject root, ScanResult scan, AvatarAnalysis analysis, Action<Object, Object> register, HashSet<Texture> excluded, OptimizationProgress progress = null)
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
                if (icons.Contains(texture) || excluded != null && excluded.Contains(texture) || texture.mipmapCount < 2 || texture.filterMode == FilterMode.Point || !TextureCompactor.Eligible(texture)) continue;
                groups.TryGetValue(texture, out var group);
                var smallest = new Vector2Int(Smallest, Smallest); // An adapter may name a size below which its shader ignores the texture.
                if (group != null) foreach (var use in group.Uses) smallest = Vector2Int.Max(smallest, use.Sampling.MinCropSize);
                // A texture that also stands for merged duplicates has uses its group may not list by this name; reach is unknown.
                var copy = Make(texture, group != null && !scan.Duplicates.ContainsValue(texture) ? group : null, smallest, coverage);
                if (!copy) continue;
                copies[texture] = copy;
                register(texture, copy);
                result.Textures++;
                result.PixelsBefore += (long)texture.width * texture.height;
                result.PixelsAfter += (long)copy.width * copy.height;
                // Smaller by construction, so an unmeasured copy is kept.
                if (BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(texture), out long before) && BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(copy), out long after)) result.Bytes += before - after;
                else result.Unmeasured++;
            }
            if (copies.Count > 0) result.Materials = TextureSizeCapPass.Repoint(root, audited, copies, register);
            return result;
        }

        // The smaller copy (cached by everything it is made from), or null when half the size would show.
        private static Texture2D Make(Texture2D source, TextureGroup group, Vector2Int smallest, UvCoverageCache coverage)
        {
            var raw = source.GetRawTextureData();
            if (raw.Length == 0) return null;
            string reach = null;
            // An unknown lookup, or UVs past the analysis budget: every texel counts.
            try { if (group != null && group.Warning == null && group.ActiveUses.Any()) reach = UvCoverageCache.CreateKey(group, source.width, source.height, 0, false, null); }
            catch (InvalidOperationException) { }
            string hash = FingerprintService.Hash(raw, System.Text.Encoding.UTF8.GetBytes(string.Join("|", Version, reach ?? "all", source.width, source.height, smallest,
                source.graphicsFormat, source.mipmapCount, source.wrapModeU, source.wrapModeV, source.filterMode, source.anisoLevel, source.mipMapBias, source.streamingMipmaps, source.streamingMipmapsPriority)));
            string kept = Version + ":" + hash;
            if (NotUniform.Known(kept)) return null; // Did not pass before (the same memo as other refused textures).
            string output = GeneratedFiles.OutputPath(Folder, GeneratedFiles.SafeName(source.name), hash, "_shrunk.asset");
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
                var mips = TextureCompactor.Decode(source, raw);
                if (mips == null) return null;
                int dropped = 0;
                while (dropped + 1 < mips.Length && source.width >> (dropped + 1) >= smallest.x && source.height >> (dropped + 1) >= smallest.y &&
                    Reproduces(mips[0], source.width, source.height, mips[dropped + 1], dropped + 1, source.isDataSRGB, sampled)) dropped++;
                if (dropped == 0) { NotUniform.Add(kept); return null; }
                int blockSize = (int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockSize(source.graphicsFormat);
                int skip = Enumerable.Range(0, dropped).Sum(level => (source.width >> level) / 4 * ((source.height >> level) / 4) * blockSize);
                copy = TextureCompactor.Save(source, source.width >> dropped, source.height >> dropped, source.mipmapCount - dropped, raw.Skip(skip).ToArray(), output, Marker + hash);
                if (!copy) return null;
            }
            CacheUsage.MarkUsed(output);
            SourceTexels.Derive(copy, source, levels => levels.Skip(source.mipmapCount - copy.mipmapCount).ToArray());
            return copy;
        }

        private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i => Mathf.GammaToLinearSpace(i / 255f)).ToArray();
        private static readonly float[] Straight = Enumerable.Range(0, 256).Select(i => i / 255f).ToArray();

        // Whether level small (1 / 2^level the size), magnified, matches the full-size texels in every patch.
        internal static bool Reproduces(Color32[] full, int width, int height, Color32[] small, int level, bool srgb, bool[] sampled)
        {
            int w = width >> level, h = height >> level, scale = 1 << level;
            var curve = srgb ? Linear : Straight;
            bool passes = true;
            Parallel.For(0, height / Patch, (row, loop) =>
            {
                for (int column = 0; column < width / Patch && passes; column++)
                {
                    double sum = 0;
                    int count = 0;
                    for (int y = row * Patch; y < (row + 1) * Patch; y++)
                        for (int x = column * Patch; x < (column + 1) * Patch; x++)
                        {
                            if (sampled != null && !sampled[y * width + x]) continue;
                            // The texel centre in the small level's texels. The outer edge reads its own texel, not the wrapped one.
                            float u = (x + .5f) / scale - .5f, v = (y + .5f) / scale - .5f;
                            int x0 = (int)Math.Floor(u), y0 = (int)Math.Floor(v);
                            float fx = u - x0, fy = v - y0;
                            int x1 = Math.Min(w - 1, x0 + 1), y1 = Math.Min(h - 1, y0 + 1);
                            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
                            Color32 a = small[y0 * w + x0], b = small[y0 * w + x1], c = small[y1 * w + x0], d = small[y1 * w + x1], from = full[y * width + x];
                            float Mix(float p, float q, float r, float s) => (p + (q - p) * fx) * (1 - fy) + (r + (s - r) * fx) * fy;
                            float Off(byte p, byte q, byte r, byte s, byte was)
                            {
                                float value = Mix(curve[p], curve[q], curve[r], curve[s]);
                                return Math.Abs((srgb ? Mathf.LinearToGammaSpace(value) : value) * 255 - was);
                            }
                            float off = Math.Max(Math.Max(Off(a.r, b.r, c.r, d.r, from.r), Off(a.g, b.g, c.g, d.g, from.g)),
                                Math.Max(Off(a.b, b.b, c.b, d.b, from.b), Math.Abs(Mix(a.a, b.a, c.a, d.a) - from.a)));
                            sum += off * off;
                            count++;
                        }
                    if (count > 0 && sum > Limit * Limit * count) { passes = false; loop.Stop(); }
                }
            });
            return passes;
        }
    }
}
