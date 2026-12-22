using System;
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

        // Test fixtures redirect the automatic cache and reports into their own folder. SessionState survives
        // Play Mode's domain reload and ends with the editor session. The redirect applies only while it
        // points inside an existing test fixture folder, so builds otherwise always use the fixed cache.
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

        // Only the NDMF entrypoint calls this in production. The optional folder isolates test fixtures.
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
            bool optimizeTextures = config.optimizeTextures && !state.VrcfuryPending; // Coverage needs the complete animation.
            // The pipeline starts the report so earlier passes can add to it; tests calling this directly get a new one.
            var log = state.Report ?? new OptimizationLog(EditorApplication.isPlayingOrWillChangePlaymode);
            if (config.enabled && EditorApplication.isPlayingOrWillChangePlaymode && SceneReloadDisabled)
            {
                // Do not destroy even the authoring component when scene restoration is unavailable.
                state.Applied = true;
                log.Add(config, "Play preview requires Scene Reload so Unity can restore the original avatar when Play Mode ends.");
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
                if (TextureUsageScanner.RepairMipmapPadding)
                    log.Add(config, "Mipmap padding repair enabled for colour textures. Existing padding is rebuilt; larger replacement PNGs are allowed. Final download size and mip appearance require a build/visual comparison.");
                selected = Prepare(scan, folder, state.Summary, log.Add, progress, state.Coverage ??= new UvCoverageCache());
                // Kept readable sources get a byte-identical Read/Write-off build copy (see ReadableTextureCopies).
                state.ReadableDrops = ReadableTextureCopies.Prepare(buildRoot, scan, selected, folder);

                // Last cancellable checkpoint (a forced dialog poll); applying replacements cannot be cancelled.
                progress?.Overall("Ready to apply replacements", .95f);
                progress?.Overall("Applying replacements", .95f, false);
                TemporaryMaterialSubstituter.Apply(buildRoot, state, register, selected, log.Add, animationContext, scan);
                if (state.ReadableDropped.Count > 0)
                    log.Add(null, "Kept pixels, Read/Write dropped: " + OptimizationLog.Plural(state.ReadableDropped.Count, "kept texture with Read/Write on is uploaded as a byte-identical build copy", "kept textures with Read/Write on are uploaded as byte-identical build copies") + " with it off, so the avatar holds no second copy of them in memory (" +
                        string.Join(", ", state.ReadableDropped.Select(t => t.name).OrderBy(n => n, StringComparer.Ordinal).Take(10)) + (state.ReadableDropped.Count > 10 ? ", ..." : "") + ").");
                log.Capture(scan, selected, state.Summary, state, optimizeTextures);
            }
            catch (OperationCanceledException)
            {
                state.Cancelled = true;
                log.Add(config, OptimizationLog.SubstitutionAbortedPrefix + " Texture optimization cancelled; original texture assignments retained. Completed outputs remain cached.");
            }
            catch (Exception e) { log.Add(config, "Automatic optimization skipped: " + e.Message); }
            finally
            {
                try
                {
                    state.Applied = true;
                    if (config) UnityEngine.Object.DestroyImmediate(config);
                    if (scan != null && !log.HasCaptured)
                        log.Capture(scan, selected, state.Summary, state, optimizeTextures);
                    if (selected) UnityEngine.Object.DestroyImmediate(selected);
                    if (enabled)
                    {
                        log.Emit(buildRoot, state, folder);
                        state.Report = log;
                        KeptTextureSummary.Record(buildRoot, scan, state);
                        if (scan != null) CacheCleanup.Schedule(folder);
                    }
                }
                finally { progress?.Dispose(); }
            }
        }

        internal static bool SceneReloadDisabled => EditorSettings.enterPlayModeOptionsEnabled &&
            (EditorSettings.enterPlayModeOptions & EnterPlayModeOptions.DisableSceneReload) != 0;

        // The coverageCache lets the later crop pass reuse this pass's UV rasters (the cache is content-keyed and
        // bounded, so sharing it cannot grow the working set).
        internal static TextureOptimizationManifest Prepare(ScanResult scan, string folder, GenerationSummary summary,
            Action<UnityEngine.Object, string> warn, OptimizationProgress progress = null, UvCoverageCache coverageCache = null)
        {
            var selected = ScriptableObject.CreateInstance<TextureOptimizationManifest>();
            // A bundle build (the compressed-size estimate) unloads objects that only managed code references.
            var keepAlive = BundleSizeEstimator.KeepObjectsAlive();
            TextureOptimizationManifest cache = null;
            bool cacheWarned = false;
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
                            if (group.Warning != null)
                            {
                                summary.Skipped++;
                                result.Outcome = TextureResultKind.Skipped;
                                result.Reason = group.Warning;
                                warn?.Invoke(group.Source, group.Warning);
                                continue;
                            }

                            measured = true;
                            result.Operation = group.RepairsPadding ? "Mipmap padding repair" : "Texture optimization";
                            string recipe = null, id = null; // Read by the RetainedException handler.
                            try
                            {
                                progress?.Stage("Identifying texture");
                                recipe = FingerprintService.Recipe(group);
                                id = FingerprintService.Id(group.Source);
                                progress?.Stage("Checking cache");
                                if (!cache)
                                {
                                    try { cache = LoadOrCreateCache(folder); }
                                    catch (Exception e) when (!cacheWarned && !(e is OperationCanceledException))
                                    {
                                        // Every texture is skipped until this is fixed by hand, so say so once where it is seen.
                                        cacheWarned = true;
                                        BuildWarnings.Report(null, "The texture cache could not be used", e.Message + " Every texture keeps its original.",
                                            "Delete " + folder + "/" + CacheFileName + " (for example after a version-control merge conflict); it is rebuilt on the next build.");
                                        throw;
                                    }
                                }
                                var mapping = cache.mappings.FirstOrDefault(m => m.sourceId == id && m.recipeHash == recipe);
                                if (mapping != null && FingerprintService.IsReady(mapping, recipe) &&
                                    AssetDatabase.GetAssetPath(mapping.replacement).StartsWith(folder + "/", StringComparison.Ordinal) &&
                                    // A replacement made without a size estimate (Play Mode) passed only the PNG-size check, which does not prove the
                                    // bundle shrinks; where an estimate can be made now (a build), it is made again and the size gate applies.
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
                                        // The import environment (not a hashed input) made this replacement fail validation after the
                                        // cheap checks passed: drop the entry so the next build regenerates instead of recording the
                                        // same skip against the same mapping forever.
                                        revalidate = false;
                                        result.CacheValidation = false;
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
                                // "No pixel changes" found without an estimate is checked again where one exists: the format alone may shrink.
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
                                // A "no saving" found by PNG size alone (Play Mode) is checked again where the compressed size can be estimated.
                                if (nonBeneficial != null && !(!nonBeneficial.compressedEstimate && BundleSizeEstimator.ShouldRetry(group.Source, nonBeneficial.estimateAttempted)))
                                {
                                    result.CacheLookup = true;
                                    MarkUsed(cache, ref nonBeneficial.lastUsedDay);
                                    summary.NotSmaller++;
                                    result.Outcome = TextureResultKind.NotSmaller;
                                    // The stored explanation is empty for older entries (a null custom reason is serialised as ""),
                                    // so the byte figures are rebuilt from the record: a cached rejection reads the same as a
                                    // fresh one instead of a bare "Cached size check:" label.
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
                                        coverageCache: coverageCache, allowNewRevision: true, progress: progress);
                                }
                                catch (NoFileSizeReductionException e)
                                {
                                    TextureFileSizePolicy.Remember(cache, (Texture2D)group.Source, id, recipe, e);
                                    summary.NotSmaller++;
                                    result.Outcome = TextureResultKind.NotSmaller;
                                    result.Reason = e.Message;
                                    warn?.Invoke(group.Source, e.Message);
                                    continue;
                                }
                                catch (NoTextureChangesException e)
                                {
                                    cache.unchangedTextures.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    // House contract: a fresh "no pixel changes" contradicts an older generated mapping
                                    // or "no saving" verdict for the same key (the mapping/Remember writers prune this way).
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
                                // A generated mapping and a remembered "no saving" for the same key cannot both be true; the
                                // generation just won that decision, so drop the stale verdict (Remember does the mirror).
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
                                // Fixed by the recipe: remembered, so later builds skip the analysis.
                                if (recipe != null && cache)
                                {
                                    cache.unchangedTextures.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
                                    // Same house contract as the mapping/Remember writers: the fresh retained verdict
                                    // contradicts any older generated mapping or "no saving" for this key.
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
                                result.Reason = e.Message;
                                warn?.Invoke(group.Source, e.Message);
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
                    if (cache) AssetDatabase.SaveAssetIfDirty(cache);
                    keepAlive.Dispose();
                }
                return selected;
            }
            catch { UnityEngine.Object.DestroyImmediate(selected); throw; }
        }
        // The sources this run will have to generate for (eligible, and with no cached mapping or verdict under their recipe)
        // are measured in one bundle build before the loop, instead of one build each inside it. Best effort and read-only:
        // it never creates or edits the cache, and a texture it leaves out or cannot measure is measured by the loop as before.
        private static void PrewarmSourceEstimates(ScanResult scan, string folder)
        {
            try
            {
                if (!BundleSizeEstimator.CanEstimate || BundleSizeEstimator.MeasureOverride != null) return;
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

        // Day granularity keeps the cache asset from being rewritten on every build.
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
                    // Our own cache written under another schema (the entry shape changed in a newer version, or a
                    // downgrade back to this one): every list can be regenerated from its source, so clear it in place
                    // instead of wedging every build on a hand-deleted file (the failure mode the warning above names).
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
                    // A folder made on disk outside Unity (or one whose import is still pending) is imported rather than
                    // treated as an obstruction; only a file in the folder's place stops the pass.
                    // Import that folder only: a project-wide Refresh here would also import a script edit and reload the
                    // domain in the middle of a build.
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
