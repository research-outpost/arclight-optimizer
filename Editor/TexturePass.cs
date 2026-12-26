using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Shared by the opt-in texture passes.
    internal static class TexturePass
    {
        internal sealed class Copied { public int Textures, Materials, Unmeasured; public long Bytes, PixelsBefore, PixelsAfter; public readonly Dictionary<string, List<string>> Kept = new Dictionary<string, List<string>>(); }

        // A texture that a copy may replace everywhere, with every use the scan found. Group: null when what its lookups reach is not known.
        internal sealed class Candidate
        {
            public Texture2D Texture; public List<TextureUsageRecord> Uses; public TextureGroup Group; public UvCoverageCache Coverage; public Edit Edit;
            public string Why; // Why it stays as it is.
            internal Texture2D Keep(string why) { Why = why; return null; }
        }

        internal const string Unsuited = "this option does not work on normal maps or on textures of this size or format";

        // Gives each texture a copy that takes less. copy: that copy, or null to leave the texture. unchanged: said after a failure or cancel, which
        // leaves every texture as it was. option: null for a pass the user does not switch on, which is not measured and says nothing when it changed
        // nothing. normalMaps: see Rewritable.
        internal static Pass Copies(BuildContext ctx, Action<Object, Object> register, string name, string title, string unchanged, float progressAt, string option, string saving,
            Func<Settings, bool> on, Func<Candidate, Texture2D> copy, Func<Copied, string> told, bool normalMaps = false) => new Direct(name, e =>
        {
            var done = new Copied();
            if (!Run(ctx, e, title, unchanged, progressAt, (scan, progress) => Replace(e, scan, register, copy, done, progress, option != null, normalMaps))) return true;
            if (done.Textures == 0) { if (option != null) e.Nothing(option, PassReport.Kept(done.Kept)); return false; }
            if (option != null) e.Saved(saving, done.Bytes, OptimizationLog.Plural(done.Textures, "texture"), done.Unmeasured);
            e.Say(told(done));
            return true;
        }, on: on);

        private static void Replace(Edit edit, ScanResult scan, Action<Object, Object> register, Func<Candidate, Texture2D> copyOf, Copied done, OptimizationProgress progress, bool measure, bool normalMaps)
        {
            var root = edit.Avatar.Root;
            var icons = MenuIconMerger.Textures(root);
            if (!GeneratedTargetValidator.IsStandalone || !edit.Avatar.Complete || icons == null) return; // Menu unreadable: an icon could be among the textures.
            var groups = scan.Groups.Where(g => g.Source).ToDictionary(g => g.Source);
            var uses = scan.Groups.SelectMany(g => g.Uses).ToLookup(u => u.Texture);
            var coverage = new UvCoverageCache();
            var copies = new Dictionary<Texture2D, Texture2D>();
            var textures = TextureSizeCapPass.Rewritable(root, edit.Avatar, out var audited, normalMaps);
            foreach (var texture in textures)
            {
                progress.CheckCancelled();
                if (icons.Contains(texture)) { done.Kept.At(TextureSizeCapPass.Needed).Add(texture.name); continue; }
                groups.TryGetValue(texture, out var group);
                var candidate = new Candidate { Texture = texture, Uses = uses[texture].ToList(), Group = group, Coverage = coverage, Edit = edit };
                var copy = copyOf(candidate);
                if (!copy) { done.Kept.At(candidate.Why).Add(texture.name); continue; }
                copies[texture] = copy;
                register(texture, copy);
                done.Textures++;
                done.PixelsBefore += (long)texture.width * texture.height;
                done.PixelsAfter += (long)copy.width * copy.height;
                if (!measure) continue;
                if (BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(texture), out long before) && BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(copy), out long after)) done.Bytes += before - after;
                else done.Unmeasured++;
            }
            if (copies.Count > 0) Journal.Whole(journal => done.Materials = TextureSizeCapPass.Repoint(root, audited, copies, register, journal: journal));
            else TextureSizeCapPass.AddNeeded(root, textures, done.Kept);
        }

        // The copy write makes of the compressed data and the texels its lookups reach (null: all), or the same one from an earlier build. key: with
        // the texture itself and that reach, everything the copy is made from; its first part is the version. write also gets the name under which a
        // texture better left alone is remembered, which ends in why.
        internal static Texture2D Make(Candidate from, string folder, string marker, string suffix, string version, Func<string, string> key, Func<byte[], bool[], string, string, string, Texture2D> write, string why = "")
        {
            var source = from.Texture;
            var raw = source.GetRawTextureData();
            if (raw.Length == 0) return null;
            string reach = null;
            // Unknown lookup, or UVs past the analysis budget: every texel counts.
            try { if (TextureCompactor.ReachKnown(from.Group)) reach = UvCoverageCache.CreateKey(from.Group, source.width, source.height, 0, false, null); }
            catch (InvalidOperationException) { }
            string hash = Hash(raw, version, key(reach ?? "all"), Kept(source)), refused = version + ":" + hash + why;
            return NotUniform.Known(refused) ? null : Cached(source, folder, hash, suffix, marker + hash, (output, mark) =>
            {
                bool[] sampled = null;
                if (reach != null)
                    try { UvCoverageRasterizer.Build(from.Group, source.width, source.height, out sampled, from.Coverage, null, pad: false); }
                    catch (InvalidOperationException) { sampled = null; }
                return write(raw, sampled, refused, output, mark);
            });
        }

        // The settings every copy keeps, written into the hash that names it. Must be last in it: the rest of a name joins with "|".
        internal static string Kept(Texture2D source) => string.Join("|", source.graphicsFormat, source.mipmapCount, source.wrapModeU, source.wrapModeV, source.filterMode,
            source.anisoLevel, source.mipMapBias, source.streamingMipmaps, source.streamingMipmapsPriority) + TextureCompactor.Unusual(source);

        internal static string Hash(byte[] raw, params string[] key) => FingerprintService.Hash(raw, System.Text.Encoding.UTF8.GetBytes(string.Join("|", key)));

        // The copy in the cache folder that hash names, made when it is not there whole. The caller marks it used once it is kept.
        internal static Texture2D Cached(Texture2D source, string folder, string hash, string suffix, string mark, Func<string, string, Texture2D> make)
        {
            string output = GeneratedFiles.OutputPath(folder, GeneratedFiles.SafeName(source.name), hash, suffix);
            if (output == null) return null;
            AutomaticTextureOptimizer.EnsureFolder(folder);
            var copy = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
            // Made from these inputs, and still the file that was written: a damaged one (a power cut, a failed sync) loads all the same. Copies of
            // 1.9.1 and earlier do not name their hash: taken as they are.
            if (copy && AssetImporter.GetAtPath(output).userData is string data && (data == mark || data == mark + ":" + FingerprintService.FileHash(output))) return copy;
            // One of ours is written over, so its GUID stays: an avatar the user baked by hand can use it.
            bool foreign = File.Exists(LongPath.For(output)) && !GeneratedFiles.HasMarker<AssetImporter>(output, mark.Substring(0, mark.IndexOf(':') + 1));
            return foreign && !AssetDatabase.DeleteAsset(output) ? null : make(output, mark);
        }

        // Runs on a fresh scan, with its own progress window. False when cancelled or failed, which the report says. left: what the avatar has then.
        internal static bool Run(BuildContext ctx, Edit edit, string title, string left, float progressAt, Action<ScanResult, OptimizationProgress> run)
        {
            try
            {
                var root = edit.Avatar.Root;
                var inventory = AnimationSnapshot.Inventory(root); // Before the virtual context, as in TextureCropper.
                ScanResult scan = null;
                ControllerCommit.Around(ctx, animation => scan = TextureUsageScanner.Scan(root, animation, inventory, allowUnsupportedShaders: edit.Settings.AllowUnsupportedShaders));
                using (var progress = new OptimizationProgress())
                {
                    progress.Overall(title, progressAt);
                    run(scan, progress);
                }
                return true;
            }
            catch (OperationCanceledException) { edit.Note(ReportStops.Prefix + title + " was cancelled; " + left + "."); }
            catch (Exception e) { edit.Stopped(title, left, e); }
            return false;
        }
    }
}
