using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Mochie Standard, Standard Lite and Standard Mobile (StandardInput.cginc). All read through _DefaultSampler's sampler state. InitializeUVs:
    // ScaleOffsetRotateScrollUV(uv[set], ST, rotation, scroll) = rotate(uv) * ST.xy + ST.zw + frac(time * scroll):
    // - uv0.xy (_UVMain*, _MainTex_ST): base colour, normal, metallic, roughness, occlusion, packed and emission maps.
    // - _DetailMask, _EmissionMask, _AlphaMask: own set, rotation, scroll and ST.
    // - uv0.zw (_UVDetail*, _DetailMainTex_ST) through _DefaultDetailSampler: detail maps (SampleDetailTexture). Standard 2.13's shadow pass also
    //   reads the detail packed map at uv0.xy (2.14.1 reads uv0.zw), so that map unions both.
    // Modeled: mesh UV sets without rotation or scroll. Stochastic, triplanar, supersampled and parallax sampling move or widen lookups: retained.
    // Audited on Standard 2.13 and 2.14.1 (Mochie Unity Shaders 1.77.1), channels also on 2.14.2 (1.78); shader names do not tell them apart, so
    // every rule holds for all. Gated on the inspector's version label (see VersionLabel): only 2.13 and 2.14.x; older releases and an unreadable
    // label retain every texture.
    // Crop basis (TextureCropper): audited on 2.14.2 (Mochie Unity Shaders 1.78.0); every 2.14.x is accepted (owner decision, 2026-11-13: 2.14.0,
    // 2.14.1 and other 2.14 patch releases unaudited). Release read from Mochie.StandardEditor's versionLabel ("v2.14.2"): _MochieMaterialVersion
    // exists only from 2.14.2 (17800). Class or field missing or renamed: no basis (fails closed). Every path above is exactly uv * ST. The ST is
    // read elsewhere only by triplanar and parallax (refused above) and alpha mip rescaling, which reads _MainTex_TexelSize/_AlphaMask_TexelSize
    // (CutoutAlpha, _ALPHATEST_ON only): a cutout material with _MipMapRescaling on keeps every texture.
    internal sealed class MochieStandardAdapter : ITextureSamplingAdapter
    {
        private const string Id = "mochie-standard-v1";
        private static readonly string[] Shaders = { "Mochie/Standard", "Mochie/Standard Lite", "Mochie/Standard Mobile" };
        private static readonly string[] ModeKeywords = { "_STOCHASTIC_ON", "_TRIPLANAR_ON", "_SUPERSAMPLING_ON", "_PARALLAX_ON" };
        private static readonly string[] DetailModeKeywords = { "_STOCHASTIC_DETAIL_ON", "_TRIPLANAR_DETAIL_ON", "_SUPERSAMPLING_DETAIL_ON" };
        private static readonly Dictionary<string, TextureSemantics> Primary = new Dictionary<string, TextureSemantics>(StringComparer.Ordinal)
        {
            { "_MainTex", TextureSemantics.Color }, { "_EmissionMap", TextureSemantics.Color }, { "_NormalMap", TextureSemantics.Normal },
            { "_MetallicMap", TextureSemantics.Data }, { "_RoughnessMap", TextureSemantics.Data },
            { "_OcclusionMap", TextureSemantics.Data }, { "_PackedMap", TextureSemantics.Data },
            // 2.14.1 specular workflow (SampleSpecularMap); 2.13 has no such property.
            { "_SpecGlossMap", TextureSemantics.Data }
        };
        private static readonly Dictionary<string, TextureSemantics> Details = new Dictionary<string, TextureSemantics>(StringComparer.Ordinal)
        {
            { "_DetailMainTex", TextureSemantics.Color }, { "_DetailNormalMap", TextureSemantics.Normal }, { "_DetailMetallicMap", TextureSemantics.Data },
            { "_DetailRoughnessMap", TextureSemantics.Data }, { "_DetailOcclusionMap", TextureSemantics.Data }, { "_DetailPackedMap", TextureSemantics.Data }
        };

        // StandardInput.cginc (2.13, 2.14.1): metallic .g in the surface, .r in the shadow pass (a float taking a float4); roughness and occlusion
        // .g; emission only .rgb (lighting and meta); packed map at the metallic, roughness and occlusion channels (height only with parallax,
        // retained).
        private static TextureChannels PrimaryChannels(Material material, string property)
        {
            switch (property)
            {
                case "_MetallicMap": return TextureChannels.R | TextureChannels.G;
                case "_RoughnessMap": case "_OcclusionMap": return TextureChannels.G;
                case "_EmissionMap": return TextureChannels.RGB;
                case "_PackedMap": return Channel(material, "_MetallicChannel") | Channel(material, "_RoughnessChannel") | Channel(material, "_OcclusionChannel");
                case "_MainTex": return MainReadsAlpha(material) ? TextureChannels.All : TextureChannels.RGB;
                default: return TextureChannels.All;
            }
        }

        // IS_TRANSPARENT (StandardDefines.cginc) gates every main alpha read (surface, shadow, picking). _AlphaSource 1 (alpha mask) or 2 (vertex
        // colour) replaces the alpha before use, except in Standard Mobile.
        private static bool MainReadsAlpha(Material material)
        {
            if (ShaderAdapterRegistry.FallbackReadsAlpha(material)) return true;
            if (!material.IsKeywordEnabled("_ALPHATEST_ON") && !material.IsKeywordEnabled("_ALPHABLEND_ON") && !material.IsKeywordEnabled("_ALPHAPREMULTIPLY_ON"))
                return false;
            float source = material.HasProperty("_AlphaSource") ? MaterialInputs.Float(material, "_AlphaSource") : 0;
            return material.shader.name == "Mochie/Standard Mobile" || (source != 1 && source != 2);
        }

        // Detail maps: base colour RGB, scalar maps R (float4 truncated); alpha only as the "Alpha" blend weight of BlendColorsAlpha /
        // BlendScalarsAlpha (blend type 1, an int cast of the float). The packed map is read at the three selected channels in surface and shadow
        // pass, and at its alpha too under that blend (2.14.2).
        private static TextureChannels DetailChannels(Material material, string property)
        {
            switch (property)
            {
                case "_DetailMainTex": return TextureChannels.RGB | BlendAlpha(material, "_DetailMainTexBlend");
                case "_DetailMetallicMap": return TextureChannels.R | BlendAlpha(material, "_DetailMetallicBlend");
                case "_DetailRoughnessMap": return TextureChannels.R | BlendAlpha(material, "_DetailRoughnessBlend");
                case "_DetailOcclusionMap": return TextureChannels.R | BlendAlpha(material, "_DetailOcclusionBlend");
                // 2.14.2 blends each packed channel with BlendScalarsAlpha(..., detailPackedMap.a): Alpha blend (1) on any of the three also reads
                // the map's alpha (surface and shadow pass).
                case "_DetailPackedMap": return Channel(material, "_DetailMetallicChannel") | Channel(material, "_DetailRoughnessChannel") | Channel(material, "_DetailOcclusionChannel") |
                    BlendAlpha(material, "_DetailMetallicBlend") | BlendAlpha(material, "_DetailRoughnessBlend") | BlendAlpha(material, "_DetailOcclusionBlend");
                default: return TextureChannels.All;
            }
        }

        private static TextureChannels BlendAlpha(Material material, string blend)
        {
            if (!material.HasProperty(blend)) return TextureChannels.A;
            float value = MaterialInputs.Float(material, blend);
            return value == Mathf.Round(value) && value != 1 ? 0 : TextureChannels.A;
        }
        // Mask texture -> UV property prefix and channel selector.
        private static readonly Dictionary<string, (string uv, string channel)> Masks = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            { "_DetailMask", ("_UVDetailMask", "_DetailMaskChannel") },
            { "_EmissionMask", ("_UVEmissionMask", "_EmissionMaskChannel") },
            { "_AlphaMask", ("_UVAlphaMask", "_AlphaMaskChannel") }
        };

        // Assigned by the inspector to every material; none read at a texture's tiling/offset (2.13 and 2.14 sources): sampler swatches at a
        // constant, _DFG by view angle and roughness, _WindNoiseTex by world position, _NoiseTexSSR by screen position, rain maps at raw UV *
        // _RainScale (their one use of _MainTex_ST is under _PARALLAX_ON, refused above).
        private static readonly HashSet<string> DefaultSlots = new HashSet<string>(StringComparer.Ordinal)
            { "_DefaultSampler", "_DefaultDetailSampler", "_DFG", "_WindNoiseTex", "_NoiseTexSSR", "_RainSheet", "_DropletMask" };

        public bool Matches(Material material) => material.shader && Array.IndexOf(Shaders, material.shader.name) >= 0;

        public SamplingDescription Describe(Material material, string property)
        {
            var stale = ShaderAdapterRegistry.StaleProperty(Id, material, property);
            if (stale != null) return stale;
            if (!IsSupportedLabel(VersionLabel()))
                return Unsupported("Only Mochie Standard 2.13 and 2.14 are supported, and Mochie's version label reads " +
                    (VersionLabel() ?? "nothing readable") + "; original retained.");
            foreach (string keyword in ModeKeywords)
                if (material.IsKeywordEnabled(keyword))
                    return Unsupported(keyword + " moves or widens texture lookups; original retained.");

            if (Primary.TryGetValue(property, out var semantics))
                return Path(material, semantics, PrimaryChannels(material, property), "_UVMain", "_MainTex");
            if (Masks.TryGetValue(property, out var mask))
                return Path(material, TextureSemantics.Data, Channel(material, mask.channel), mask.uv, property);
            if (Details.TryGetValue(property, out var detail))
            {
                foreach (string keyword in DetailModeKeywords)
                    if (material.IsKeywordEnabled(keyword))
                        return Unsupported(keyword + " moves or widens detail lookups; original retained.");
                var detailPath = Path(material, detail, DetailChannels(material, property), "_UVDetail", "_DetailMainTex", "_DefaultDetailSampler");
                if (property != "_DetailPackedMap" || !detailPath.Supported) return detailPath;
                var shadowPath = Path(material, detail, detailPath.Channels, "_UVMain", "_MainTex", "_DefaultDetailSampler");
                if (!shadowPath.Supported) return shadowPath;
                detailPath.Paths.AddRange(shadowPath.Paths);
                return detailPath;
            }
            var unsupported = Unsupported("Unverified Mochie Standard texture property; original retained.");
            unsupported.ReadsNoOtherTransform = DefaultSlots.Contains(property);
            return unsupported;
        }

        private static SamplingDescription Path(Material material, TextureSemantics semantics, TextureChannels channels, string uv, string stProperty,
            string samplerProperty = "_DefaultSampler")
        {
            float set = MaterialInputs.Float(material, uv + "Set");
            if (set != Mathf.Round(set) || set < 0 || set > 4) return Unsupported(uv + "Set is not a mesh UV set; original retained.");
            if (MaterialInputs.Float(material, uv + "Rotation") != 0) return Unsupported(uv + "Rotation rotates the UVs; original retained.");
            var scroll = MaterialInputs.Vector(material, uv + "Scroll");
            if (scroll.x != 0 || scroll.y != 0) return Unsupported(uv + "Scroll moves sampling over time; original retained.");
            var sampler = material.HasProperty(samplerProperty) ? material.GetTexture(samplerProperty) : null;
            bool croppable = CropAudited() && (!material.IsKeywordEnabled("_ALPHATEST_ON") ||
                material.HasProperty("_MipMapRescaling") && MaterialInputs.Float(material, "_MipMapRescaling") == 0);
            // Cropping is proven on PC builds only (ShaderAdapterRegistry.CropBasisAllowed).
            bool basis = croppable && ShaderAdapterRegistry.CropBasisAllowed;
            return new SamplingDescription { AdapterId = Id, Supported = true, Semantics = semantics, Channels = channels,
                CropReason = !CropAudited() ? "Mochie Standard cropping covers 2.14 only, and Mochie's version label could not be read as a 2.14 release"
                    : !ShaderAdapterRegistry.CropBasisAllowed ? "Mochie Standard cropping is proven on PC builds only; original retained on this target."
                    : null,
                Paths = new List<SamplingPath> { new SamplingPath { UvChannel = (int)set, Scale = MaterialInputs.Scale(material, stProperty),
                    Offset = MaterialInputs.Offset(material, stProperty), SamplerTexture = sampler, FixedRepeat = !sampler,
                    Label = "Mochie " + uv + " UV", Basis = basis ? stProperty : null, Dependencies = basis ? new[] { stProperty } : null } } };
        }

        // Mochie's inspector label ("v2.14.2"), read once per domain; null: Mochie.StandardEditor or versionLabel missing, renamed or
        // unconstructible.
        private static bool labelRead;
        private static string versionLabel;
        private static string VersionLabel()
        {
            if (!labelRead)
            {
                labelRead = true;
                try
                {
                    var editor = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Mochie.StandardEditor")).FirstOrDefault(t => t != null);
                    var field = editor?.GetField("versionLabel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                    if (field != null && field.FieldType == typeof(string))
                        versionLabel = field.GetValue(Activator.CreateInstance(editor)) as string;
                }
                catch (Exception) { versionLabel = null; }
            }
            return versionLabel;
        }

        // Audited: Standard 2.13 and 2.14.x (2.14.0 may label itself "v2.14"). Older (2.7-2.11.1 in the past year) and unreadable labels are retained
        // (fails closed).
        internal static bool IsSupportedLabel(string label) => label != null && System.Text.RegularExpressions.Regex.IsMatch(label, @"\Av2\.1[34](\.\d+)?\z");
        // Standard 2.14.x, the line the crop basis covers (class comment).
        internal static bool IsCropLabel(string label) => label != null && System.Text.RegularExpressions.Regex.IsMatch(label, @"\Av2\.14(\.\d+)?\z");
        internal static bool CropAudited() => IsCropLabel(VersionLabel());

        private static TextureChannels Channel(Material material, string property)
        {
            // A missing selector float reads as 0 (channel R), too narrow; widen like Orels does.
            if (!material.HasProperty(property)) return TextureChannels.All;
            float value = MaterialInputs.Float(material, property);
            return value == 0 ? TextureChannels.R : value == 1 ? TextureChannels.G : value == 2 ? TextureChannels.B
                : value == 3 ? TextureChannels.A : TextureChannels.All;
        }

        private static SamplingDescription Unsupported(string reason) => ShaderAdapterRegistry.Unsupported(Id, reason);
    }
}
