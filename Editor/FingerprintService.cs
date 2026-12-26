using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Mono's file APIs in the editor are not long-path aware even when Windows is: files at MAX_PATH or longer (Unity itself imports them) cannot be
    // opened by name. \\?\ lifts that; it needs the absolute, backslash-separated path of Path.GetFullPath, and \\?\UNC\ for UNC roots. Shorter paths
    // are unchanged.
    internal static class LongPath
    {
        internal static string For(string path)
        {
            if (UnityEngine.Application.platform != UnityEngine.RuntimePlatform.WindowsEditor ||
                path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            string full = Path.GetFullPath(path);
            if (full.Length < 260) return path;
            return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }

        // Use for every size check: a stat of the bare path fails past MAX_PATH while the reads next to it succeed.
        internal static long Length(string path) => new FileInfo(For(path)).Length;
    }

    // Shared by the generated build copies (audio, capped textures, crops, generated PNGs). Every string built here is part of a cache file's name,
    // marker or SessionState key: changing one regenerates the cache.
    internal static class GeneratedFiles
    {
        internal static string SafeName(string name) =>
            new string(name.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').Take(36).ToArray());

        // folder/<safeName, shortened as needed>_<12 signature hex digits><tail>. Unity's own tools fail past MAX_PATH, so the copy's .meta, the
        // longest file, stays within 259 characters. Null: folder too deep; a source left as it is beats stopping every later pass.
        internal static string OutputPath(string folder, string safeName, string signature, string tail)
        {
            tail = "_" + signature.Substring(0, 12) + tail;
            int budget = 259 - Path.GetFullPath(folder + "/" + tail + ".meta").Length;
            if (budget < 0) return null;
            return folder + "/" + safeName.Substring(0, Math.Min(safeName.Length, budget)) + tail;
        }

        // A remade copy keeps the GUID of the one it replaces: an avatar the user baked by hand can use it.
        internal static string KeepGuid(string meta, string path)
        {
            string old = OldGuid(path);
            Unlock(path);
            return old == null ? meta : System.Text.RegularExpressions.Regex.Replace(meta, "(?m)^guid: [0-9a-f]{32}", "guid: " + old);
        }

        // Leaves only the old copy's GUID at this path; the next import starts from the default settings.
        internal static void MakeWay(string path)
        {
            Unlock(path);
            if (OldGuid(path) is string old) File.WriteAllText(LongPath.For(path + ".meta"), "fileFormatVersion: 2\nguid: " + old + "\n");
        }

        // A file under version control is read-only, and Windows gives its copy the same.
        internal static void CopyFile(string from, string path)
        {
            File.Copy(LongPath.For(from), LongPath.For(path), true);
            Unlock(path);
        }

        private static void Unlock(string path)
        {
            foreach (string file in new[] { LongPath.For(path), LongPath.For(path + ".meta") })
                if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }

        private static string OldGuid(string path)
        {
            string meta = LongPath.For(path + ".meta");
            var found = File.Exists(meta) ? System.Text.RegularExpressions.Regex.Match(File.ReadAllText(meta), "(?m)^guid: ([0-9a-f]{32})") : null;
            return found != null && found.Success ? found.Groups[1].Value : null;
        }

        // Whether path holds an importer of type T whose userData starts with marker (a copy Arclight wrote).
        internal static bool HasMarker<T>(string path, string marker) where T : AssetImporter =>
            !string.IsNullOrEmpty(path) && AssetImporter.GetAtPath(path) is T importer &&
            (importer.userData ?? "").StartsWith(marker, StringComparison.Ordinal);

        // Hash of the source's bytes, raw .meta and extra: names and marks a copy. Memoized in SessionState (survives Play Mode's domain reloads)
        // under keyPrefix + version + Unity's dependency hash (content and importer) + the .meta's hash + keySuffix, so a big source is re-read only
        // when it changes. Null when either file cannot be read; not memoized.
        internal static string SourceSignature(string keyPrefix, string path, string meta, string keySuffix = "", byte[] extra = null)
        {
            try
            {
                string key = keyPrefix + FingerprintService.Version + "." + AssetDatabase.GetAssetDependencyHash(path) + "." + FingerprintService.FileHash(meta) + keySuffix;
                string cached = SessionState.GetString(key, "");
                if (cached.Length > 0) return cached;
                var source = File.ReadAllBytes(LongPath.For(path));
                var metaBytes = File.ReadAllBytes(LongPath.For(meta));
                string hash = extra == null ? FingerprintService.Hash(source, metaBytes) : FingerprintService.Hash(source, metaBytes, extra);
                SessionState.SetString(key, hash);
                return hash;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
        }
    }

    internal static class Lookups
    {
        internal static TValue At<TKey, TValue>(this Dictionary<TKey, TValue> lookup, TKey key) where TValue : new()
        {
            if (!lookup.TryGetValue(key, out var value)) lookup.Add(key, value = new TValue());
            return value;
        }
    }

    internal static class Duplicates
    {
        // Each item equal to an earlier one, with the first such. signature: everything that tells items apart; null: stays out. The hash only sorts;
        // the data itself is compared.
        internal static Dictionary<T, T> Of<T>(IEnumerable<T> items, Func<T, byte[]> signature)
        {
            var keepers = new Dictionary<string, List<(T Item, byte[] Data)>>(StringComparer.Ordinal);
            var replace = new Dictionary<T, T>();
            foreach (var item in items)
            {
                byte[] data = signature(item);
                if (data == null) continue;
                string hash = FingerprintService.Hash(data);
                var bucket = keepers.At(hash);
                int at = bucket.FindIndex(k => k.Data.SequenceEqual(data));
                if (at < 0) bucket.Add((item, data)); else replace.Add(item, bucket[at].Item);
            }
            return replace;
        }
    }

    internal static class FingerprintService
    {
        public const string Version = "png-reimport-v22-r8";
        public static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes));
        }
        // Equals Hash of the joined array, without copying large files into one array.
        public static string Hash(params byte[][] parts) => Hex(Sha256(parts));
        internal static byte[] Sha256(params byte[][] parts)
        {
            using (var sha = SHA256.Create())
            {
                foreach (var part in parts) sha.TransformBlock(part, 0, part.Length, null, 0);
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return sha.Hash;
            }
        }
        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        // A build asks for the same hash several times (scan, recipe, cache check, apply): re-read only when size or write time changed. Main thread
        // only.
        private static readonly Dictionary<string, (long Length, long Written, string Hash)> fileHashes = new Dictionary<string, (long, long, string)>(StringComparer.Ordinal);

        public static string FileHash(string path)
        {
            var info = new FileInfo(LongPath.For(path));
            long length = info.Length, written = info.LastWriteTimeUtc.Ticks;
            if (fileHashes.TryGetValue(path, out var known) && known.Length == length && known.Written == written) return known.Hash;
            string hash;
            using (var stream = File.OpenRead(LongPath.For(path)))
            using (var sha = SHA256.Create()) hash = Hex(sha.ComputeHash(stream));
            if (fileHashes.Count > 4096) fileHashes.Clear(); // A long editor session.
            fileHashes[path] = (length, written, hash);
            return hash;
        }
        public static string Id(UnityEngine.Object asset)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long localId) || string.IsNullOrEmpty(guid))
                throw new InvalidOperationException("Texture needs a persistent asset GUID.");
            return guid + "_" + localId;
        }
        public static string ImporterHash(UnityEngine.Object asset) => FileHash(AssetDatabase.GetAssetPath(asset) + ".meta");

        // Identifies the generated PNG, so only what determines its pixels and import: source bytes and importer (padding, normal fill, copied
        // settings), and the sampled UV geometry of every use. Material values, object names and animation count only through the sampling paths, so
        // colour edits, renames or other avatars with the same coverage reuse one output. Every scan re-checks eligibility and animation safety.
        // Shader files, meshes and triangle order do not count: lilToon rewrites its own files at an upload, and variants of one avatar can share
        // copies. A changed shader model that samples otherwise records other paths.
        public static string Recipe(TextureGroup group)
        {
            if (group.CachedRecipe != null) return group.CachedRecipe;
            return RecomputeRecipe(group);
        }

        // Not the memo: the recheck during generation must notice a source that changed on disk since. FileHash re-reads when size or write time
        // changed.
        public static string RecipeRefreshed(TextureGroup group) => RecomputeRecipe(group);

        private static string RecomputeRecipe(TextureGroup group)
        {
            var path = AssetDatabase.GetAssetPath(group.Source);
            string sourceHash = FileHash(path);
            var uses = SampledTriangles(group);
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Version); writer.Write(Id(group.Source)); writer.Write(sourceHash);
                writer.Write(ImporterHash(group.Source));
                writer.Write(group.RepairsPadding);
                // Opt-in: a verdict decided with it on must never be reused with it off.
                writer.Write(ChannelFormats.NarrowBc7);
                // A texture in the Exclude Textures From Narrowing list keeps BC7, so its verdict differs. Only with the option on: default recipes
                // are unchanged.
                if (ChannelFormats.NarrowBc7) writer.Write(ChannelFormats.NarrowExcluded(group.Source));
                // Constants a cached "retained" outcome depends on: a change revisits those textures.
                writer.Write(RetainedException.MinimumUnusedTexels);
                writer.Write(AvatarTextureOptimizer.GetPaddingPixels(group.Source.width, group.Source.height));
                // The size estimate that gates a replacement depends on the build target.
                writer.Write((int)EditorUserBuildSettings.activeBuildTarget);
                writer.Write(ImportOverride);
                // A platform switch can change the imported resolution but not the source metadata.
                writer.Write(group.Source.width); writer.Write(group.Source.height);
                writer.Write((int)group.Source.wrapModeU); writer.Write((int)group.Source.wrapModeV);
                writer.Write(uses.Count);
                foreach (string use in uses) writer.Write(use);
                writer.Flush(); stream.Position = 0;
                using (var sha = SHA256.Create())
                {
                    group.CachedSourceHash = sourceHash;
                    return group.CachedRecipe = Hex(sha.ComputeHash(stream));
                }
            }
        }

        // "Texture Compression" in Unity's Build Settings changes every import, so every measured size and "no saving". Empty without it.
        internal static string ImportOverride => EditorUserBuildSettings.overrideTextureCompression == UnityEditor.Build.OverrideTextureCompression.NoOverride
            ? "" : "|" + EditorUserBuildSettings.overrideTextureCompression;

        internal static string SourceHash(TextureGroup group)
        {
            Recipe(group);
            return group.CachedSourceHash;
        }

        // All the generator takes from the uses: the kind of sampling and each path's triangles. Coverage is their union.
        private static SortedSet<string> SampledTriangles(TextureGroup group)
        {
            string Exact(params float[] values) => string.Join(",", values.Select(BitConverter.SingleToInt32Bits));
            var sampled = new Dictionary<string, HashSet<(UnityEngine.Vector2, UnityEngine.Vector2, UnityEngine.Vector2)>>();
            foreach (var use in group.ActiveUses)
                foreach (var path in use.Sampling.GetPaths())
                {
                    string key = use.Sampling.Semantics + "|" + use.Sampling.Channels + "|" + path.UvChannel + "|" + Exact(path.Scale.x, path.Scale.y, path.Offset.x, path.Offset.y) + "|" + path.FixedRepeat + "|" +
                        path.WrapU(group.Source) + "|" + path.WrapV(group.Source) + "|" + string.Join(";", (path.AnimatedTransforms ?? Enumerable.Empty<UnityEngine.Vector4>()).Select(t => Exact(t.x, t.y, t.z, t.w)));
                    if (!sampled.TryGetValue(key, out var triangles)) sampled[key] = triangles = new HashSet<(UnityEngine.Vector2, UnityEngine.Vector2, UnityEngine.Vector2)>();
                    var mesh = use.ReadMesh(path.UvChannel);
                    for (int i = 0; i + 2 < mesh.Indices.Length; i += 3) triangles.Add((mesh.Uvs[mesh.Indices[i]], mesh.Uvs[mesh.Indices[i + 1]], mesh.Uvs[mesh.Indices[i + 2]]));
                }
            var entries = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var pair in sampled)
            {
                ulong first = 0, second = 0; // Sums: order does not count.
                foreach (var (a, b, c) in pair.Value)
                {
                    ulong h = 14695981039346656037UL, k = 0x9E3779B97F4A7C15UL;
                    foreach (float value in new[] { a.x, a.y, b.x, b.y, c.x, c.y })
                    {
                        uint bits = (uint)BitConverter.SingleToInt32Bits(value);
                        h = (h ^ bits) * 0xFF51AFD7ED558CCDUL; h ^= h >> 32;
                        k = (k + bits) * 0xC4CEB9FE1A85EC53UL; k ^= k >> 29;
                    }
                    first += h; second += k;
                }
                entries.Add(pair.Key + "|" + pair.Value.Count + "|" + first.ToString("x16") + second.ToString("x16"));
            }
            return entries;
        }

        public static bool IsReady(GeneratedTextureMapping mapping, string recipe)
        {
            if (mapping == null || !mapping.replacement || mapping.recipeHash != recipe ||
                !mapping.source || mapping.width <= 0 || mapping.height <= 0 || mapping.padding != AvatarTextureOptimizer.GetPaddingPixels(mapping.source.width, mapping.source.height)) return false;
            string path = AssetDatabase.GetAssetPath(mapping.replacement);
            try
            {
                return path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(path) && TextureFileSizePolicy.IsBeneficial(mapping) && FileHash(path) == mapping.outputHash && ImporterHash(mapping.replacement) == mapping.outputImporterHash;
            }
            catch (IOException) { return false; }
        }
    }
}
