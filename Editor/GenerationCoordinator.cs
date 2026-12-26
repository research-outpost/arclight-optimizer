using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal sealed class NoTextureChangesException : InvalidOperationException
    {
        public const string Explanation = "Clearing unused pixels and adding the edge-extension band would not change any RGBA pixels. Original retained; no duplicate needed.";
        // Whether this run had compressed-size estimates (BundleSizeEstimator.CanEstimate is only the capability to try); the finding is checked
        // again where one exists.
        public readonly bool Estimated;
        public NoTextureChangesException(bool estimated) : base(Explanation) { Estimated = estimated; }
    }

    internal sealed class NoFileSizeReductionException : InvalidOperationException
    {
        public readonly long SourceBytes, CandidateBytes;
        public readonly bool Compressed;
        // Set when the byte counts would misreport the decision (a flattened source compared without an estimate); Explain/Remember quote this
        // instead.
        public readonly string CustomReason;
        public NoFileSizeReductionException(long sourceBytes, long candidateBytes, bool compressed = false, string reason = null)
            : base(reason ?? Explain(sourceBytes, candidateBytes, compressed))
        { SourceBytes = sourceBytes; CandidateBytes = candidateBytes; Compressed = compressed; CustomReason = reason; }
        public static string Explain(long sourceBytes, long candidateBytes, bool compressed = false) => compressed
            ? $"No compressed-size saving: estimated candidate {candidateBytes:N0} bytes, original {sourceBytes:N0} bytes (compressed texture data as stored in the avatar bundle). Original retained."
            : $"No PNG file-size saving: candidate {candidateBytes:N0} bytes, original {sourceBytes:N0} bytes. Original retained.";
    }

    internal static class TextureFileSizePolicy
    {
        public static bool IsSmaller(long sourceBytes, long candidateBytes) =>
            sourceBytes > 0 && candidateBytes > 0 && candidateBytes < sourceBytes;

        public static void Validate(long sourceBytes, long candidateBytes)
        {
            if (!IsSmaller(sourceBytes, candidateBytes)) throw new NoFileSizeReductionException(sourceBytes, candidateBytes);
        }

        public static bool IsSmaller(Texture2D source, Texture2D candidate) =>
            IsSmaller(LongPath.Length(AssetDatabase.GetAssetPath(source)), LongPath.Length(AssetDatabase.GetAssetPath(candidate)));

        // Made under the compressed-size estimate or by padding repair: PNG file sizes do not decide.
        public static bool SkipsPngGate(GeneratedTextureMapping mapping) =>
            mapping.repairedPadding || mapping.compressedSourceBytes > 0;

        // Estimated mappings keep their estimate; older ones are judged by their original PNG rule.
        public static bool IsBeneficial(GeneratedTextureMapping mapping) =>
            mapping.compressedSourceBytes > 0
                ? IsSmaller(mapping.compressedSourceBytes, mapping.compressedReplacementBytes)
                : mapping.repairedPadding || IsSmaller(mapping.source, mapping.replacement);

        public static NonBeneficialTextureAnalysis Find(TextureOptimizationManifest manifest, string id, string recipe) =>
            manifest.nonBeneficialTextures?.FirstOrDefault(m => m.sourceId == id && m.recipeHash == recipe);

        public static void Remember(TextureOptimizationManifest manifest, Texture2D source, string id, string recipe, NoFileSizeReductionException e)
        {
            if (manifest.nonBeneficialTextures == null)
                manifest.nonBeneficialTextures = new System.Collections.Generic.List<NonBeneficialTextureAnalysis>();
            manifest.nonBeneficialTextures.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
            manifest.nonBeneficialTextures.Add(new NonBeneficialTextureAnalysis
                { source = source, sourceId = id, recipeHash = recipe, sourceBytes = e.SourceBytes, candidateBytes = e.CandidateBytes, compressedEstimate = e.Compressed,
                  // The whole sentence, not just a custom override: a cached run reports this record, and the band note lives in it (LowPoly build,
                  // 2026-11-17).
                  explanation = e.CustomReason ?? NoFileSizeReductionException.Explain(e.SourceBytes, e.CandidateBytes, e.Compressed),
                  estimateAttempted = BundleSizeEstimator.CanEstimate, lastUsedDay = CacheCleanup.Today });
            // Mappings only; existing PNG assets are never deleted.
            manifest.mappings.RemoveAll(m => m.sourceId == id && m.recipeHash == recipe);
            EditorUtility.SetDirty(manifest);
        }
    }

    internal enum TextureResultKind
    {
        Generated, Reused, Unchanged, NotSmaller, Skipped, NotSampled, NotProcessed
    }

    internal sealed class TextureGenerationResult
    {
        public Texture Source;
        public TextureResultKind Outcome;
        public string Reason;
        public bool CacheLookup;
        public bool CacheValidation;
        // Per texture, this run; excludes the shared scan and duplicate detection.
        public long PreparationMilliseconds = -1;
    }

    internal sealed class GenerationSummary
    {
        public int Generated, Reused, Unchanged, NotSmaller, Skipped;
        public readonly System.Collections.Generic.List<TextureGenerationResult> TextureResults =
            new System.Collections.Generic.List<TextureGenerationResult>();
        public override string ToString() =>
            $"{Generated} generated | {Reused} reused | {Unchanged} no changes needed | {NotSmaller} no size saving | {Skipped} skipped.";
    }

    internal static class GenerationCoordinator
    {
        internal static Exception SelectNoOutputException(NoFileSizeReductionException rejectedCandidate, bool unchangedFallback, bool estimated)
        {
            if (rejectedCandidate != null) return rejectedCandidate;
            if (unchangedFallback) return new NoTextureChangesException(estimated);
            return new InvalidOperationException("No texture candidate was produced.");
        }
        // Extend by one quarter of the imported padding, then round up in source texels.
        internal static int ExtensionRadius(int padding, int encodedSize, int importedSize) =>
            (int)Math.Ceiling(padding * 0.25 * encodedSize / importedSize);

        // Size rejection of a candidate that also rebuilds the padding band. The first sentence stays the exception's own: the report groups kept
        // textures by it. The second says where the bytes went, or the crop seems to have earned nothing (LowPoly audit, 2026-11-16). The band is a
        // settled always-on decision: don't offer to turn it off.
        internal static string WithBandNote(long sourceBytes, long candidateBytes, int radiusX, int radiusY) =>
            radiusX <= 0 && radiusY <= 0 ? null
                : NoFileSizeReductionException.Explain(sourceBytes, candidateBytes, true) +
                  " The candidate also rebuilds the mip padding band (edge extension " + radiusX + " x " + radiusY +
                  " source texels), so part of the area it cleared is spent on the band.";

        // Generated PNGs that needed the API copy plus a second import (for tests/diagnostics).
        internal static int ImporterFallbacks;

        // Unity tools and editor scripts fail on paths past MAX_PATH: the full path, with the longest file written ("<name>.png.writing") and a
        // revision suffix, stays within 259 characters. Name: source name (shortened as needed) plus 8 recipe hex digits; the manifest keeps the full
        // identity.
        internal static string OutputPath(string folder, string sourceName, string recipe)
        {
            const int RevisionSuffix = 4; // AssetDatabase.GenerateUniqueAssetPath appends " 1", " 2", ...
            string hash = "_" + recipe.Substring(0, 8);
            string safeName = GeneratedFiles.SafeName(sourceName);
            int budget = 259 - RevisionSuffix - Path.GetFullPath(folder + "/" + hash + ".png.writing").Length;
            if (budget < 0)
                throw new IOException("The cache folder path is too long for generated textures; move the project to a shorter path. Original retained.");
            return folder + "/" + safeName.Substring(0, Math.Min(safeName.Length, budget)) + hash + ".png";
        }

        // Writing the source importer's metadata before the first import lets Unity compress the new PNG once, with exactly the source settings. Only
        // GUID, userData and asset-bundle assignment differ. Unexpected layouts return null: settings are then copied through the importer API.
        internal static string CopiedImporterMeta(string sourceMetaPath, string userData)
        {
            if (!File.Exists(LongPath.For(sourceMetaPath))) return null;
            string text = File.ReadAllText(LongPath.For(sourceMetaPath));
            string newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Split(new[] { newline }, StringSplitOptions.None);
            int guid = 0, textureImporter = 0, user = 0, bundle = 0, variant = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.StartsWith("guid: ", StringComparison.Ordinal)) { lines[i] = "guid: " + Guid.NewGuid().ToString("N"); guid++; }
                else if (line == "TextureImporter:") textureImporter++;
                else if (line.StartsWith("  userData:", StringComparison.Ordinal)) { lines[i] = "  userData: " + userData; user++; }
                else if (line.StartsWith("  assetBundleName:", StringComparison.Ordinal)) { lines[i] = "  assetBundleName: "; bundle++; }
                else if (line.StartsWith("  assetBundleVariant:", StringComparison.Ordinal)) { lines[i] = "  assetBundleVariant: "; variant++; }
            }
            if (guid != 1 || textureImporter != 1 || user != 1 || bundle > 1 || variant > 1) return null;
            return string.Join(newline, lines);
        }

        // Copied importer metadata with the Standalone block's format replaced, so the first import already compresses to the channel format and
        // saves a second one (SetPlatformTextureSettings + SaveAndReimport). Requires exactly one Standalone block with exactly one textureFormat
        // line and "overridden: 1": only that line then changes, as in ChannelFormats.Standalone. Any other layout returns null: the caller imports
        // with the copied settings and changes the format through the importer.
        internal static string WithStandaloneFormat(string meta, TextureImporterFormat format)
        {
            if (meta == null) return null;
            string newline = meta.Contains("\r\n") ? "\r\n" : "\n";
            var lines = meta.Split(new[] { newline }, StringSplitOptions.None);
            int blocks = 0, formatLine = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i] != "    buildTarget: Standalone") continue;
                if (++blocks > 1) return null;
                // The block's fields are the four-space lines around its buildTarget line, between two "  - " list items.
                int first = i, last = i;
                while (first > 0 && lines[first - 1].StartsWith("    ", StringComparison.Ordinal)) first--;
                if (first == 0 || !lines[first - 1].StartsWith("  - ", StringComparison.Ordinal)) return null;
                while (last + 1 < lines.Length && lines[last + 1].StartsWith("    ", StringComparison.Ordinal)) last++;
                int formats = 0, overridden = 0;
                for (int j = first - 1; j <= last; j++)
                {
                    string field = lines[j].Substring(4);
                    if (field.StartsWith("textureFormat:", StringComparison.Ordinal)) { formats++; formatLine = j; }
                    else if (field == "overridden: 1") overridden++;
                    else if (field.StartsWith("overridden:", StringComparison.Ordinal)) return null;
                }
                if (formats != 1 || overridden != 1) return null;
            }
            if (blocks != 1 || formatLine < 0) return null;
            lines[formatLine] = lines[formatLine].Substring(0, 4) + "textureFormat: " + (int)format;
            return string.Join(newline, lines);
        }

        internal static GeneratedTextureMapping GenerateOne(TextureGroup group, string folder, string recipe, Action cancel = null, UvCoverageCache coverageCache = null, bool allowNewRevision = false, OptimizationProgress progress = null, Func<string, GeneratedTextureMapping[]> made = null)
        {
            Action checkCancelled = cancel ?? (progress == null ? null : (Action)progress.CheckCancelled);

            progress?.Stage("Validating texture source");
            checkCancelled?.Invoke();
            if (group.Warning != null) throw new InvalidOperationException(group.Warning);
            folder = TextureSafety.ValidateFolder(folder);
            var source = (Texture2D)group.Source;
            var sourceImporter = TextureSafety.ValidateUsage(group);
            if (!group.ActiveUses.Any()) throw new InvalidOperationException("No sampled texture uses.");

            string sourcePath = AssetDatabase.GetAssetPath(source);
            bool flattened = !SourceImages.IsPng(sourcePath);
            // A flattened source (PSD...) and its PNG replacement are only comparable by estimated compressed size: without an estimate (Play Mode, a
            // failed bundle build) the source is kept.
            if (flattened && !BundleSizeEstimator.TryMeasure(sourcePath, out _))
                throw new InvalidOperationException("Sources other than PNG need the compressed-size estimate, which is unavailable here; original retained.");
            const string mismatch = "This source's 8-bit copy does not import to the same texture data on this platform; original retained.";
            if (PngPixels.KnownMismatch(source)) throw new InvalidOperationException(mismatch); // Compared below, in an earlier build.
            progress?.Stage(flattened ? "Flattening source image" : "Reading and decoding PNG", !flattened);
            checkCancelled?.Invoke();
            var bytes = File.ReadAllBytes(LongPath.For(sourcePath));
            PngInfo info;
            var pixels = flattened ? SourceImages.Flatten(sourcePath, folder, out info) : PngPixels.Decode(bytes, out info);
            checkCancelled?.Invoke();
            bool normal = sourceImporter.textureType == TextureImporterType.NormalMap;
            // A source deeper than 8 bits is read rounded, a flattened normal map (PSD, TGA...) as Unity imported it: the replacement must import to
            // the same texture data before the pixels (and the flat-normal fill) are used.
            if (info.BitDepth == 16 || flattened && (normal || SourceImages.Deep(sourcePath, bytes)))
            {
                bool? same = PngPixels.ImportMatches(source, pixels, info, folder);
                if (same != true) throw new InvalidOperationException(same == false ? mismatch : "Unity did not import an 8-bit copy of this source to compare; original retained.");
            }
            if (normal)
                for (int i = 0; i < pixels.Length; i++)
                {
                    if ((i & 0xffff) == 0) checkCancelled?.Invoke();
                    if (pixels[i].a != 255)
                        throw new RetainedException("Non-opaque normal PNG alpha is unsupported; original retained.");
                }

            progress?.Stage("Finding used areas");
            checkCancelled?.Invoke();
            bool repair = !normal && group.RepairsPadding;
            var mask = UvCoverageRasterizer.Build(group, info.Width, info.Height, out var sampled, coverageCache, checkCancelled, pad: !repair);
            checkCancelled?.Invoke();
            if (normal && mask.Count(used => !used) < RetainedException.MinimumUnusedTexels)
                throw new RetainedException("Fewer than 256 unused texels remain after padding; no useful output.");
            // Normal maps fill with the flat normal (authored RGB, never Unity's platform-packed form), colour textures with the dominant sampled
            // colour, original safety padding excluded. Keep the edge/cleared-colour fallbacks and file-size gate. Data maps retain their old policy.
            progress?.Stage("Choosing fill colour");
            checkCancelled?.Invoke();
            bool colour = group.ActiveUses.All(use => use.Sampling.Semantics == TextureSemantics.Color);
            if (repair && !sampled.Any(used => used)) throw new InvalidOperationException("No sampled UV texels to rebuild padding from.");
            if (repair) mask = sampled; // Preserve only the modeled sampled coverage.
            // Channels any use can read. Only the Standalone (PC) import ever gets a smaller format.
            var channels = group.ActiveUses.Aggregate((TextureChannels)0, (read, use) => read | use.Sampling.Channels);
            // Alpha Is Transparency gives clear texels the colours of visible ones around them, which a shader that never reads alpha shows: write
            // them as imported and opaque, or the copy's import takes the colours it finds around them instead.
            if (sourceImporter.alphaIsTransparency && sourceImporter.alphaSource == TextureImporterAlphaSource.FromInput && (channels & TextureChannels.A) == 0 &&
                source.format != TextureFormat.DXT1 && source.format != TextureFormat.DXT1Crunched && UnityEngine.Experimental.Rendering.GraphicsFormatUtility.HasAlphaChannel(source.graphicsFormat) &&
                Enumerable.Range(0, pixels.Length).Any(i => mask[i] && pixels[i].a == 0))
            {
                if (!flattened) pixels = SourceImages.Flatten(sourcePath, folder, out _);
                for (int i = 0; i < pixels.Length; i++) pixels[i].a = 255;
            }
            // opaque: every written texel has alpha 255. DXT5 then decodes alpha to exactly 1 at every mip level, as DXT1 does, so the alpha read no
            // longer blocks DXT1.
            // Exclude Textures From Narrowing names the SOURCE, but the importer asked about below is usually the written copy: verdict taken here,
            // passed in.
            bool narrowExcluded = ChannelFormats.NarrowExcluded(source);
            TextureImporterFormat? ChannelFormat(TextureImporter importer, bool opaque) =>
                GeneratedTargetValidator.IsStandalone ? ChannelFormats.Choose(importer, opaque && !normal && ChannelFormats.AlphaIsTheFiles(importer) ? channels & ~TextureChannels.A : channels, narrowExcluded) : null;
            // A texture with (almost) nothing to clear can still shrink through its format alone (the texels kept decide whether it stays opaque).
            bool keptOpaque = Enumerable.Range(0, pixels.Length).All(i => !mask[i] || pixels[i].a == 255);
            bool formatOnly = ChannelFormat(sourceImporter, keptOpaque) != null && ChannelFormats.Shrinks(sourceImporter, narrowExcluded);
            TextureImporterFormat? standaloneFormat = null;
            var candidates = repair ? new[] { BackgroundValueDetector.DetectUsed(pixels, sampled).Value }
                : normal ? new[] { new Color32(128, 128, 255, 255) }
                : new[] { colour ? BackgroundValueDetector.DetectUsed(pixels, sampled) : null,
                    BackgroundValueDetector.DetectEdge(pixels, mask, info.Width, info.Height),
                    formatOnly && mask.Count(used => !used) < RetainedException.MinimumUnusedTexels ? BackgroundValueDetector.DetectUsed(pixels, sampled) : BackgroundValueDetector.Detect(pixels, mask) }
                    .Where(c => c.HasValue).Select(c => c.Value).Distinct().ToArray();
            int padding = AvatarTextureOptimizer.GetPaddingPixels(source.width, source.height);
            int radiusX = ExtensionRadius(padding, info.Width, source.width);
            int radiusY = ExtensionRadius(padding, info.Height, source.height);
            if (repair)
            {
                radiusX += (int)Math.Ceiling((double)padding * info.Width / source.width);
                radiusY += (int)Math.Ceiling((double)padding * info.Height / source.height);
            }
            var samplingPaths = group.ActiveUses.SelectMany(use => use.Sampling.GetPaths()).ToArray();
            bool repeatX = samplingPaths.Any(path => path.WrapU(source) == TextureWrapMode.Repeat);
            bool repeatY = samplingPaths.Any(path => path.WrapV(source) == TextureWrapMode.Repeat);
            int preserved = mask.Count(used => used);
            Color32 background = default;
            Color32[] output = null;
            var attempt = new Color32[pixels.Length]; // one buffer for every candidate; `output` ends up holding it
            var extenderScratch = new EdgeValueExtender.Scratch();
            string path = null;
            Texture2D replacement = null;
            long compressedSource = 0, compressedReplacement = 0;
            bool unchanged = false;
            NoFileSizeReductionException notSmallerPng = null, notSmallerCompressed = null;
            // The bundle ships the compressed texture, not the PNG: a larger PNG with flat unused areas can still shrink. Without a usable estimate
            // (Play Mode, a failed build) PNG file size decides, for padding repair too: a larger repaired PNG made in Play Mode and reused by a
            // build grew uploads.
            progress?.Stage("Estimating original compressed size", false);
            bool estimate = BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(source), out compressedSource);
            checkCancelled?.Invoke();

            // A new asset: nothing is overwritten.
            (string Path, Texture2D Replacement) Materialize(byte[] png, Color32[] expected)
            {
                progress?.Stage("Validating encoded PNG");
                checkCancelled?.Invoke();
                var decoded = PngPixels.Decode(png, out var encodedInfo);
                checkCancelled?.Invoke();
                if (encodedInfo.Width != info.Width || encodedInfo.Height != info.Height || !decoded.SequenceEqual(expected))
                    throw new InvalidOperationException("PNG round-trip changed encoded pixels; output not written.");
                progress?.Stage("Rechecking source inputs");
                checkCancelled?.Invoke();
                // RecipeRefreshed bypasses the scan's memo, so drift since the bytes were read is caught.
                if (FingerprintService.RecipeRefreshed(group) != recipe || FingerprintService.SourceHash(group) != FingerprintService.Hash(bytes))
                    throw new InvalidOperationException("Inputs changed during generation; retry.");
                checkCancelled?.Invoke();
                string outPath = OutputPath(folder, source.name, recipe);
                if (File.Exists(outPath) || File.Exists(outPath + ".meta"))
                {
                    if (!allowNewRevision)
                        throw new InvalidOperationException("Output path already exists without a matching valid mapping. Keep or move it before regenerating; it will not be overwritten.");
                    outPath = AssetDatabase.GenerateUniqueAssetPath(outPath);
                    if (File.Exists(outPath) || File.Exists(outPath + ".meta"))
                        throw new InvalidOperationException("Could not allocate a new cache revision without overwriting an existing asset.");
                }
                // Final cancellable checkpoint before staging files are created.
                progress?.Stage("Preparing output PNG");
                checkCancelled?.Invoke();
                // CreateNew prevents accidental overwrites. Unity cannot import the .writing file as a PNG.
                string staging = outPath + ".writing";
                string userData = "AvatarTextureOptimizer:" + recipe;
                string meta = CopiedImporterMeta(AssetDatabase.GetAssetPath(source) + ".meta", userData);
                // Decided on the written pixels and the source's settings, which the copy imports with: known before the first import, so it folds
                // into it (see WithStandaloneFormat).
                var plannedFormat = ChannelFormat(sourceImporter, expected.All(p => p.a == 255));
                string foldedMeta = plannedFormat != null ? WithStandaloneFormat(meta, plannedFormat.Value) : null;
                bool ownsStaging = false, ownsMeta = false;
                progress?.Stage("Writing PNG", false);
                try
                {
                    using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write))
                    {
                        ownsStaging = true;
                        stream.Write(png, 0, png.Length);
                    }
                    if (meta != null)
                    {
                        using (var stream = new FileStream(outPath + ".meta", FileMode.CreateNew, FileAccess.Write))
                        {
                            ownsMeta = true;
                            var metaBytes = new System.Text.UTF8Encoding(false).GetBytes(foldedMeta ?? meta);
                            stream.Write(metaBytes, 0, metaBytes.Length);
                        }
                    }
                    File.Move(staging, outPath);
                    ownsStaging = ownsMeta = false;
                }
                finally
                {
                    if (ownsStaging && File.Exists(staging)) File.Delete(staging);
                    if (ownsMeta && File.Exists(outPath + ".meta")) File.Delete(outPath + ".meta");
                }
                progress?.Stage("Importing PNG", false);
                // A rejection after the import (validation, the DXT1 probe, a cancel) must delete the fresh asset: an orphan with no mapping makes
                // the next attempt take the exists/new-revision path.
                try
                {
                    AssetDatabase.ImportAsset(outPath, ImportAssetOptions.ForceSynchronousImport);
                    var importer = (TextureImporter)AssetImporter.GetAtPath(outPath);
                    // Folded: the Standalone block equals what the settings round below would have written, everything else equals the source's.
                    // Otherwise two imports.
                    bool folded = foldedMeta != null && importer.userData == userData &&
                        TextureSafety.SettingsFingerprint(importer, withoutStandalone: true) == TextureSafety.SettingsFingerprint(sourceImporter, withoutStandalone: true) &&
                        ChannelFormats.Matches(sourceImporter, importer, plannedFormat.Value);
                    if (!folded && (meta == null || importer.userData != userData ||
                        TextureSafety.SettingsFingerprint(importer) != TextureSafety.SettingsFingerprint(sourceImporter)))
                    {
                        // Copied metadata unavailable or not applied: copy settings through the API and reimport.
                        ImporterFallbacks++;
                        TextureSafety.CopyImporter(sourceImporter, importer);
                        importer.userData = userData;
                        importer.SaveAndReimport();
                    }
                    TextureSafety.DropReadable(importer);
                    // Decided on the written output: clearing unused pixels can leave its alpha fully opaque.
                    standaloneFormat = folded ? plannedFormat : ChannelFormat(importer, expected.All(p => p.a == 255));
                    if (standaloneFormat != null && !folded)
                    {
                        progress?.Stage("Importing with " + standaloneFormat.Value + " format", false);
                        importer.SetPlatformTextureSettings(ChannelFormats.Standalone(importer, standaloneFormat.Value));
                        importer.SaveAndReimport();
                    }
                    progress?.Stage("Validating imported PNG", false);
                    var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(outPath);
                    GeneratedTargetValidator.ValidatePair(source, imported, repair || estimate, (int)(standaloneFormat ?? 0));
                    // DXT1 with alpha read relies on the encoder never using its transparent index on opaque input; the GPU's decode confirms it
                    // where the active platform imports the DXT1.
                    if (standaloneFormat == TextureImporterFormat.DXT1 && (channels & TextureChannels.A) != 0 && imported.format == TextureFormat.DXT1 &&
                        !TextureCropper.OpaqueOnGpu(imported))
                        throw new InvalidOperationException("The DXT1 replacement decodes a texel with alpha below 1.");
                    return (outPath, imported);
                }
                catch (Exception e) when (e is InvalidOperationException || e is OperationCanceledException)
                {
                    AssetDatabase.DeleteAsset(outPath);
                    throw;
                }
            }

            // The copy an earlier recipe made, when it holds the same picture with the same settings. It stays, and all made from it: crops, compact
            // copies, measured sizes.
            string kept = null;
            (string Path, Texture2D Replacement)? Kept(byte[] png, Color32[] expected)
            {
                // ValidatePair compares every setting but these two.
                string Rest(TextureImporter importer) => JsonUtility.ToJson(importer.GetPlatformTextureSettings("iPhone")) + "|" + importer.mipmapLimitGroupName;
                bool opaque = expected.All(p => p.a == 255);
                foreach (var earlier in made?.Invoke(FingerprintService.Hash(png)) ?? new GeneratedTextureMapping[0])
                {
                    string path = AssetDatabase.GetAssetPath(earlier.replacement);
                    var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                    if (Rest(sourceImporter) != Rest(importer)) continue;
                    // As decided when the copy was made: a copy without a format of its own was asked, not the source.
                    var format = ChannelFormat(earlier.standaloneFormat == 0 ? importer : sourceImporter, opaque);
                    try { GeneratedTargetValidator.ValidatePair(source, earlier.replacement, repair || estimate, (int)(format ?? 0)); }
                    catch (InvalidOperationException) { continue; }
                    if (format == TextureImporterFormat.DXT1 && (channels & TextureChannels.A) != 0 && earlier.replacement.format == TextureFormat.DXT1 &&
                        !TextureCropper.OpaqueOnGpu(earlier.replacement)) continue;
                    if (FingerprintService.RecipeRefreshed(group) != recipe || FingerprintService.SourceHash(group) != FingerprintService.Hash(bytes))
                        throw new InvalidOperationException("Inputs changed during generation; retry.");
                    standaloneFormat = format;
                    return (kept = path, earlier.replacement);
                }
                return null;
            }

            foreach (var candidate in candidates)
            {
                progress?.Stage("Filling unused pixels");
                checkCancelled?.Invoke();
                // One buffer for every candidate: the loop rewrites every texel, and a Clone per candidate costs up to 3 x 64 MB at the pixel cap.
                for (int i = 0; i < attempt.Length; i++)
                {
                    if ((i & 0xffff) == 0) checkCancelled?.Invoke();
                    attempt[i] = mask[i] ? pixels[i] : candidate;
                }
                progress?.Stage("Fixing edges");
                EdgeValueExtender.Extend(pixels, attempt, mask, info.Width, info.Height, radiusX, radiusY, repeatX, repeatY, checkCancelled, extenderScratch);
                // Unchanged pixels are still worth writing for a smaller format, which only the estimate can show.
                if (!(formatOnly && estimate) && attempt.SequenceEqual(pixels)) { unchanged = true; continue; }
                checkCancelled?.Invoke();
                progress?.Stage("Encoding PNG");
                var encoded = PngPixels.Encode(attempt, info);
                checkCancelled?.Invoke();
                bool pngSmaller = TextureFileSizePolicy.IsSmaller(bytes.LongLength, encoded.LongLength);
                void RejectByPngSize(string reason = null)
                {
                    // Units never mix: the closest PNG-rule rejection is chosen only among PNG-rule rejections.
                    if (notSmallerPng == null || encoded.LongLength < notSmallerPng.CandidateBytes)
                        notSmallerPng = new NoFileSizeReductionException(bytes.LongLength, encoded.LongLength, false, reason);
                }
                // Without an estimate, compare complete encoded files (including preserved profiles) before writing anything.
                if (!estimate && !pngSmaller) { RejectByPngSize(); continue; }

                var written = Kept(encoded, attempt) ?? Materialize(encoded, attempt);
                if (estimate)
                {
                    progress?.Stage("Estimating compressed size", false);
                    if (BundleSizeEstimator.TryMeasure(written.Path, out long candidateCompressed))
                    {
                        if (!TextureFileSizePolicy.IsSmaller(compressedSource, candidateCompressed))
                        {
                            // A fresh asset of this run: a rejected texture leaves nothing behind.
                            if (written.Path != kept) AssetDatabase.DeleteAsset(written.Path);
                            if (notSmallerCompressed == null || candidateCompressed < notSmallerCompressed.CandidateBytes)
                                notSmallerCompressed = new NoFileSizeReductionException(compressedSource, candidateCompressed, true,
                                    WithBandNote(compressedSource, candidateCompressed, radiusX, radiusY));
                            continue;
                        }
                        compressedReplacement = candidateCompressed;
                    }
                    else
                    {
                        // The estimate failed mid-run: this and later candidates fall back to PNG file size.
                        estimate = false;
                        compressedSource = 0;
                        if (flattened || !pngSmaller)
                        {
                            if (written.Path != kept) AssetDatabase.DeleteAsset(written.Path);
                            // A flattened source has no comparable PNG file size: quoting its whole-file bytes as PNG bytes would misreport the
                            // decision.
                            RejectByPngSize(flattened
                                ? "The compressed-size estimate failed mid-run and the flattened source has no comparable PNG file size, so the candidate was discarded. Original retained."
                                : null);
                            continue;
                        }
                    }
                }
                background = candidate; output = attempt; path = written.Path; replacement = written.Replacement;
                break;
            }
            if (output == null)
            {
                // A changed candidate rejected by the size gate is the useful result, even if a later fallback matched the source exactly. Prefer a
                // compressed-rule rejection; never compare the two rules' units.
                throw SelectNoOutputException(notSmallerCompressed ?? notSmallerPng, unchanged, estimate);
            }
            return new GeneratedTextureMapping
            {
                source = source, replacement = replacement, sourceId = FingerprintService.Id(source),
                recipeHash = recipe, outputHash = FingerprintService.FileHash(path),
                outputImporterHash = FingerprintService.ImporterHash(replacement), width = info.Width, height = info.Height,
                padding = padding, preservedPixels = preserved, background = background, repairedPadding = repair, hasReportMetadata = true, extensionRadiusX = radiusX, extensionRadiusY = radiusY,
                compressedSourceBytes = estimate ? compressedSource : 0, compressedReplacementBytes = estimate ? compressedReplacement : 0,
                estimateAttempted = BundleSizeEstimator.CanEstimate,
                standaloneFormat = (int)(standaloneFormat ?? 0),
                // Only the active target has actually been imported. Does not certify visual equivalence.
                standaloneValidated = GeneratedTargetValidator.IsStandalone,
                androidValidated = EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android
            };
        }
    }
}
