using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Expression menu icons, which the texture scan never sees (not on materials). Outfits often carry one icon under several names; every control
    // then points at one copy. Icons merge when file bytes and import settings are identical; PNGs saved again (different bytes) also when they
    // decode to the same pixels, alpha kind and colour metadata with identical import settings and imported size (the rule for duplicate material
    // textures). The menu tree is copied first (source menus are never edited); nothing changes when it cannot be read.
    // Every icon also gets an optimized copy when one measures smaller (MenuIconOptimizer: mips dropped, opaque narrowed, maxIconSize > 0 caps the
    // resolution; 0 keeps the authored size). An icon matching a material texture on the avatar (file bytes, import settings) points at it; an icon a
    // material uses itself stays: it ships anyway. So run once material textures are final; before generation and cropping, a texture about to be
    // replaced would count as shipping.
    internal static class MenuIconMerger
    {
        // After the material textures are final, before the size cap, which moves a menu control along with the texture it names.
        internal static Pass Step() => new Direct(nameof(MenuIconMerger), e =>
        {
            Result icons;
            try { icons = Run(e.Avatar.Root, e.Avatar, e.Settings.MenuIconCap); }
            catch (Exception x) { e.Stopped("Menu icon optimization", "the menu kept its icons", x); return true; }
            if (icons.Total > 0)
            {
                var parts = new List<string>();
                if (icons.Merged > 0) parts.Add(icons.Merged + " merged onto an identical icon or texture");
                if (icons.Capped > 0) parts.Add(icons.Capped + " capped at " + e.Settings.MenuIconCap + " px");
                if (icons.Optimized - icons.Capped > 0) parts.Add((icons.Optimized - icons.Capped) + " optimized without resizing (lighter format)");
                e.Say("Pointed the expressions menu at " + OptimizationLog.Plural(icons.Total, "build copy", "build copies") + ": " + string.Join("; ", parts) + ".");
            }
            // Only the icon copies have a byte figure, and some may have no estimate.
            if (icons.BeforeBytes > icons.AfterBytes)
                e.Saved("Menu icons", icons.BeforeBytes - icons.AfterBytes, OptimizationLog.Plural(icons.Optimized - icons.Unmeasured, "icon build copy measured", "icon build copies measured"), icons.Unmeasured);
            return icons.Total > 0;
        });

        internal sealed class Result { public int Total, Merged, Optimized, Capped, Unmeasured; public long BeforeBytes, AfterBytes; }

        internal static Result Run(GameObject root, AvatarAnalysis analysis, int maxIconSize = 0)
        {
            var result = new Result();
            var menu = Descriptor.Menu(root);
            if (!menu) return result;

            var menus = new List<Object>();
            if (!Collect(menu, menus)) return result;
            // The same art often ships as material texture and menu icon. Both are plain Texture2D references, so an icon with the same file bytes
            // and import settings points at the material's texture.
            var materialTextures = root.GetComponentsInChildren<Renderer>(true)
                .SelectMany(r => r.sharedMaterials).Concat(analysis.AnimatedObjectValues.OfType<Material>()).Where(m => m).Distinct()
                .SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)).OfType<Texture2D>()
                .Where(t => t).Distinct().ToList();
            var icons = menus.SelectMany(Icons).Select(p => p.Texture).Distinct().Where(i => !materialTextures.Contains(i)).ToList();
            var keeper = new Dictionary<Texture2D, Texture2D>();
            var onMaterials = new Dictionary<string, Texture2D>();
            foreach (var texture in materialTextures)
            {
                string key = Identity(texture);
                if (key != null && !onMaterials.ContainsKey(key)) onMaterials[key] = texture;
            }
            foreach (var icon in icons)
            {
                string key = Identity(icon);
                if (key != null && onMaterials.TryGetValue(key, out var shared)) keeper[icon] = shared;
            }
            // Re-saved art across the two domains: same import settings and imported size, then the same decoded pixels. Grouped by that key first to
            // bound the PNG decodes.
            var candidates = icons.Where(i => !keeper.ContainsKey(i)).Concat(materialTextures).ToList();
            foreach (var group in candidates.GroupBy(DecodedKey).Where(g => g.Key != null && g.Count() > 1))
            {
                var materialSide = group.Where(t => !icons.Contains(t)).ToList();
                if (materialSide.Count == 0) continue;
                foreach (var icon in group.Where(t => icons.Contains(t)).ToList())
                    foreach (var texture in materialSide)
                    {
                        if (!TextureUsageScanner.SameDecodedPng(AssetDatabase.GetAssetPath(texture), AssetDatabase.GetAssetPath(icon))) continue;
                        keeper[icon] = texture;
                        break;
                    }
            }
            foreach (var group in icons.Where(i => !keeper.ContainsKey(i)).GroupBy(Identity).Where(g => g.Key != null && g.Count() > 1))
                foreach (var duplicate in group.Skip(1)) keeper[duplicate] = group.First();
            // Re-encoded copies among the icons still apart: same import settings and imported size, then the same decoded image.
            foreach (var group in icons.Where(i => !keeper.ContainsKey(i)).GroupBy(DecodedKey).Where(g => g.Key != null && g.Count() > 1))
            {
                var kept = new List<Texture2D>();
                foreach (var icon in group)
                {
                    var same = kept.FirstOrDefault(k => TextureUsageScanner.SameDecodedPng(AssetDatabase.GetAssetPath(k), AssetDatabase.GetAssetPath(icon)));
                    if (same) keeper[icon] = same; else kept.Add(icon);
                }
            }
            // A kept icon can itself have merged onto a re-saved copy: its duplicates follow.
            foreach (var pair in keeper.ToList())
                if (keeper.TryGetValue(pair.Value, out var last)) keeper[pair.Key] = last;
            foreach (var pair in keeper) ChannelFormats.ListAlso(pair.Key, pair.Value);
            result.Merged = keeper.Count;
            // A copy can measure smaller even without a cap: mips dropped, opaque DXT5 narrowed to DXT1. Only a kept icon gets one; icons merged onto
            // it move along.
            var resized = new Dictionary<Texture2D, Texture2D>();
            foreach (var icon in icons.Where(i => !keeper.ContainsKey(i)))
            {
                var copy = MenuIconOptimizer.Resize(icon, maxIconSize, out long before, out long after);
                if (!copy) continue;
                resized[icon] = copy;
                result.Optimized++;
                // Only copies have a byte figure: a duplicate pointing at one is worth its own estimate, which this pass does not take.
                if (before > 0 && after > 0) { result.BeforeBytes += before; result.AfterBytes += after; }
                else result.Unmeasured++;
                if (maxIconSize > 0 && copy.width < icon.width) result.Capped++;
            }
            if (resized.Count > 0)
            {
                foreach (var pair in keeper.ToList())
                    if (resized.TryGetValue(pair.Value, out var copy)) keeper[pair.Key] = copy;
                foreach (var pair in resized) keeper[pair.Key] = pair.Value;
            }
            if (keeper.Count == 0) return result;

            Journal.Whole(journal => Repoint(root, keeper, journal));
            result.Total = keeper.Count;
            return result;
        }

        // Null when a menu cannot be read.
        internal static HashSet<Texture2D> Textures(GameObject root)
        {
            var found = new HashSet<Texture2D>();
            var menu = Descriptor.Menu(root);
            var menus = new List<Object>();
            if (!menu) return found;
            if (!Collect(menu, menus)) return null;
            found.UnionWith(menus.SelectMany(Icons).Select(p => p.Texture));
            return found;
        }

        // Points every menu reference to a texture in `map` at its replacement, in new copies of the whole menu tree: menu assets are never edited,
        // and journal takes back the old tree. The cap pass calls this so a capped texture keeps one upload even when a menu control names it too
        // (MenuIconMerger may have pointed an icon at a material's texture).
        internal static int Repoint(GameObject root, Dictionary<Texture2D, Texture2D> map, Journal journal)
        {
            var menu = Descriptor.Menu(root);
            var menus = new List<Object>();
            if (!menu || !Collect(menu, menus)) return 0;
            var copies = menus.ToDictionary(one => one, one =>
            {
                var copy = Object.Instantiate(one);
                copy.name = one.name;
                return copy;
            });
            int changed = 0;
            foreach (var copy in copies.Values)
                foreach (var field in References.In(copy))
                    if (copies.TryGetValue(field.objectReferenceValue, out var sub)) field.objectReferenceValue = sub;
                    else if (field.objectReferenceValue is Texture2D icon && map.TryGetValue(icon, out var replacement)) { field.objectReferenceValue = replacement; changed++; }
            if (changed > 0) journal.Do(() => Descriptor.SetMenu(root, copies[menu]), () => Descriptor.SetMenu(root, menu));
            return changed;
        }

        private static bool Collect(Object menu, List<Object> into)
        {
            if (into.Contains(menu)) return true;
            into.Add(menu);
            using (var serialized = new SerializedObject(menu))
            {
                var controls = serialized.FindProperty("controls");
                if (controls == null) return false;
                for (int i = 0; i < controls.arraySize; i++)
                {
                    var sub = controls.GetArrayElementAtIndex(i).FindPropertyRelative("subMenu")?.objectReferenceValue;
                    if (sub && !Collect(sub, into)) return false;
                }
            }
            return true;
        }

        private static IEnumerable<(string Path, Texture2D Texture)> Icons(Object menu) =>
            References.In(menu).Where(f => f.objectReferenceValue is Texture2D).Select(f => (f.propertyPath, (Texture2D)f.objectReferenceValue)).ToList();

        // What re-encoded copies of one PNG share before their pixels are compared: import settings but Read/Write (see Identity), imported size and
        // format. Null for anything but a PNG texture file of its own.
        private static string DecodedKey(Texture2D texture)
        {
            string path = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !AssetDatabase.IsMainAsset(texture) ||
                !(AssetImporter.GetAtPath(path) is TextureImporter importer) || !File.Exists(LongPath.For(path))) return null;
            return texture.width + "|" + texture.height + "|" + texture.format + "|" + texture.mipmapCount + "|" + TextureSafety.DuplicateKey(importer, EditorUserBuildSettings.activeBuildTarget, ignoreReadable: true);
        }

        // File bytes and every import setting but Read/Write, which changes no pixel: a material's texture can be a Read/Write-off copy of the icon
        // (ReadableTextureCopies). Null for anything but a texture file of its own. Shared with CookieMerger.
        internal static string Identity(Texture2D texture)
        {
            string path = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(path) || !AssetDatabase.IsMainAsset(texture) || !(AssetImporter.GetAtPath(path) is TextureImporter importer) || !File.Exists(LongPath.For(path)))
                return null;
            return FingerprintService.FileHash(path) + "|" + Path.GetExtension(path).ToLowerInvariant() + "|" + TextureSafety.DuplicateKey(importer, EditorUserBuildSettings.activeBuildTarget, ignoreReadable: true);
        }
    }
}
