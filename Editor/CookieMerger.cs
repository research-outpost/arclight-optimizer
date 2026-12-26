using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The texture scan walks renderer materials only, so it never deduplicates light cookies. Byte-identical cookie files with identical import
    // settings import to the same texture and ship once when all lights point at one. No crop, narrowing or resize: no UV coverage or sampling proof
    // exists for a cookie.
    internal sealed class CookieMerger : Pass
    {
        private static bool IsCookie(Texture2D texture) =>
            AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) is TextureImporter importer &&
            importer.textureType == TextureImporterType.Cookie;

        internal override void Run(Edit edit)
        {
            // Unity accepts only a texture imported as a Cookie back on the light.
            var lights = edit.Avatar.Root.GetComponentsInChildren<Light>(true)
                .Where(light => light && light.cookie is Texture2D cookie && IsCookie(cookie)).ToList();
            if (lights.Count < 2) return;
            // An excluded light keeps its cookie: the others move to that copy.
            var excluded = new HashSet<Texture>(lights.Where(light => Exclusions.Excluded(light)).Select(light => light.cookie));
            var keep = new Dictionary<string, Texture2D>();
            var merged = new Dictionary<Texture2D, Texture2D>();
            foreach (var cookie in lights.Select(light => (Texture2D)light.cookie).Distinct().OrderByDescending(excluded.Contains))
            {
                string key = MenuIconMerger.Identity(cookie);
                if (key == null) continue;
                if (!keep.TryGetValue(key, out var kept)) keep[key] = cookie;
                else if (!excluded.Contains(cookie)) merged[cookie] = kept;
            }
            foreach (var light in lights)
                if (merged.TryGetValue((Texture2D)light.cookie, out var kept))
                    edit.Write(light, now => now.FindProperty("m_Cookie").objectReferenceValue = kept);
            if (merged.Count > 0) edit.Say("Pointed " + OptimizationLog.Plural(merged.Count, "light cookie") + " at an identical copy already on the avatar (same file and import settings).");
        }
    }
}
