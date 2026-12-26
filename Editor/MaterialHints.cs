using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal static class MaterialHints
    {
        internal static Pass Step() => new Direct(nameof(MaterialHints), e =>
        {
            var renderers = e.Avatar.Root.GetComponentsInChildren<Renderer>(true);
            // Excluded objects' materials stay, whatever the shader.
            var cleaned = renderers.Where(r => !Exclusions.Excluded(r)).ToList();
            // Unlocked Poiyomi: Arclight reads the full, unspecialized shader, which keeps data the locked one would not need.
            var poiyomi = new PoiyomiAdapter();
            var unlocked = cleaned.SelectMany(r => r.sharedMaterials)
                .Where(m => m && poiyomi.Matches(m) && !m.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal) && PoiyomiAdapter.ReadsLocked(m.shader))
                .Select(m => m.name.Replace("(Clone)", "")).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
            if (unlocked.Count > 0)
                e.Note("You could: lock " + OptimizationLog.Plural(unlocked.Count, "Poiyomi material") + " in Poiyomi's inspector before building (" +
                    OptimizationLog.FirstNames(unlocked, 10) + "). Unlocked, Arclight reads the full Poiyomi shader, " +
                    "so it keeps textures and values the locked shader would never use. If d4rk merges these materials, it prefers them unlocked " +
                    "(it bakes its own constants), except materials with Rename Animated properties, which should stay locked.");
            string update = cleaned.SelectMany(r => e.Avatar.ShownMaterials(r)).Any(m => m && m.shader && m.shader.name.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0)
                ? LilToonUpdate(LilToonSourceGuard.Version) : null;
            if (update != null) e.Note(update);
            // VRCFury copies a texture with mipmaps but without Streaming Mipmaps (the SDK requires it) into its build folder
            // (FixMipmapStreamingService). The copy is already compressed, so Arclight keeps it; with Streaming Mipmaps on in the source's import
            // settings there is no copy and the source image is processed.
            var shown = renderers.SelectMany(r => e.Avatar.ShownMaterials(r)).Where(m => m).Distinct()
                .SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)).OfType<Texture2D>().Distinct().ToList();
            var copies = shown.Where(t => RivalState.IsToolCopy(AssetDatabase.GetAssetPath(t)) && t.streamingMipmaps)
                // Same-named textures in different folders are common: list all, don't guess.
                .SelectMany(t => AssetDatabase.FindAssets(t.name + " t:Texture2D").Select(AssetDatabase.GUIDToAssetPath)
                    .Where(p => p.StartsWith("Assets/", StringComparison.Ordinal) && System.IO.Path.GetFileNameWithoutExtension(p) == t.name &&
                        AssetImporter.GetAtPath(p) is TextureImporter importer && importer.mipmapEnabled && !importer.streamingMipmaps))
                .Where(p => p != null).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
            if (copies.Count > 0)
                e.Note("You could: turn on Streaming Mipmaps in the import settings of " + OptimizationLog.Plural(copies.Count, "texture") + " (" +
                    string.Join(", ", copies.Take(10).Select(System.IO.Path.GetFileNameWithoutExtension)) + (copies.Count > 10 ? ", ..." : "") +
                    "). VRChat requires it, so VRCFury uploads an already compressed copy of each instead, which Arclight cannot optimize; with it on, Arclight optimizes the original images.");
            // Without such a copy Arclight's texture takes the setting over, and NDMF's Auto Fix only changes that one, which the next build makes
            // again.
            var off = shown.Select(AssetDatabase.GetAssetPath).Where(p => p.StartsWith("Assets/", StringComparison.Ordinal) && !RivalState.IsToolCopy(p) &&
                    AssetImporter.GetAtPath(p) is TextureImporter importer && importer.mipmapEnabled && !importer.streamingMipmaps)
                .Except(copies).Distinct().OrderBy(p => p, StringComparer.Ordinal).Select(System.IO.Path.GetFileNameWithoutExtension).ToList();
            if (off.Count > 0)
                e.Note("You could: turn on Streaming Mipmaps in the import settings of " + OptimizationLog.Plural(off.Count, "texture") + " (" + OptimizationLog.FirstNames(off, 10) +
                    "). VRChat requires it.");
            return false;
        }, Needs.Nothing, s => true);

        // For an unchecked lilToon older than a checked one. With a newer one the user could do nothing, so say nothing.
        internal static string LilToonUpdate(string installed)
        {
            var newest = VertexStreamStripper.AuditedLilToonVersions.Select(v => new Version(v)).Max();
            return LilToonSourceGuard.IsCompatibleVersion(installed) && !LilToonSourceGuard.Audited1x.Contains(installed) && !VertexStreamStripper.AuditedLilToonVersions.Contains(installed) &&
                Version.TryParse(installed.Split('-', '+')[0], out var version) && version < newest
                ? "You could: update lilToon from " + installed + " to " + newest + ". Arclight has not been checked with " + installed + ", so it leaves some mesh data in place that it could remove." : null;
        }
    }
}
