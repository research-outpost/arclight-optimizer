using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Menu icons are drawn small but imported at authored resolution (commonly 512-1024 squared, BC3 with mips), and the texture pass never sees them
    // (not on a material). Build copy through CappedCopy: mipmaps dropped (the GPU would read them only where the menu draws the icon smaller than
    // its own pixels), opaque DXT5 narrowed to DXT1, optional cap resampled by Unity's importer. Source never changed; copy kept only when the
    // measured bundle shrinks. An icon a build tool made has no file to import again: its copy takes the finished levels it needs.
    internal static class MenuIconOptimizer
    {
        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/MenuIcons";
        internal const string Marker = "ArclightIcon:";

        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        // Null: not a main texture asset, already as small as these changes allow, or not measured smaller. maxSize 0 keeps the authored size.
        // before/after: measured bundle bytes; both 0 without an estimate (Play Mode, a failed bundle build), shown as unmeasured.
        internal static Texture2D Resize(Texture2D source, int maxSize, out long before, out long after) =>
            CappedCopy.Make(source, maxSize, dropMips: true, narrowOpaque: true, Folder, Marker, "icon", allowCacheSource: false, out before, out after) ?? OneLevel(source, maxSize);

        // The largest level within the cap, alone, without the copy for scripts. Always smaller, so not measured.
        private static Texture2D OneLevel(Texture2D source, int maxSize)
        {
            string path = AssetDatabase.GetAssetPath(source);
            if (AssetImporter.GetAtPath(path) is TextureImporter || path.StartsWith(AutomaticTextureOptimizer.CacheFolder + "/", StringComparison.Ordinal) || GraphicsFormatUtility.IsCrunchFormat(source.format)) return null;
            int Size(int w, int h) => (int)((w + GraphicsFormatUtility.GetBlockWidth(source.graphicsFormat) - 1) / GraphicsFormatUtility.GetBlockWidth(source.graphicsFormat) *
                ((h + GraphicsFormatUtility.GetBlockHeight(source.graphicsFormat) - 1) / GraphicsFormatUtility.GetBlockHeight(source.graphicsFormat)) * GraphicsFormatUtility.GetBlockSize(source.graphicsFormat));
            int width = source.width, height = source.height, start = 0;
            bool anySize = GraphicsFormatUtility.IsASTCFormat(source.graphicsFormat) || !GraphicsFormatUtility.IsCompressedFormat(source.graphicsFormat);
            for (int level = 1; maxSize > 0 && Math.Max(width, height) > maxSize && level < source.mipmapCount; level++)
            {
                if (!anySize && ((width / 2) % 4 != 0 || (height / 2) % 4 != 0)) break; // No texture can start with such a level.
                start += Size(width, height);
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            if (source.mipmapCount == 1 && !source.isReadable) return null;
            var raw = source.GetRawTextureData();
            if (raw.Length < start + Size(width, height)) return null;
            var data = new byte[Size(width, height)];
            Buffer.BlockCopy(raw, start, data, 0, data.Length);
            string hash = TexturePass.Hash(data, "level-v1", source.name, width.ToString(), height.ToString(), TexturePass.Kept(source));
            var copy = TexturePass.Cached(source, Folder, hash, "_icon.asset", Marker + hash, (output, mark) => TextureCompactor.Save(source, width, height, 1, data, output, mark));
            if (copy) CacheUsage.MarkUsed(AssetDatabase.GetAssetPath(copy));
            return copy;
        }
    }
}
