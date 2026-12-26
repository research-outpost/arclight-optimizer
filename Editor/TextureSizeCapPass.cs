using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in texture size cap, applied last: after generation (clears and pads at the authored resolution, where the pixel geometry lives) and
    // cropping (cuts full-resolution pixels and often brings a texture under the cap by itself, so nothing is downscaled needlessly). Its own step,
    // not part of the cropper: it considers every texture the build's materials use, including those no other pass touched.
    // A capped copy is a byte copy with its importer capped; source file and importer never change. The build's materials get a clone naming the
    // copy, and the duplicate is registered like every other replacement.
    // Left alone: textures within the cap, in Textures to Keep Full Size, named directly by an animation, or that this pass cannot also repoint (held
    // by a particle, trail or line renderer, another component itself, an excluded renderer, or a material an animation swaps in): capping only the
    // mesh side would ship source and copy together. Also everything while VRCFury has not built the avatar yet.
    internal static class TextureSizeCapPass
    {
        internal static Pass Step(Action<Object, Object> register) => new Direct("TextureSizeCap", e =>
        {
            int cap = e.Settings.TextureSizeCap;
            Result done;
            try { done = Run(e.Avatar.Root, e.Avatar, cap, register, e.Settings.KeepSize); }
            catch (Exception x) { e.Stopped("Texture size cap", "textures kept their authored size", x); return true; }
            if (done.Textures == 0) { e.Nothing("Texture Size Cap (" + cap + " px)", PassReport.Kept(done.Kept)); return false; }
            e.Saved("Textures", done.Bytes, "capped " + OptimizationLog.Plural(done.Textures, "texture") + " at " + cap + " px", done.Unmeasured);
            e.Say("Capped " + OptimizationLog.Plural(done.Textures, "texture") + " at " + cap + " px in build copies (" + OptimizationLog.Plural(done.Materials, "material") +
                (done.MenuIcons > 0 ? ", " + OptimizationLog.Plural(done.MenuIcons, "menu icon") : "") + " repointed).");
            return true;
        }, on: s => s.TextureSizeCap > 0);

        internal sealed class Result { public int Textures, Materials, MenuIcons; public long Bytes; public int Unmeasured; public readonly Dictionary<string, List<string>> Kept = new Dictionary<string, List<string>>(); }

        // Why a texture stays as it is, in the words of all options that change textures.
        internal const string Listed = "it is in Textures to Keep Full Size", NotSmaller = "a copy would not be smaller",
            NotAnImage = "it is not an image file, so Arclight cannot make a smaller copy",
            Needed = "a menu icon, an animation, a particle system, an excluded object or a later optimizer needs it as it is";

        // excluded: from Textures to Keep Full Size, left at their authored size. Capping one would also need its slot repointed.
        internal static Result Run(GameObject root, AvatarAnalysis analysis, int cap, Action<Object, Object> register,
            HashSet<Texture> excluded = null)
        {
            var result = new Result();
            if (cap <= 0 || !analysis.Complete) return result;
            var capped = new Dictionary<Texture2D, Texture2D>();
            var textures = Replaceable(root, analysis, out var audited);
            foreach (var texture in textures)
            {
                if (Math.Max(texture.width, texture.height) <= cap) { result.Kept.At("it already fits").Add(texture.name); continue; }
                if (excluded != null && excluded.Contains(texture)) { result.Kept.At(Listed).Add(texture.name); continue; }
                var copy = CappedCopy.Make(texture, cap, dropMips: false, narrowOpaque: false, CappedCopy.Folder, CappedCopy.Marker,
                    "cap", allowCacheSource: true, out long before, out long after);
                if (!copy) { result.Kept.At(AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) is TextureImporter ? NotSmaller : NotAnImage).Add(texture.name); continue; }
                capped[texture] = copy;
                result.Textures++;
                // A cached copy comes back without figures: ask for the remembered ones.
                if (before <= 0) BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(texture), out before);
                if (after <= 0) BundleSizeEstimator.TryMeasure(AssetDatabase.GetAssetPath(copy), out after);
                if (before > 0 && after > 0) result.Bytes += before - after; else result.Unmeasured++;
            }
            if (capped.Count == 0) { AddNeeded(root, textures, result.Kept); return result; }

            // A menu control can name a texture the materials use (MenuIconMerger points an icon at an identical one). It follows the cap, or both
            // would ship. A control naming a source the build replaced keeps it: the icon would show the replacement's cleared areas.
            Journal.Whole(journal =>
            {
                result.MenuIcons = MenuIconMerger.Repoint(root, capped, journal);
                result.Materials = Repoint(root, audited, capped, register, journal: journal);
            });
            return result;
        }

        // Textures of the avatar's mesh materials a copy may replace everywhere (see the class comment).
        // audited: renderers whose slots Repoint may change.
        // orKept: also those a particle, trail, line or other component keeps whole (ScanResult.Kept), for a caller weighing what a second copy
        // costs.
        internal static List<Texture2D> Replaceable(GameObject root, AvatarAnalysis analysis, out List<Renderer> audited, bool orKept = false)
        {
            var renderers = root.GetComponentsInChildren<Renderer>(true).Where(r => r).ToList();
            var ours = audited = renderers.Where(r => (r is MeshRenderer || r is SkinnedMeshRenderer) && !Exclusions.Excluded(r)).ToList();
            var exempt = new HashSet<Texture>(analysis.AnimatedObjectValues.OfType<Texture>());
            if (!orKept) exempt.UnionWith(TextureUsageScanner.HeldByComponents(root));
            foreach (var renderer in renderers.Where(r => !orKept || r is MeshRenderer || r is SkinnedMeshRenderer))
            {
                if (!ours.Contains(renderer)) AddTextures(renderer.sharedMaterials, exempt);
                AddTextures(analysis.SwappedMaterials(renderer), exempt);
            }
            return audited.SelectMany(r => r.sharedMaterials).Where(m => m)
                .SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)).OfType<Texture2D>()
                .Where(t => t && !exempt.Contains(t)).Distinct().ToList();
        }

        // Mesh textures that are not replaceable, with that as the reason.
        internal static void AddNeeded(GameObject root, List<Texture2D> replaceable, Dictionary<string, List<string>> kept)
        {
            var all = new HashSet<Texture>();
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true).Where(r => r is MeshRenderer || r is SkinnedMeshRenderer)) AddTextures(renderer.sharedMaterials, all);
            var needed = all.OfType<Texture2D>().Except(replaceable).Select(t => t.name).ToList();
            if (needed.Count > 0) kept.At(Needed).AddRange(needed);
        }

        // Replaceable, for copies that are texture assets, not image files. A later tool that puts textures of several materials into one array takes
        // such an asset for a colour texture, so a mask it could put there stays an image file.
        // normalMaps: false for a pass that repacks whole sets, which their normal maps (BC5) would all hold back.
        internal static List<Texture2D> Rewritable(GameObject root, AvatarAnalysis analysis, out List<Renderer> audited, bool normalMaps = false)
        {
            var textures = Replaceable(root, analysis, out audited);
            if (!RivalState.MergesTextures(root)) return textures;
            bool Mask(Texture t) => t is Texture2D image && (normalMaps || image.format != TextureFormat.BC5) && AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(image)) is TextureImporter importer && !importer.sRGBTexture;
            var merged = new HashSet<Texture>();
            foreach (var materials in audited.SelectMany(r => r.sharedMaterials).Where(m => m).Distinct().GroupBy(m => m.shader))
            {
                // Only slots where materials of one shader hold different textures.
                var masks = materials.First().GetTexturePropertyNames().Select(p => materials.Select(m => m.GetTexture(p)).Where(t => t).Distinct().ToList())
                    .Where(held => held.Count > 1).SelectMany(held => held).Where(Mask).ToList();
                if (masks.Count > 0 && RivalState.MergesTexturesOf(materials.Key)) merged.UnionWith(masks);
            }
            return textures.Where(t => !merged.Contains(t)).ToList();
        }

        // One clone per material, naming every copy it uses, for renderer slots; a material an animation swaps in keeps its own, so that state shows
        // the original texture.
        // edit: further changes (original, clone). only: materials that may be cloned, null for all. journal: takes the slots back when what the
        // caller does with them fails. Returns the number of materials cloned.
        internal static int Repoint(GameObject root, List<Renderer> audited, Dictionary<Texture2D, Texture2D> copies, Action<Object, Object> register, Action<Material, Material> edit = null, ICollection<Material> only = null, Journal journal = null)
        {
            var clones = new Dictionary<Material, Material>();
            foreach (var material in audited.SelectMany(r => r.sharedMaterials).Where(m => m && (only == null || only.Contains(m))).Distinct().ToList())
            {
                var properties = material.GetTexturePropertyNames()
                    .Where(p => material.GetTexture(p) is Texture2D texture && copies.ContainsKey(texture)).ToArray();
                if (properties.Length == 0) continue;
                var copy = new Material(material) { name = material.name };
                foreach (string property in properties) copy.SetTexture(property, copies[(Texture2D)material.GetTexture(property)]);
                edit?.Invoke(material, copy);
                clones[material] = copy;
                register(material, copy);
            }
            var before = audited.Select(r => (Renderer: r, Slots: r.sharedMaterials)).Where(p => p.Slots.Any(m => m && clones.ContainsKey(m))).ToList();
            (journal ?? new Journal()).Do(
                () => Unbound(root, () => { foreach (var (renderer, slots) in before) renderer.sharedMaterials = slots.Select(m => m && clones.TryGetValue(m, out var copy) ? copy : m).ToArray(); }),
                () => Unbound(root, () => { foreach (var (renderer, slots) in before) renderer.sharedMaterials = slots; }));
            return clones.Count;
        }

        // With every Animator unbound: a bound one can write materials captured before this pass into an animated slot (see
        // ControllerCommit.Preserving).
        private static void Unbound(GameObject root, Action write)
        {
            var animators = root.GetComponentsInChildren<Animator>(true).Where(a => a.runtimeAnimatorController)
                .ToDictionary(a => a, a => a.runtimeAnimatorController);
            foreach (var animator in animators.Keys) animator.runtimeAnimatorController = null;
            try { write(); }
            finally { foreach (var pair in animators) pair.Key.runtimeAnimatorController = pair.Value; }
        }

        private static void AddTextures(IEnumerable<Material> materials, HashSet<Texture> into)
        {
            foreach (var material in materials.Where(m => m))
                foreach (string property in material.GetTexturePropertyNames())
                    if (material.GetTexture(property) is Texture texture && texture) into.Add(texture);
        }
    }
}
