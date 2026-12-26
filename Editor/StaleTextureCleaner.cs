using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A material keeps every texture it was ever given, also in slots its current shader does not declare, and keywords its shader lacks. The shader
    // reads neither, but the upload carries the textures, and leftovers make identical materials look different to merging. Each such material the
    // avatar can show (renderer slots, animation swaps) is replaced by a build copy without them; sources are never edited. Also cleared, as nothing
    // can sample them:
    // - on audited lilToon entries, textures whose feature switch is off and no animation can turn on (every lookup sits inside the switch's branch
    //   in lilToon 2.3.4's lil_common_frag.hlsl);
    // - on materials whose shader is missing (drawn with Unity's error shader), every texture, fallback slots included unless swapped with a material
    //   that is not pink.
    // Otherwise slots VRChat's fallback can read always stay. Undeclared textures go for shaders whose source is audited (lilToon entries, Unity's
    // built-ins, VRChat's mobile shaders), and on PC for any other shader when no compiled variant binds them (VertexStreamStripper.Uniforms).
    // Materials an excluded renderer or one with a property block uses are left alone.
    internal sealed class StaleTextureCleaner : Pass
    {
        // VRChat's shader fallback (what others see with shaders blocked) reads these by name, whatever the shader declares: never cleared but for
        // one kind of fallback (SlotsOfFallback).
        internal static readonly HashSet<string> FallbackSlots = new HashSet<string>(StringComparer.Ordinal)
            { "_MainTex", "_BumpMap", "_EmissionMap", "_MetallicGlossMap", "_OcclusionMap", "_DetailNormalMap", "_DetailAlbedoMap", "_MatCap", "_Ramp",
              "_SpecGlossMap", "_ParallaxMap", "_DetailMask" };

        // VRChat documents no see-through toon fallback: shown with Unlit/Transparent, which reads the main texture alone
        // (creators.vrchat.com/avatars/shader-fallback-system). The ramp stays too: it is what tells a toon material by itself.
        private static readonly HashSet<string> TransparentToonSlots = new HashSet<string>(StringComparer.Ordinal) { "_MainTex", "_Ramp" };
        // Words that can choose another fallback.
        private static readonly string[] OtherFallbacks = { "Standard", "Cutout", "MatCap", "Particle", "Sprite", "VertexLit" };

        // Slots this material's fallback can read. Chosen by the VRCFallback tag, else by the shader's name, both case-sensitive. renamed: a later
        // tool gives the material a shader of another name, so only a tag tells.
        private static HashSet<string> SlotsOfFallback(Material material, bool renamed)
        {
            string tag = material.GetTag("VRCFallback", false, ""), chooses = tag.Length > 0 ? tag : renamed ? "" : material.shader.name;
            bool Has(string word) => chooses.IndexOf(word, StringComparison.Ordinal) >= 0;
            return Has("Toon") && (Has("Transparent") || Has("Fade")) && !OtherFallbacks.Any(Has) && chooses.IndexOf("toonstandard", StringComparison.OrdinalIgnoreCase) < 0 &&
                (tag.Length > 0 || Array.IndexOf(material.shaderKeywords, "_ALPHATEST_ON") < 0) ? TransparentToonSlots : FallbackSlots;
        }

        // VRCFallback=toonstandard is shown with Toon Standard, which copies every property of the same name (ramp, masks, colours, toggles). Null
        // keeps everything: the SDK's Toon Standard was not found.
        internal static readonly string[] ToonStandardShaders = { "VRChat/Mobile/Toon Standard", "VRChat/Mobile/Toon Standard (Outline)" };
        internal static HashSet<string> ToonStandardFallbackNames(Material material)
        {
            var empty = new HashSet<string>(StringComparer.Ordinal);
            if (!material.shader || Array.IndexOf(ToonStandardShaders, material.shader.name) >= 0 ||
                material.GetTag("VRCFallback", false, "").IndexOf("toonstandard", StringComparison.OrdinalIgnoreCase) < 0) return empty;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (string shaderName in ToonStandardShaders)
            {
                var shader = Shader.Find(shaderName);
                if (!shader) return null;
                for (int i = 0; i < shader.GetPropertyCount(); i++)
                {
                    string name = shader.GetPropertyName(i);
                    names.Add(name);
                    if (shader.GetPropertyType(i) == UnityEngine.Rendering.ShaderPropertyType.Texture) names.Add(name + "_ST");
                }
            }
            return names;
        }

        private sealed class Result { public int Materials, Textures, Keywords, Values; public readonly HashSet<Texture> Cleared = new HashSet<Texture>(); }

        internal override void Run(Edit edit)
        {
            var result = new Result();
            var analysis = edit.Avatar;
            var root = analysis.Root;
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            // Left alone: materials an excluded renderer draws or swaps in (the swap rewrite below is not per renderer), and those a renderer with a
            // property block draws (the block can switch on a feature stored as off).
            var untouched = new HashSet<Material>(renderers.Where(r => Exclusions.Excluded(r) || TextureUsageScanner.HasPropertyBlock(r))
                .SelectMany(r => analysis.ShownMaterials(r)).Where(m => m));
            var materials = renderers.SelectMany(r => r.sharedMaterials).Concat(analysis.AnimatedObjectValues.OfType<Material>())
                .Where(m => m && m.shader && !untouched.Contains(m)).Distinct().ToList();
            var animated = new HashSet<string>(analysis.Bindings.Where(b => b.Property.StartsWith("material.", StringComparison.Ordinal))
                .Select(b => b.Property.Substring(9).Split('.')[0]), StringComparer.Ordinal);
            // Each material gets the switches animated on the renderers that draw it or swap it in. Curves whose renderer cannot be told, and
            // materials swapped in on a renderer that cannot be found, keep the avatar-wide set.
            var unplacedNames = new HashSet<string>(analysis.Bindings.Where(b => b.Property.StartsWith("material.", StringComparison.Ordinal) &&
                !(b.Target is Renderer r && renderers.Contains(r))).Select(b => b.Property.Substring(9).Split('.')[0]), StringComparer.Ordinal);
            var perMaterial = new Dictionary<Material, HashSet<string>>();
            foreach (var renderer in renderers)
            {
                var names = analysis.AnimatedMaterialProperties(renderer).ToList();
                foreach (var m in analysis.ShownMaterials(renderer).Where(m => m))
                {
                    if (!perMaterial.TryGetValue(m, out var set)) perMaterial[m] = set = new HashSet<string>(unplacedNames, StringComparer.Ordinal);
                    set.UnionWith(names);
                }
            }
            Func<string, bool> AnimatedOn(Material m) => perMaterial.TryGetValue(m, out var set) ? set.Contains : (Func<string, bool>)animated.Contains;
            // A material with a missing shader keeps VRChat's fallback slots when an animation can swap between it and one that is not pink (same
            // renderer): the swap may be how the avatar shows it. Swaps among pink materials only clear fully; one swapped in on a renderer that
            // cannot be found keeps them.
            bool Pink(Material m) => !m.shader || m.shader.name == "Hidden/InternalErrorShader";
            var swapped = new HashSet<Material>();
            var placed = new HashSet<Material>();
            foreach (var renderer in renderers)
            {
                var swaps = analysis.SwappedMaterials(renderer).Where(m => m).ToList();
                if (swaps.Count == 0) continue;
                placed.UnionWith(swaps);
                var shown = renderer.sharedMaterials.Where(m => m).Concat(swaps).ToList();
                if (shown.Any(m => !Pink(m))) swapped.UnionWith(shown);
            }
            swapped.UnionWith(analysis.AnimatedObjectValues.OfType<Material>().Where(m => !placed.Contains(m)));
            bool renamed = RivalState.Of(root).StructureChanges;
            foreach (var original in materials)
            {
                // A material variant holds only what differs from its parent, and shows the parent's texture again where its own entry is deleted:
                // leftovers are looked for in a copy that stands alone.
                var material = original;
                if (original.isVariant) material = new Material(original) { name = original.name, parent = null };
                var stale = StaleTextures(material, AnimatedOn(original), renamed);
                if (swapped.Contains(original)) stale.ExceptWith(FallbackSlots);
                var keywords = InvalidKeywords(material);
                var values = StaleValues(material);
                if (stale.Count == 0 && keywords.Count == 0 && values.Count == 0)
                {
                    if (material != original) Object.DestroyImmediate(material);
                    continue;
                }
                var copy = original.isVariant ? material : new Material(original) { name = original.name };
                using (var serialized = new SerializedObject(copy))
                {
                    var textures = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                    for (int i = textures.arraySize - 1; i >= 0; i--)
                    {
                        var entry = textures.GetArrayElementAtIndex(i);
                        if (!stale.Contains(entry.FindPropertyRelative("first").stringValue)) continue;
                        if (entry.FindPropertyRelative("second.m_Texture").objectReferenceValue is Texture cleared) result.Cleared.Add(cleared);
                        textures.DeleteArrayElementAtIndex(i);
                    }
                    foreach (string list in ValueLists) RemoveEntries(serialized.FindProperty(list), values);
                    var invalid = serialized.FindProperty("m_InvalidKeywords");
                    for (int i = keywords.Count == 0 ? -1 : invalid.arraySize - 1; i >= 0; i--)
                        if (keywords.Contains(invalid.GetArrayElementAtIndex(i).stringValue)) invalid.DeleteArrayElementAtIndex(i);
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                edit.Repoint(original, copy);
                result.Materials++;
                result.Textures += stale.Count;
                result.Keywords += keywords.Count;
                result.Values += values.Count;
            }
            if (result.Materials == 0) return;
            edit.Then(() =>
            {
                // A cleared texture nothing else uses leaves the bundle: its whole compressed size is saved.
                long dropped = 0;
                int count = 0, unmeasured = 0;
                foreach (var texture in Dropped(edit.Avatar.Root, edit.Avatar, result.Cleared))
                {
                    // Unity's built-in textures ship with the player, not in the bundle.
                    string path = AssetDatabase.GetAssetPath(texture);
                    if (path.StartsWith("Resources/", StringComparison.Ordinal) || path.StartsWith("Library/", StringComparison.Ordinal)) continue;
                    count++;
                    // A texture inside another asset (an FBX) would measure as that whole file.
                    if (AssetDatabase.IsMainAsset(texture) && BundleSizeEstimator.TryMeasure(path, out long bytes)) dropped += bytes;
                    else unmeasured++;
                }
                if (count > 0) edit.Saved("Cleared textures", dropped, OptimizationLog.Plural(count, "texture") + " no longer uploaded", unmeasured);
                edit.Say("Cleared " + OptimizationLog.Plural(result.Textures, "texture slot") + ", " + OptimizationLog.Plural(result.Values, "value") + " and " + OptimizationLog.Plural(result.Keywords, "keyword") + " left on " + OptimizationLog.Plural(result.Materials, "material") +
                    " that the shader never reads (left from earlier shaders, for other render pipelines, in switched-off lilToon features, or on materials whose shader is missing)" +
                    (count > 0 ? "; " + OptimizationLog.Plural(count, "texture is", "textures are") + " no longer uploaded" : "") + ".");
            });
        }

        // Cleared textures nothing on the avatar references any more (drawn or swapped-in material, menu icon, other component): they leave the
        // bundle. One still referenced ships anyway and is left out; later passes only replace existing references, so their savings are not counted
        // twice.
        internal static List<Texture> Dropped(GameObject root, AvatarAnalysis analysis, IEnumerable<Texture> cleared)
        {
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            var roots = new List<Object> { root };
            roots.AddRange(renderers.SelectMany(r => analysis.ShownMaterials(r)).Where(m => m));
            roots.AddRange(analysis.AnimatedObjectValues);
            var still = new HashSet<Object>(EditorUtility.CollectDependencies(roots.Distinct().ToArray()));
            return cleared.Where(t => t && !still.Contains(t)).ToList();
        }

        private static readonly string[] ValueLists = { "m_SavedProperties.m_Floats", "m_SavedProperties.m_Colors", "m_SavedProperties.m_Ints" };

        // Keeps the others in order, as one delete per entry would, but in one pass: a locked Poiyomi material can hold thousands of stale values,
        // and each DeleteArrayElementAtIndex shifts the whole serialized array (about a millisecond apiece), which took minutes on large avatars.
        private static void RemoveEntries(SerializedProperty array, HashSet<string> names)
        {
            if (array == null || names.Count == 0) return;
            int count = array.arraySize;
            var kept = new List<(string Name, SerializedPropertyType Type, float Float, Color Color, int Int)>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = array.GetArrayElementAtIndex(i);
                string name = entry.FindPropertyRelative("first").stringValue;
                if (names.Contains(name)) continue;
                var value = entry.FindPropertyRelative("second");
                switch (value.propertyType)
                {
                    case SerializedPropertyType.Float: kept.Add((name, value.propertyType, value.floatValue, default, 0)); break;
                    case SerializedPropertyType.Color: kept.Add((name, value.propertyType, 0, value.colorValue, 0)); break;
                    case SerializedPropertyType.Integer: kept.Add((name, value.propertyType, 0, default, value.intValue)); break;
                    default:
                        // A value kind this does not copy: delete one by one.
                        for (int j = count - 1; j >= 0; j--)
                            if (names.Contains(array.GetArrayElementAtIndex(j).FindPropertyRelative("first").stringValue)) array.DeleteArrayElementAtIndex(j);
                        return;
                }
            }
            if (kept.Count == count) return;
            for (int i = 0; i < kept.Count; i++)
            {
                var entry = array.GetArrayElementAtIndex(i);
                entry.FindPropertyRelative("first").stringValue = kept[i].Name;
                var value = entry.FindPropertyRelative("second");
                if (kept[i].Type == SerializedPropertyType.Float) value.floatValue = kept[i].Float;
                else if (kept[i].Type == SerializedPropertyType.Color) value.colorValue = kept[i].Color;
                else value.intValue = kept[i].Int;
            }
            array.arraySize = kept.Count;
        }
        // VRChat's shader fallback (Standard) may read these by name; same list as Avatar Optimizer's.
        private static readonly HashSet<string> FallbackValues = new HashSet<string>(StringComparer.Ordinal)
        {
            "_Color", "_EmissionColor", "_Cutoff", "_Glossiness", "_GlossMapScale", "_Metallic", "_BumpScale", "_OcclusionStrength",
            "_DetailNormalMapScale", "_Mode", "_SrcBlend", "_DstBlend", "_ZWrite", "_MainTex_ST",
            "_SpecColor", "_SpecularHighlights", "_GlossyReflections", "_SmoothnessTextureChannel", "_Parallax", "_UVSec"
        };

        // Saved floats, colours and integers the shader does not declare. Unity binds a saved value to any shader uniform of that name, declared or
        // not, so a name is cleared only when no stage of any pass reads it on PC, compiled with the material's keywords alone and with each global
        // keyword (from the compiled constant buffers). VRChat's fallback values always stay.
        internal static HashSet<string> StaleValues(Material material)
        {
            var stale = new HashSet<string>(StringComparer.Ordinal);
            var shader = material.shader;
            if (SkinnedMeshMerger.Broken(shader) || !GeneratedTargetValidator.IsStandalone) return stale; // Only PC compiles are read.
            var fallback = ToonStandardFallbackNames(material);
            if (fallback == null) return stale;
            using (var serialized = new SerializedObject(material))
                foreach (string list in ValueLists)
                {
                    var array = serialized.FindProperty(list);
                    for (int i = 0; array != null && i < array.arraySize; i++)
                    {
                        string name = array.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue;
                        if (shader.FindPropertyIndex(name) < 0 && !FallbackValues.Contains(name) && !fallback.Contains(name)) stale.Add(name);
                    }
                }
            if (stale.Count == 0) return stale;
            // ShaderLab render state ([_Cull], [_ZWrite], stencil, blend) reads a saved value by name without a constant buffer: any bracketed name
            // in the shader file or in files of its UsePass shaders stays. Unity's built-in shaders declare every name their state reads. Any other
            // shader without a readable file keeps all its values.
            var source = ShaderSource(shader, new HashSet<Shader>());
            if (source == null) return new HashSet<string>(StringComparer.Ordinal);
            stale.RemoveWhere(name => source.Contains("[" + name + "]"));
            if (stale.Count == 0) return stale;
            var read = VertexStreamStripper.Uniforms(material, stale.Select(name => new[] { name }).ToList());
            if (read == null) return new HashSet<string>(StringComparer.Ordinal);
            stale.ExceptWith(read);
            return stale;
        }

        // The shader's file and those of every shader it takes passes from; "" for Unity's built-in shaders; null: a file cannot be read or a UsePass
        // target not found.
        private static string ShaderSource(Shader shader, HashSet<Shader> seen)
        {
            if (!shader || !seen.Add(shader)) return shader ? "" : null;
            string path = AssetDatabase.GetAssetPath(shader);
            if (path.StartsWith("Resources/unity_builtin", StringComparison.Ordinal) || path.StartsWith("Library/unity default resources", StringComparison.Ordinal))
                return "";
            if (!path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(path)) return null;
            string text = System.IO.File.ReadAllText(path);
            var all = new System.Text.StringBuilder(text);
            foreach (var (name, _) in ShaderFacts.UsePasses(shader))
            {
                string other = ShaderSource(Shader.Find(name), seen);
                if (other == null) return null;
                all.Append('\n').Append(other);
            }
            return all.ToString();
        }

        private static bool AuditedSource(Material material)
        {
            var shader = material.shader;
            if (VertexStreamStripper.IsAuditedLilToonShader(shader, out _) || new VRChatMobileAdapter().Matches(material)) return true;
            string path = AssetDatabase.GetAssetPath(shader);
            return path.StartsWith("Resources/unity_builtin", StringComparison.Ordinal) || path.StartsWith("Library/unity default resources", StringComparison.Ordinal);
        }

        // Saved texture entries holding a texture nothing reads: its feature is switched off for good, no compiled variant binds it, or the shader is
        // missing. A name the shader does not declare proves nothing by itself (code can bind a texture it never lists in its Properties block): the
        // source must be audited, or no compiled variant bind it. Slots VRChat's fallback can read stay, unless the shader is missing.
        internal static HashSet<string> StaleTextures(Material material, Func<string, bool> animated = null, bool renamed = false)
        {
            var stale = new HashSet<string>(StringComparer.Ordinal);
            // Only a missing shader, drawn with the error shader on every machine. ShaderHasError can report a variant or platform never used here;
            // isSupported answers for this editor's graphics device, not the players'.
            bool errorShader = material.shader.name == "Hidden/InternalErrorShader";
            var fallback = ToonStandardFallbackNames(material);
            var switchedOff = new HashSet<string>(StringComparer.Ordinal);
            if (VertexStreamStripper.IsAuditedLilToonShader(material.shader, out bool outline))
            {
                foreach (var pair in LilToonSwitchedTextures)
                    if (material.HasProperty(pair.Switch) && material.GetFloat(pair.Switch) == 0 && !(animated?.Invoke(pair.Switch) ?? true))
                        switchedOff.UnionWith(pair.Textures);
                // Read only by the outline passes (FORWARD_OUTLINE, FORWARD_ADD_OUTLINE, SHADOW_CASTER_OUTLINE, which define LIL_OUTLINE); an entry
                // without "_o" uses none (lts.shader and the other audited entries UsePass only FORWARD, FORWARD_BACK, FORWARD_ADD, SHADOW_CASTER and
                // META).
                if (!outline) switchedOff.UnionWith(OutlineTextures);
            }
            if (VRChatMobileAdapter.IsAuditedToonStandard(material))
                foreach (var (keyword, textures) in VRChatMobileAdapter.ToonStandardKeywordSlots)
                    if (!material.IsKeywordEnabled(keyword)) switchedOff.UnionWith(textures);
            // Not declared is enough only for shaders whose source was audited (lilToon entries, Unity's built-ins, VRChat's mobile shaders): code
            // can bind a texture it never declares, and a name match proves nothing about the code. Any other shader needs NeverBound.
            bool audited = AuditedSource(material);
            // On PC the compiled variants show which textures are bound; one no variant binds is never read, declared or not (a feature compiled out,
            // or a slot for other render pipelines, such as lilToon's _BaseMap). Animation cannot change keywords, so the variants are fixed, but for
            // one keyword lilToon turns on during the upload, after this: its Multi shaders get hue and gradation when an animation changes them.
            bool late = material.shader.name.Substring(material.shader.name.LastIndexOf('/') + 1).Contains("Multi") &&
                (animated == null || animated("_MainTexHSVG") || animated("_MainGradationStrength"));
            HashSet<string> bound = null;
            // _ST, _TexelSize and HDR decode values come from the same saved entry: none may be read either.
            string[] Uses(string name) => new[] { name, name + "_ST", name + "_TexelSize", name + "_HDR" };
            var asked = new List<string[]>(); // Every name NeverBound will be asked about: the compiled check answers only these.
            bool Unbound(string name) => audited || NeverBound(name);
            bool NeverBound(string name)
            {
                if (!GeneratedTargetValidator.IsStandalone || SkinnedMeshMerger.Broken(material.shader)) return false;
                if (late && (name == "_MainColorAdjustMask" || name == "_MainGradationTex")) return false;
                if (bound == null) bound = VertexStreamStripper.Uniforms(material, asked) ?? new HashSet<string> { null };
                return !bound.Contains(null) && !Uses(name).Any(bound.Contains);
            }
            var kept = SlotsOfFallback(material, renamed);
            bool Candidate(string name, Object texture) => texture && (!(kept.Contains(name) || fallback == null || fallback.Contains(name)) || errorShader);
            using (var serialized = new SerializedObject(material))
            {
                var textures = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                for (int i = 0; textures != null && i < textures.arraySize; i++)
                {
                    var entry = textures.GetArrayElementAtIndex(i);
                    string name = entry.FindPropertyRelative("first").stringValue;
                    if (Candidate(name, entry.FindPropertyRelative("second.m_Texture").objectReferenceValue) && !errorShader && !switchedOff.Contains(name) &&
                        (material.shader.FindPropertyIndex(name) >= 0 || !audited)) asked.Add(Uses(name));
                }
                for (int i = 0; textures != null && i < textures.arraySize; i++)
                {
                    var entry = textures.GetArrayElementAtIndex(i);
                    string name = entry.FindPropertyRelative("first").stringValue;
                    var texture = entry.FindPropertyRelative("second.m_Texture").objectReferenceValue;
                    if (!texture || (kept.Contains(name) || fallback == null || fallback.Contains(name)) && !errorShader) continue; // Without its shader the material is broken for everyone; nothing is kept for the fallback.
                    if (errorShader || switchedOff.Contains(name) ||
                        (material.shader.FindPropertyIndex(name) < 0 ? Unbound(name) : NeverBound(name))) stale.Add(name);
                }
            }
            return stale;
        }

        // lilToon 2.3.4 feature switches and textures only read inside them (lil_common_frag.hlsl: Main2nd 740-814, Main3rd 836-910, matcaps
        // 1517-1636, rim 1643-1757, backlight 1233-1267, glitter 1758-1807, emission 1815-1955; no other include samples these slots).
        private static readonly (string Switch, string[] Textures)[] LilToonSwitchedTextures =
        {
            ("_UseMain2ndTex", new[] { "_Main2ndTex", "_Main2ndBlendMask", "_Main2ndDissolveMask", "_Main2ndDissolveNoiseMask" }),
            ("_UseMain3rdTex", new[] { "_Main3rdTex", "_Main3rdBlendMask", "_Main3rdDissolveMask", "_Main3rdDissolveNoiseMask" }),
            ("_UseMatCap", new[] { "_MatCapTex", "_MatCapBlendMask", "_MatCapBumpMap" }),
            ("_UseMatCap2nd", new[] { "_MatCap2ndTex", "_MatCap2ndBlendMask", "_MatCap2ndBumpMap" }),
            ("_UseRim", new[] { "_RimColorTex" }),
            ("_SSAO", new[] { "_SSAOMask" }), // lilSSAO only (see VertexStreamStripper.AuditedLilSsao); lilToon has no _SSAO.
            ("_UseBacklight", new[] { "_BacklightColorTex" }),
            ("_UseGlitter", new[] { "_GlitterColorTex", "_GlitterShapeTex" }),
            ("_UseEmission", new[] { "_EmissionMap", "_EmissionBlendMask", "_EmissionGradTex" }),
            ("_UseEmission2nd", new[] { "_Emission2ndMap", "_Emission2ndBlendMask", "_Emission2ndGradTex" }),
            ("_UseRimShade", new[] { "_RimShadeMask" }), // lilGetRimShade: sampled only inside if(_UseRimShade) (lil_common_frag.hlsl 1202-1213).
        };

        private static readonly string[] OutlineTextures = { "_OutlineTex", "_OutlineWidthMask", "_OutlineVectorTex" };

        // Keywords Unity keeps on the material that its shader does not declare (never compiled).
        internal static HashSet<string> InvalidKeywords(Material material)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            // Toon Standard's features are keywords the fallback copies from the material.
            var fallback = ToonStandardFallbackNames(material);
            if (fallback == null || fallback.Count > 0) return names;
            using (var serialized = new SerializedObject(material))
            {
                var invalid = serialized.FindProperty("m_InvalidKeywords");
                for (int i = 0; invalid != null && i < invalid.arraySize; i++) names.Add(invalid.GetArrayElementAtIndex(i).stringValue);
            }
            // Without a fallback tag VRChat looks for these two to tell a cutout or transparent material.
            if (material.GetTag("VRCFallback", false, "").Length == 0) names.ExceptWith(new[] { "_ALPHATEST_ON", "_ALPHABLEND_ON" });
            return names;
        }
    }
}
