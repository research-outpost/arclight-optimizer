using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Accepted: shader_master_label Poiyomi 9.x.x-11.x.x, locked or unlocked (owner decision: versions other than the audited ones are supported
    // unaudited). Model by layout: with the global _UVSettings* stage Toon 10.0.22, without it 9.x, audited from Pro 9.3.64 (9.3.67 Toon shares its
    // raw-UV0 and Repeat-sampler rules). Toon 8.1 has its own model and only the releases that were read (see Fields81). Fur entries add the Lil Fur
    // paths. Audited: every Toon 10.0.22 entry and Pro 9.3.64. Missing sampling controls retain the texture.
    // Lil Fur (10.0.22): UVs interpolated inside each triangle, _FurMask read at raw UV0 in the geometry stage; the fur fragment resets poiMesh.uv to
    // raw mesh UVs after lighting setup, so later lookups skip global UV tiling/offset and backface shift.
    // Crop basis (TextureCropper): audited on the installed Toon 10.0.29, 9.3.67 and 11.0.43 sources, every entry. Each CropAudited field's
    // <field>_ST and <field>_TexelSize appear only in poiUV(poiMesh.uv[<field>UV], <field>_ST) for its own lookup, except: the 10.0 and 11.0 glitter
    // colour map takes its mip level from plain UV0 (uncropped while glitter is on); _MainTex_ST is read by Video Effects screen UVs
    // (_VideoEffectsEnable), _MainTex_TexelSize by pixel mode (already refused) and sharpened alpha-to-coverage (main texture uncropped). Basis only
    // for 10.0.x, 9.3.x and 11.0.x labels, fragment mesh-UV paths with the field's own ST, identity global UV stage, no backface shift, no fur; never
    // for locked shaders (Thry may bake the _ST into the code).
    internal sealed class PoiyomiAdapter : ITextureSamplingAdapter
    {
        private const string Id = "poiyomi-toon-static-v2";
        private const string ProId = "poiyomi-9x-static-v2";
        private const string VersionReason = "Poiyomi 9.x-11.x shaders and the public Toon 8.1 releases are supported; this shader is labelled as neither. Original retained.";
        private static HashSet<string> Set(string fields) => new HashSet<string>(fields.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        internal static readonly HashSet<string> ModeledFields = Set(
            "_MainTex _BumpMap _AlphaMask _MainColorAdjustTexture _MainTintTexture _Bump2ndMap _Bump2ndScaleMask _BentNormalMap " +
            "_DetailMask _DetailTex _DetailNormalMap _BackFaceTexture _BackFaceMask _RGBMask _RGBAMetallicMaps _RGBASmoothnessMaps " +
            "_RedTexture _GreenTexture _BlueTexture _AlphaTexture _RgbNormalR _RgbNormalG _RgbNormalB _RgbNormalA _DecalMask " +
            "_LightingAOMaps _LightingDetailShadowMaps _LightingShadowMasks _LightDataSDFMap _ShadowColorTex _Shadow2ndColorTex _Shadow3rdColorTex " +
            "_ShadowStrengthMask _ShadowBorderMask _MultilayerMathBlurMap _1st_ShadeMap _2nd_ShadeMap _SkinThicknessMap _ClothMetallicSmoothnessMap " +
            "_SDFShadingTexture _AnisoColorMap _MatcapMask _Matcap2Mask _Matcap3Mask _Matcap4Mask _CubeMapMask _Set_RimLightMask _RimMask _RimTex _RimColorTex " +
            "_Set_Rim2LightMask _Rim2Mask _Rim2Tex _Rim2ColorTex _DepthRimMask _SSSThicknessMap _MochieMetallicMaps _AnisotropyMap _ClearCoatMaps " +
            "_RimEnviroMask _HighColor_Tex _Set_HighColorMask _SmoothnessTex _MetallicGlossMap _ReflectionColorTex _BacklightColorTex " +
            "_OutlineMask _OutlineTexture _DepthBulgeMask _DissolveNoiseTexture _DissolveToTexture _DissolveDetailNoise _DissolveMask _FlipbookMask _FlipbookMask1 " +
            "_EmissionMask _EmissionMap _EmissionMask1 _EmissionMap1 _EmissionMask2 _EmissionMap2 _EmissionMask3 _EmissionMap3 " +
            "_GlitterColorMap _GlitterMask _PathingMap _PathingColorMap _MirrorTexture _DepthMask _DepthTexture _ParallaxInternalMapMask " +
            "_VideoMaskTexture _VoronoiNoise _VoronoiMask _TruchetMask _ALDecalColorMask _VertexManipulationHeightMask _LookAtMask _VertexGlitchingMask _UzumoreMask _VertexBasicsMask " +
            "_GlobalMaskTexture0 _GlobalMaskTexture1 _GlobalMaskTexture2 _GlobalMaskTexture3 _DistortionMask _DistortionFlowTexture _DistortionFlowTexture1 _Heightmask _PPMask " +
            "_GrabPassBlendMap _FurMask _FurNoiseMask " +
            // Read at poiUV(poiMesh.uv[<field>UV], <field>_ST), panned, through the _MainTex sampler (audited 2026-11-16 on every 11.0.43 Toon and
            // Pro entry; _AnisotropyDirectionMap/_ContactShadowsMask on 10.0.28). _AnisotropyDirectionMap is on 10.0 and 11.0, _ContactShadowsMask on
            // Pro only, the rest 11.0 only. Exception: _PathingMaskMap has a fixed _linear_repeat sampler (see Repeat).
            "_AnisotropyDirectionMap _OutlineEmissionMap _ContactShadowsMask _PathingMaskMap _PoiPBRMaskMap " +
            "_BacklightColorTex__1 _RGBAAOMaps _SSAOMask _ConstellationMask " +
            // Custom matcap normal maps: every 10.0.22 entry samples them only in calculateNormal, at poiUV(poiMesh.uv[<UV>], _ST) panned, main
            // sampler; only the matcap lookup after it is view-dependent.
            "_Matcap0NormalMap _Matcap1NormalMap _Matcap2NormalMap _Matcap3NormalMap");
        internal static readonly HashSet<string> ProModeledFields = BuildProModeledFields();
        // Own _ST read only for the field's own mesh-UV lookup (audit: class comment).
        internal static readonly HashSet<string> CropAudited = Set(
            "_MainTex _1st_ShadeMap _2nd_ShadeMap _ALDecalColorMask _AlphaMask _AnisoColorMap _AnisotropyMap _BackFaceMask _BackFaceTexture " +
            "_BacklightColorTex _Bump2ndMap _Bump2ndScaleMask _BumpMap _ClearCoatMaps _ClothMetallicSmoothnessMap _CubeMapMask _DecalMask _DepthMask " +
            "_DepthRimMask _DetailMask _DetailNormalMap _DetailTex _DissolveMask _DissolveNoiseTexture _DissolveToTexture _DistortionFlowTexture " +
            "_DistortionFlowTexture1 _FlipbookMask _GlitterColorMap _GlitterMask _GlobalMaskTexture0 _GlobalMaskTexture1 _GlobalMaskTexture2 " +
            "_GlobalMaskTexture3 _GrabPassBlendMap _HighColor_Tex _LightDataSDFMap _LightingAOMaps _LightingDetailShadowMaps _LightingShadowMasks " +
            "_MainColorAdjustTexture _MainTintTexture _Matcap2Mask _Matcap3Mask _Matcap4Mask _MatcapMask _MetallicGlossMap _MirrorTexture " +
            "_MochieMetallicMaps _MultilayerMathBlurMap _OutlineTexture _PPMask _ParallaxInternalMapMask _PathingColorMap _PathingMap " +
            "_RGBAMetallicMaps _RGBASmoothnessMaps _RGBMask _ReflectionColorTex _Rim2ColorTex _Rim2Mask _Rim2Tex _RimColorTex _RimMask _RimTex " +
            "_SSSThicknessMap _Set_HighColorMask _Set_Rim2LightMask _Set_RimLightMask _Shadow2ndColorTex _Shadow3rdColorTex _ShadowColorTex " +
            "_ShadowStrengthMask _SkinThicknessMap _SmoothnessTex _VideoMaskTexture _VoronoiMask _VoronoiNoise " +
            // Audited 2026-11-16 on 11.0.43 (and 10.0.28 for the two older fields): _ST read only by the field's own poiUV(poiMesh.uv[<field>UV],
            // <field>_ST), no _TexelSize read.
            "_AnisotropyDirectionMap _OutlineEmissionMap _ContactShadowsMask _PathingMaskMap _PoiPBRMaskMap _BacklightColorTex__1");
        private static readonly HashSet<string> Normals = Set("_IridescenceNormalMap _BumpMap _Bump2ndMap _BentNormalMap _DetailNormalMap _RgbNormalR _RgbNormalG _RgbNormalB _RgbNormalA " +
            "_Matcap0NormalMap _Matcap1NormalMap _Matcap2NormalMap _Matcap3NormalMap");
        private static readonly HashSet<string> Repeat = Set("_LightDataSDFMap _ShadowBorderMask _SmoothnessTex _MetallicGlossMap _ReflectionColorTex _OutlineMask _DepthBulgeMask _DissolveDetailNoise _PathingMap _VertexManipulationHeightMask _LookAtMask _VertexGlitchingMask _UzumoreMask _VertexBasicsMask _Heightmask _FurMask _FurNoiseMask " +
            // 11.0 samples the pathing mask through its own _linear_repeat sampler, not _MainTex's.
            "_PathingMaskMap");
        private static readonly HashSet<string> ProRepeat = BuildProRepeat();
        private static readonly HashSet<string> VertexOnly = Set("_DepthBulgeMask _VertexManipulationHeightMask _LookAtMask _VertexGlitchingMask _UzumoreMask _VertexBasicsMask");
        private static readonly HashSet<string> VertexAndFragment = Set("_OutlineMask _DissolveNoiseTexture _DissolveDetailNoise");
        private static readonly HashSet<string> Raw = Set("_RimEnviroMask _DistortionMask");
        // 9.3.67 Lil Fur also reads [NoScaleOffset] _FurMask at raw UV0, Repeat sampler. 9.3 Pro Fur and World Fur have a UV selector for it: read
        // like any other field (see AddPath).
        private static readonly HashSet<string> ProRawUv0 = Set("_SmoothnessTex _MetallicGlossMap _ReflectionColorTex _FurMask");
        private static readonly string[] Colors = { "Red", "Green", "Blue", "Alpha" };
        // 10.x: every sample site in all seven Toon 10.0.22 entries takes a fixed swizzle. Other fields read the whole texel or a channel picked by a
        // material value; 9.x was not audited for channels: all channels kept.
        private static readonly Dictionary<string, TextureChannels> ToonChannels = new Dictionary<string, TextureChannels>(StringComparer.Ordinal)
        {
            { "_Bump2ndScaleMask", TextureChannels.R }, { "_SkinThicknessMap", TextureChannels.R }, { "_SDFShadingTexture", TextureChannels.R },
            { "_SmoothnessTex", TextureChannels.R }, { "_MetallicGlossMap", TextureChannels.R }, { "_DissolveNoiseTexture", TextureChannels.R },
            { "_DissolveMask", TextureChannels.R }, { "_VertexGlitchingMask", TextureChannels.R },
            { "_DetailMask", TextureChannels.R | TextureChannels.G }, { "_LightDataSDFMap", TextureChannels.R | TextureChannels.G },
            // _BacklightColorTex not listed: from Toon 10.0.26 its alpha is read (backlightAmount * backlightColor.a).
            { "_DetailTex", TextureChannels.RGB },
            { "_GlitterColorMap", TextureChannels.RGB }, { "_DepthTexture", TextureChannels.RGB },
            // Checked on all seven Toon 10.0.23 entries: detail noise, fur noise .r, shadow strength mask .r only, specular map into a half3, blur
            // map .r/.g/.b, border mask .r/.g/.b/.rgb/.rgbr, flow textures .xy.
            { "_DissolveDetailNoise", TextureChannels.R }, { "_FurNoiseMask", TextureChannels.R }, { "_ShadowStrengthMask", TextureChannels.R },
            { "_HighColor_Tex", TextureChannels.RGB }, { "_MultilayerMathBlurMap", TextureChannels.RGB },
            { "_DistortionFlowTexture", TextureChannels.R | TextureChannels.G }, { "_DistortionFlowTexture1", TextureChannels.R | TextureChannels.G },
            // Anisotropy: .rg, a tangent-space direction; outline emission: colour times .rgb (both 10.0.28 and 11.0.43); constellation mask: .r
            // only.
            { "_AnisotropyDirectionMap", TextureChannels.R | TextureChannels.G }, { "_OutlineEmissionMap", TextureChannels.RGB },
            { "_ConstellationMask", TextureChannels.R },
        };
        // Only sample site in every Toon 10.0.22 entry is tex[<channel property>]: one channel chosen by a material value (0-3 = R, G, B, A).
        // Material values are read through MaterialInputs, so animating them is checked like any sampling input.
        private static readonly Dictionary<string, string> SelectedChannel = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "_BackFaceMask", "_BackFaceMaskChannel" }, { "_CubeMapMask", "_CubeMapMaskChannel" },
            { "_Set_RimLightMask", "_Set_RimLightMaskChannel" }, { "_Set_Rim2LightMask", "_Set_Rim2LightMaskChannel" },
            { "_DepthRimMask", "_DepthRimMaskChannel" }, { "_RimEnviroMask", "_RimEnviroChannel" },
            { "_Set_HighColorMask", "_Set_HighColorMaskChannel" }, { "_DepthBulgeMask", "_DepthBulgeMaskChannel" },
            { "_FlipbookMask", "_FlipbookMaskChannel" }, { "_FlipbookMask1", "_FlipbookMaskChannel1" },
            { "_EmissionMask", "_EmissionMaskChannel" }, { "_EmissionMask1", "_EmissionMask1Channel" },
            { "_EmissionMask2", "_EmissionMask2Channel" }, { "_EmissionMask3", "_EmissionMask3Channel" },
            { "_GlitterMask", "_GlitterMaskChannel" }, { "_DepthMask", "_DepthMaskChannel" },
            { "_ParallaxInternalMapMask", "_ParallaxInternalMapMaskChannel" }, { "_VideoMaskTexture", "_VideoMaskTextureChannel" },
            { "_VoronoiNoise", "_VoronoiNoiseChannel" }, { "_VoronoiMask", "_VoronoiMaskChannel" },
            { "_TruchetMask", "_TruchetMaskChannel" }, { "_VertexManipulationHeightMask", "_VertexManipulationHeightMapChannel" },
            { "_UzumoreMask", "_UzumoreMaskChannel" }, { "_Heightmask", "_HeightmaskChannel" }, { "_DistortionMask", "_DistortionMaskChannel" },
            // Pro entries only; 11.0 keeps every channel except the fields in ElevenChannels.
            { "_ContactShadowsMask", "_ContactShadowsMaskChannel" }, { "_SSAOMask", "_SSAOMaskChannel" },
        };

        // 9.x Toon, and Pro 9.3 (see NineChannelsRead): every sample site in the installed 9.0, 9.1 and 9.3 Toon entries (Toon, Two Pass, Early
        // Outline, Grab Pass, World, Lil Fur) takes .r alone. Other shader names keep every channel (locked ones keep the name): Pro 9.0-9.2 not
        // audited, and SPS-patched copies hide their origin.
        private static readonly Dictionary<string, TextureChannels> NineToonChannels = new Dictionary<string, TextureChannels>(StringComparer.Ordinal)
            { { "_SkinThicknessMap", TextureChannels.R }, { "_DissolveMask", TextureChannels.R }, { "_SmoothnessTex", TextureChannels.R } };
        // 9.3 Toon only (audited 2026-11-16 on all seven 9.3.67 Toon entries; same lookup lines in 9.3.63 and 9.3.64): every sample site swizzles the
        // sample itself, so no other channel reaches the shader. _RimEnviroMask is read only as tex[_RimEnviroChannel].
        private static readonly Dictionary<string, TextureChannels> NineThreeToonChannels = new Dictionary<string, TextureChannels>(StringComparer.Ordinal)
        {
            { "_AlphaMask", TextureChannels.R }, { "_DissolveNoiseTexture", TextureChannels.R }, { "_MetallicGlossMap", TextureChannels.R },
            { "_SDFShadingTexture", TextureChannels.R }, { "_DetailMask", TextureChannels.R | TextureChannels.G },
            { "_LightDataSDFMap", TextureChannels.R | TextureChannels.G }, { "_DetailTex", TextureChannels.RGB },
            { "_BacklightColorTex", TextureChannels.RGB }, { "_GlitterColorMap", TextureChannels.RGB }, { "_DepthTexture", TextureChannels.RGB },
            { "_FurNoiseMask", TextureChannels.R },
        };

        // Pro 9.3 (audited 2026-11-16 on all eighteen 9.3.67 Pro entries, Geom/Tessellated/Particle/Fur included) reads the fields of
        // NineToonChannels and NineThreeToonChannels with the same fixed swizzle: shares both sets. Pro 9.0-9.2 not audited.
        private static TextureChannels NineChannelsRead(Material material, string version, string property)
        {
            bool nineThree = version.StartsWith("9.3.", StringComparison.Ordinal);
            bool toon = material.shader.name.IndexOf("Poiyomi Toon", StringComparison.Ordinal) >= 0;
            bool pro = nineThree && material.shader.name.IndexOf("Poiyomi Pro", StringComparison.Ordinal) >= 0;
            if (!toon && !pro) return TextureChannels.All;
            if (NineToonChannels.TryGetValue(property, out var read)) return read;
            if (!nineThree) return TextureChannels.All;
            if (NineThreeToonChannels.TryGetValue(property, out read)) return read;
            if (property == "_RimEnviroMask")
                return material.HasProperty("_RimEnviroChannel") ? ChannelOf(Number(material, "_RimEnviroChannel")) : TextureChannels.All;
            return TextureChannels.All;
        }

        // 11.x masks pass through PoiMaskLevels4, which keeps every channel: All, unless every sample site swizzles the sample itself. Audited
        // 2026-11-16 on all 27 entries of 11.0.43; only Pro's Triple Outline entry (refused in Describe) has an outline emission site that reads the
        // whole texel.
        private static readonly Dictionary<string, TextureChannels> ElevenChannels = new Dictionary<string, TextureChannels>(StringComparer.Ordinal)
        {
            { "_AnisotropyDirectionMap", TextureChannels.R | TextureChannels.G }, { "_LightDataSDFMap", TextureChannels.R | TextureChannels.G },
            { "_ConstellationMask", TextureChannels.R }, { "_DissolveDetailNoise", TextureChannels.R }, { "_DissolveNoiseTexture", TextureChannels.R },
            { "_MetallicGlossMap", TextureChannels.R }, { "_SDFShadingTexture", TextureChannels.R }, { "_SkinThicknessMap", TextureChannels.R },
            { "_SmoothnessTex", TextureChannels.R },
            { "_DepthTexture", TextureChannels.RGB }, { "_DetailTex", TextureChannels.RGB }, { "_GlitterColorMap", TextureChannels.RGB },
            { "_OutlineEmissionMap", TextureChannels.RGB },
        };

        private static TextureChannels ElevenChannelsRead(Material material, string property)
        {
            if (ElevenChannels.TryGetValue(property, out var read)) return read;
            // One channel chosen by a material value, as on 10.x.
            if (property == "_VoronoiNoise") return Pick(material, "_VoronoiNoiseChannel", false, false);
            if (property == "_VertexManipulationHeightMask") return Pick(material, "_VertexManipulationHeightMapChannel", false, false);
            if (property == "_SSAOMask") return Pick(material, "_SSAOMaskChannel", false, false);
            return TextureChannels.All;
        }

        // Checked on all seven Toon 10.0.23 entries: channels picked by several material values. Raw: tex[<selector>] (0-3, else undefined). Clamped:
        // tex[min(<selector>, 3)]. Guarded: read only while the selector is below 4.
        private static readonly Dictionary<string, string[]> RawSelectors = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            { "_AnisotropyMap", new[] { "_AnisotropyMapChannel" } },
            { "_MatcapMask", new[] { "_MatcapMaskChannel", "_MatcapMaskSmoothnessChannel" } },
            { "_Matcap2Mask", new[] { "_Matcap2MaskChannel", "_Matcap2MaskSmoothnessChannel" } },
            { "_Matcap3Mask", new[] { "_Matcap3MaskChannel", "_Matcap3MaskSmoothnessChannel" } },
            { "_Matcap4Mask", new[] { "_Matcap4MaskChannel", "_Matcap4MaskSmoothnessChannel" } },
            { "_OutlineMask", new[] { "_OutlineMaskChannel", "_OutlineZOffsetChannel" } },
            { "_PPMask", new[] { "_PPMaskChannel", "_PPHueOffsetMask" } },
            { "_FurMask", new[] { "_FurAlphaChannel", "_FurLengthChannel" } },
        };
        private static readonly Dictionary<string, string[]> ClampedSelectors = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            { "_MochieMetallicMaps", new[] { "_MochieMetallicMapsMetallicChannel", "_MochieMetallicMapsRoughnessChannel", "_MochieMetallicMapsReflectionMaskChannel", "_MochieMetallicMapsSpecularMaskChannel" } },
            { "_ClearCoatMaps", new[] { "_ClearCoatMapsClearCoatMaskChannel", "_ClearCoatMapsRoughnessChannel", "_ClearCoatMapsReflectionMaskChannel", "_ClearCoatMapsSpecularMaskChannel" } },
        };
        private static readonly Dictionary<string, string[]> GuardedSelectors = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            // decalMask = channel > 3 ? 1 : mask; then mask[min(channel, 3)], per decal 0-3.
            { "_DecalMask", new[] { "_Decal0MaskChannel", "_Decal1MaskChannel", "_Decal2MaskChannel", "_Decal3MaskChannel" } },
            { "_GrabPassBlendMap", new[] { "_GrabRefractionMaskChannel", "_GrabBlurMaskChannel", "_GrabColorMaskChannel", "_GrabAlphaMaskChannel", "_GrabPixelMaskChannel", "_GrabRampMaskChannel" } },
        };
        // lerp(1, tex.<c>, strength) per channel: at strength 0 the channel does not matter.
        private static readonly Dictionary<string, string[]> WeightedChannels = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            { "_LightingAOMaps", new[] { "_LightDataAOStrength" } },
            { "_LightingDetailShadowMaps", new[] { "_LightingDetailShadowStrength", "_LightingAddDetailShadowStrength" } },
            { "_LightingShadowMasks", new[] { "_LightingShadowMaskStrength" } },
            // poiSampleMask: r * strength.x, then lerp(mask, blend(mask, g/b/a), strength.y/z/w).
            { "_AlphaMask", new[] { "_AlphaMask" } },
        };

        private static TextureChannels Pick(Material material, string selector, bool clamped, bool guarded)
        {
            if (!material.HasProperty(selector)) return TextureChannels.All;
            float value = Number(material, selector);
            if (guarded && value >= 4) return 0;
            if (value != Mathf.Floor(value) || value < 0) return TextureChannels.All;
            if (value > 3) return clamped || guarded ? TextureChannels.A : TextureChannels.All;
            return ChannelOf(value);
        }

        // On when the material lacks it: a version without the switch is not assumed to skip the read.
        private static bool Toggle(Material material, string property) => !material.HasProperty(property) || Number(material, property) != 0;

        private static TextureChannels Weighted(Material material, string prefix)
        {
            TextureChannels read = 0;
            foreach (var (suffix, channel) in new[] { ("R", TextureChannels.R), ("G", TextureChannels.G), ("B", TextureChannels.B), ("A", TextureChannels.A) })
                if (!material.HasProperty(prefix + suffix) || Number(material, prefix + suffix) != 0) read |= channel;
            return read;
        }

        private static TextureChannels ToonChannelsRead(Material material, string property)
        {
            if (ToonChannels.TryGetValue(property, out var fixedRead)) return fixedRead;
            if (RawSelectors.TryGetValue(property, out var raw)) return raw.Aggregate((TextureChannels)0, (read, s) => read | Pick(material, s, false, false));
            if (ClampedSelectors.TryGetValue(property, out var clamped)) return clamped.Aggregate((TextureChannels)0, (read, s) => read | Pick(material, s, true, false));
            if (GuardedSelectors.TryGetValue(property, out var guarded)) return guarded.Aggregate((TextureChannels)0, (read, s) => read | Pick(material, s, false, true));
            if (WeightedChannels.TryGetValue(property, out var weights)) return weights.Aggregate((TextureChannels)0, (read, p) => read | Weighted(material, p));
            // Vertex effects index an eight-entry array: texture R, G, B, A, then vertex colour R, G, B, A (no texture read).
            if (property == "_VertexBasicsMask")
            {
                TextureChannels read = 0;
                foreach (string basics in new[] { "_VertexBasicsMaskChannel", "_VertexManipulationHeightMaskChannel", "_VertexBarrelMaskChannel",
                    "_VertexSphereMaskChannel", "_VertexTornadoMaskChannel", "_VertexWindMaskChannel", "_VertexRoundingMaskChannel" })
                {
                    if (!material.HasProperty(basics)) return TextureChannels.All;
                    float value = Number(material, basics);
                    if (value != Mathf.Floor(value) || value < 0 || value > 7) return TextureChannels.All;
                    if (value <= 3) read |= ChannelOf(value);
                }
                return read;
            }
            // Cloth map: G always (cloth mask); R times _ClothMetallic, B times _ClothReflectance, A times _ClothSmoothness.
            if (property == "_ClothMetallicSmoothnessMap")
                return TextureChannels.G | (Toggle(material, "_ClothMetallic") ? TextureChannels.R : 0) |
                    (Toggle(material, "_ClothReflectance") ? TextureChannels.B : 0) | (Toggle(material, "_ClothSmoothness") ? TextureChannels.A : 0);
            // Look-at mask: each channel only in its own enabled branch, scaled by that colour's alpha.
            if (property == "_LookAtMask")
            {
                TextureChannels read = 0;
                foreach (var (color, channel) in new[] { ("Red", TextureChannels.R), ("Green", TextureChannels.G), ("Blue", TextureChannels.B), ("Alpha", TextureChannels.A) })
                    if ((!material.HasProperty("_LookAt" + color + "MaskEnabled") || Number(material, "_LookAt" + color + "MaskEnabled") >= 0.5f) &&
                        Toggle(material, "_LookAt" + color + "Alpha")) read |= channel;
                return read;
            }
            // .r/.g/.b/.rgb in every 10.x entry. From Toon 10.0.26 "Packed RGBA" (_ShadowBorderMaskMode 1) also reads .a, weighted by lerp(1, .a,
            // _ShadowBorderMaskStrengthA). Older versions have neither property, which counts as on: alpha kept.
            if (property == "_ShadowBorderMask")
                return TextureChannels.RGB | (Toggle(material, "_ShadowBorderMaskMode") && Toggle(material, "_ShadowBorderMaskStrengthA") ? TextureChannels.A : 0);
            // Rim masks: tex[<channel>] plus .a as the bias.
            if (property == "_RimMask" || property == "_Rim2Mask")
                return TextureChannels.A | Pick(material, property == "_RimMask" ? "_RimMaskChannel" : "_Rim2MaskChannel", false, false);
            // Shade maps: .rgb always; .a as a shadow mask when its toggle is on. The second map becomes lerp(second, first, _Use_1stAs2nd), so the
            // first's alpha also reaches the second's shadow mask.
            if (property == "_1st_ShadeMap")
                return TextureChannels.RGB | (Toggle(material, "_Use_1stShadeMapAlpha_As_ShadowMask") ||
                    Toggle(material, "_Use_1stAs2nd") && Toggle(material, "_Use_2ndShadeMapAlpha_As_ShadowMask") ? TextureChannels.A : 0);
            if (property == "_2nd_ShadeMap")
                return TextureChannels.RGB | (Toggle(material, "_Use_2ndShadeMapAlpha_As_ShadowMask") ? TextureChannels.A : 0);
            if (SelectedChannel.TryGetValue(property, out string selector))
                return material.HasProperty(selector) ? ChannelOf(Number(material, selector)) : TextureChannels.All;
            // Every main-texture read is followed by mainTexture.a = max(mainTexture.a, _MainIgnoreTexAlpha): alpha unused at 1 or more. (The
            // video-pixelate resample skips that line; unsupported above.)
            if (property == "_MainTex" && ShaderAdapterRegistry.FallbackReadsAlpha(material)) return TextureChannels.All;
            if (property == "_MainTex" && material.HasProperty("_MainIgnoreTexAlpha") && Number(material, "_MainIgnoreTexAlpha") >= 1)
                return TextureChannels.RGB;
            if (property == "_MainTex" && ForcedOpaque(material)) return TextureChannels.RGB;
            return TextureChannels.All;
        }

        // Every non-fur pass of every Toon 10.0.22 entry ends with alpha = _AlphaForceOpaque ? 1 : alpha (_AlphaForceOpaque2 for the Two Pass second
        // pass) before output, blending, clipping or fog. Before that, main alpha changes colour only through premultiply, lilToon-style reflection
        // transparency, video effects and the Grab Pass blend. Lil Fur passes skip the force line and keep main alpha. Pro's SSAO darkens colour by
        // lerp(1, alpha, _SSAOAlphaFade).
        private static bool ForcedOpaque(Material material)
        {
            if (IsFur(material) || IsEntry(material, "Grab", "_GrabPassBlendMap")) return false;
            if ((On(material, "_SSAOEnabled") || material.IsKeywordEnabled("POI_SSAO")) && Number(material, "_SSAOAlphaFade") != 0) return false;
            foreach (string force in new[] { "_AlphaForceOpaque", "_AlphaForceOpaque2" })
                if (material.HasProperty(force) && Number(material, force) == 0) return false;
            if (!material.HasProperty("_AlphaForceOpaque") || On(material, "_AlphaPremultiply") || On(material, "_VideoEffectsEnable"))
                return false;
            bool reflection = On(material, "_StylizedSpecular") || material.IsKeywordEnabled("POI_STYLIZED_StylizedSpecular");
            return !(reflection && Number(material, "_ReflectionApplyTransparency") >= 0.5f);
        }

        // SPS-patched copies are named by hash, so an entry is also known by a property only it declares (checked on every installed 9.3, 10.0 and
        // 11.0 entry). Of the fur entries only Lil Fur declares _FurNoiseMask.
        private static bool IsEntry(Material material, string name, string property) =>
            material.HasProperty(property) || material.shader.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
        private static bool IsFur(Material material) => IsEntry(material, "Fur", "_FurMask");

        // Outside 0-3 is undefined and keeps every channel.
        internal static TextureChannels ChannelOf(float index) =>
            index == 0 ? TextureChannels.R : index == 1 ? TextureChannels.G : index == 2 ? TextureChannels.B : index == 3 ? TextureChannels.A : TextureChannels.All;
        // What differs between the audited sampling layouts.
        private sealed class Layout
        {
            internal string Id;
            internal HashSet<string> Fields, Repeat, VertexAndFragment, RawUv0;
            internal Func<string, string> Excluded;
            internal HashSet<string> OwnSampler = Set("");
            internal bool GlobalUv, PbrMaskRepeat, ColorLayers = true;
        }
        // 10.x (audited: Toon 10.0.22 entries): global _UVSettings* stage.
        private static readonly Layout Toon10 = new Layout { Id = Id, Fields = ModeledFields, Repeat = Repeat,
            VertexAndFragment = VertexAndFragment, RawUv0 = Set(""), Excluded = ExcludedReason, GlobalUv = true };
        // 9.x (audited: Pro 9.3.64; 9.3.67 Toon matches): no global stage, raw-UV0 Repeat fields, Repeat PBR masks.
        private static readonly Layout NineX = new Layout { Id = ProId, Fields = ProModeledFields, Repeat = ProRepeat,
            VertexAndFragment = Set("_OutlineMask"), RawUv0 = ProRawUv0, Excluded = ProExcludedReason, PbrMaskRepeat = true };

        // Toon 8.1 (audited 2026-12-25: every entry of the eight public releases, each lookup and each UV write in all passes). Like 9.x no global UV
        // stage. Differences:
        // - No field merges a colour layer's tiling; all fragment fields but _PathingMap and _Heightmask use _MainTex's sampler.
        // - The three masks a vertex stage reads (the outline's in the fragment stage too) use their own file's sampler.
        // - _MirrorTexture ignores its tiling before 8.1.162 (see Describe).
        // - Parallax replaces its UV channel at every strength (see Displaced).
        // Left out, read at generated coordinates: matcaps, ramps, decals, glitter shapes, glyphs, parallax maps, video grids.
        private static readonly HashSet<string> Fields81 = Set(
            "_MainTex _BumpMap _ClippingMask _MainColorAdjustTexture _DetailMask _DetailTex _DetailNormalMap _BackFaceTexture _BackFaceMask _RGBMask " +
            "_RedTexture _GreenTexture _BlueTexture _AlphaTexture _RgbNormalR _RgbNormalG _RgbNormalB _RgbNormalA _DecalMask " +
            "_GlobalMaskTexture0 _GlobalMaskTexture1 _GlobalMaskTexture2 _GlobalMaskTexture3 _LightingAOMaps _LightingDetailShadowMaps _LightingShadowMasks " +
            "_MultilayerMathBlurMap _ShadowColorTex _Shadow2ndColorTex _Shadow3rdColorTex _1st_ShadeMap _2nd_ShadeMap _SkinThicknessMap " +
            "_ClothMetallicSmoothnessMap _SDFShadingTexture _AnisoColorMap _MatcapMask _Matcap2Mask _Matcap3Mask _Matcap4Mask _CubeMapMask " +
            "_Matcap0NormalMap _Matcap1NormalMap _Matcap2NormalMap _Matcap3NormalMap _RimTex _RimMask _Set_RimLightMask _RimColorTex " +
            "_Rim2Tex _Rim2Mask _Set_Rim2LightMask _Rim2ColorTex _SSSThicknessMap _MochieMetallicMaps _ClearCoatMaps _RimEnviroMask _HighColor_Tex " +
            "_Set_HighColorMask _BacklightColorTex _DissolveToTexture _DissolveNoiseTexture _DissolveDetailNoise _DissolveMask _FlipbookMask " +
            "_EmissionMap _EmissionMask _EmissionMap1 _EmissionMask1 _EmissionMap2 _EmissionMask2 _EmissionMap3 _EmissionMask3 " +
            "_GlitterColorMap _GlitterMask _PathingMap _PathingColorMap _MirrorTexture _DepthMask _DepthTexture _IridescenceMask _IridescenceNormalMap " +
            "_PPMask _ParallaxInternalMapMask _VideoMaskTexture _ALDecalColorMask _DistortionMask _DistortionFlowTexture _DistortionFlowTexture1 _Heightmask " +
            "_OutlineTexture _OutlineMask _GrabPassBlendMap _VertexManipulationHeightMask _DepthBulgeMask");
        private static readonly Layout Toon81 = new Layout { Id = "poiyomi-8.1-static-v1", Fields = Fields81, Repeat = Set("_PathingMap _Heightmask"),
            OwnSampler = Set("_OutlineMask _VertexManipulationHeightMask _DepthBulgeMask"), VertexAndFragment = Set(""), RawUv0 = Set(""),
            Excluded = ExcludedReason, ColorLayers = false };
        // Every lookup of these swizzles the sample itself.
        private static readonly Dictionary<string, TextureChannels> Channels81 = new Dictionary<string, TextureChannels>(StringComparer.Ordinal)
        {
            { "_ClippingMask", TextureChannels.R }, { "_SkinThicknessMap", TextureChannels.R }, { "_SDFShadingTexture", TextureChannels.R },
            { "_DissolveMask", TextureChannels.R }, { "_DissolveNoiseTexture", TextureChannels.R }, { "_DetailMask", TextureChannels.R | TextureChannels.G },
            { "_DetailTex", TextureChannels.RGB }, { "_GlitterColorMap", TextureChannels.RGB }, { "_BacklightColorTex", TextureChannels.RGB },
            { "_DepthTexture", TextureChannels.RGB },
        };
        // Public releases and their entry names (9.0 ships 8.1.167 under Old Versions). Pro 8.1 was never public, so nobody read it: another label or
        // name keeps every texture, and so does an SPS copy, whose name hides the entry.
        private static readonly HashSet<string> Releases81 = Set("8.1.156 8.1.160 8.1.161 8.1.162 8.1.163 8.1.165 8.1.166 8.1.167");
        private static readonly System.Text.RegularExpressions.Regex Entry81 = new System.Text.RegularExpressions.Regex(
            @"\A(?:Hidden/Locked/)?\.poiyomi/(?:Poiyomi 8\.1|Old Versions/8\.1)/Poiyomi (?:Toon|Toon Outline|Toon Outline Early|Toon Early Z|(?:Toon )?World|(?:Toon )?Grab Pass)(?:/[0-9a-f]{32})?\z");
        private static bool Is81(string version) => version.StartsWith("8.1.", StringComparison.Ordinal);

        private static HashSet<string> BuildProModeledFields()
        {
            var fields = new HashSet<string>(ModeledFields, StringComparer.Ordinal);
            fields.ExceptWith(Set("_BentNormalMap _Bump2ndMap _Bump2ndScaleMask _DepthRimMask _FlipbookMask1 _MainTintTexture _VertexGlitchingMask _UzumoreMask " +
                "_Matcap0NormalMap _Matcap1NormalMap _Matcap2NormalMap _Matcap3NormalMap")); // Matcap normals: audited in 10.x only.
            fields.UnionWith(Set("_SSAOMask _SSAOColorMap _ConstellationMask"));
            return fields;
        }

        private static HashSet<string> BuildProRepeat()
        {
            var repeat = new HashSet<string>(Repeat, StringComparer.Ordinal);
            // Pro samples dissolve detail noise with the main texture sampler.
            repeat.Remove("_DissolveDetailNoise");
            // These Pro properties explicitly use sampler_trilinear_repeat.
            repeat.UnionWith(Set("_RGBMask _RedTexture _GreenTexture _BlueTexture _AlphaTexture _RgbNormalR _RgbNormalG _RgbNormalB _RgbNormalA _RGBAMetallicMaps _RGBASmoothnessMaps"));
            return repeat;
        }

        // SPS-patched copies are named by hash; the version label still marks them as Poiyomi. SPS changes only vertex positions, so sampling is the
        // underlying shader's.
        public bool Matches(Material material) => material.shader &&
            (material.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0 ||
             SpsLilToonAdapter.IsSps(material.shader) && !SpsLilToonAdapter.HasLilToonInventory(material) && Version(material.shader) != null);

        public SamplingDescription Describe(Material material, string property)
        {
            // Toon 10.0.29 added URP entries (".poiyomi/Poiyomi Toon URP", "... URP Grab Pass", "... URP + Lil Fur", "... URP World"; locked copies
            // keep the name). Not audited; avatars use the built-in pipeline.
            if (material.shader.name.IndexOf("Poiyomi Toon URP", StringComparison.Ordinal) >= 0)
                return Unsupported("Poiyomi URP entries are not audited; original retained.");
            // Pro "Triplanar Projection" (10.0.28) replaces poiMesh.uv[0] with an object-space projection: nothing is read at mesh UVs (audited
            // 2026-11-16).
            if (IsEntry(material, "Triplanar Projection", "_TriplanarMode"))
                return Unsupported("Poiyomi Triplanar Projection samples at projected positions, not mesh UVs; original retained.");
            // Pro 11 "Triple Outline" compiles POI_OUTLINE_LAYERS: each layer reads its own UV, tiling and mask selectors.
            if (IsEntry(material, "Triple Outline", "_EnableOutlineLayer1"))
                return Unsupported("Poiyomi Triple Outline layers are not modeled; original retained.");
            // Pro "Particle" and "Two Pass Particle" spawn quads showing the whole 0-1 square, wherever the mesh's UVs lie.
            if (IsEntry(material, "Particle", "_ParticleDensity"))
                return Unsupported("Poiyomi Particle quads show the whole texture, not the mesh's UV area; original retained.");
            if (material.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal))
                return DescribeLocked(material, property);
            string version = Version(material.shader);
            if (version == null) return Unsupported(VersionReason);
            bool fur = IsFur(material);
            var layout = Is81(version) ? Toon81 : material.shader.FindPropertyIndex("_UVSettingsTiling0") >= 0 ? Toon10 : NineX;
            string id = layout.Id + "/" + version;
            if (!layout.Fields.Contains(property))
                return ShaderAdapterRegistry.FallbackSlot(id, material, property, CropBasis(material, version, "_MainTex", fur) != null) ??
                    Unsupported(id, layout.Excluded(property));
            bool eleven = version.StartsWith("11.", StringComparison.Ordinal);
            try
            {
                if (eleven) Eleven(material, property);
                // Pro "Geometric Dissolve" up to 10.x gives its pyramid's tip _GeoDissolveUV's coordinate (a world or local position, or another mesh
                // UV) as UV0; 11.x the triangle's UV0 centre.
                else if (Number(material, "_GeoDissolveShapeType") != 0 && Number(material, "_GeoDissolveUV") != 0)
                    throw new InvalidOperationException("Geometric Dissolve pyramids read UV0 at the dissolve coordinate.");
                if (property == "_MainTex" && (On(material, "_MainPixelMode") || On(material, "_VideoPixelateToResolution")))
                    throw new InvalidOperationException("Main texture pixel/grid sampling is not modeled.");
                if (property.StartsWith("_EmissionMap", StringComparison.Ordinal) &&
                    On(material, "_EmissionCenterOutEnabled" + property.Substring("_EmissionMap".Length)))
                    throw new InvalidOperationException("Emission center-out sampling is view-dependent.");
                if ((property == "_ShadowBorderMask" || property == "_LightDataSDFMap") && On(material, property + "LOD"))
                    throw new InvalidOperationException("Forced sampling LOD can read beyond the protected texel region.");
                if (property == "_VertexBasicsMask" && On(material, "_VertexWindEnabled"))
                    throw new InvalidOperationException("Vertex wind samples the basics mask through world-space noise.");
                if (property == "_SSAOColorMap" && On(material, "_SSAOAsRamp"))
                    throw new InvalidOperationException("SSAO color ramp mode samples this texture with a generated ramp coordinate.");
                string uv = property == "_VertexBasicsMask" ? "VertexBasicsMaskUV" : property == "_FlipbookMask1" ? "_FlipbookMaskUV1" :
                    property == "_BacklightColorTex__1" ? "_BacklightColorTexUV__1" : property + "UV";
                string pan = property == "_VertexBasicsMask" ? "_VertexBasicsMaskUVPan" : property == "_FlipbookMask1" ? "_FlipbookMaskPan1" :
                    property == "_BacklightColorTex__1" ? "_BacklightColorTexPan__1" : property + "Pan";
                // 11.x reads the environment-rim and distortion masks through their own tiling/offset (10.x: raw).
                bool raw = Raw.Contains(property) && !eleven || property == "_MirrorTexture" && layout == Toon81 && string.CompareOrdinal(version, "8.1.162") < 0;
                Vector4 st = raw ? new Vector4(1, 1, 0, 0) : TextureST(material, property);
                // 11.x "Use Main Texture UV" rim colour: poiUV(POI_PAN_UV(poiUV(uv[_MainTexUV], _MainTex_ST), _MainTexPan), own ST). Also reads
                // _MainTex_ST, so no crop basis: rewriting both STs would apply this crop on top of the main texture's own.
                bool foreignSt = false;
                if (eleven && (property == "_RimColorTex" && On(material, "_RimUseMainTexUV") || property == "_Rim2ColorTex" && On(material, "_Rim2UseMainTexUV")))
                {
                    if (Moving(material, "_MainTexPan")) throw new InvalidOperationException("The rim colour follows the panning main texture UV.");
                    Vector4 main = TextureST(material, "_MainTex");
                    st = new Vector4(main.x * st.x, main.y * st.y, main.z * st.x + st.z, main.w * st.y + st.w);
                    uv = "_MainTexUV";
                    foreignSt = true;
                }
                string layer = layout.ColorLayers ? Layer(property) : null;
                if (layer != null) st = Merge(st, Vector(material, "_RGBA" + layer + "ScaleOffset"));
                var paths = new List<SamplingPath>();
                // One packed AO mask read per colour region: each enabled region takes its own channel and merges the region's layer offset into the
                // lookup, with its own UV/pan/stochastic when Custom Sampling is on. The field's own ST alone would under-cover the area: no generic
                // path.
                if (property == "_RGBAAOMaps")
                {
                    bool any = false;
                    foreach (var (colour, channel) in new[] { ("Red", TextureChannels.R), ("Green", TextureChannels.G), ("Blue", TextureChannels.B), ("Alpha", TextureChannels.A) })
                    {
                        if (!Toggle(material, "_RGBA" + colour + "Enable")) continue;
                        if (material.HasProperty("_RGBA" + colour + "AOStrength") && Number(material, "_RGBA" + colour + "AOStrength") <= 0) continue;
                        any = true;
                        bool custom = On(material, "_RGBA" + colour + "AOCustomSampling");
                        AddPath(material, layout, property, paths,
                            custom ? "_RGBA" + colour + "AOUV" : uv, custom ? "_RGBA" + colour + "AOPan" : pan,
                            custom ? "_RGBA" + colour + "AOStochastic" : property + "Stochastic",
                            Merge(custom ? Vector(material, "_RGBA" + colour + "AOScaleOffset") : st, Vector(material, "_RGBA" + colour + "ScaleOffset")),
                            false, layout.Repeat.Contains(property), fur);
                    }
                    // No region enabled: nothing is read, but the field's own lookup still keeps its texels.
                    if (!any) AddPath(material, layout, property, paths, uv, pan, property + "Stochastic", st, false, layout.Repeat.Contains(property), fur);
                }
                else
                    AddPath(material, layout, property, paths, uv, pan, property + "Stochastic", st, VertexOnly.Contains(property), layout.Repeat.Contains(property), fur,
                        layer == null && !raw && !foreignSt ? CropBasis(material, version, property, fur) : null);
                if (layout.VertexAndFragment.Contains(property))
                    AddPath(material, layout, property, paths, uv, pan, null, st, true, true, fur);
                // 9.3 Lil Fur strands read the main texture at raw UV0 whatever _MainTexUV selects.
                if (fur && !layout.GlobalUv && property == "_MainTex" && material.HasProperty("_FurNoiseMask") && paths[0].UvChannel != 0)
                    paths.Add(new SamplingPath { UvChannel = 0, Scale = paths[0].Scale, Offset = paths[0].Offset,
                        FixedRepeat = paths[0].FixedRepeat, SamplerTexture = paths[0].SamplerTexture, Label = "Poiyomi fur raw UV0" });
                if (fur && property == "_FurMask")
                    paths.Add(new SamplingPath { UvChannel = 0, Scale = new Vector2(st.x, st.y), Offset = new Vector2(st.z, st.w),
                        FixedRepeat = true, Label = "Poiyomi fur length raw UV0" });
                if (property == "_SDFShadingTexture")
                {
                    foreach (var path in paths.ToArray())
                        paths.Add(new SamplingPath { UvChannel = path.UvChannel, Scale = new Vector2(-path.Scale.x, path.Scale.y),
                            Offset = new Vector2(-path.Offset.x, path.Offset.y), SamplerTexture = path.SamplerTexture,
                            FixedRepeat = path.FixedRepeat, Label = "SDF flipped U" });
                }
                if (property.StartsWith("_GlobalMaskTexture", StringComparison.Ordinal) && On(material, property + "Split"))
                    foreach (string channel in new[] { "G", "B", "A" })
                        AddPath(material, layout, property, paths, uv, property + "SplitPan_" + channel, null,
                            Vector(material, property + "SplitTilingOffset_" + channel), false, false, fur);
                if (property == "_MochieMetallicMaps" && On(material, "_PBRSplitMaskSample"))
                    AddPath(material, layout, property, paths, "_MochieMetallicMasksUV", "_MochieMetallicMasksPan", "_PBRSplitMaskStochastic",
                        Vector(material, "_PBRMaskScaleTiling"), false, false, fur);
                if (property == "_RGBAMetallicMaps" || property == "_RGBASmoothnessMaps")
                    foreach (string color in Colors)
                        if (On(material, "_RGBA" + color + "PBRSplitMaskSample"))
                            AddPath(material, layout, property, paths, "_RGBA" + color + "PBRUV", "_RGBA" + color + "PBRMasksPan",
                                "_RGBA" + color + "PBRSplitMaskStochastic",
                                Merge(Vector(material, "_RGBA" + color + "PBRMaskScaleTiling"), Vector(material, "_RGBA" + color + "ScaleOffset")),
                                false, layout.PbrMaskRepeat, fur);
                return new SamplingDescription { AdapterId = id, Supported = true,
                    Semantics = Normals.Contains(property) ? TextureSemantics.Normal : TextureSemantics.Data, Paths = paths,
                    Channels = layout == Toon81 ? (Channels81.TryGetValue(property, out var read81) ? read81 : TextureChannels.All) :
                        eleven ? ElevenChannelsRead(material, property) : layout == Toon10 ? ToonChannelsRead(material, property) : NineChannelsRead(material, version, property),
                    // Last, to see every input read above. Clips written for the locked result animate a renamed property under its locked name.
                    MaterialInputsUnknown = MaterialInputs.Current.Any(input => IsRenamedAnimated(material, input)) };
            }
            catch (InvalidOperationException e)
            {
                var excluded = Unsupported(id, e.Message + " Original retained.");
                excluded.OverrideExcluded = e.Message.StartsWith("Matcap UV", StringComparison.Ordinal);
                return excluded;
            }
        }

        // Thry's locker generates a shader from the original source with every non-animated value baked in as the material's stored value, disabled
        // features stripped, and the original shader recorded in material tags: sampling is the original model with the stored values. Properties
        // marked animated stay real; renamed ones get a per-material name not mapped back here, so a lookup they steer is retained. The original
        // shader must be installed, and the locked code must carry a 9-11 label too. The two labels may differ (material shipped locked with another
        // release): accepted unaudited.
        private SamplingDescription DescribeLocked(Material material, string property)
        {
            string locked = Version(material.shader);
            if (locked == null) return Unsupported(VersionReason);
            if (Is81(locked)) return Describe81Locked(material, property, locked);
            var original = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(material.GetTag("OriginalShaderGUID", false, "")));
            if (!original || original.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) < 0 ||
                EntryName(material.GetTag("OriginalShader", false, "")) != EntryName(original.name))
                return Unsupported(NoOriginal);
            if (Version(original) is string version && Is81(version)) return Unsupported(Id + "/locked", VersionReason); // The code is another version's.
            return DescribeUnlocked(material, property, original);
        }

        private const string NoOriginal = "The locked Poiyomi material's original shader is not installed or could not be verified; original retained.";

        // The 8.1 locker saves the original shader's name, not its GUID, and keywords only from 8.1.160 on. The name must lead to exactly the release
        // the locked code is labelled with, there or where 9.0 moved it.
        private SamplingDescription Describe81Locked(Material material, string property, string version)
        {
            string name = material.GetTag("OriginalShader", false, "");
            var original = new[] { name, name.Replace("/Poiyomi 8.1/", "/Old Versions/8.1/") }.Select(Shader.Find).FirstOrDefault(s => s && Version(s) == version);
            if (!original || material.GetTag("OriginalKeywords", false, "").Length == 0 || !material.shader.name.StartsWith("Hidden/Locked/" + name + "/", StringComparison.Ordinal))
                return Unsupported(NoOriginal);
            return DescribeUnlocked(material, property, original);
        }

        // The 8.1.156 locker saves no keywords: its materials keep their textures (see Describe81Locked).
        internal static bool ReadsLocked(Shader shader) => Version(shader) != "8.1.156";

        private SamplingDescription DescribeUnlocked(Material material, string property, Shader original)
        {
            var copy = new Material(material) { shader = original };
            try
            {
                copy.shaderKeywords = material.GetTag("OriginalKeywords", false, "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var result = Describe(copy, property);
                result.AdapterId += "/locked";
                // The locker may bake <field>_ST into the code, where a rewritten material value is never read.
                foreach (var path in result.GetPaths()) { path.Basis = null; path.Dependencies = null; }
                if (result.Supported) result.CropReason = "a locked Poiyomi material, never cropped (the lock can bake tiling and offset into the shader)";
                // The locked shader reads a renamed property under its new name. The value under the old one is out of date once the locked material
                // is edited, and StaleTextureCleaner deletes it.
                if (result.MaterialInputsUnknown)
                    return Unsupported(result.AdapterId, "A sampling control of this locked Poiyomi material is renamed for animation, so its value is not known; original retained.");
                return result;
            }
            finally { UnityEngine.Object.DestroyImmediate(copy); }
        }

        // Installing a newer major version moves an entry to ".poiyomi/Old Versions/<x.y>/<entry>"; GUID and code stay.
        private static string EntryName(string name) => System.Text.RegularExpressions.Regex.Replace(name, @"Old Versions/[^/]+/", "");

        // "x.y.z" from a shader_master_label of Poiyomi 9.x.x-11.x.x or a public Toon 8.1 release, else null. 11.x follows the 10.x model with the
        // differences at Eleven (audited on 11.0.43, Pro and the Toon entries it bundles); no 12.x exists.
        internal static string Version(Shader shader)
        {
            int index = shader.FindPropertyIndex("shader_master_label");
            if (index < 0) return null;
            var match = System.Text.RegularExpressions.Regex.Match(shader.GetPropertyDescription(index), @"Poiyomi (\d+)\.(\d+)\.(\d+)");
            if (match.Success && match.Groups[1].Value == "8")
            {
                string release = match.Value.Substring("Poiyomi ".Length);
                return Releases81.Contains(release) && Entry81.IsMatch(shader.name) ? release : null;
            }
            return match.Success && int.TryParse(match.Groups[1].Value, out int major) && major >= 9 && major <= 11
                ? match.Groups[1].Value + "." + match.Groups[2].Value + "." + match.Groups[3].Value : null;
        }

        // Poiyomi 11 against the 10.x model, audited 2026-11-16 on 11.0.43 (all seven Toon and twenty Pro entries; Pro 11.0.50 was the newest release
        // then). UV construction (applyUVSettings, vertexUV, poiUV) and every other modeled lookup's UV are unchanged. Changed:
        // - most masks pass the whole texel through PoiMaskLevels4 (channels kept, see Describe);
        // - _RimEnviroMask and _DistortionMask apply their own _ST;
        // - _RimUseMainTexUV / _Rim2UseMainTexUV read the rim colour textures through the main UV (modeled in Describe);
        // - _ALDecalMaskSpace 1 reads the AudioLink decal mask in decal space;
        // - the outline texture adds an AudioLink offset and chrono scroll;
        // - Pro's _OutlineCurvatureUVs replaces poiMesh.uv[0] with a band coordinate in the outline pass;
        // - Pro "Triple Outline" adds outline layers (rejected in Describe).
        // Cropped on the same CropAudited fields as 10.x (audited 2026-11-16 on every 11.0.43 entry).
        private static void Eleven(Material m, string property)
        {
            // Curvature UVs act only in the outline pass and only with a curvature bake assigned (switch: the bake's width, 512-1280). With outlines
            // off that pass draws nothing: its vertex stage returns NaN, and a lock strips it.
            if (Number(m, "_OutlineCurvatureUVs") >= 0.5f && Number(m, "_EnableOutlines") >= 0.01f && CurvatureBaked(m))
                throw new InvalidOperationException("Outline curvature UVs replace UV0 in the outline pass.");
            if (property == "_ALDecalColorMask" && Number(m, "_ALDecalMaskSpace") >= 0.5f)
                throw new InvalidOperationException("The AudioLink decal mask follows the spectrum's coordinates.");
            if (property == "_OutlineTexture" && (Any(m, "_AudioLinkOutlineTextureOffset") || Any(m, "_AudioLinkOutlineTextureChronoSpeed")))
                throw new InvalidOperationException("AudioLink offsets or scrolls the outline texture.");
        }

        // The shader's outlineCurvatureBaked: bake 512-1280 texels wide, vertex count above zero (vertexId < count).
        private static bool CurvatureBaked(Material m) => Number(m, "_OutlineCurvatureVertexCount") > 0 && m.HasProperty("_OutlineCurvatureData") &&
            m.GetTexture("_OutlineCurvatureData") is Texture bake && bake && (bake.width == 512 || bake.width == 768 || bake.width == 1024 || bake.width == 1280);

        private static bool Any(Material m, string property)
        {
            if (!m.HasProperty(property)) return false;
            Vector4 v = Vector(m, property);
            return v.x != 0 || v.y != 0 || v.z != 0 || v.w != 0;
        }

        // Thry tags a property "<name>Animated" = "2" to rename it on lock, a texture's _ST with it; UV/Pan selectors are never renamed.
        private static bool IsRenamedAnimated(Material material, string input)
        {
            string name = input.EndsWith("_ST", StringComparison.Ordinal) ? input.Substring(0, input.Length - 3) : input;
            if (name.EndsWith("UV", StringComparison.Ordinal) || name.EndsWith("Pan", StringComparison.Ordinal)) return false;
            return material.GetTag(name + "Animated", false, "") == "2";
        }

        // The field whose own _ST the main lookup reads, when the class comment's crop audit covers it; else null.
        // 11.0 (audited 2026-11-16, every 11.0.43 Toon and Pro entry), like 10.0 and 9.3: no CropAudited field's _ST samples another texture, no
        // lookup reads another field's _ST; other uses are precomputed own-UV locals and the _MainTex mip-level/video/screen uses guarded below.
        // 8.1 (audited 2026-12-25, every entry of all eight releases): the same, also for its three fields without a newer name.
        private static string CropBasis(Material m, string version, string property, bool fur)
        {
            if (Is81(version))
                return !ShaderAdapterRegistry.CropBasisAllowed || !Fields81.Contains(property) ||
                    !CropAudited.Contains(property) && property != "_ClippingMask" && property != "_IridescenceMask" && property != "_IridescenceNormalMap" ||
                    property == "_MainTex" && (On(m, "_VideoEffectsEnable") || On(m, "_AlphaSharpenedA2C") && On(m, "_AlphaToCoverage")) ? null : property;
            if (fur || !CropAudited.Contains(property) || !(version.StartsWith("10.0.", StringComparison.Ordinal) ||
                version.StartsWith("9.3.", StringComparison.Ordinal) || version.StartsWith("11.0.", StringComparison.Ordinal)) ||
                !ShaderAdapterRegistry.CropBasisAllowed)
                return null;
            // From 10.0 the glitter colour map is sampled with the derivatives of plain UV0, not its own tiled UV: a crop would read a sharper mip
            // level.
            if (property == "_GlitterColorMap" && !version.StartsWith("9.3.", StringComparison.Ordinal) &&
                (On(m, "_GlitterEnable") || m.IsKeywordEnabled("_SUNDISK_SIMPLE"))) return null;
            if (property == "_MainTex" && (On(m, "_VideoEffectsEnable") || On(m, "_AlphaSharpenedA2C") && On(m, "_AlphaToCoverage"))) return null;
            return property;
        }

        // One selected mesh-UV lookup. 10.x then applies the global per-channel tiling/offset to fragment lookups; 9.x reads its raw-UV0 fields at
        // UV0 with a Repeat sampler. basis: set on the fragment path only while it is exactly raw UV * basis_ST (identity global stage, no backface
        // shift).
        private static void AddPath(Material m, Layout layout, string property, List<SamplingPath> paths, string uvProperty, string pan,
            string stochastic, Vector4 st, bool vertex, bool repeat, bool fur, string basis = null)
        {
            if (layout.RawUv0.Contains(property) && !(property == "_FurMask" && m.HasProperty(uvProperty)))
            {
                if (ParallaxDisplaces(m, 0))
                    throw new InvalidOperationException("Parallax displaces the sampled UV channel; original retained.");
                paths.Add(new SamplingPath { UvChannel = 0, FixedRepeat = true, Label = "Poiyomi raw UV0" });
                return;
            }
            // 9.3 Lil Fur has no selector for its noise: raw UV0.
            float selected = property == "_FurNoiseMask" && !m.HasProperty(uvProperty) ? 0 : Number(m, uvProperty, true);
            if (selected == 9) throw new InvalidOperationException("Matcap UV sampling is excluded even with Unsupported Shaders enabled.");
            if (selected < 0 || selected > 3 || selected != Mathf.Floor(selected))
                throw new InvalidOperationException(property + " requires mesh UV0-UV3; view, world, polar, distorted and screen-space UVs are not modeled.");
            int uv = (int)selected;
            if (Moving(m, pan) || On(m, stochastic)) throw new InvalidOperationException(property + " uses panning or stochastic sampling.");
            Vector2 scale = new Vector2(st.x, st.y), offset = new Vector2(st.z, st.w);
            Vector2 rawScale = scale, rawOffset = offset;
            if (!vertex)
            {
                if (layout.GlobalUv && (Moving(m, "_UVSettingsPan" + uv) || Number(m, "_UVSettingsRotate" + uv) != 0 || Number(m, "_UVSettingsAngle" + uv) != 0))
                    throw new InvalidOperationException("Poiyomi global UV rotation/panning is not modeled.");
                if (Displaced(m, layout, uv))
                    throw new InvalidOperationException("Parallax displaces the sampled UV channel; original retained.");
                if (layout.GlobalUv)
                {
                    Vector4 tiling = Vector(m, "_UVSettingsTiling" + uv), shift = Vector(m, "_UVSettingsOffset" + uv);
                    offset += Vector2.Scale(new Vector2(shift.x, shift.y), scale);
                    scale = Vector2.Scale(scale, new Vector2(tiling.x, tiling.y));
                    if (tiling.x != 1 || tiling.y != 1 || shift.x != 0 || shift.y != 0 || On(m, "_UVSettingsShiftBackfaceUV")) basis = null;
                }
            }
            else basis = null;
            // Fur and World Fur read their mask through MainTex's sampler, Lil Fur through a fixed Repeat one. They differ only while MainTex does
            // not repeat.
            if (property == "_FurMask" && !m.HasProperty("_FurNoiseMask") && m.GetTexture("_MainTex") is Texture main && main &&
                (main.wrapModeU != TextureWrapMode.Repeat || main.wrapModeV != TextureWrapMode.Repeat)) repeat = false;
            // Most fields borrow MainTex's sampler; the unassigned default white texture repeats.
            bool own = layout.OwnSampler.Contains(property);
            Texture sampler = repeat || own ? null : m.GetTexture("_MainTex");
            var path = new SamplingPath { UvChannel = uv, Scale = scale, Offset = offset,
                FixedRepeat = repeat || !sampler && !own, SamplerTexture = sampler, Label = vertex ? "Poiyomi vertex UV" : "Poiyomi mesh UV",
                Basis = basis, Dependencies = basis == null ? null : new[] { basis } };
            paths.Add(path);
            if (!vertex && layout.GlobalUv && On(m, "_UVSettingsShiftBackfaceUV"))
                paths.Add(new SamplingPath { UvChannel = uv, Scale = scale, Offset = offset + new Vector2(st.x, 0),
                    FixedRepeat = path.FixedRepeat, SamplerTexture = sampler, Label = "Poiyomi backface UV" });
            if (!vertex && fur && (rawScale != scale || rawOffset != offset))
                paths.Add(new SamplingPath { UvChannel = uv, Scale = rawScale, Offset = rawOffset,
                    FixedRepeat = path.FixedRepeat, SamplerTexture = sampler, Label = "Poiyomi fur raw mesh UV" });
        }

        private static string Layer(string property)
        {
            for (int i = 0; i < Colors.Length; i++)
                if (property == "_" + Colors[i] + "Texture" || property == "_RgbNormal" + "RGBA"[i]) return Colors[i];
            return null;
        }
        private static Vector4 Merge(Vector4 a, Vector4 b) => new Vector4(a.x * b.x, a.y * b.y, a.z + b.z, a.w + b.w);
        private static Vector4 TextureST(Material m, string p)
        {
            Vector2 s = MaterialInputs.Scale(m, p), o = MaterialInputs.Offset(m, p);
            return new Vector4(s.x, s.y, o.x, o.y);
        }
        private static Vector4 Vector(Material m, string p)
        {
            if (!m.HasProperty(p)) throw new InvalidOperationException("Missing Poiyomi sampling control: " + p);
            var v = MaterialInputs.Vector(m, p);
            if (float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z) || float.IsNaN(v.w) ||
                float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z) || float.IsInfinity(v.w))
                throw new InvalidOperationException("Non-finite Poiyomi sampling control: " + p);
            return v;
        }
        private static float Number(Material m, string p, bool required = false)
        {
            if (string.IsNullOrEmpty(p) || !m.HasProperty(p))
            {
                if (required) throw new InvalidOperationException("Missing Poiyomi UV selector: " + p);
                return 0;
            }
            int index = m.shader.FindPropertyIndex(p);
            float value = index >= 0 && m.shader.GetPropertyType(index) == UnityEngine.Rendering.ShaderPropertyType.Int
                ? MaterialInputs.Int(m, p) : MaterialInputs.Float(m, p);
            if (float.IsNaN(value) || float.IsInfinity(value)) throw new InvalidOperationException("Non-finite Poiyomi control: " + p);
            return value;
        }
        private static bool Moving(Material m, string p) => m.HasProperty(p) && (Vector(m, p).x != 0 || Vector(m, p).y != 0);
        // Parallax rewrites poiMesh.uv[_ParallaxUV] before the lookups through that channel: no longer at mesh UVs. Except at zero strength: 9.3 and
        // 10.x return early while parallaxStrength <= 0, 11.x computes depth = _HeightStrength * mask and returns baseUV at depth <= 0. A nonzero
        // strength displaces by heightOffset * strength * tan/max(|tan.z|, 0.001) (up to 1000x the strength on 9.3/10.x, 30x the depth on 11.x),
        // which no aligned crop cell could hold: retained rather than padded.
        private static bool ParallaxDisplaces(Material m, int uv) =>
            (On(m, "_PoiParallax") || m.IsKeywordEnabled("POI_PARALLAX")) && Number(m, "_HeightStrength") > 0 &&
            Number(m, "_ParallaxUV") == uv;
        // 8.1 writes the height map's own coordinate, tiling included, over the channel even at strength 0.
        private static bool Displaced(Material m, Layout layout, int uv) => layout == Toon81
            ? (On(m, "_PoiParallax") || m.IsKeywordEnabled("POI_PARALLAX")) && Number(m, "_ParallaxUV") == uv : ParallaxDisplaces(m, uv);
        private static bool On(Material m, string p) => Number(m, p) != 0;
        private static SamplingDescription Unsupported(string reason) => ShaderAdapterRegistry.Unsupported(Id, reason);
        internal static string ExcludedReason(string property)
        {
            if (property.IndexOf("matcap", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Matcap images/custom normal paths are retained; only modeled mesh-UV blend masks are supported.";
            if (property.Contains("Cube") || property.Contains("Fallback") || property.Contains("Array"))
                return "Cubemap and array textures cannot be represented by the PNG replacement pipeline.";
            if (property.Contains("LUT") || property.Contains("Ramp") || property.Contains("Curve") || property == "_MainGradationTex" || property == "_ClothDFG")
                return "Lookup/ramp/curve textures are not sampled through mesh UV coverage.";
            if (property.StartsWith("_DecalTexture", StringComparison.Ordinal))
                // A decal maps its whole texture inside the region its position, scale and rotation cover: every texel is sampled wherever it shows,
                // so cropping frees nothing (LowPoly audit, 2026-11-17). Rotation, parallax and per-hand modes only move the region. Do not word the
                // reason as a missing feature: it suggests a saving that does not exist.
                return "A decal maps its whole texture inside the region its placement covers, so no texel is unused and cropping cannot save anything; the original is kept.";
            if (property == "_FurVectorTex")
                return "Fur direction maps are tangent-space vector fields that require separate encoding validation; original retained.";
            if (property.StartsWith("_RNM", StringComparison.Ordinal))
                return "Bakery directional lightmaps are sampled at lightmap UVs; original retained.";
            return "Poiyomi procedural, derived-coordinate or unmodeled sampling path; original retained.";
        }

        private static string ProExcludedReason(string property)
        {
            if (property == "_UzumoreMask")
                return "This vertex mask uses fixed point/Clamp sampling that is not modeled; original retained.";
            if (property == "_DissolveEdgeGradient")
                return "Dissolve edge gradient is a lookup texture sampled with generated edge alpha coordinates; original retained.";
            if (property == "_TPS_BakedMesh" || property == "_OrificeData")
                return "Baked mesh/orifice data is shader-specific structured data rather than a mesh-UV image; original retained.";
            return ExcludedReason(property);
        }

        private static SamplingDescription Unsupported(string id, string reason) => new SamplingDescription
        {
            AdapterId = id,
            Supported = false,
            Reason = reason
        };
    }
}
