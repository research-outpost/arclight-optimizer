using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer
{
    // Transparent materials that render too dark in some worlds. Judged as authored (the build only clones materials). Both read the blend values
    // lilToon, Poiyomi and most toon shaders save as _SrcBlend/_DstBlend.
    // - Blended material in the opaque range (queue 2500 or lower): Unity draws its shadow pass into the camera depth texture, which a transparent
    //   shader dithers by alpha: noisy depth for screen-space shadows, SSAO and world AO.
    // - lilToon overlay with Max light blending (_BlendOpFA 4) over an opaque material of the same texture on the same renderer (blush, face or hair
    //   overlays): Max keeps only the brighter of the overlay's point or spot light and what is under it, so a lit surface loses that light in the
    //   overlay's shape. Not when the surface uses Max too and the overlay has lilToon's Alpha Boost of 10: then both are lit as fully.
    internal static partial class AvatarAnalyzer
    {
        private const int OpaqueQueueEnd = 2500, BlendOpMax = 4, FullAlphaBoost = 10; // lilToon's default boost.

        private static bool Blended(Material m) => m && m.HasProperty("_DstBlend") && m.GetFloat("_DstBlend") != 0;

        private static IEnumerable<Material> SwappedIn(Avatar avatar) => avatar.Playables.SelectMany(ClipsOf)
            .SelectMany(c => UnityEditor.AnimationUtility.GetObjectReferenceCurveBindings(c).SelectMany(b => UnityEditor.AnimationUtility.GetObjectReferenceCurve(c, b))).Select(k => k.value).OfType<Material>();

        private static void MaterialChecks(Avatar avatar, List<Finding> findings)
        {
            var renderers = avatar.Root.GetComponentsInChildren<Renderer>(true)
                .Where(r => (r is SkinnedMeshRenderer || r is MeshRenderer) && !EditorOnly(r.transform, avatar.Root.transform)).ToList();

            var opaqueQueue = new List<string>();
            Material firstQueue = null;
            foreach (var material in renderers.SelectMany(r => r.sharedMaterials).Where(Blended).Distinct())
            {
                if (material.renderQueue > OpaqueQueueEnd) continue;
                opaqueQueue.Add(material.name + " (queue " + material.renderQueue + ")");
                firstQueue = firstQueue ?? material;
            }
            if (opaqueQueue.Count > 0)
                findings.Add(new Finding
                {
                    Severity = Severity.WorthChecking, Key = "transqueue|", Target = firstQueue,
                    Title = N(opaqueQueue.Count, "transparent material") + " may show a dark veil in some worlds",
                    Detail = "Render queue 2500 or lower counts as opaque, so worlds with realtime shadows or ambient occlusion draw a dark veil over these see-through parts:\n" + Bullets(opaqueQueue),
                    Fix = "Set the render queue to 2501 or higher (3000 is the usual transparent queue), keeping their order relative to each other.",
                    Identity = string.Join("\n", opaqueQueue)
                });

            var maxBlend = new List<string>();
            bool overAdd = false, lowBoost = false;
            Material firstMax = null;
            foreach (var renderer in renderers)
            {
                var materials = renderer.sharedMaterials;
                foreach (var overlay in materials.Where(m => Blended(m) && m.HasProperty("_BlendOpFA") && (int)m.GetFloat("_BlendOpFA") == BlendOpMax).Distinct())
                {
                    var texture = overlay.HasProperty("_MainTex") ? overlay.GetTexture("_MainTex") : null;
                    var under = materials.FirstOrDefault(m => m && m != overlay && !Blended(m) && texture && m.HasProperty("_MainTex") && m.GetTexture("_MainTex") == texture);
                    if (!under) continue;
                    bool bothMax = under.HasProperty("_BlendOpFA") && (int)under.GetFloat("_BlendOpFA") == BlendOpMax;
                    if (bothMax && overlay.HasProperty("_AlphaBoostFA") && overlay.GetFloat("_AlphaBoostFA") >= FullAlphaBoost) continue;
                    string line = overlay.name + " over " + under.name + " on " + PathOf(avatar, renderer.gameObject);
                    if (maxBlend.Contains(line)) continue;
                    maxBlend.Add(line);
                    if (bothMax) lowBoost = true; else overAdd = true;
                    firstMax = firstMax ?? overlay;
                }
            }
            // Mipmaps on, Streaming Mipmaps off, on any material shown or swapped in by an animation. The SDK refuses to upload one on any renderer's
            // material but misses one only an animation swaps in; VRCFury uploads a copy of the compressed texture with the setting on, which
            // Arclight cannot optimize.
            var shown = avatar.Root.GetComponentsInChildren<Renderer>(true).Where(r => !EditorOnly(r.transform, avatar.Root.transform)).SelectMany(r => r.sharedMaterials).Concat(SwappedIn(avatar)).Where(m => m).Distinct();
            var noStreaming = shown.SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)).Where(t => t).Distinct()
                .Select(UnityEditor.AssetDatabase.GetAssetPath)
                .Where(p => p.StartsWith("Assets/", System.StringComparison.Ordinal) &&
                    UnityEditor.AssetImporter.GetAtPath(p) is UnityEditor.TextureImporter importer && importer.mipmapEnabled && !importer.streamingMipmaps)
                .Distinct().OrderBy(p => p, System.StringComparer.Ordinal).ToList();
            if (noStreaming.Count > 0)
                findings.Add(new Finding
                {
                    Severity = Severity.WorthChecking, Key = "mipstream|", Target = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture>(noStreaming[0]),
                    Title = N(noStreaming.Count, "texture") + " " + (noStreaming.Count == 1 ? "has" : "have") + " Streaming Mipmaps off",
                    Detail = "VRChat requires Streaming Mipmaps on textures with mipmaps. The SDK won't upload while one on the avatar's own materials lacks it. For one that only an animation swaps in, VRCFury uploads a copy of the already compressed texture, which Arclight can't optimize:\n" + Bullets(noStreaming.Select(System.IO.Path.GetFileName)),
                    Fix = "Select the textures, tick Streaming Mipmaps in their import settings and click Apply. Nothing about how they look changes.",
                    Identity = string.Join("\n", noStreaming),
                    Data = new Fixes.Streaming { Paths = noStreaming }
                });

            if (maxBlend.Count > 0)
                findings.Add(new Finding
                {
                    Severity = Severity.WorthChecking, Key = "maxblend|", Target = firstMax,
                    Title = N(maxBlend.Count, "overlay material") + " may darken under point and spot lights",
                    Detail = "These see-through overlays use Max light blending over an opaque material with the same texture. Max blending keeps only the brighter light, so the surface beneath loses its point or spot light and a dark patch appears in worlds with those lights:\n" + Bullets(maxBlend),
                    Fix = "In the overlay's lilToon Rendering settings, under Forward Add: " +
                        (overAdd ? "set Light Blending to Add (BlendOp RGB and Alpha), and keep Alpha Boost at 1" + (lowBoost ? ". Where the material beneath uses Max too, " : ".") : "") +
                        (lowBoost ? "set Alpha Boost back to " + FullAlphaBoost + ", lilToon's default." : ""),
                    Identity = string.Join("\n", maxBlend)
                });
        }
    }
}
