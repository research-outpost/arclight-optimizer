using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Source images other than PNG (PSD, TGA, TIFF, BMP, JPEG). Unity flattens these itself, so pixels are read from an uncompressed copy with the
    // source's importer metadata: exactly the full-resolution pixels before GPU compression and mips. The replacement is a PNG of them with the same
    // import settings: the file type changes, the imported texture does not.
    internal static class SourceImages
    {
        private static readonly string[] Flattened = { ".psd", ".tga", ".tif", ".tiff", ".bmp", ".jpg", ".jpeg" };
        private static readonly string[] Platforms = { "Standalone", "Android", "iPhone", "WebGL", "Windows Store Apps" };
        internal const string TempPrefix = "_flatten_";

        internal static bool IsPng(string path) => path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

        internal static bool IsFlattened(string path) =>
            Flattened.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

        internal static bool IsSupported(string path) => IsPng(path) || IsFlattened(path);

        // Full resolution, as Unity imports the source file.
        internal static void Size(TextureImporter importer, out int width, out int height) =>
            importer.GetSourceTextureWidthAndHeight(out width, out height);

        // More than 8 bits per channel, which the 8-bit copy rounds. PSD and TIFF can; an unreadable header counts.
        internal static bool Deep(string path, byte[] file)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".psd") return file.Length < 24 || (file[22] << 8 | file[23]) > 8;
            return (extension == ".tif" || extension == ".tiff") && TiffBits(file) > 8;
        }

        // Tag 258 of a TIFF's first image; 16 when unreadable.
        private static int TiffBits(byte[] file)
        {
            if (file.Length < 8 || file[0] != file[1] || file[0] != 'I' && file[0] != 'M') return 16;
            bool little = file[0] == 'I';
            if (file[little ? 2 : 3] != 42) return 16; // BigTIFF (43) has another layout.
            long Read(long at, int size)
            {
                if (at < 0 || at + size > file.Length) return -1;
                long value = 0;
                for (int i = 0; i < size; i++) value |= (long)file[at + i] << 8 * (little ? i : size - 1 - i);
                return value;
            }
            long directory = Read(4, 4), count = Read(directory, 2);
            if (count <= 0) return 16;
            for (long i = 0, entry = directory + 2; i < count; i++, entry += 12)
                if (Read(entry, 2) == 258) return (int)(Read(entry + 4, 4) <= 2 ? Read(entry + 8, 2) : Read(Read(entry + 8, 4), 2)) is int bits && bits > 0 ? bits : 16;
            return 1; // The tag's default.
        }

        // The temporary copy lives in the cache folder only during the call.
        internal static Color32[] Flatten(string path, string folder, out PngInfo info)
        {
            string sourceMeta = path + ".meta";
            if (!File.Exists(LongPath.For(sourceMeta))) throw new InvalidOperationException("Source importer metadata is missing; original retained.");
            // Alpha from grayscale is derived again when the output imports, and transparency dilation has by then changed the RGB of see-through
            // pixels, so their alpha could change.
            if (AssetImporter.GetAtPath(path) is TextureImporter source && source.alphaSource == TextureImporterAlphaSource.FromGrayScale && source.alphaIsTransparency)
                throw new InvalidOperationException("Alpha from grayscale would be derived twice; original retained.");
            // Same metadata, so format options such as PSD matte removal and the alpha source match.
            string meta = GenerationCoordinator.CopiedImporterMeta(sourceMeta, "AvatarTextureOptimizer:flatten");
            if (meta == null) throw new InvalidOperationException("Source importer metadata could not be reused to flatten the image; original retained.");

            string temp = folder + "/" + TempPrefix + Guid.NewGuid().ToString("N") + Path.GetExtension(path).ToLowerInvariant();
            try
            {
                GeneratedFiles.CopyFile(path, temp);
                File.WriteAllText(temp + ".meta", meta, new UTF8Encoding(false));
                AssetDatabase.ImportAsset(temp, ImportAssetOptions.ForceSynchronousImport);
                var importer = AssetImporter.GetAtPath(temp) as TextureImporter;
                if (!importer) throw new InvalidOperationException("The source image could not be imported for flattening; original retained.");
                importer.isReadable = true;
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                importer.crunchedCompression = false;
                importer.mipmapEnabled = false;
                importer.streamingMipmaps = false;
                importer.npotScale = TextureImporterNPOTScale.None;
                importer.maxTextureSize = 16384;
                // The replacement imports with the source's swizzle, so the pixels must not carry it already.
                importer.swizzleR = TextureImporterSwizzle.R; importer.swizzleG = TextureImporterSwizzle.G;
                importer.swizzleB = TextureImporterSwizzle.B; importer.swizzleA = TextureImporterSwizzle.A;
                // Nor a normal map import's changes: a flipped green channel, X and Y stored in other channels.
                if (importer.textureType == TextureImporterType.NormalMap)
                {
                    importer.flipGreenChannel = false;
                    importer.textureType = TextureImporterType.Default;
                    importer.sRGBTexture = false;
                }
                foreach (string platform in Platforms) importer.ClearPlatformTextureSettings(platform);
                importer.SaveAndReimport();

                var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(temp);
                if (!texture) throw new InvalidOperationException("The source image could not be flattened; original retained.");
                importer.GetSourceTextureWidthAndHeight(out int width, out int height);
                if (texture.width != width || texture.height != height)
                    throw new InvalidOperationException("The flattened image size differs from the source size; original retained.");
                UvCoverageRasterizer.ValidateSize(width, height);
                bool alpha = texture.format == TextureFormat.RGBA32 || texture.format == TextureFormat.ARGB32;
                info = new PngInfo { Width = width, Height = height, Alpha = alpha, BitDepth = 8, ColorType = alpha ? 6 : 2 };
                return texture.GetPixels32();
            }
            finally
            {
                if (File.Exists(temp) || File.Exists(temp + ".meta")) AssetDatabase.DeleteAsset(temp);
                if (File.Exists(temp)) File.Delete(temp);
                if (File.Exists(temp + ".meta")) File.Delete(temp + ".meta");
            }
        }
    }
}
