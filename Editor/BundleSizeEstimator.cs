using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A download carries a texture's compressed data (imported GPU format with mips, then the bundle's compression), not the PNG. Measured as a
    // throwaway bundle of only that asset, on the real import settings for the active build target. The real bundle also compresses across assets: a
    // close proxy, not the exact upload size. Touches no importer or asset-bundle name.
    internal static class BundleSizeEstimator
    {
        // Test stub for the build. 0 or less: no estimate available.
        internal static Func<string, long> MeasureOverride;

        // A bundle build unloads every object only managed code references, destroying what other build plugins hold mid-build (and our own
        // manifests). Marks every loaded object DontUnloadUnusedAsset, restores the flags afterwards. Nested scopes share the outer one.
        private static int guardDepth;
        private static System.Collections.Generic.List<(UnityEngine.Object Object, HideFlags Original)> guarded;

        internal sealed class KeepAlive : IDisposable
        {
            private bool disposed;

            internal KeepAlive(bool active)
            {
                if (!active || guardDepth++ > 0) { if (!active) disposed = true; return; }
                guarded = new System.Collections.Generic.List<(UnityEngine.Object, HideFlags)>();
                foreach (var candidate in Resources.FindObjectsOfTypeAll<UnityEngine.Object>())
                {
                    try
                    {
                        if (!candidate || (candidate.hideFlags & HideFlags.DontUnloadUnusedAsset) != 0) continue;
                        guarded.Add((candidate, candidate.hideFlags));
                        candidate.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                    }
                    catch (Exception) { }
                }
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (--guardDepth > 0) return;
                foreach (var entry in guarded)
                    try { if (entry.Object) entry.Object.hideFlags = entry.Original; } catch (Exception) { }
                guarded = null;
            }
        }

        private static bool WillBuild => MeasureOverride == null && !EditorApplication.isPlayingOrWillChangePlaymode;

        // Not in Play Mode; with a test stub, whether it gives estimates at all.
        internal static bool CanEstimate => MeasureOverride != null ? MeasureOverride(string.Empty) > 0 : !EditorApplication.isPlayingOrWillChangePlaymode;

        // Hold around repeated estimates, so the object scan happens once. No-op when no bundle is built.
        internal static KeepAlive KeepObjectsAlive() => new KeepAlive(WillBuild);

        // A failed estimate (manifest missing, zero bytes, exception) is systemic, not per-texture: after the first per build target, no more
        // throwaway builds. Retried on the next avatar build and when the target changes; the memo below still records successes.
        private static BuildTarget? failedTarget;
        private static bool retryFailed; // See ShouldRetry.

        internal static void BeginBuild() { failedTarget = null; retryFailed = false; }

        // Whether to redo a result recorded without an estimate. Recorded where none was possible (Play Mode): redone wherever one is. Tried and
        // failed: redone once its source can be measured. While that still fails, it costs one throwaway build per avatar build: the first failure
        // ends these retries, not the estimates of other textures.
        internal static bool ShouldRetry(Texture source, bool attempted)
        {
            if (!CanEstimate || failedTarget == EditorUserBuildSettings.activeBuildTarget) return false;
            if (!attempted) return true;
            if (retryFailed) return false;
            if (TryMeasure(AssetDatabase.GetAssetPath(source), out _)) return true;
            failedTarget = null;
            retryFailed = true;
            return false;
        }

        // False when no estimate could be made (Play Mode, failed build); callers fall back to the PNG file size.
        internal static bool TryMeasure(string assetPath, out long bytes)
        {
            bytes = 0;
            if (MeasureOverride != null)
            {
                bytes = MeasureOverride(assetPath);
                return bytes > 0;
            }
            if (EditorApplication.isPlayingOrWillChangePlaymode) return false;
            var target = EditorUserBuildSettings.activeBuildTarget;
            if (failedTarget == target) return false;
            string dependencyHash = AssetDatabase.GetAssetDependencyHash(assetPath).ToString();
            // Survives domain reloads within an editor session; keyed on asset content, import settings and target.
            string key = "Arclight.Optimizer.BundleBytes." + target + "." + dependencyHash;
            if (long.TryParse(SessionState.GetString(key, ""), out bytes) && bytes > 0) return true;
            // Survives the editor session (see PersistentBytes).
            if (PersistentBytes.TryGet(PersistentKey(target, dependencyHash), out bytes))
            {
                SessionState.SetString(key, bytes.ToString());
                return true;
            }
            if (!Bundle(assetPath, target, out bytes)) { failedTarget = target; return false; }
            SessionState.SetString(key, bytes.ToString());
            PersistentBytes.Set(PersistentKey(target, dependencyHash), bytes);
            return true;
        }

        private static bool Bundle(string assetPath, BuildTarget target, out long bytes)
        {
            bytes = 0;
            string directory = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "ArclightBundleSize", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(directory);
                var build = new AssetBundleBuild { assetBundleName = "size", assetNames = new[] { assetPath } };
                AssetBundleManifest manifest;
                using (KeepObjectsAlive())
                    manifest = BuildPipeline.BuildAssetBundles(directory, new[] { build }, BuildAssetBundleOptions.None, target);
                string file = Path.Combine(directory, "size");
                if (!manifest || !File.Exists(file)) return false;
                bytes = new FileInfo(file).Length;
                return bytes > 0;
            }
            catch (Exception) { bytes = 0; return false; }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (IOException) { }
            }
        }

        // A bundle also holds the asset's path and numbers from its GUID, random for a file made in the build. They move the size by some bytes (93
        // at most seen), so sizes this close are measured again by content alone.
        private const long Chance = 512;
        private const string ContentGuid = "a5c11647000000000000000000000001", ContentFile = "/ArclightMeasure.asset";

        // The same answer in every project and build. before/after: from TryMeasure; two close ones become the sizes the answer rests on.
        internal static bool IsSmaller(Texture2D source, Texture2D copy, ref long before, ref long after)
        {
            if (MeasureOverride == null && Math.Abs(before - after) <= Chance && ContentBytes(source, out long whole) && ContentBytes(copy, out long less)) (before, after) = (whole, less);
            return after < before;
        }

        // Size as an asset that always has the same name, path and GUID.
        internal static bool ContentBytes(Texture2D texture, out long bytes)
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var raw = texture.GetRawTextureData();
            string key = PersistentKey(target, "content-v1:" + FingerprintService.Hash(raw, System.Text.Encoding.UTF8.GetBytes(string.Join("|", texture.width, texture.height, TexturePass.Kept(texture)))));
            if (PersistentBytes.TryGet(key, out bytes)) return true;
            if (raw.Length == 0) return false;
            string path = AutomaticTextureOptimizer.CacheFolder + ContentFile;
            try
            {
                AutomaticTextureOptimizer.EnsureFolder(AutomaticTextureOptimizer.CacheFolder);
                AssetDatabase.DeleteAsset(path); // Left by an editor that was closed meanwhile.
                File.WriteAllText(LongPath.For(path + ".meta"), "fileFormatVersion: 2\nguid: " + ContentGuid + "\nNativeFormatImporter:\n  mainObjectFileID: 2800000\n");
                if (!TextureCompactor.Save(texture, texture.width, texture.height, texture.mipmapCount, raw, path, "", "ArclightMeasure") || AssetDatabase.AssetPathToGUID(path) != ContentGuid || !Bundle(path, target, out bytes)) return false;
                PersistentBytes.Set(key, bytes);
                return true;
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        // Depends on content and import settings (dependency hash), build target and the Unity version that compresses; not on the package version.
        private static string PersistentKey(BuildTarget target, string dependencyHash) =>
            target + "|" + Application.unityVersion + "|" + dependencyHash;

        // Measures every not yet memoized asset in ONE build (one single-asset bundle each) and records the sizes where TryMeasure finds them: one
        // throwaway build instead of one per texture when all miss the cache. Bundles hold exactly what TryMeasure's would, under names of the same
        // length, so the name adds the same bytes. Best effort: a failure records nothing (never memoized here), and TryMeasure measures each on its
        // own, keeping its failed-target rule. Returns how many sizes were recorded.
        internal static int MeasureBatch(System.Collections.Generic.IEnumerable<string> assetPaths)
        {
            if (!WillBuild) return 0;
            var target = EditorUserBuildSettings.activeBuildTarget;
            if (failedTarget == target) return 0;
            var pending = new System.Collections.Generic.List<(string Path, string Hash)>();
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (string path in assetPaths)
            {
                if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                string hash = AssetDatabase.GetAssetDependencyHash(path).ToString();
                if (long.TryParse(SessionState.GetString("Arclight.Optimizer.BundleBytes." + target + "." + hash, ""), out long known) && known > 0) continue;
                if (PersistentBytes.TryGet(PersistentKey(target, hash), out _)) continue;
                pending.Add((path, hash));
            }
            // One asset gains nothing from a batch; names run s000..szzz.
            if (pending.Count < 2 || pending.Count > 36 * 36 * 36) return 0;
            const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
            string Name(int i) => "s" + digits[i / 1296 % 36] + digits[i / 36 % 36] + digits[i % 36];
            string directory = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "ArclightBundleSize", Guid.NewGuid().ToString("N"));
            int recorded = 0;
            try
            {
                Directory.CreateDirectory(directory);
                var builds = new AssetBundleBuild[pending.Count];
                for (int i = 0; i < builds.Length; i++) builds[i] = new AssetBundleBuild { assetBundleName = Name(i), assetNames = new[] { pending[i].Path } };
                AssetBundleManifest manifest;
                using (KeepObjectsAlive())
                    manifest = BuildPipeline.BuildAssetBundles(directory, builds, BuildAssetBundleOptions.None, target);
                if (!manifest) return 0;
                for (int i = 0; i < builds.Length; i++)
                {
                    string file = Path.Combine(directory, Name(i));
                    long bytes = File.Exists(file) ? new FileInfo(file).Length : 0;
                    if (bytes <= 0) continue;
                    SessionState.SetString("Arclight.Optimizer.BundleBytes." + target + "." + pending[i].Hash, bytes.ToString());
                    PersistentBytes.Set(PersistentKey(target, pending[i].Hash), bytes);
                    recorded++;
                }
                return recorded;
            }
            catch (Exception e) when (!(e is OperationCanceledException)) { return recorded; }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (IOException) { }
            }
        }

        // Measured sizes across editor sessions, so an upload after a restart does not repeat every throwaway build. One "key<TAB>bytes<TAB>day" line
        // each in the project's Library folder (never version-controlled, like NotUniform's memo); a key's later line wins. Entries unused for
        // CacheCleanup.AnalysisUnusedDays are dropped at the next load. Only successes are written. An unreadable file, malformed line or failed
        // write only means another bundle build, never a wrong size. Tests that stub the measurement never reach it.
        internal static class PersistentBytes
        {
            internal static string FileName = "Library/AvatarTextureOptimizer/bundle-bytes.txt";
            private static System.Collections.Generic.Dictionary<string, (long Bytes, int Day)> known;

            // Tests point FileName elsewhere; the next access loads that file.
            internal static void Reload() => known = null;

            internal static bool TryGet(string key, out long bytes)
            {
                bytes = 0;
                if (!Load().TryGetValue(key, out var entry) || entry.Bytes <= 0) return false;
                bytes = entry.Bytes;
                if (entry.Day != CacheCleanup.Today) Set(key, bytes); // Day granularity: at most one line per key per day.
                return true;
            }

            internal static void Set(string key, long bytes)
            {
                if (bytes <= 0 || key.IndexOf('\t') >= 0 || key.IndexOf('\n') >= 0) return;
                var entries = Load();
                if (entries.TryGetValue(key, out var entry) && entry.Bytes == bytes && entry.Day == CacheCleanup.Today) return;
                entries[key] = (bytes, CacheCleanup.Today);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FileName));
                    File.AppendAllText(FileName, key + "\t" + bytes + "\t" + CacheCleanup.Today + "\n");
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { } // A memo only: measured again next session.
            }

            private static System.Collections.Generic.Dictionary<string, (long Bytes, int Day)> Load()
            {
                if (known != null) return known;
                known = new System.Collections.Generic.Dictionary<string, (long, int)>(StringComparer.Ordinal);
                try
                {
                    if (!File.Exists(FileName)) return known;
                    var lines = File.ReadAllLines(FileName);
                    int today = CacheCleanup.Today;
                    bool compact = false;
                    foreach (string line in lines)
                    {
                        var parts = line.Split('\t');
                        if (parts.Length != 3 || !long.TryParse(parts[1], out long bytes) || bytes <= 0 || !int.TryParse(parts[2], out int day)) { compact = true; continue; }
                        if (today - day > CacheCleanup.AnalysisUnusedDays) { compact = true; continue; }
                        if (known.ContainsKey(parts[0])) compact = true;
                        known[parts[0]] = (bytes, day);
                    }
                    if (compact)
                        File.WriteAllLines(FileName, System.Linq.Enumerable.Select(known, p => p.Key + "\t" + p.Value.Bytes + "\t" + p.Value.Day));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                return known;
            }
        }
    }
}
