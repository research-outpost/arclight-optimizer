using System;
using System.Collections.Generic;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Sunao Shader 1.6.x (audited: 1.6.2), every entry. All passes (forward, outline, shadow caster) build their UV as uv0 * _MainTex_ST; with UV
    // animation and scrolling off, MainUV and SubUV are both that UV:
    // - _MainTex, _MetallicGlossMap (own samplers) and _SubTex, _AlphaMask, _OcclusionMap, _ShadeMask, _LightMask, _RimLitMask, _MatCapMask,
    //   _OutLineTexture (main texture's sampler) read it directly; the shadow caster reads _AlphaMask through its own sampler.
    // - _OutLineMask: at it, in the outline and shadow vertex stages (tex2Dlod, own sampler).
    // - _BumpMap: MixingTransformTex(SubUV, _MainTex_ST, _BumpMap_ST), the main transform twice, then its own.
    // - _EmissionMap, _EmissionMap2: MixingTransformTex(uv0, _MainTex_ST, own ST), own samplers; emission animation and scrolling must be off.
    // - Decals, parallax emission and matcaps move sampling off the mesh UVs: retained.
    // Crop basis (TextureCropper), audited on the 1.6.2 Cginc sources: the main UV feeds only texture lookups, except decal placement (SS_Decal.cginc
    // reads IN.uv while _DecalEnable is on), so with the decal off every fragment path that is exactly uv0 * _MainTex_ST names _MainTex. No
    // _TexelSize of these fields is read. No basis for the normal map (main transform twice) and the outline mask (vertex stages); emission maps only
    // while their own ST is identity.
    // Fur (audited 2026-11-16 on 1.6.2): its two non-fur passes and shadow caster build from the same Core/SC sources; the two fur passes
    // (SunaoShader_FR + SunaoShader_Geom) emit shells from edge midpoints of each triangle, so their UVs stay inside it (uv0 * _MainTex_ST, UV
    // animation guarded above). They read _FurMask with tex2Dlod at that UV (own sampler, MonoColor of .rgb). _FurShapeTex is read at frac(MainUV *
    // width) (a tiled pattern): retained. _FurTex and _FurDirection are declared but never read. The fur pattern (frac(dot(MainUV, ...))) and shell
    // roughness (frac(dot(uv, ...))) take the transformed UV as a coordinate: a Fur material is never cropped.
    internal sealed class SunaoAdapter : ITextureSamplingAdapter
    {
        private const string Id = "sunao-1.6-static-v1";

        public bool Matches(Material material) => material.shader &&
            material.shader.name.StartsWith("Sunao Shader/", StringComparison.Ordinal);

        public SamplingDescription Describe(Material material, string property)
        {
            bool fur = material.shader.name == "Sunao Shader/Fur" || material.shader.name.EndsWith("/Fur", StringComparison.Ordinal);
            if (!material.HasProperty("_VersionH") || Value(material, "_VersionH") != 1 || Value(material, "_VersionM") != 6)
                return Unsupported("Only Sunao Shader 1.6.x is supported; original retained.");
            var stale = ShaderAdapterRegistry.StaleProperty(Id, material, property);
            if (stale != null) return stale;
            if (Value(material, "_UVAnimation") > 0 || Value(material, "_UVScrollX") != 0 || Value(material, "_UVScrollY") != 0)
                return Unsupported("Sunao UV animation or scrolling moves sampling over time; original retained.");

            Vector2 mainScale = MaterialInputs.Scale(material, "_MainTex"), mainOffset = MaterialInputs.Offset(material, "_MainTex");
            bool croppable = Value(material, "_DecalEnable") == 0 && !fur;
            if (fur)
                switch (property)
                {
                    case "_FurMask": return Path(material, TextureSemantics.Data, mainScale, mainOffset, false, TextureChannels.RGB);
                    case "_FurShapeTex": return Unsupported("Sunao fur shape tiles across the whole texture; original retained.");
                    case "_FurTex": case "_FurDirection":
                        return new SamplingDescription { AdapterId = Id, Supported = true, NotSampled = true,
                            Reason = "Declared by Sunao Fur but never read by its 1.6.2 source." };
                }
            switch (property)
            {
                case "_MainTex": return Path(material, TextureSemantics.Color, mainScale, mainOffset, false, TextureChannels.All, croppable);
                case "_SubTex": return Path(material, TextureSemantics.Color, mainScale, mainOffset, true, TextureChannels.All, croppable);
                case "_OutLineTexture": return Path(material, TextureSemantics.Color, mainScale, mainOffset, true, TextureChannels.All, croppable);
                case "_MetallicGlossMap": return Path(material, TextureSemantics.Data, mainScale, mainOffset, false, TextureChannels.All, croppable);
                case "_MatCapMask": return Path(material, TextureSemantics.Data, mainScale, mainOffset, true, TextureChannels.All, croppable);
                case "_AlphaMask":
                {
                    var alpha = Path(material, TextureSemantics.Data, mainScale, mainOffset, true, TextureChannels.RGB, croppable);
                    // The second sampler is a path of its own only where the mask's wrap mode differs from the borrowed one.
                    var path = alpha.Paths[0];
                    var mask = material.GetTexture(property);
                    if (mask && (mask.wrapModeU != path.WrapU(mask) || mask.wrapModeV != path.WrapV(mask)))
                        alpha.Paths.Add(new SamplingPath { UvChannel = 0, Scale = path.Scale, Offset = path.Offset, Label = "Sunao shadow caster",
                            Basis = path.Basis, Dependencies = path.Dependencies });
                    return alpha;
                }
                case "_OcclusionMap": case "_ShadeMask": case "_LightMask": case "_RimLitMask":
                    return Path(material, TextureSemantics.Data, mainScale, mainOffset, true, TextureChannels.RGB, croppable);
                case "_OutLineMask": return Path(material, TextureSemantics.Data, mainScale, mainOffset, false, TextureChannels.RGB);
                case "_BumpMap":
                {
                    Vector2 scale = MaterialInputs.Scale(material, property), offset = MaterialInputs.Offset(material, property);
                    // (uv * S + O) * S * B + O + Bo
                    return Path(material, TextureSemantics.Normal, Vector2.Scale(Vector2.Scale(mainScale, mainScale), scale),
                        Vector2.Scale(Vector2.Scale(mainOffset, mainScale), scale) + mainOffset + offset, false, TextureChannels.All);
                }
                case "_EmissionMap": case "_EmissionMap2":
                {
                    // Emission animation/scrolling is one state for both maps: guard both.
                    if (Value(material, "_EmissionAnimation") > 0 ||
                        Value(material, "_EmissionScrX") != 0 || Value(material, "_EmissionScrY") != 0)
                        return Unsupported("Sunao emission animation or scrolling moves sampling over time; original retained.");
                    Vector2 scale = MaterialInputs.Scale(material, property), offset = MaterialInputs.Offset(material, property);
                    return Path(material, TextureSemantics.Color, Vector2.Scale(mainScale, scale), mainOffset + offset, false, TextureChannels.All,
                        croppable && scale == Vector2.one && offset == Vector2.zero, property);
                }
            }
            var unsupported = Unsupported(property.IndexOf("MatCap", StringComparison.Ordinal) >= 0
                ? "Matcaps are sampled by view-space normals; original retained."
                : property.StartsWith("_Parallax", StringComparison.Ordinal) ? "Parallax emission is view-dependent; original retained."
                : property == "_DecalTex" ? "Decals use their own placed, rotated and mirrored coordinates; original retained."
                : "Unverified Sunao texture property; original retained.");
            // SS_Reflection.cginc: the matcap reads view and normal directions, biased by a mask texel.
            unsupported.ReadsNoOtherTransform = property == "_MatCap";
            return unsupported;
        }

        private static float Value(Material material, string property) =>
            material.HasProperty(property) ? MaterialInputs.Float(material, property) : 0;

        // borrowsMain: read through _MainTex's sampler; without a main texture that is the default white (Repeat).
        // croppable: the path is exactly uv0 * _MainTex_ST and the decal is off (class comment).
        private static SamplingDescription Path(Material material, TextureSemantics semantics, Vector2 scale, Vector2 offset, bool borrowsMain, TextureChannels channels,
            bool croppable = false, string ownTransform = null)
        {
            var main = borrowsMain ? material.GetTexture("_MainTex") : null;
            // Cropping this family is proven on PC builds only (ShaderAdapterRegistry.CropBasisAllowed).
            bool basis = croppable && ShaderAdapterRegistry.CropBasisAllowed;
            return new SamplingDescription
            {
                AdapterId = Id, Supported = true, Semantics = semantics, Channels = channels,
                Paths = new List<SamplingPath> { new SamplingPath { UvChannel = 0, Scale = scale, Offset = offset,
                    SamplerTexture = main, FixedRepeat = borrowsMain && !main, Label = "Sunao uv0 * _MainTex_ST",
                    Basis = basis ? "_MainTex" : null,
                    Dependencies = !basis ? null : ownTransform == null ? new[] { "_MainTex" } : new[] { "_MainTex", ownTransform } } }
            };
        }

        private static SamplingDescription Unsupported(string reason) => ShaderAdapterRegistry.Unsupported(Id, reason);
    }
}
