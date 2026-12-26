using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Shrink Smooth Textures, PC only): halves a texture (down to 128 texels) whose full resolution shows next to nothing its half does not.
    // Drops the full-size mip level and keeps the rest byte for byte: nothing is encoded again, and the GPU picks the same level as before wherever
    // it did not use the dropped one. Only a close look can differ.
    // - The half-size level, scaled up as the GPU magnifies it (bilinear, in linear light for colour textures), is compared with the full one. In
    //   every Patch x Patch part the mesh reads, the root mean square difference on the channel that differs most must stay within Limit levels of
    //   255: an average over the texture would hide one soft edge. Unknown lookups: compared everywhere.
    // - Repeated while the smaller level still passes against the original.
    // - A texture read at a given mip level (a blurred matcap) stays: with fewer levels the same number is a blurrier one.
    // Runs after the size cap, on the textures that ship. Left alone: what the size cap could not replace everywhere, the cap's exclusion list, menu
    // icons, normal maps, point-filtered textures, formats TextureCompactor does not edit.
    internal static class TextureShrinker
    {
        internal static Pass Step(BuildContext ctx, Action<Object, Object> register) => TexturePass.Copies(ctx, register, nameof(TextureShrinker), "Shrinking smooth textures",
            "no texture was shrunk", .92f, "Shrink Smooth Textures", "Shrunk textures", s => s.ShrinkTextures, Copy, done =>
                "Shrank " + OptimizationLog.Plural(done.Textures, "smooth texture") + " (" + (100 - 100 * done.PixelsAfter / Math.Max(1, done.PixelsBefore)) + "% fewer pixels).");

        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Shrunk";
        internal const string Marker = "ArclightShrunk:";
        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        private const string Version = "shrink-v1";
        private const int Patch = 32, Smallest = 128;
        private const float Limit = 4;

        // Null when half the size would show.
        private static Texture2D Copy(TexturePass.Candidate from)
        {
            var source = from.Texture;
            var excluded = from.Edit.Settings.KeepSize;
            if (excluded != null && excluded.Contains(source)) return from.Keep(TextureSizeCapPass.Listed);
            if (source.mipmapCount < 2 || source.filterMode == FilterMode.Point || !TextureCompactor.Eligible(source) || TextureCompactor.IsNormalMap(from.Uses)) return from.Keep(TexturePass.Unsuited);
            if (from.Uses.Count == 0 || from.Uses.Any(u => MayReadGivenLevel(u, from.Edit.Avatar))) return from.Keep("its shader may need the full size");
            var smallest = new Vector2Int(Smallest, Smallest); // An adapter may name a size below which its shader ignores the texture.
            foreach (var use in from.Uses) smallest = Vector2Int.Max(smallest, use.Sampling.MinCropSize);
            if (source.width >> 1 < smallest.x || source.height >> 1 < smallest.y) return from.Keep(TexturePass.Unsuited);
            var copy = TexturePass.Make(from, Folder, Marker, "_shrunk.asset", Version, reach => string.Join("|", reach, source.width, source.height, smallest) + Between(from.Group, reach), (raw, sampled, refused, output, mark) =>
            {
                var mips = TextureCompactor.Decode(source, raw);
                if (mips == null) return null;
                int dropped = 0;
                while (dropped + 1 < mips.Length && source.width >> (dropped + 1) >= smallest.x && source.height >> (dropped + 1) >= smallest.y &&
                    Reproduces(mips[0], source.width, source.height, mips[dropped + 1], dropped + 1, source.isDataSRGB, sampled)) dropped++;
                if (dropped == 0) { NotUniform.Add(refused); return null; }
                int blockSize = (int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockSize(source.graphicsFormat);
                int skip = Enumerable.Range(0, dropped).Sum(level => (source.width >> level) / 4 * ((source.height >> level) / 4) * blockSize);
                return TextureCompactor.Save(source, source.width >> dropped, source.height >> dropped, source.mipmapCount - dropped, raw.Skip(skip).ToArray(), output, mark);
            });
            if (!copy) return from.Keep("half the size would look different");
            CacheUsage.MarkUsed(AssetDatabase.GetAssetPath(copy));
            SourceTexels.Derive(copy, source, levels => levels.Skip(source.mipmapCount - copy.mipmapCount).ToArray());
            return copy;
        }

        // Up to 1.9.1 a triangle thinner than a texel was compared at the texel it lies in, not at all it reads: only copies made for such triangles,
        // and refusals, get another name.
        private static string Between(TextureGroup group, string reach) => reach != "all" && UvCoverageRasterizer.HasThin(group) ? "|between" : "";

        // Of lilToon's own textures only matcaps are read at a given level, their Blur setting (lil_common_frag.hlsl 1542 and 1610; every other
        // explicit level there is 0). Elsewhere only a lookup an adapter describes is known to pick its level by distance.
        private static bool MayReadGivenLevel(TextureUsageRecord use, AvatarAnalysis analysis)
        {
            if (!LilToonAdapter.Fields.ContainsKey(use.Property) || use.Sampling.AdapterId?.Contains(LilToonAdapter.Id) != true)
                return (!use.Sampling.Supported || use.Sampling.UnsafeOverride) && !use.Sampling.NotSampled;
            string blur = use.Property == "_MatCapTex" ? "_MatCapLod" : use.Property == "_MatCap2ndTex" ? "_MatCap2ndLod" : null;
            return blur != null && use.Material.HasProperty(blur) && (use.Material.GetFloat(blur) != 0 || analysis.AnimatedMaterialProperties(use.Renderer).Contains(blur));
        }

        private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i => Mathf.GammaToLinearSpace(i / 255f)).ToArray();
        private static readonly float[] Straight = Enumerable.Range(0, 256).Select(i => i / 255f).ToArray();

        // Level small (1 / 2^level the size), magnified, matches the full-size texels in every patch.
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
                            // Texel centre in the small level's texels. The outer edge reads its own texel, not the wrapped one.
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
