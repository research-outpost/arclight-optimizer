using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The opt-in texture size cap, applied last: after generation (which clears and pads at the authored resolution, where
    // the pixel geometry lives) and after cropping (which cuts full-resolution pixels and often brings a texture under the
    // cap by itself, so nothing is downscaled needlessly). Every texture the build's materials use is considered, including
    // the ones no other pass touched — which is why this is its own step and not part of the cropper.
    // A capped copy is a byte copy of the texture with its importer capped, so the source file and its importer are never
    // changed; the build's materials get a clone naming the copy, and the duplicate is registered like every other
    // replacement. Left alone: textures within the cap, textures named in the component's Exclude Textures From Cap list,
    // textures an animation names directly, and any texture this pass
    // cannot also repoint (held by a particle, trail or line renderer, by an excluded renderer, or by a material an
    // animation swaps in) — capping those on the mesh side alone would ship the source and the copy together. Also left
    // alone: everything while VRCFury has not built the avatar yet.
    internal static class TextureSizeCapPass
    {
        internal sealed class Result { public int Textures, Materials, MenuIcons; public long Bytes; public int Unmeasured; }

        // excluded: textures the component's Exclude Textures From Cap list names, left at their authored size. Capping one
        // would also need its slot repointed, and the list exists so the user keeps a single texture sharp.
        internal static Result Run(GameObject root, AvatarAnalysis analysis, int cap, Action<Object, Object> register,
            HashSet<Texture> excluded = null)
        {
            var result = new Result();
            if (cap <= 0 || !analysis.Complete) return result;
            var capped = new Dictionary<Texture2D, Texture2D>();
            var textures = Replaceable(root, analysis, out var audited);
            foreach (var texture in textures)
            {
                if (excluded != null && excluded.Contains(texture) || Math.Max(texture.width, texture.height) <= cap) continue;
                var copy = CappedCopy.Make(texture, cap, dropMips: false, narrowOpaque: false, CappedCopy.Folder, CappedCopy.Marker,
                    "cap", allowCacheSource: true, out long before, out long after);
                if (!copy) continue;
                capped[texture] = copy;
                result.Textures++;
                if (before > 0 && after > 0) result.Bytes += before - after; else result.Unmeasured++;
            }
            if (capped.Count == 0) return result;

            // A menu control can name a texture the materials use (MenuIconMerger points an icon at one when they are
            // identical). It follows the cap, or the texture and its capped copy would both ship. A control naming a source
            // that the build replaced keeps it: the replacement's unused areas are cleared, and the icon would show that.
            result.MenuIcons = MenuIconMerger.Repoint(root, capped);
            result.Materials = Repoint(root, audited, capped, register);
            return result;
        }

        // The textures of the avatar's mesh materials that a copy may replace everywhere they are used (see the class comment).
        // audited: the renderers whose slots Repoint may change.
        internal static List<Texture2D> Replaceable(GameObject root, AvatarAnalysis analysis, out List<Renderer> audited)
        {
            var renderers = root.GetComponentsInChildren<Renderer>(true).Where(r => r).ToList();
            var ours = audited = renderers.Where(r => (r is MeshRenderer || r is SkinnedMeshRenderer) && !Exclusions.Excluded(r)).ToList();
            var exempt = new HashSet<Texture>(analysis.AnimatedObjectValues.OfType<Texture>());
            foreach (var renderer in renderers.Where(r => !ours.Contains(r))) AddTextures(renderer.sharedMaterials, exempt);
            foreach (var renderer in audited) AddTextures(analysis.SwappedMaterials(renderer), exempt);
            return audited.SelectMany(r => r.sharedMaterials).Where(m => m)
                .SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)).OfType<Texture2D>()
                .Where(t => t && !exempt.Contains(t)).Distinct().ToList();
        }

        // One clone per material, naming every copy it uses. Renderer slots point at the clones; a material an animation swaps
        // in keeps its own, so that state shows the original texture. edit: further changes to a clone (original, clone). Returns the number of materials cloned.
        internal static int Repoint(GameObject root, List<Renderer> audited, Dictionary<Texture2D, Texture2D> copies, Action<Object, Object> register, Action<Material, Material> edit = null)
        {
            var clones = new Dictionary<Material, Material>();
            foreach (var material in audited.SelectMany(r => r.sharedMaterials).Where(m => m).Distinct().ToList())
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
            // Slots are written with every Animator unbound: a bound one can write the materials it captured before this
            // pass into an animated slot (see ControllerCommit.Preserving).
            var animators = root.GetComponentsInChildren<Animator>(true).Where(a => a.runtimeAnimatorController)
                .ToDictionary(a => a, a => a.runtimeAnimatorController);
            foreach (var animator in animators.Keys) animator.runtimeAnimatorController = null;
            try
            {
                foreach (var renderer in audited)
                {
                    var slots = renderer.sharedMaterials;
                    var changed = false;
                    for (int i = 0; i < slots.Length; i++)
                        if (slots[i] && clones.TryGetValue(slots[i], out var copy)) { slots[i] = copy; changed = true; }
                    if (changed) renderer.sharedMaterials = slots;
                }
            }
            finally { foreach (var pair in animators) pair.Key.runtimeAnimatorController = pair.Value; }
            // One save for the whole pass: an unflushed mark dies at the next domain reload and the cleanup can then trash a
            // copy this build is using.
            CacheUsage.FlushUsage();
            return clones.Count;
        }

        private static void AddTextures(IEnumerable<Material> materials, HashSet<Texture> into)
        {
            foreach (var material in materials.Where(m => m))
                foreach (string property in material.GetTexturePropertyNames())
                    if (material.GetTexture(property) is Texture texture && texture) into.Add(texture);
        }
    }
}
