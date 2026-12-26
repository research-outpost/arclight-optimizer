using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer
{
    // Large textures, and the opt-in setting that shrinks them: Compact Textures first (keeps every pixel); once on, Texture Size Cap, whose loss
    // shows most. An offer, not a warning; Arclight never changes a source file.
    internal static partial class AvatarAnalyzer
    {
        private const int CapCandidate = 2048, CapTarget = 1024;

        private static void CapChecks(Avatar avatar, List<Finding> findings)
        {
            var component = avatar.Root.GetComponent<AvatarTextureOptimizer>();
            // Neither setting does anything on another platform.
            if (!component || !component.enabled || component.textureSizeCap != TextureSizeCap.Off || !GeneratedTargetValidator.IsStandalone) return;
            // Only what the cap would touch (TextureSizeCapPass.Replaceable): not textures the user keeps, nor any also shown by an excluded object,
            // another kind of renderer or a material an animation swaps in.
            IEnumerable<Texture> Textures(IEnumerable<Material> materials) => materials.Where(m => m).SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture));
            bool Ours(Renderer r) => (r is SkinnedMeshRenderer || r is MeshRenderer) && !r.GetComponentInParent<ArclightExclude>(true) && !component.exclude.Any(t => t && r.transform.IsChildOf(t));
            var renderers = avatar.Root.GetComponentsInChildren<Renderer>(true).Where(r => !EditorOnly(r.transform, avatar.Root.transform)).ToList();
            var kept = new HashSet<Texture>(Textures(renderers.Where(r => !Ours(r)).SelectMany(r => r.sharedMaterials).Concat(SwappedIn(avatar))).Where(t => t));
            var large = Textures(renderers.Where(Ours).SelectMany(r => r.sharedMaterials))
                .OfType<Texture2D>().Where(t => t && !kept.Contains(t) && Mathf.Max(t.width, t.height) >= CapCandidate).Distinct()
                .Select(t => (Texture: t, Size: Mathf.Max(t.width, t.height), Bytes: CostHints.Bytes(t)))
                .OrderByDescending(t => t.Size).ThenByDescending(t => t.Bytes).ToList();
            // The keep-full-size list does not stop Compact Textures: size stays.
            var compactable = component.compactTextures ? large.Take(0).ToList() : large.Where(t => TextureCompactor.Eligible(t.Texture)).ToList();
            bool compact = compactable.Count > 0;
            large = compact ? compactable : large.Where(t => !component.textureSizeCapExclude.Contains(t.Texture)).ToList();
            if (large.Count == 0) return;
            findings.Add(new Finding
            {
                Severity = Severity.TidyUp, Key = "texcap|", Target = large[0].Texture,
                Title = N(large.Count, "texture") + " " + (large.Count == 1 ? "is" : "are") + " " + CapCandidate + " px or larger",
                Detail = (compact
                        ? "The Compact Textures setting makes textures download smaller. They keep their size in pixels and their texture memory. " +
                          "Cost: small colour changes, in a few spots clearly more. You would see it first on skin and hands close up."
                        : "The Texture Size Cap setting makes each one " + CapTarget + " px in the build, which takes about a quarter of the space or less. " +
                          "Cost: they look softer when displayed large.") +
                    " Texture memory now: " + Bytes(large.Sum(t => t.Bytes)) + ".\n" + Bullets(large.Select(t => t.Texture.name + " (" + t.Size + " px, " + Bytes(t.Bytes) + ")")),
                Fix = compact
                    ? "Turn on Compact Textures (PC only) on the Arclight Optimizer component. Build, and check skin and hands close up. If the avatar is still too big, check again: this card then offers Texture Size Cap, which can save more but makes textures softer."
                    : "Set Texture Size Cap to " + CapTarget + " px (PC only) on the Arclight Optimizer component. Check the avatar close up afterwards; Textures to Keep Full Size keeps single textures at full size, and Exclude Objects keeps whole objects.",
                Identity = string.Join("\n", large.Select(t => t.Texture.name + "|" + t.Size)),
                Data = new Fixes.SmallerTextures { Component = component, Compact = compact }
            });
        }

        private static string Bytes(long bytes) =>
            bytes >= 1024 * 1024 ? (bytes / (1024.0 * 1024.0)).ToString("F1") + " MiB" : (bytes / 1024.0).ToString("F0") + " KiB";
    }
}
