using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Collects build notes and writes one easy-to-share report per avatar name.
    internal sealed class OptimizationLog
    {
        private const int MaxNamePartLength = 48;
        // Prefixes this log parses (Add, the report): writers must use these constants.
        internal const string SkippedPrefix = "Skipped; original texture retained for all its assignments.";
        internal const string DuplicateKeptPrefix = "Duplicate kept:";
        internal const string NotPutOn = "The cleaned textures could not be put on the avatar";

        private readonly List<string> stops = new List<string>();
        private readonly List<Note> notes = new List<Note>();
        private readonly List<UnknownShader> unknownShaders = new List<UnknownShader>();
        private readonly HashSet<string> seenNotes = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<TextureSnapshot> textureResults = new List<TextureSnapshot>();
        private readonly Dictionary<Texture, string> duplicateRejections = new Dictionary<Texture, string>();
        private readonly Dictionary<Texture, List<string>> textureIssues = new Dictionary<Texture, List<string>>();
        private bool emitted;
        private bool captured;
        private readonly bool isPlayMode;
        private string substitutionFailure;
        private int scannedGroups;
        private int eligibleGroups;
        private string reportPath;
        // In report order. Bytes: saved; Detail: what saved them; Unmeasured: items whose size could not be estimated.
        private readonly List<(string Category, long Bytes, string Detail, int Unmeasured)> savings = new List<(string, long, string, int)>();

        internal OptimizationLog(bool isPlayMode = false) { this.isPlayMode = isPlayMode; }
        internal void Add(UnityEngine.Object related, string message)
        {
            if (related is Texture texture && !string.IsNullOrEmpty(message))
            {
                if (message.StartsWith(DuplicateKeptPrefix, StringComparison.Ordinal))
                    duplicateRejections[texture] = ReasonText(message);
                else textureIssues.At(texture).Add(ReasonText(message));
            }
            if (message != null && ReportSections.Plain(message).StartsWith(NotPutOn, StringComparison.Ordinal))
                substitutionFailure = ReasonText(ReportSections.Plain(message));

            var detailLines = (message ?? "").Replace("\r", "").Split('\n')
                .Select(line => Compact(line.Replace(SkippedPrefix, "")))
                .Where(line => line.Length > 0).ToArray();
            if (detailLines.Length == 0) return;

            if (ReportStops.Is(detailLines[0]))
            {
                string stop = "- " + ReportSections.Plain(string.Join("\n  ", detailLines));
                if (seenNotes.Add(stop)) stops.Add(stop);
                return;
            }

            if (seenNotes.Add((related ? related.GetInstanceID() + ": " : "") + string.Join("\n", detailLines)))
                notes.Add(new Note { Texture = related as Texture, Name = related is Texture ? Compact(related.name) : null, Lines = detailLines });
        }
        // Call while the temporary selected manifest is alive: Emit runs after it is destroyed.
        internal void Capture(ScanResult scan, TextureOptimizationManifest selected,
            GenerationSummary summary = null, SubstitutionState state = null, bool optimizeTextures = true)
        {
            if (captured) return;
            captured = true;
            scannedGroups = scan?.Groups?.Count ?? 0;
            eligibleGroups = scan?.Groups?.Count(group => group != null && group.Warning == null && group.ActiveUses.Any()) ?? 0;
            textureResults.Clear();
            if (scan == null) return;
            long textureBytes = 0;
            int replaced = 0, merged = 0, textureUnmeasured = 0;

            var resultBySource = (summary?.TextureResults ?? new List<TextureGenerationResult>())
                .Where(result => result != null && result.Source)
                .GroupBy(result => result.Source)
                .ToDictionary(group => group.Key, group => group.Last());
            var mappingBySource = new Dictionary<Texture, GeneratedTextureMapping>();
            if (selected?.mappings != null)
            {
                foreach (var mapping in selected.mappings)
                {
                    if (mapping == null || !mapping.source || !mapping.replacement) continue;
                    mappingBySource[mapping.source] = mapping;
                }
            }

            // Apart from the other reasons because the user can act on it, so nothing else may keep the texture.
            unknownShaders.AddRange(scan.Groups.Where(group => group?.Source && !scan.Kept.Contains(group.Source) &&
                    group.ActiveUses.All(use => use.Warning == null || use.Warning == ShaderAdapterRegistry.UnknownShader)).SelectMany(group => group.ActiveUses.Select(use => (Use: use, group.Source)))
                .Where(use => use.Use.Material && use.Use.Material.shader && use.Use.Warning == ShaderAdapterRegistry.UnknownShader &&
                    use.Use.Material.shader.name != "Hidden/InternalErrorShader") // A missing shader has its own line (CostHints).
                .GroupBy(use => use.Use.Material.shader.name).Select(shader => new UnknownShader
                {
                    Name = Compact(shader.Key),
                    Materials = shader.Select(use => Compact(use.Use.Material.name)).Distinct().ToList(),
                    Textures = shader.Select(use => use.Source).Distinct().Count(),
                    Bytes = shader.Select(use => use.Source).Distinct().Sum(CostHints.Bytes)
                }).OrderByDescending(shader => shader.Bytes));

            foreach (var group in scan.Groups.Where(group => group != null)
                         .OrderBy(group => AssetDatabase.GetAssetPath(group.Source), StringComparer.Ordinal))
            {
                resultBySource.TryGetValue(group.Source, out var result);
                mappingBySource.TryGetValue(group.Source, out var mapping);
                bool made = result != null && (result.Outcome == TextureResultKind.Generated || result.Outcome == TextureResultKind.Reused);
                var row = AddRow(group.Source, result != null ? ReasonText(result.Reason) : FallbackReason(group, mapping, optimizeTextures));
                row.Unused = result != null ? result.Outcome == TextureResultKind.NotSampled : mapping == null && !group.ActiveUses.Any();
                if (result != null && result.PreparationMilliseconds >= 0)
                    row.Time = (!result.CacheLookup ? "Made in " : result.CacheValidation ? "Checked in the cache in " : "Found in the cache in ") + Number(result.PreparationMilliseconds) + " ms.";
                if (mapping != null) ApplyMapping(row, mapping);
                // Kept readable source uploaded as its byte-identical Read/Write-off copy.
                row.ReadWriteOff = state != null && group.Source && state.ReadableDropped.Contains(group.Source);

                row.Replaced = mapping != null && made;
                if (row.Replaced)
                {
                    string issue = substitutionFailure ?? (textureIssues.TryGetValue(group.Source, out var issues) ? issues.FirstOrDefault(value => value.Length > 0) : null);
                    if (!string.IsNullOrEmpty(issue)) { row.Replaced = false; row.Reason = issue; }
                }
                if (state != null && state.Cancelled &&
                    (made || (result == null || result.Outcome == TextureResultKind.NotProcessed) && group.Warning == null && group.ActiveUses.Any()))
                {
                    row.Replaced = false;
                    row.Reason = "Cleaning textures was cancelled, so no cleaned copy was applied.";
                }
                if (row.Replaced)
                {
                    replaced++;
                    if (mapping.compressedSourceBytes > 0 && mapping.compressedReplacementBytes > 0)
                        textureBytes += mapping.compressedSourceBytes - mapping.compressedReplacementBytes;
                    else textureUnmeasured++;
                }
            }

            foreach (var duplicate in scan.Duplicates.OrderBy(pair => AssetDatabase.GetAssetPath(pair.Key), StringComparer.Ordinal))
            {
                string targetPath = duplicate.Value ? AssetDatabase.GetAssetPath(duplicate.Value) : "";
                bool retained = duplicateRejections.TryGetValue(duplicate.Key, out var rejection) ||
                    state == null || !state.MergedDuplicates.Contains(duplicate.Key);
                AddRow(duplicate.Key, rejection ?? (retained
                    ? substitutionFailure ?? "The same picture as another texture, but the two were not merged."
                    : "The same picture as " + (string.IsNullOrEmpty(targetPath) ? Compact(duplicate.Value ? duplicate.Value.name : "(missing texture)") : Compact(targetPath)) +
                      ", which is used in its place.")).Replaced = !retained;
                if (!retained)
                {
                    // The dropped copy equals the kept texture in pixels and import settings, so it would have shipped at the same size (usually
                    // already measured this session).
                    merged++;
                    if (BundleSizeEstimator.TryMeasure(targetPath, out long duplicateBytes)) textureBytes += duplicateBytes;
                    else textureUnmeasured++;
                }
            }
            textureResults.Sort((a, b) => string.CompareOrdinal(a.SourcePath, b.SourcePath));
            if (replaced + merged > 0)
                savings.Add(("Textures", textureBytes, Count(replaced, "replaced") + Count(merged, "duplicate merged", "duplicates merged"), textureUnmeasured));
        }

        private TextureSnapshot AddRow(Texture source, string reason)
        {
            var row = new TextureSnapshot
            {
                Source = source, SourceName = source ? Compact(source.name) : "(missing texture)", SourcePath = source ? Compact(AssetDatabase.GetAssetPath(source)) : "",
                Bytes = source ? CostHints.Bytes(source) : 0, Reason = reason
            };
            textureResults.Add(row);
            return row;
        }

        internal string Format(GameObject root, SubstitutionState state)
        {
            var output = new StringBuilder();
            output.AppendLine("Arclight Optimizer report");
            output.Append("Avatar: ").AppendLine(Compact(root ? root.name : "(unavailable)"));
            output.Append(ReportStops.SceneLines());
            output.Append("Created: ").AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            output.Append("Arclight ").Append(PackageVersion()).Append(", built for ").Append(EditorUserBuildSettings.activeBuildTarget.ToString())
                .AppendLine(isPlayMode ? " in Play Mode" : "");
            output.AppendLine();
            if (stops.Count > 0)
            {
                output.AppendLine(ReportStops.Heading);
                foreach (string stop in stops) output.AppendLine(stop);
                output.AppendLine();
            }

            // Notes about a texture are told once, in the list of textures.
            var other = new List<Note>();
            foreach (var note in notes)
            {
                var row = note.Texture ? textureResults.Find(r => r.Source == note.Texture) : null;
                string text = string.Join(" | ", note.Lines);
                if (row == null) other.Add(note);
                else if ((row.Reason ?? "").IndexOf(text, StringComparison.Ordinal) < 0) row.Reason = ((row.Reason ?? "") + " " + text).Trim();
            }
            var bySection = other.ToLookup(note => ReportSections.Of(note.Lines[0]));
            AppendBuildSavings(output, bySection.Contains(ReportSections.Done));
            AppendSection(output, ReportSections.Hints, unknownShaders.Select(Hint).Concat(bySection[ReportSections.Hints].Select(Text)));
            AppendSection(output, ReportSections.Reasons, bySection[ReportSections.Reasons].Select(Text));
            AppendSection(output, ReportSections.Done, bySection[ReportSections.Done].Select(Text));
            AppendTextures(output);

            var summary = state?.Summary;
            AppendSection(output, ReportSections.BugReport, new[]
            {
                "Texture cleaning: " + Number(summary?.Generated ?? 0) + " generated, " + Number(summary?.Reused ?? 0) + " reused, " + Number(summary?.Unchanged ?? 0) + " unchanged, " +
                    Number(summary?.NotSmaller ?? 0) + " not smaller, " + Number(summary?.Skipped ?? 0) + " skipped; " + Number(state?.AppliedTextures ?? 0) + " applied, " +
                    Number(state?.MergedDuplicates.Count ?? 0) + " duplicates merged" +
                    (captured ? "; " + Plural(scannedGroups, "texture") + " scanned, " + Number(eligibleGroups) + " could be cleaned" : "") + "."
            }.Concat(bySection[ReportSections.BugReport].Select(Text)));
            return output.ToString().TrimEnd() + Environment.NewLine;
        }

        private static string Text(Note note) => (note.Name != null ? note.Name + ": " : "") + ReportSections.Plain(string.Join("\n  ", note.Lines));

        private static string Hint(UnknownShader shader) => "Arclight does not know the shader " + shader.Name + " (" + Plural(shader.Materials.Count, "material") + ": " +
            FirstNames(shader.Materials, 3) + "), so it could not clean " + Plural(shader.Textures, "texture") +
            " (" + Size(shader.Bytes) + " of texture memory). Unsupported Shaders may allow it. Check how the avatar looks afterwards.";

        private static void AppendSection(StringBuilder output, string heading, IEnumerable<string> lines)
        {
            var all = lines.ToList();
            if (all.Count == 0) return;
            output.AppendLine(heading);
            foreach (string line in all) output.Append("- ").AppendLine(line);
            output.AppendLine();
        }

        // The NDMF report is written before the SDK-stage late hook (VRChat SDK callbacks), which adds what it changed or why it stopped, apart from
        // the totals measured earlier. Neutral heading: the late stage runs with or without a third-party optimizer.
        internal static void AppendLate(GameObject root, IList<string> lines, string folder = AvatarTextureOptimizer.OutputFolder)
        {
            if (!root || lines.Count == 0 || Analyzer.AvatarAnalyzer.Building) return;
            try
            {
                string path = folder.TrimEnd('/') + "/" + ReportFileName(root.name, EditorApplication.isPlayingOrWillChangePlaymode, folder);
                if (!File.Exists(path)) return;
                RejectReparsePoint(path);
                string text = File.ReadAllText(path);
                text = ReportStops.Insert(text, lines.Where(line => ReportStops.Is(line) && !text.Contains("- " + ReportSections.Plain(line)))); // The build itself may have said it.
                foreach (var part in lines.Where(line => !ReportStops.Is(line)).GroupBy(ReportSections.Of))
                    text = ReportSections.Insert(text, part.Key == ReportSections.Done ? ReportSections.Late : part.Key, part.Select(ReportSections.Plain));
                File.WriteAllText(path, text, new UTF8Encoding(false));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            }
            catch (Exception e) { Debug.LogWarning("Arclight Optimizer: could not add the late-stage results to the report: " + e.Message); }
        }

        internal void Emit(GameObject root, SubstitutionState state,
            string folder = AvatarTextureOptimizer.OutputFolder)
        {
            if (emitted) return;
            emitted = true;
            // The hidden copies of Check and Proof share the avatar's name: their report would replace the last real build's.
            if (Analyzer.AvatarAnalyzer.Building) return;

            string reportPath = "";
            try
            {
                AutomaticTextureOptimizer.EnsureFolder(folder);
                reportPath = folder.TrimEnd('/') + "/" + ReportFileName(root ? root.name : "(unavailable)", isPlayMode, folder);
                RejectReparsePoint(reportPath);
                RejectReparsePoint(reportPath + ".meta");
                File.WriteAllText(reportPath, Format(root, state), new UTF8Encoding(false));
                AssetDatabase.ImportAsset(reportPath, ImportAssetOptions.ForceSynchronousImport);
                this.reportPath = reportPath;
            }
            catch (Exception e)
            {
                string target = string.IsNullOrEmpty(reportPath) ? Compact(folder) : reportPath;
                Debug.LogWarning("Arclight Optimizer: Could not write report to '" + target + "': " + Compact(e.Message), root);
            }
        }

        internal bool MeshesCutLater; // A later optimizer would remove much of the same mesh data itself.

        // After the report is first written, later passes rewrite it in place.
        internal void AddSavings(string category, long bytes, string detail, int unmeasured = 0)
        {
            if (!string.IsNullOrEmpty(detail)) savings.Add((category, bytes, detail, unmeasured));
        }

        internal void Refresh(GameObject root, SubstitutionState state)
        {
            if (reportPath == null) return;
            try
            {
                File.WriteAllText(reportPath, Format(root, state), new UTF8Encoding(false));
                AssetDatabase.ImportAsset(reportPath, ImportAssetOptions.ForceSynchronousImport);
            }
            catch (Exception e) { Debug.LogWarning("Arclight Optimizer: Could not update report '" + reportPath + "': " + Compact(e.Message), root); }
        }

        private void AppendBuildSavings(StringBuilder output, bool more)
        {
            output.Append("Saved this build: ");
            // Two figures that do not add up: compressed download estimates (textures, icons, audio) and mesh data before compression. Counts only:
            // animator cleanup, and meshes another optimizer cuts down later.
            bool Mesh((string Category, long, string, int) entry) => entry.Category == "Meshes";
            bool Counts((string Category, long, string, int) entry) => entry.Category == AnimatorCategory || MeshesCutLater && Mesh(entry);
            long download = savings.Where(s => !Mesh(s)).Sum(s => s.Bytes), mesh = savings.Where(s => Mesh(s) && !Counts(s)).Sum(s => s.Bytes);
            output.AppendLine(download > 0 ? "about " + Size(download) + " of download." : mesh > 0 ? Size(mesh) + " of mesh data, before compression." :
                "nothing that can be measured in bytes" + (more ? ", but see what was done below." : "."));
            foreach (var entry in savings.OrderBy(s => Counts(s) ? 2 : Mesh(s) ? 1 : 0).ThenByDescending(s => s.Bytes))
            {
                output.Append("  ").Append(entry.Category).Append(": ");
                if (Counts(entry))
                {
                    output.AppendLine(entry.Detail.TrimEnd(',', ' ') + (Mesh(entry) ? ". The other optimizer on this avatar also removes unused mesh data, so what this saves can't be told." : ""));
                    continue;
                }
                output.Append(Size(entry.Bytes)).Append(Mesh(entry) ? " before compression (" : " (").Append(entry.Detail.TrimEnd(',', ' ')).Append(')');
                if (entry.Unmeasured > 0) output.Append("; ").Append(Plural(entry.Unmeasured, "item")).Append(" could not be estimated");
                output.AppendLine();
            }
            if (!savings.All(Counts)) output.AppendLine("  These are estimates. What cropping, repacking, clearing and trimming saved is not counted.");
            output.AppendLine();
        }

        internal static string Count(int count, string what) => count > 0 ? Number(count) + " " + what + ", " : "";
        // Count(3, "layer folded", "layers folded") gives "3 layers folded, ".
        internal static string Count(int count, string one, string many) => count > 0 ? Plural(count, one, many) + ", " : "";
        // "1 texture" / "3 textures"; pass the plural when adding "s" is wrong ("mesh", "meshes").
        internal static string Plural(long count, string one, string many = null) => Number(count) + " " + (count == 1 ? one : many ?? one + "s");
        internal static string FirstNames(IReadOnlyCollection<string> names, int shown) =>
            string.Join(", ", names.Take(shown)) + (names.Count > shown ? ", ..." : "");

        // Animator structure (layers, parameters, drivers, menu icons): counts with no byte figure.
        internal const string AnimatorCategory = "Animator";

        internal static string ReportFileName(string name, bool playMode, string folder)
        {
            string sanitized = Regex.Replace(name ?? "", @"[^A-Za-z0-9_-]+", "_").Trim('_', '-');
            if (sanitized.Length == 0) sanitized = "Avatar";
            if (sanitized.Length > MaxNamePartLength) sanitized = sanitized.Substring(0, MaxNamePartLength);

            byte[] digest;
            using (var sha = SHA256.Create()) digest = sha.ComputeHash(Encoding.UTF8.GetBytes(name ?? ""));
            string hash = BitConverter.ToString(digest).Replace("-", "").Substring(0, 16).ToLowerInvariant();
            const string prefix = "ArclightTextureOptimizer_";
            string suffix = (playMode ? "_Play" : "") + "_" + hash + ".txt";
            // Keep the full-name hash and leave space for Unity's .meta under Windows MAX_PATH.
            int nameBudget = 259 - Path.GetFullPath(Path.Combine(folder, prefix + suffix + ".meta")).Length;
            if (nameBudget < 0) throw new IOException("Report folder path is too long even without an avatar name.");
            if (sanitized.Length > nameBudget) sanitized = sanitized.Substring(0, nameBudget);
            return prefix + sanitized + suffix;
        }

        // Every texture once: what was replaced, then what stayed by reason (most texture memory first), then what the avatar does not use.
        private void AppendTextures(StringBuilder output)
        {
            output.AppendLine(ReportSections.Textures);
            if (!captured || textureResults.Count == 0)
            {
                output.Append("  ").AppendLine(captured ? "None found." : "Not looked at in this build.").AppendLine();
                return;
            }
            var replaced = textureResults.Where(row => row.Replaced).ToList();
            var unused = textureResults.Where(row => row.Unused).ToList();
            var kept = textureResults.Except(replaced).Except(unused).GroupBy(row => TextureReasons.Group(row.Reason))
                .Select(group => (Rows: group.OrderByDescending(row => row.Bytes).ToList(), Bytes: group.Sum(row => row.Bytes))).OrderByDescending(group => group.Bytes).ToList();
            output.Append("  ").Append(Plural(textureResults.Count, "texture")).Append(": ").Append(Number(replaced.Count)).Append(" replaced or merged, ")
                .Append(Number(kept.Sum(group => group.Rows.Count))).Append(" not cleaned").AppendLine(unused.Count > 0 ? ", " + Number(unused.Count) + " that the shaders never show." : ".");
            if (replaced.Count > 0)
            {
                output.AppendLine().AppendLine("  Replaced or merged");
                foreach (var row in replaced) AppendTexture(output, row, null);
            }
            foreach (var (rows, bytes) in kept)
            {
                string shown = rows.Select(row => TextureReasons.Plain(row.Reason)).Distinct().Count() == 1 ? TextureReasons.Plain(rows[0].Reason) : TextureReasons.Group(rows[0].Reason);
                output.AppendLine().Append("  Not cleaned, ").Append(Size(bytes)).Append(" of texture memory: ").AppendLine(shown);
                foreach (var row in rows) AppendTexture(output, row, shown);
            }
            if (unused.Count > 0)
            {
                output.AppendLine().AppendLine("  Never shown by the shaders");
                foreach (var row in unused) AppendTexture(output, row, null);
            }
            output.AppendLine();
        }

        private static void AppendTexture(StringBuilder output, TextureSnapshot row, string heading)
        {
            output.Append("  - ").Append(row.SourceName);
            if (!string.IsNullOrEmpty(row.SourcePath)) output.Append(" (").Append(row.SourcePath).Append(")");
            if (row.CompressedSourceBytes > 0 && row.Replaced)
                output.Append(": about ").Append(Size(row.CompressedSourceBytes)).Append(" -> ").Append(Size(row.CompressedReplacementBytes)).Append(" of download");
            else if (!string.IsNullOrEmpty(heading)) output.Append(": ").Append(Size(row.Bytes));
            output.AppendLine();
            string details = TextureReasons.Details(row.Reason, heading);
            if (details != null) output.Append("      ").AppendLine(details);
            if (row.ReadWriteOff) output.AppendLine("      Read/Write is turned off in the build, which saves memory.");
            if (!row.Replaced) return;
            if (!string.IsNullOrEmpty(row.ReplacementPath)) output.Append("      Replacement: ").AppendLine(row.ReplacementPath);
            if (!string.IsNullOrEmpty(row.PaddingMode)) output.Append("      ").Append(row.PaddingMode).Append(" Fill colour: ").AppendLine(row.FillColour);
            if (row.Time != null) output.Append("      ").AppendLine(row.Time);
        }

        private static string FallbackReason(TextureGroup group, GeneratedTextureMapping mapping, bool optimizeTextures)
        {
            if (mapping != null) return "A replacement mapping was selected.";
            if (!group.ActiveUses.Any()) return ReasonText(group.Warning ?? "No active sampled uses were found.");
            if (group.Warning != null) return ReasonText(group.Warning);
            return optimizeTextures
                ? "Arclight stopped before it finished this texture; see \"" + ReportStops.Heading + "\" at the top."
                : "Texture optimization was disabled for this run; the original was retained.";
        }

        private static string ReasonText(string reason)
        {
            return string.Join(" | ", (reason ?? "").Replace("\r", "").Split('\n')
                .Select(line => Compact(line.Replace(SkippedPrefix, "")))
                .Where(line => line.Length > 0));
        }

        private static void ApplyMapping(TextureSnapshot row, GeneratedTextureMapping mapping)
        {
            row.ReplacementPath = Compact(AssetDatabase.GetAssetPath(mapping.replacement));
            row.CompressedSourceBytes = mapping.compressedSourceBytes;
            row.CompressedReplacementBytes = mapping.compressedReplacementBytes;
            if (!mapping.hasReportMetadata) return;
            var colour = mapping.background;
            row.FillColour = FormattableString.Invariant($"RGBA({colour.r}, {colour.g}, {colour.b}, {colour.a})");
            row.PaddingMode = (mapping.repairedPadding ? "Edges rebuilt" : "Unused areas cleared and edges extended") + FormattableString.Invariant($" by {mapping.extensionRadiusX} x {mapping.extensionRadiusY} pixels.") +
                (mapping.standaloneFormat == 0 ? "" : " Stored as " + (UnityEditor.TextureImporterFormat)mapping.standaloneFormat +
                    " on PC, " + (mapping.standaloneFormat == (int)TextureImporterFormat.DXT1 && AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(mapping.source)) is TextureImporter source &&
                        ChannelFormats.Current(source) == TextureImporterFormat.BC7
                        ? "in half the space (Narrow Opaque Textures). Very smooth gradients can show bands." : "which leaves out only channels its shaders never read."));
        }

        internal static string PackageVersion()
        {
            try { return PackageInfo.FindForAssembly(typeof(OptimizationLog).Assembly)?.version ?? "unavailable"; }
            catch { return "unavailable"; }
        }
        private static void RejectReparsePoint(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("report path is a filesystem link");
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException("report path is a directory");
        }

        private static string Size(long bytes)
        {
            double magnitude = Math.Abs((double)bytes);
            if (magnitude >= 1048576) return (bytes / 1048576.0).ToString("0.##", CultureInfo.InvariantCulture) + " MiB";
            if (magnitude >= 1024) return (bytes / 1024.0).ToString("0.##", CultureInfo.InvariantCulture) + " KiB";
            return Number(bytes) + " bytes";
        }
        private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
        private static string Compact(string value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();

        private sealed class Note
        {
            public Texture Texture;
            public string Name; // The texture's: it can be gone by the time the report is written.
            public string[] Lines;
        }

        private sealed class UnknownShader
        {
            public string Name;
            public List<string> Materials;
            public int Textures;
            public long Bytes;
        }

        private sealed class TextureSnapshot
        {
            public Texture Source;
            public string SourceName, SourcePath, Reason, FillColour, PaddingMode, ReplacementPath, Time;
            public bool Replaced, Unused, ReadWriteOff;
            public long Bytes; // Texture memory of the original.
            public long CompressedSourceBytes, CompressedReplacementBytes; // Estimated compressed bundle bytes; 0 = not estimated.
        }
    }
}