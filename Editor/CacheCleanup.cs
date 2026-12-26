using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine.SceneManagement;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Removes cached outputs no recent build used; all can be regenerated from their source, so it only costs a later rebuild. Only files this
    // optimizer generated (images, .asset textures and sounds, identified by importer userData); they move to the system trash.
    internal static class CacheCleanup
    {
        internal const int UnusedDays = 30;
        // Analysis-only records (unchanged/not-smaller verdicts) have no PNG on disk: evicting them on the PNG clock gains nothing and makes anyone
        // building less than monthly redo the pixel decode and bundle size estimate every time. Active avatars refresh on every cache hit.
        internal const int AnalysisUnusedDays = 4 * UnusedDays;
        private const string OwnerPrefix = "AvatarTextureOptimizer:";

        internal static int Today =>
            (int)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalDays;

        internal sealed class Plan
        {
            internal readonly List<string> Assets = new List<string>();
            internal readonly List<string> StagingFiles = new List<string>();
            internal readonly HashSet<string> InUse = new HashSet<string>(StringComparer.Ordinal); // Would go, but see KeepUsedElsewhere.
            internal long Bytes;
            internal int StaleEntries;
            internal int Today;
            internal int UnusedDays;
            internal int AnalysisUnusedDays;
            internal bool IsEmpty => Assets.Count == 0 && StagingFiles.Count == 0 && StaleEntries == 0;
        }

        // Cache folder before 1.3.7. Moving it with the AssetDatabase keeps every GUID, so mappings (object references) and reports stay valid. Only
        // when the new folder does not exist yet; an emptied Textures folder is removed.
        private const string OldFolder = "Assets/Arclight/Optimizer/Textures/Cache";

        [InitializeOnLoadMethod]
        private static void ScheduleMove() => EditorApplication.delayCall += MoveOldFolder;

        internal static void MoveOldFolder()
        {
            if (!AssetDatabase.IsValidFolder(OldFolder)) return;
            if (AssetDatabase.IsValidFolder(AvatarTextureOptimizer.OutputFolder))
            {
                // A batchmode build can create the new folder (EnsureFolder) before this delayCall runs, or it never runs: say so instead of silently
                // orphaning the old cache's GUIDs, mappings and reports.
                UnityEngine.Debug.LogWarning("Arclight Optimizer: the pre-1.3.7 cache at " + OldFolder + " was not moved because " + AvatarTextureOptimizer.OutputFolder + " already exists; merge or delete " + OldFolder + " manually.");
                return;
            }
            string error = AssetDatabase.MoveAsset(OldFolder, AvatarTextureOptimizer.OutputFolder);
            if (!string.IsNullOrEmpty(error)) { UnityEngine.Debug.LogWarning("Arclight Optimizer: could not move the cache to " + AvatarTextureOptimizer.OutputFolder + ": " + error); return; }
            string parent = Path.GetDirectoryName(OldFolder).Replace('\\', '/');
            if (AssetDatabase.IsValidFolder(parent) && AssetDatabase.GetSubFolders(parent).Length == 0 && AssetDatabase.FindAssets("", new[] { parent }).Length == 0)
                AssetDatabase.DeleteAsset(parent);
            UnityEngine.Debug.Log("Arclight Optimizer: moved the cache to " + AvatarTextureOptimizer.OutputFolder + ".");
        }

        internal static Plan Prepare(string folder = AvatarTextureOptimizer.OutputFolder, int today = -1, int unusedDays = UnusedDays)
        {
            // Manual clear (negative window) clears everything; otherwise analysis records age no faster than their floor and no slower than a
            // caller's explicit window.
            var plan = new Plan { Today = today < 0 ? Today : today, UnusedDays = unusedDays,
                AnalysisUnusedDays = unusedDays < 0 ? -1 : Math.Max(unusedDays, AnalysisUnusedDays) };
            if (!AssetDatabase.IsValidFolder(folder)) return plan;
            TextureSafety.ValidateFolder(folder);
            CacheUsage.FlushUsage();
            var cache = LoadOwnedCache(folder);
            // Read/Write-off copies have a file on disk, so they age on the file clock like generated mappings.
            var entries = !cache ? new List<(string File, int Day)>() : cache.mappings.Select(m => (File: PathOf(m.replacement), Day: m.lastUsedDay))
                .Concat((cache.readableDrops ?? new List<ReadableDropCopy>()).Select(d => (File: PathOf(d.copy), Day: d.lastUsedDay))).ToList();
            // A file something else uses has its day in the usage record, whatever its entry says.
            var kept = new HashSet<string>(entries.Where(e => e.File.Length > 0 && !IsStale(plan, e.Day)).Select(e => e.File)
                .Concat(CacheUsage.LoadUsage().Where(p => !IsStale(plan, p.Value)).Select(p => p.Key)), StringComparer.Ordinal);
            foreach (string file in Directory.GetFiles(folder).Select(p => p.Replace('\\', '/')).OrderBy(p => p, StringComparer.Ordinal))
            {
                // Only names Arclight makes: "_flatten_" plus a 32-digit GUID (SourceImages, TextureSafety), or a PNG being written.
                if (file.EndsWith(".meta", StringComparison.Ordinal) &&
                    !File.Exists(file.Substring(0, file.Length - ".meta".Length)) &&
                    File.ReadAllText(file).Contains(OwnerPrefix))
                    plan.StagingFiles.Add(file); // The orphaned meta of an owned generated PNG (its asset is already gone).
                else if (file.EndsWith(".png.writing", StringComparison.OrdinalIgnoreCase) ||
                    System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file), "^" + SourceImages.TempPrefix + @"[0-9a-f]{32}\.[a-z0-9]+$"))
                {
                    plan.StagingFiles.Add(file);
                    plan.Bytes += new FileInfo(file).Length;
                }
                // Outputs are PNGs; a Read/Write-off copy keeps its source's file type (ReadableTextureCopies).
                else if ((file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || SourceImages.IsFlattened(file)) && !kept.Contains(file) && IsGeneratedOutput(file))
                {
                    plan.Assets.Add(file);
                    plan.Bytes += new FileInfo(file).Length;
                }
            }
            // Each folder's orphan metas carry that folder's own userData marker.
            PrepareTracked(plan, folder + "/Audio", AudioMonoConverter.IsGenerated, decodeCopies: true, ownerMarker: "ArclightMono:");
            PrepareTracked(plan, folder + "/Audio/Vorbis", AudioCompressor.IsGenerated, decodeCopies: false, ownerMarker: "ArclightVorbis:");
            PrepareTracked(plan, folder + "/MenuIcons", MenuIconOptimizer.IsGenerated, decodeCopies: false, ownerMarker: MenuIconOptimizer.Marker);
            PrepareTracked(plan, folder + "/Capped", path => CappedCopy.IsGenerated(path, CappedCopy.Marker), decodeCopies: false, ownerMarker: CappedCopy.Marker);
            PrepareTracked(plan, folder + "/Compact", TextureCompactor.IsGenerated, decodeCopies: false, ownerMarker: TextureCompactor.Marker);
            PrepareTracked(plan, folder + "/Repacked", TextureRepacker.IsGenerated, decodeCopies: false, ownerMarker: TextureRepacker.Marker);
            PrepareTracked(plan, folder + "/Shrunk", TextureShrinker.IsGenerated, decodeCopies: false, ownerMarker: TextureShrinker.Marker);
            PrepareTracked(plan, folder + "/Crops", TextureCropper.IsGenerated, decodeCopies: false, ownerMarker: "ArclightCrop:");
            PrepareTracked(plan, TextureCropper.BlockFolder(folder), TextureCropper.IsBlockCopy, decodeCopies: false, ownerMarker: TextureCropper.BlockMarker);
            KeepUsedElsewhere(plan, folder);
            plan.StaleEntries = entries.Count(e => IsStale(plan, e.Day) && !kept.Contains(e.File) && !plan.InUse.Contains(e.File));
            if (cache)
                plan.StaleEntries += cache.unchangedTextures.Count(e => IsAnalysisStale(plan, e.lastUsedDay)) +
                    (cache.nonBeneficialTextures?.Count(e => IsAnalysisStale(plan, e.lastUsedDay)) ?? 0);
            return plan;
        }

        private static string PathOf(UnityEngine.Object asset) => asset ? AssetDatabase.GetAssetPath(asset) : "";

        // An avatar baked by hand, any user asset that took over one of its materials, and what stands in an open scene (saved or not) use these
        // files for good, and no build makes them again for it. Checked only when there is something to remove.
        private static void KeepUsedElsewhere(Plan plan, string folder)
        {
            if (plan.Assets.Count == 0) return;
            var holders = AssetDatabase.GetAllAssetPaths().Where(path => path.StartsWith("Assets/", StringComparison.Ordinal) &&
                !path.StartsWith(folder + "/", StringComparison.Ordinal) && !RivalState.IsBuildOutput(path) && Holds.Contains(Path.GetExtension(path))).ToArray();
            var used = new HashSet<string>(AssetDatabase.GetDependencies(holders, false), StringComparer.Ordinal);
            var roots = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(s => s.isLoaded).SelectMany(s => s.GetRootGameObjects());
            used.UnionWith(EditorUtility.CollectDependencies(roots.ToArray()).Select(PathOf));
            plan.InUse.UnionWith(plan.Assets.Where(used.Contains));
            if (plan.InUse.Count == 0) return;
            plan.Assets.RemoveAll(plan.InUse.Contains);
            plan.Bytes -= plan.InUse.Sum(file => new FileInfo(file).Length);
            // Counts as a use today, or every later build would ask again. Clearing by hand says nothing about use.
            if (plan.UnusedDays < 0) return;
            var usage = CacheUsage.LoadUsage();
            foreach (string file in plan.InUse) usage[file] = plan.Today;
            CacheUsage.SaveUsage(usage);
        }

        // File types that can reference a texture or sound on an avatar.
        private static readonly HashSet<string> Holds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".asset", ".mat", ".prefab", ".unity", ".controller", ".overrideController", ".anim" };

        // Generated sounds, menu icons and textures (identified by importer userData) follow the same 30-day rule, by the last-used record their passes
        // keep. No record yet: the 30 days start now, except on a manual clear. Leftover audio decode copies from an interrupted build are removed.
        private static void PrepareTracked(Plan plan, string folder, Func<string, bool> generated, bool decodeCopies, string ownerMarker)
        {
            if (!AssetDatabase.IsValidFolder(folder)) return;
            var usage = CacheUsage.LoadUsage();
            bool recorded = false;
            foreach (string file in Directory.GetFiles(folder).Select(p => p.Replace('\\', '/')).OrderBy(p => p, StringComparer.Ordinal))
            {
                if (file.EndsWith(".meta", StringComparison.Ordinal))
                {
                    // Orphaned meta of a generated file (asset gone, our userData inside): removed here instead of waiting for Unity's meta garbage
                    // collection.
                    string asset = file.Substring(0, file.Length - ".meta".Length);
                    if (!File.Exists(asset) && File.ReadAllText(file).Contains(ownerMarker)) plan.StagingFiles.Add(file);
                    continue;
                }
                // AudioMonoConverter names decode copies by a GUID (12 hex digits of the clip hash before 1.2.3) plus "_decode".
                bool decode = decodeCopies && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(file), "^([0-9A-Fa-f]{12}|[0-9a-f]{32})_decode$");
                if (!decode && !generated(file)) continue;
                // Manual clear (UnusedDays < 0) removes every generated file, recorded or not.
                if (!decode && plan.UnusedDays >= 0 && !usage.ContainsKey(file)) { usage[file] = plan.Today; recorded = true; continue; }
                if (!decode && plan.UnusedDays >= 0 && !IsStale(plan, usage[file])) continue;
                plan.Assets.Add(file);
                plan.Bytes += new FileInfo(file).Length;
            }
            if (recorded) CacheUsage.SaveUsage(usage);
        }

        // Tests pass moveToTrash: false to keep fixtures out of the user's trash.
        internal static void Apply(Plan plan, string folder = AvatarTextureOptimizer.OutputFolder, bool moveToTrash = true)
        {
            // Load before deleting: a foreign manifest must stop Apply while every file is untouched.
            var cache = LoadOwnedCache(folder);
            var failed = new List<string>();
            bool allRemoved = plan.Assets.Count == 0 || (moveToTrash
                ? AssetDatabase.MoveAssetsToTrash(plan.Assets.ToArray(), failed)
                : AssetDatabase.DeleteAssets(plan.Assets.ToArray(), failed));
            // False without naming a file still guarantees nothing was removed: name them all.
            if (!allRemoved && failed.Count == 0) failed.AddRange(plan.Assets);
            // Files first, records after: pruning the manifest first drops entries whose PNGs survive a partial failure, so nothing tracks those
            // files. A stale entry whose file is still there (not removed, or used elsewhere) stays.
            if (cache)
            {
                cache.mappings.RemoveAll(m => IsStale(plan, m.lastUsedDay) && !StillThere(m.replacement));
                cache.readableDrops?.RemoveAll(d => IsStale(plan, d.lastUsedDay) && !StillThere(d.copy));
                cache.unchangedTextures.RemoveAll(e => IsAnalysisStale(plan, e.lastUsedDay));
                cache.nonBeneficialTextures?.RemoveAll(e => IsAnalysisStale(plan, e.lastUsedDay));
                EditorUtility.SetDirty(cache);
                AssetDatabase.SaveAssetIfDirty(cache);
            }
            var usage = CacheUsage.LoadUsage();
            bool usageChanged = false;
            // Every record whose file is gone, not just this sweep's: clips deleted by hand, or removed after an earlier failed sweep, would leak
            // theirs forever.
            foreach (string path in usage.Keys.ToList())
                if (!File.Exists(path)) { usage.Remove(path); usageChanged = true; }
            if (usageChanged) CacheUsage.SaveUsage(usage);
            foreach (string file in plan.StagingFiles)
            {
                if (File.Exists(file)) File.Delete(file);
                if (File.Exists(file + ".meta")) File.Delete(file + ".meta"); // The paired meta goes too, or it waits for Unity's own meta GC.
            }
            if (failed.Count > 0)
                throw new IOException("Could not remove: " + string.Join(", ", failed));
        }

        private static bool StillThere(UnityEngine.Object replacement) => File.Exists(PathOf(replacement));

        private static readonly HashSet<string> Pending = new HashSet<string>(StringComparer.Ordinal);

        // SessionState survives the domain reloads that discard the static Pending set and the queued delayCall. One "folder<TAB>trash flag" line per
        // scheduled folder; ResumeScheduled re-arms them.
        internal const string PendingKey = "dev.okarin.avatar-texture-optimizer.pending-cleanup";

        // Runs after the synchronous avatar passes refresh last-used dates and finish generating PNGs. Coalesces avatars sharing one cache; never
        // scan or save during inspector repaint.
        internal static void Schedule(string folder, bool moveToTrash = true)
        {
            if (!Pending.Add(folder)) return;
            var markers = MarkerLines();
            if (!markers.Any(m => MarkerFolder(m) == folder)) markers.Add(folder + "\t" + (moveToTrash ? "1" : "0"));
            SessionState.SetString(PendingKey, string.Join("\n", markers));
            EditorApplication.delayCall += () => RunScheduled(folder, moveToTrash);
        }

        private static List<string> MarkerLines() =>
            SessionState.GetString(PendingKey, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        private static string MarkerFolder(string marker) => marker.Split('\t')[0];
        private static void Forget(string folder)
        {
            var kept = MarkerLines().Where(m => MarkerFolder(m) != folder).ToList();
            if (kept.Count == 0) SessionState.EraseString(PendingKey);
            else SessionState.SetString(PendingKey, string.Join("\n", kept));
        }

        // Runs after every reload, when the previous delayCall and Pending are gone: re-arms each marked folder through Schedule, so orphaned staging
        // files do not wait for some later build. A missing folder is forgotten; a cleanup whose Apply threw keeps its marker, so the next reload
        // retries it.
        [InitializeOnLoadMethod]
        private static void ResumeScheduled()
        {
            foreach (string marker in MarkerLines())
            {
                string folder = MarkerFolder(marker);
                if (!AssetDatabase.IsValidFolder(folder)) { Forget(folder); continue; }
                Schedule(folder, marker.EndsWith("\t1", StringComparison.Ordinal));
            }
        }

        private static void RunScheduled(string folder, bool moveToTrash)
        {
            Pending.Remove(folder);
            try
            {
                var plan = Prepare(folder);
                if (!plan.IsEmpty) Apply(plan, folder, moveToTrash);
                Forget(folder);
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning("Arclight Optimizer: Automatic cache cleanup stopped: " + e.Message);
            }
        }
        private static bool IsStale(Plan plan, int lastUsedDay) =>
            lastUsedDay <= 0 || plan.Today - lastUsedDay > plan.UnusedDays;

        private static bool IsAnalysisStale(Plan plan, int lastUsedDay) =>
            lastUsedDay <= 0 || plan.Today - lastUsedDay > plan.AnalysisUnusedDays;

        private static bool IsGeneratedOutput(string path) =>
            AssetImporter.GetAtPath(path) is TextureImporter importer &&
            (importer.userData ?? "").StartsWith(OwnerPrefix, StringComparison.Ordinal);

        private static TextureOptimizationManifest LoadOwnedCache(string folder)
        {
            string path = folder + "/" + AutomaticTextureOptimizer.CacheFileName;
            if (!File.Exists(path)) return null;
            var cache = AssetDatabase.LoadAssetAtPath<TextureOptimizationManifest>(path);
            if (!cache || cache.cacheOwner != AutomaticTextureOptimizer.CacheOwner)
                throw new InvalidOperationException("The cache manifest is not owned by this optimizer; nothing was removed.");
            return cache;
        }
    }

    // Last build day each generated file (mono and Vorbis clips, capped textures, texture crops) was used, for the 30-day rule. The record file keeps
    // its historical name.
    internal static class CacheUsage
    {
        // In Library: per machine, like the builds that refresh it, and changing it reimports nothing. Test fixtures redirect the cache folder
        // (AutomaticTextureOptimizer.CacheFolder); the record follows, so they never touch the shared file.
        private static string UsageFile => AutomaticTextureOptimizer.CacheFolder == AvatarTextureOptimizer.OutputFolder
            ? "Library/AvatarTextureOptimizer/audio-usage.json"
            : AutomaticTextureOptimizer.CacheFolder + "/audio-usage.json";
        [Serializable] private sealed class Usage { public List<string> paths = new List<string>(); public List<int> days = new List<int>(); }

        internal static Dictionary<string, int> LoadUsage()
        {
            var usage = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(UsageFile)) return usage;
                var stored = UnityEngine.JsonUtility.FromJson<Usage>(File.ReadAllText(UsageFile));
                for (int i = 0; stored != null && i < Math.Min(stored.paths.Count, stored.days.Count); i++) usage[stored.paths[i]] = stored.days[i];
            }
            catch (Exception) { } // An unreadable record only restarts the 30 days.
            return usage;
        }

        internal static void SaveUsage(Dictionary<string, int> usage)
        {
            var stored = new Usage();
            foreach (var pair in usage.OrderBy(p => p.Key, StringComparer.Ordinal)) { stored.paths.Add(pair.Key); stored.days.Add(pair.Value); }
            Directory.CreateDirectory(Path.GetDirectoryName(UsageFile));
            File.WriteAllText(UsageFile, UnityEngine.JsonUtility.ToJson(stored));
        }

        // Used since the last save. Saved by the build once, after its last pass, and by the cleanup before it judges anything, so no pass has to.
        private static readonly HashSet<string> used = new HashSet<string>(StringComparer.Ordinal);

        internal static void MarkUsed(string path) => used.Add(path);

        internal static void FlushUsage()
        {
            if (used.Count == 0) return;
            var usage = LoadUsage();
            foreach (string path in used) usage[path] = CacheCleanup.Today;
            SaveUsage(usage);
            used.Clear();
        }
    }
}
