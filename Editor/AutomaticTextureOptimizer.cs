using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal static class AutomaticTextureOptimizer
    {
        internal const string CacheFileName = "TextureOptimizerCache.asset";
        internal const string CacheOwner = "dev.okarin.avatar-texture-optimizer/automatic-v1";

        // Redirects the automatic cache and reports into a test fixture. SessionState survives Play Mode's domain reload and ends with the editor
        // session. Applies only inside an existing test fixture folder, so builds always use the fixed cache.
        internal const string TestCacheFolderKey = "dev.okarin.avatar-texture-optimizer.test-cache-folder";
        private const string TestFixturePrefix = "Assets/__TextureOptimizerTest_";

        internal static string CacheFolder
        {
            get
            {
                string redirect = SessionState.GetString(TestCacheFolderKey, "");
                if (!redirect.StartsWith(TestFixturePrefix, StringComparison.Ordinal)) return AvatarTextureOptimizer.OutputFolder;
                int slash = redirect.IndexOf('/', TestFixturePrefix.Length);
                string fixture = slash < 0 ? redirect : redirect.Substring(0, slash);
                return AssetDatabase.IsValidFolder(fixture) ? redirect : AvatarTextureOptimizer.OutputFolder;
            }
        }

        // Production caller: only the NDMF entrypoint. folder isolates test fixtures.
        internal static void Run(GameObject buildRoot, SubstitutionState state,
            Action<UnityEngine.Object, UnityEngine.Object> register,
            string folder = null,
            VirtualControllerContext animationContext = null,
            OptimizationProgress progress = null)
        {
            folder = folder ?? CacheFolder;
            if (state.Applied) { progress?.Dispose(); return; }
            var config = buildRoot.GetComponent<AvatarTextureOptimizer>();
            if (!config) { progress?.Dispose(); return; }
            bool enabled = config.enabled;
            bool optimizeTextures = config.optimizeTextures && !state.AnimationIncomplete; // Coverage needs the complete animation.
            // The pipeline starts the report so earlier passes can add to it; tests calling this directly get a new one.
            var log = state.Report ?? new OptimizationLog(EditorApplication.isPlayingOrWillChangePlaymode);
            if (config.enabled && EditorApplication.isPlayingOrWillChangePlaymode && SceneReloadDisabled)
            {
                // Do not destroy even the authoring component when scene restoration is unavailable.
                state.Applied = true;
                log.Add(config, ReportStops.Prefix + "Play preview requires Scene Reload so Unity can restore the original avatar when Play Mode ends.");
                try { log.Emit(buildRoot, state, folder); }
                finally { progress?.Dispose(); }
                return;
            }
            TextureOptimizationManifest selected = null;
            ScanResult scan = null;
            if (enabled && optimizeTextures && progress == null) progress = new OptimizationProgress();
            try
            {
                if (!enabled || !optimizeTextures) return;
                // Never call the legacy authoring generator here: it records Undo and edits scene configuration.
                scan = TextureUsageScanner.Scan(buildRoot, animationContext, state.SerializedAnimation, progress);
                foreach (string warning in scan.Warnings) log.Add(config, warning);
                foreach (var group in scan.Groups.Where(g => g.Warning == null && scan.Kept.Contains(g.Source)))
                    group.Warning = "Also used by a particle, trail, line or another component, which keeps the original; a replacement would only add to the download.";
                if (TextureUsageScanner.RepairMipmapPadding)
                    log.Add(config, "Mipmap padding repair enabled for colour textures. Existing padding is rebuilt.");
                selected = Prepare(scan, folder, state.Summary, log.Add, progress, state.Coverage ??= new UvCoverageCache());
                // Kept readable sources get a byte-identical Read/Write-off copy (see ReadableTextureCopies).
                state.ReadableDrops = ReadableTextureCopies.Prepare(buildRoot, scan, selected, folder);

                // Last cancellable checkpoint (a forced dialog poll): applying replacements cannot be cancelled.
                progress?.Overall("Ready to apply replacements", .95f);
                progress?.Overall("Applying replacements", .95f, false);
                TemporaryMaterialSubstituter.Apply(buildRoot, state, register, selected, log.Add, animationContext, scan);
                if (state.ReadableDropped.Count > 0)
                    log.Add(null, "Kept pixels, Read/Write dropped: " + OptimizationLog.Plural(state.ReadableDropped.Count, "kept texture with Read/Write on is uploaded as a byte-identical build copy", "kept textures with Read/Write on are uploaded as byte-identical build copies") + " with it off, so the avatar holds no second copy of " + (state.ReadableDropped.Count == 1 ? "it" : "them") + " in memory (" +
                        string.Join(", ", state.ReadableDropped.Select(t => t.name).OrderBy(n => n, StringComparer.Ordinal).Take(10)) + (state.ReadableDropped.Count > 10 ? ", ..." : "") + ").");
            }
            catch (OperationCanceledException)
            {
                state.Cancelled = true;
                log.Add(config, ReportStops.Prefix + "Cleaning textures was cancelled, so no cleaned copy was applied. Finished copies stay cached, and the steps after it still ran.");
            }
            catch (Exception e) { Stopped(buildRoot, log, e); }
            finally
            {
                try
                {
                    state.Applied = true;
                    if (config) UnityEngine.Object.DestroyImmediate(config);
                    if (scan != null) BuildWarnings.Try("report what became of each texture", () => log.Capture(scan, selected, state.Summary, state, optimizeTextures));
                    if (selected) UnityEngine.Object.DestroyImmediate(selected);
                    if (enabled)
                    {
                        log.Emit(buildRoot, state, folder);
                        state.Report = log;
                        if (scan != null) BuildWarnings.Try("schedule the cleanup of the cache", () => CacheCleanup.Schedule(folder));
                    }
                }
                finally { progress?.Dispose(); }
            }
        }

        internal static void Stopped(GameObject avatar, OptimizationLog log, Exception e)
        {
            string text = "Cleaning textures stopped: " + ReportStops.Reason(e);
            BuildWarnings.Stopped(avatar, "Texture optimization stopped", text, e);
            log.Add(null, ReportStops.Prefix + text);
        }

        internal static bool SceneReloadDisabled => EditorSettings.enterPlayModeOptionsEnabled &&
            (EditorSettings.enterPlayModeOptions & EnterPlayModeOptions.DisableSceneReload) != 0;

        // coverageCache: lets the later crop pass reuse these UV rasters (content-keyed and bounded, so sharing cannot grow the working set).
        internal static TextureOptimizationManifest Prepare(ScanResult scan, string folder, GenerationSummary summary,
            Action<UnityEngine.Object, string> warn, OptimizationProgress progress = null, UvCoverageCache coverageCache = null)
        {
            var selected = ScriptableObject.CreateInstance<TextureOptimizationManifest>();
            // A bundle build (the size estimate) unloads objects only managed code references.
            var keepAlive = BundleSizeEstimator.KeepObjectsAlive();
            TextureOptimizationManifest cache = null;
            bool cacheWarned = false;
            var faults = new List<string>(); // Textures given up on for a reason nobody planned.
            coverageCache = coverageCache ?? new UvCoverageCache();
            summary.TextureResults.Clear();
            try
            {
                try
                {
                    PrewarmSourceEstimates(scan, folder);
                    int textureIndex = 0;
                    foreach (var group in scan.Groups)
                    {
                        var result = new TextureGenerationResult { Source = group.Source, Outcome = TextureResultKind.NotProcessed };
                        var timer = Stopwatch.StartNew();
                        bool measured = false;
                        try
                        {
                            progress?.BeginTexture(group.Source, textureIndex++, scan.Groups.Count);
                            progress?.Stage("Checking texture uses");
                            if (!group.ActiveUses.Any())
                            {
                                result.Outcome = TextureResultKind.NotSampled;
                                result.Reason = group.Warning ?? "No active sampled uses were found.";
                                continue;
                            }
                            // Before anything is written: a replacement could not be checked on another platform.
                            string refused = group.Warning ?? (GeneratedTargetValidator.IsSupported ? null : GeneratedTargetValidator.UnsupportedTarget);
                            if (refused != null)
                            {
                                summary.Skipped++;
                                result.Outcome = TextureResultKind.Skipped;
                                result.Reason = refused;
                                warn?.Invoke(group.Source, refused);
                                continue;
                            }

                            measured = true;
                            string recipe = null, id = null; // Read by the RetainedException handler.
                            try
                            {
                                progress?.Stage("Identifying texture");
                                recipe = FingerprintService.Recipe(group);
                                id = FingerprintService.Id(group.Source);
                                progress?.Stage("Checking cache");
                                if (!cache)
                                {
                                    bool folderReady = false;
                                    try { EnsureFolder(folder); folderReady = true; cache = LoadOrCreateCache(folder); }
                                    catch (Exception e) when (!cacheWarned && !(e is OperationCanceledException))
                                    {
                                        // Every texture is skipped until fixed by hand: say so once where it is seen.
                                        cacheWarned = true;
                                        string advice = folderReady && (File.Exists(folder + "/" + CacheFileName) || File.Exists(folder + "/" + CacheFileName + ".meta"))
                                                ? "Delete " + folder + "/" + CacheFileName + "; the next build makes a new one."
                                            : "Make " + folder + " an ordinary folder inside this project; the next build fills it.";
                                        BuildWarnings.Report(null, "Arclight could not use its texture cache", e.Message + " Every texture keeps its original.", advice);
                                        warn?.Invoke(null, ReportStops.Prefix + "Arclight could not use its texture cache, so no texture was cleaned. " + advice + " (Details: " + ReportStops.Reason(e) + ")");
                                        throw;
                                    }
                                }
                                var mapping = cache.mappings.FirstOrDefault(m => m.sourceId == id && m.recipeHash == recipe);
                                if (mapping != null && FingerprintService.IsReady(mapping, recipe) &&
                                    AssetDatabase.GetAssetPath(mapping.replacement).StartsWith(folder + "/", StringComparison.Ordinal) &&
                                    // Without a size estimate (Play Mode) a replacement passed only the PNG-size check, which does not prove the
                                    // bundle shrinks: make it again where an estimate is possible (a build), so the size gate applies.
                                    !(mapping.compressedSourceBytes == 0 && BundleSizeEstimator.ShouldRetry(group.Source, mapping.estimateAttempted)))
                                {
                                    result.CacheLookup = true;
                                    result.CacheValidation = true;
                                    progress?.Stage("Validating cached replacement");
                                    bool revalidate = true;
                                    try
                                    {
                                        // Copies made before 1.1.13. The .meta changes, so its recorded hash follows, or the next build would remake it.
                                        var replacementImporter = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(mapping.replacement)) as TextureImporter;
                                        if (replacementImporter != null && TextureSafety.DropReadable(replacementImporter))
                                        {
                                            mapping.outputImporterHash = FingerprintService.ImporterHash(mapping.replacement);
                                            EditorUtility.SetDirty(cache);
                                        }
                                        GeneratedTargetValidator.ValidatePair((Texture2D)group.Source, mapping.replacement, TextureFileSizePolicy.SkipsPngGate(mapping), mapping.standaloneFormat);
                                        if (!GeneratedTargetValidator.IsValidated(mapping))
                                        {
                                            GeneratedTargetValidator.ValidateExisting(mapping);
                                            EditorUtility.SetDirty(cache);
                                        }
                                    }
                                    catch (OperationCanceledException) { throw; }
                                    catch (Exception)
                                    {
                                        // The import environment (not a hashed input) made this replacement fail validation after the cheap checks:
                                        // drop the entry so the next build regenerates instead of repeating the skip forever.
                                        revalidate = false;
                                        result.CacheLookup = result.CacheValidation = false;
                                    }
                                    if (revalidate)
                                    {
                                        progress?.CheckCancelled();
                                        MarkUsed(cache, ref mapping.lastUsedDay);
                                        selected.mappings.Add(mapping);
                                        summary.Reused++;
                                        result.Outcome = TextureResultKind.Reused;
                                        result.Reason = "A matching validated replacement was reused from the cache.";
                                        continue;
                                    }
                                    cache.mappings.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    EditorUtility.SetDirty(cache);
                                }
                                var unchanged = cache.unchangedTextures.FirstOrDefault(m => m.sourceId == id && m.recipeHash == recipe);
                                // Without an estimate, "no pixel changes" is rechecked where one exists: the format alone may shrink.
                                if (unchanged != null && !(string.IsNullOrEmpty(unchanged.retainedReason) && !unchanged.estimated && BundleSizeEstimator.ShouldRetry(group.Source, unchanged.estimateAttempted)))
                                {
                                    result.CacheLookup = true;
                                    MarkUsed(cache, ref unchanged.lastUsedDay);
                                    if (!string.IsNullOrEmpty(unchanged.retainedReason))
                                    {
                                        summary.Skipped++;
                                        result.Outcome = TextureResultKind.Skipped;
                                        result.Reason = unchanged.retainedReason;
                                        warn?.Invoke(group.Source, unchanged.retainedReason);
                                        continue;
                                    }
                                    summary.Unchanged++;
                                    result.Outcome = TextureResultKind.Unchanged;
                                    result.Reason = "A matching cached result found no pixel changes; the original was retained.";
                                    continue;
                                }
                                if (unchanged != null) { cache.unchangedTextures.Remove(unchanged); EditorUtility.SetDirty(cache); } // Checked again below.
                                var nonBeneficial = TextureFileSizePolicy.Find(cache, id, recipe);
                                // "No saving" by PNG size alone (Play Mode) is rechecked where the compressed size can be estimated.
                                if (nonBeneficial != null && !(!nonBeneficial.compressedEstimate && BundleSizeEstimator.ShouldRetry(group.Source, nonBeneficial.estimateAttempted)))
                                {
                                    result.CacheLookup = true;
                                    MarkUsed(cache, ref nonBeneficial.lastUsedDay);
                                    summary.NotSmaller++;
                                    result.Outcome = TextureResultKind.NotSmaller;
                                    // Empty in older entries (a null reason is serialised as ""): rebuild the byte figures, so a cached rejection
                                    // reads like a fresh one.
                                    result.Reason = string.IsNullOrEmpty(nonBeneficial.explanation)
                                        ? NoFileSizeReductionException.Explain(nonBeneficial.sourceBytes, nonBeneficial.candidateBytes, nonBeneficial.compressedEstimate)
                                        : nonBeneficial.explanation;
                                    warn?.Invoke(group.Source, result.Reason);
                                    continue;
                                }
                                try
                                {
                                    progress?.Stage("Generating optimized texture");
                                    mapping = GenerationCoordinator.GenerateOne(group, folder, recipe,
                                        coverageCache: coverageCache, allowNewRevision: true, progress: progress,
                                        made: hash => cache.mappings.Where(m => m.sourceId == id && m.outputHash == hash && FingerprintService.IsReady(m, m.recipeHash) &&
                                            AssetDatabase.GetAssetPath(m.replacement).StartsWith(folder + "/", StringComparison.Ordinal)).Reverse().ToArray());
                                    if (!cache) cache = LoadOrCreateCache(folder); // Measuring can unload it if its folder was deleted while Unity was open.
                                }
                                catch (NoFileSizeReductionException e)
                                {
                                    if (!cache) cache = LoadOrCreateCache(folder);
                                    TextureFileSizePolicy.Remember(cache, (Texture2D)group.Source, id, recipe, e);
                                    summary.NotSmaller++;
                                    result.Outcome = TextureResultKind.NotSmaller;
                                    result.Reason = e.Message;
                                    warn?.Invoke(group.Source, e.Message);
                                    continue;
                                }
                                catch (NoTextureChangesException e)
                                {
                                    if (!cache) cache = LoadOrCreateCache(folder);
                                    cache.unchangedTextures.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    // House contract: a fresh "no pixel changes" contradicts an older mapping or "no saving" for the same key (the
                                    // mapping/Remember writers prune this way).
                                    cache.nonBeneficialTextures?.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    cache.mappings.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    cache.unchangedTextures.Add(new UnchangedTextureAnalysis { source = (Texture2D)group.Source, sourceId = id, recipeHash = recipe, lastUsedDay = CacheCleanup.Today, estimated = e.Estimated, estimateAttempted = BundleSizeEstimator.CanEstimate });
                                    EditorUtility.SetDirty(cache);
                                    summary.Unchanged++;
                                    result.Outcome = TextureResultKind.Unchanged;
                                    result.Reason = e.Message;
                                    continue;
                                }
                                // Keep other avatars' recipes. Never delete or overwrite old PNG revisions.
                                cache.mappings.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                // A mapping and a "no saving" for one key cannot both be true; the generation just won (Remember does the mirror).
                                cache.nonBeneficialTextures?.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                mapping.lastUsedDay = CacheCleanup.Today;
                                cache.mappings.Add(mapping);
                                EditorUtility.SetDirty(cache);
                                selected.mappings.Add(mapping);
                                summary.Generated++;
                                result.Outcome = TextureResultKind.Generated;
                                result.Reason = group.RepairsPadding
                                    ? "A replacement PNG was generated and selected; mipmap padding repair may increase its file size."
                                    : "A smaller replacement PNG was generated and selected.";
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (RetainedException e)
                            {
                                // Fixed by the recipe: remembered to skip the analysis later.
                                if (recipe != null && cache)
                                {
                                    cache.unchangedTextures.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    // House contract, as in the mapping/Remember writers: the fresh retained verdict contradicts any older mapping or
                                    // "no saving" for this key.
                                    cache.nonBeneficialTextures?.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    cache.mappings.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    cache.unchangedTextures.Add(new UnchangedTextureAnalysis { source = (Texture2D)group.Source, sourceId = id, recipeHash = recipe, lastUsedDay = CacheCleanup.Today, retainedReason = e.Message });
                                    EditorUtility.SetDirty(cache);
                                }
                                summary.Skipped++;
                                result.Outcome = TextureResultKind.Skipped;
                                result.Reason = e.Message;
                                warn?.Invoke(group.Source, e.Message);
                            }
                            catch (Exception e)
                            {
                                summary.Skipped++;
                                result.Outcome = TextureResultKind.Skipped;
                                result.Reason = ReportStops.Reason(e);
                                warn?.Invoke(group.Source, result.Reason);
                                if (ReportStops.Unexpected(e) && !cacheWarned) faults.Add(group.Source.name + ", " + result.Reason);
                            }
                        }
                        catch (OperationCanceledException e)
                        {
                            result.Outcome = TextureResultKind.NotProcessed;
                            result.Reason = e.Message;
                            throw;
                        }
                        finally
                        {
                            timer.Stop();
                            result.PreparationMilliseconds = measured ? timer.ElapsedMilliseconds : -1;
                            summary.TextureResults.Add(result);
                        }
                    }
                }
                finally
                {
                    if (faults.Count > 0) warn?.Invoke(null, ReportStops.Faults(faults));
                    if (cache) AssetDatabase.SaveAssetIfDirty(cache);
                    keepAlive.Dispose();
                }
                return selected;
            }
            catch { UnityEngine.Object.DestroyImmediate(selected); throw; }
        }
        // Measures all sources this run must generate for (eligible, no cached mapping or verdict under their recipe) in one bundle build instead of
        // one each in the loop. Best effort and read-only: never creates or edits the cache; the loop measures what it leaves out or cannot measure.
        private static void PrewarmSourceEstimates(ScanResult scan, string folder)
        {
            try
            {
                if (!GeneratedTargetValidator.IsSupported || !BundleSizeEstimator.CanEstimate || BundleSizeEstimator.MeasureOverride != null) return;
                var cache = AssetDatabase.LoadAssetAtPath<TextureOptimizationManifest>(folder + "/" + CacheFileName);
                if (cache && cache.cacheOwner != CacheOwner) return;
                var paths = new System.Collections.Generic.List<string>();
                foreach (var group in scan.Groups)
                {
                    if (group.Warning != null || !(group.Source is Texture2D) || !group.ActiveUses.Any()) continue;
                    string id, recipe;
                    try { recipe = FingerprintService.Recipe(group); id = FingerprintService.Id(group.Source); }
                    catch (Exception e) when (e is InvalidOperationException || e is IOException || e is UnauthorizedAccessException) { continue; }
                    if (cache && (cache.mappings.Any(m => m.sourceId == id && m.recipeHash == recipe) ||
                        cache.unchangedTextures.Any(m => m.sourceId == id && m.recipeHash == recipe) ||
                        TextureFileSizePolicy.Find(cache, id, recipe) != null)) continue;
                    paths.Add(AssetDatabase.GetAssetPath(group.Source));
                }
                BundleSizeEstimator.MeasureBatch(paths);
            }
            catch (Exception e) when (!(e is OperationCanceledException)) { }
        }

        // Day granularity: the cache asset is not rewritten on every build.
        private static void MarkUsed(TextureOptimizationManifest cache, ref int lastUsedDay)
        {
            int today = CacheCleanup.Today;
            if (lastUsedDay == today) return;
            lastUsedDay = today;
            EditorUtility.SetDirty(cache);
        }

        internal static TextureOptimizationManifest LoadOrCreateCache(string folder)
        {
            EnsureFolder(folder);
            string path = folder + "/" + CacheFileName;
            var cache = AssetDatabase.LoadAssetAtPath<TextureOptimizationManifest>(path);
            if (cache)
            {
                if (cache.cacheOwner != CacheOwner)
                    throw new InvalidOperationException("Automatic cache path is occupied by an unrecognized manifest; original textures retained.");
                if (cache.schemaVersion != 1)
                {
                    // Our own cache under another schema (newer or downgraded): every list can be regenerated, so clear it in place instead of
                    // wedging every build until the file is deleted by hand (the failure the warning above names).
                    UnityEngine.Debug.LogWarning("Arclight Optimizer: the automatic cache was written under schema version " + cache.schemaVersion +
                        "; its regenerable entries were cleared and start again under schema 1.");
                    cache.mappings = new System.Collections.Generic.List<GeneratedTextureMapping>();
                    cache.unchangedTextures = new System.Collections.Generic.List<UnchangedTextureAnalysis>();
                    cache.nonBeneficialTextures = new System.Collections.Generic.List<NonBeneficialTextureAnalysis>();
                    cache.readableDrops = new System.Collections.Generic.List<ReadableDropCopy>();
                    cache.schemaVersion = 1;
                    EditorUtility.SetDirty(cache);
                }
                cache.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                return cache;
            }
            if (File.Exists(path) || File.Exists(path + ".meta"))
                throw new InvalidOperationException("Automatic cache path is occupied by another asset; it will not be overwritten.");
            cache = ScriptableObject.CreateInstance<TextureOptimizationManifest>();
            cache.cacheOwner = CacheOwner;
            AssetDatabase.CreateAsset(cache, path);
            cache.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            return cache;
        }

        internal static void EnsureFolder(string folder)
        {
            var parts = folder.Split('/');
            if (parts.Length < 2 || parts[0] != "Assets" || parts.Any(p => p == ".." || p == "." || string.IsNullOrEmpty(p)))
                throw new InvalidOperationException("Generated cache must remain under Assets.");
            string current = "Assets";
            foreach (var part in parts.Skip(1))
            {
                TextureSafety.ValidateFolder(current); // Reject filesystem links before creating children.
                string next = current + "/" + part;
                if (!AssetDatabase.IsValidFolder(next))
                {
                    // A folder made outside Unity, or with its import pending, is imported; only a file in its place stops the pass. Import that
                    // folder only: a project-wide Refresh would also import a script edit and reload the domain mid-build.
                    if (Directory.Exists(next) || File.Exists(next + ".meta")) AssetDatabase.ImportAsset(next, ImportAssetOptions.ImportRecursive | ImportAssetOptions.ForceSynchronousImport);
                    if (File.Exists(next)) throw new InvalidOperationException("Cache folder path is occupied by a file: " + next);
                    if (!AssetDatabase.IsValidFolder(next) && string.IsNullOrEmpty(AssetDatabase.CreateFolder(current, part)))
                        throw new InvalidOperationException("Cannot create cache folder: " + next);
                }
                current = next;
            }
            TextureSafety.ValidateFolder(current);
        }
    }
}
