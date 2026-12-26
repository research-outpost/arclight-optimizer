using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Uncompressed texels (RGBA32, per mip level) the importer encoded a texture from: a temporary copy of its file, imported with the same settings
    // but uncompressed. A copy this build made by moving another texture's compressed blocks registers the change (Derive), to repeat it on the
    // texels. Null when a texture or one of its levels has no source.
    internal static class SourceTexels
    {
        private static readonly Dictionary<Texture2D, (Texture2D From, Func<byte[][], byte[][]> Change)> Made = new Dictionary<Texture2D, (Texture2D, Func<byte[][], byte[][]>)>();
        internal static void BeginBuild() => Made.Clear();
        internal static void Derive(Texture2D copy, Texture2D from, Func<byte[][], byte[][]> change) => Made[copy] = (from, change);

        // Null: no file to read.
        private static string File(Texture2D texture)
        {
            string path = AssetDatabase.GetAssetPath(texture);
            return AssetImporter.GetAtPath(path) is TextureImporter && System.IO.File.Exists(LongPath.For(path)) ? path : null;
        }

        // What the texels come from, for cache keys.
        internal static string Key(Texture2D texture) =>
            Made.TryGetValue(texture, out var made) ? Key(made.From) : File(texture) is string path ? FingerprintService.FileHash(path) : "none";

        // Import settings the texels were made with; null: not known.
        internal static TextureImporter Importer(Texture2D texture) =>
            Made.TryGetValue(texture, out var made) ? Importer(made.From) : AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) as TextureImporter;

        internal static byte[][] Of(Texture2D texture)
        {
            if (Made.TryGetValue(texture, out var made)) return Of(made.From) is byte[][] from ? made.Change(from) : null;
            if (!(File(texture) is string path)) return null;
            // Name lets cache cleanup remove one an interrupted build left behind.
            string copy = AutomaticTextureOptimizer.CacheFolder + "/" + SourceImages.TempPrefix + Guid.NewGuid().ToString("N") + Path.GetExtension(path).ToLowerInvariant();
            try
            {
                GeneratedFiles.CopyFile(path, copy);
                AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
                if (!(AssetImporter.GetAtPath(copy) is TextureImporter plain)) return null;
                TextureSafety.CopyImporter((TextureImporter)AssetImporter.GetAtPath(path), plain);
                plain.SetPlatformTextureSettings(ChannelFormats.Standalone(plain, TextureImporterFormat.RGBA32));
                plain.SaveAndReimport();
                var read = AssetDatabase.LoadAssetAtPath<Texture2D>(copy);
                if (!read || read.format != TextureFormat.RGBA32 || read.width != texture.width || read.height != texture.height || read.mipmapCount != texture.mipmapCount) return null;
                var raw = read.GetRawTextureData();
                int at = 0;
                return Enumerable.Range(0, texture.mipmapCount).Select(level =>
                {
                    var texels = new byte[Math.Max(1, texture.width >> level) * Math.Max(1, texture.height >> level) * 4];
                    Buffer.BlockCopy(raw, at, texels, 0, texels.Length);
                    at += texels.Length;
                    return texels;
                }).ToArray();
            }
            finally { AssetDatabase.DeleteAsset(copy); }
        }
    }
}
