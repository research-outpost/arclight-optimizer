using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer
{
    // Large texture whose texels are almost all fully transparent (decal, cutout): draws next to nothing wherever the shader uses its alpha, still
    // costs full texture memory. No build pass can shrink one (a decal maps its whole texture inside its placement, so no unused texel to crop), so a
    // card states the cost and the manual fix.
    // Read from the decoded PNG, not the import: that may be compressed already, and a palette image's alpha only shows once decoded.
    internal static partial class AvatarAnalyzer
    {
        private const int EmptySizeCandidate = 1024;
        private const double EmptyTransparentShare = 0.999;
        // Below this no card even for an empty image: the card is about memory somebody would miss (98 KiB of mostly transparent 2048 px title card
        // next to a 5.3 MiB decal only dilutes it).
        private const long EmptyMemoryFloor = 512 * 1024;

        private static void EmptyTextureChecks(Avatar avatar, List<Finding> findings)
        {
            var seen = new HashSet<Texture2D>();
            var empty = new List<(Texture2D Texture, double Share, int Size, string Content)>();
            var textures = avatar.Root.GetComponentsInChildren<Renderer>(true)
                .Where(r => (r is SkinnedMeshRenderer || r is MeshRenderer) && !EditorOnly(r.transform, avatar.Root.transform))
                .SelectMany(r => r.sharedMaterials).Where(m => m)
                .SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)).OfType<Texture2D>();
            foreach (var texture in textures)
            {
                if (!texture || !seen.Add(texture)) continue;
                int size = Mathf.Max(texture.width, texture.height);
                if (size < EmptySizeCandidate || CostHints.Bytes(texture) < EmptyMemoryFloor) continue;
                double share = TransparentShare(texture, out string content);
                if (share < EmptyTransparentShare) continue;
                empty.Add((texture, share, size, content));
            }
            if (empty.Count == 0) return;

            empty = empty.OrderByDescending(entry => CostHints.Bytes(entry.Texture)).ToList();
            long bytes = empty.Sum(entry => CostHints.Bytes(entry.Texture));
            findings.Add(new Finding
            {
                Severity = Severity.TidyUp, Key = "emptytexture|", Target = empty[0].Texture,
                Title = N(empty.Count, "texture") + (empty.Count == 1 ? " is" : " are") + " almost entirely transparent",
                Detail = N(empty.Count, "texture") + " at " + EmptySizeCandidate + " px or more " +
                    (empty.Count == 1 ? "is" : "are") + " at least 99.9% fully transparent: wherever a shader uses that alpha " +
                    "(a decal, a mask, a cutout) almost nothing is drawn, yet the texels cost their full size in texture memory. " +
                    "No build pass can shrink one, because a decal maps its whole texture inside the region its placement covers. " +
                    "Texture memory: " + Bytes(bytes) + "." + "\n" +
                    Bullets(empty.Select(entry => entry.Texture.name + " (" + entry.Size + " px, " + Percent(entry.Share) +
                        " transparent, " + Bytes(CostHints.Bytes(entry.Texture)) + ")" +
                        (string.IsNullOrEmpty(entry.Content) ? "" : "; " + entry.Content))),
                Fix = "If the decal or mask is not needed, clear its texture slot. If it is, a decal whose whole content is the " +
                    "rectangle named above can use a copy of exactly that rectangle for a fraction of the memory: multiply its X and Y scale " +
                    "by the scale the line gives, and add (place - 0.5) x its old scale to its position. Otherwise lower that " +
                    "texture's Max Size in its import settings, and Texture Size Cap does the same for every texture on the avatar.",
                Identity = string.Join("\n", empty.Select(entry => entry.Texture.name + "|" + entry.Size + "|" + Percent(entry.Share)))
            });
        }

        // Share of texels with alpha exactly 0. -1 when that says nothing: not readable as PNG here (not an asset, no alpha channel, unhandled
        // header), import takes alpha from elsewhere or drops it, or clear texels hold more than one colour (packed mask, whose data alpha does not
        // hide).
        private static double TransparentShare(Texture2D texture, out string content)
        {
            content = null;
            string path = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(LongPath.For(path)) || !(AssetImporter.GetAtPath(path) is TextureImporter importer) ||
                importer.alphaSource != TextureImporterAlphaSource.FromInput || importer.swizzleA != TextureImporterSwizzle.A) return -1;
            try
            {
                // Decode only files with alpha: a 4096 px one takes 64 MB. Inspect counts a palette's transparency.
                var bytes = File.ReadAllBytes(LongPath.For(path));
                if (!PngPixels.Inspect(bytes).Alpha) return -1;
                var pixels = PngPixels.Decode(bytes, out var info);
                if (pixels == null || pixels.Length == 0) return -1;
                long transparent = 0;
                var clear = new Color32();
                foreach (var pixel in pixels)
                {
                    if (pixel.a != 0) continue;
                    if (transparent++ == 0) clear = pixel;
                    else if (pixel.r != clear.r || pixel.g != clear.g || pixel.b != clear.b) return -1;
                }
                double share = (double)transparent / pixels.Length;
                if (share >= EmptyTransparentShare) content = Content(pixels, info.Width, info.Height);
                return share;
            }
            catch (Exception) { return -1; }
        }

        // For visible texels of one colour: the rectangle to use instead of the sheet, its colour, centre in the sheet and share of the sheet's width
        // and height. Empty when nothing is visible or there is more than one colour (no such copy exists).
        private static string Content(Color32[] pixels, int width, int height)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            var colours = new HashSet<Color32>();
            for (int i = 0; i < pixels.Length; i++)
            {
                if (pixels[i].a == 0) continue;
                int x = i % width, y = i / width;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                if (colours.Count < 8) colours.Add(pixels[i]);
            }
            if (maxX < minX || colours.Count > 1) return null;
            int squareWidth = maxX - minX + 1, squareHeight = maxY - minY + 1;
            var colour = colours.First();
            string where = "at (" + minX + "," + minY + "), " + "place " +
                Number((minX + squareWidth / 2f) / width, 4) + ", " + Number((minY + squareHeight / 2f) / height, 4) +
                ", scale " + Number((float)squareWidth / width, 4) + ", " + Number((float)squareHeight / height, 4);
            return "content " + squareWidth + "x" + squareHeight + " of RGBA(" + colour.r + "," + colour.g + "," + colour.b + "," + colour.a +
                ") " + where;
        }

        private static string Number(float value, int decimals) =>
            value.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture);

        private static string Percent(double share) => (share * 100.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "%";
    }
}
