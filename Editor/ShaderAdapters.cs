using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    public enum TextureSemantics { Color, Data, Normal, Unknown }

    // Channels a property can read in every compiled pass. Only an audited adapter narrows this; All keeps the source's compressed format.
    [System.Flags] public enum TextureChannels { R = 1, G = 2, B = 4, A = 8, RGB = R | G | B, All = RGB | A }

    public sealed class SamplingPath
    {
        public int UvChannel;
        public Vector2 Scale = Vector2.one;
        public Vector2 Offset;
        public Texture SamplerTexture;
        public bool FixedRepeat;
        public string Label;
        // Set only by animation modeling: every (scale.xy, offset.zw) the path can take; coverage uses the convex hull of each triangle under all.
        // Null: the static Scale/Offset.
        public List<Vector4> AnimatedTransforms;
        // Set when the adapter knows the path's whole transform is raw UV * Basis_ST.xy + Basis_ST.zw and the shader reads Basis_ST only for texture
        // lookups: cropping may then rewrite that _ST. Null: cannot be cropped. Dependencies: every texture whose _ST the path reads.
        public string Basis;
        public string[] Dependencies;
        public TextureWrapMode WrapU(Texture source) => FixedRepeat ? TextureWrapMode.Repeat : (SamplerTexture ? SamplerTexture : source).wrapModeU;
        public TextureWrapMode WrapV(Texture source) => FixedRepeat ? TextureWrapMode.Repeat : (SamplerTexture ? SamplerTexture : source).wrapModeV;
    }

    public sealed class SamplingDescription
    {
        public string AdapterId;
        public bool Supported;
        public bool UnsafeOverride;
        public bool OverrideExcluded;
        // Only a verified adapter may assert that an assigned property is never sampled.
        public bool NotSampled;
        public string Reason;
        // Set only after auditing an unsupported field's lookup: its coordinates never pass through another texture's _ST, nor a value read at one (a
        // matcap: view, normal and raw UV1). The field's texture is kept, but the material's others may be cropped (TextureCropper): rewriting their
        // tiling/offset cannot move this lookup.
        public bool ReadsNoOtherTransform;
        // The build report's reason for not cropping when the adapter's own gate (a version range, a locked shader), not the lookup, withholds the
        // crop basis. Null otherwise.
        public string CropReason;
        // For shaders that treat a texture as missing below some size (an _TexelSize test): the smallest imported width and height, in texels,
        // TextureCropper may leave. Zero: no limit beyond the crop's 4-texel blocks.
        public Vector2Int MinCropSize;
        public TextureSemantics Semantics = TextureSemantics.Unknown;
        public TextureChannels Channels = TextureChannels.All;
        public List<SamplingPath> Paths;
        // Material float/vector/ST values read for this description; animating any other cannot change it. Null: unknown.
        public HashSet<string> MaterialInputs;
        // Animation can reach the inputs under names the adapter cannot map (e.g. locked shaders with renamed animated properties); MaterialInputs
        // then stays null.
        public bool MaterialInputsUnknown;

        public IEnumerable<SamplingPath> GetPaths()
        {
            if (NotSampled || Paths == null) yield break;
            foreach (var path in Paths) yield return path;
        }
    }

    /// <summary>Adapters must describe every sampling path for an eligible property.</summary>
    internal interface ITextureSamplingAdapter
    {
        bool Matches(Material material);
        SamplingDescription Describe(Material material, string property);
    }

    public static class ShaderAdapterRegistry
    {
        private static readonly List<ITextureSamplingAdapter> Adapters =
            new List<ITextureSamplingAdapter> { new KnownUnityShaderAdapter(), new StandardShaderAdapter(), new LilToonAdapter(), new SpsLilToonAdapter(), new PoiyomiAdapter(), new NonToonAdapter(), new VRChatMobileAdapter(), new SunaoAdapter(), new OrelsToonAdapter(), new MochieStandardAdapter(), new MochieUberAdapter(), new UnityToonAdapter(), new UnlitWFAdapter(), new FilamentedAdapter() };

        private static readonly Dictionary<string, string> pinnedSourceFailures = new Dictionary<string, string>(System.StringComparer.Ordinal);

        internal const string UnknownShader = "Arclight does not know this shader.";

        // Whether a shader adapter recognizes the material's shader (audited sampling model).
        internal static bool Recognizes(Material material) => material && material.shader && Adapters.Exists(a => a.Matches(material));

        // Crop bases are proven on PC builds only: Quest keeps its 1.5.4 crop behaviour (the pinned mobile shaders, audited for it) until the newer
        // families are tested on a device. Null asks the active build target; tests set it, as switching targets would reimport the project.
        internal static bool? CropBasisTargetOverride;

        internal static bool CropBasisAllowed => CropBasisTargetOverride ?? GeneratedTargetValidator.IsStandalone;

        internal static void BeginScan() { LilToonSourceGuard.BeginScan(); pinnedSourceFailures.Clear(); }

        // For adapters pinned to an audited source hash; hashes each source once per scan. Null: the hash matches, else the failure reason.
        internal static string PinnedSourceFailure(string key, string expectedHash, System.Func<string> hash, string failure) =>
            PinnedSourceFailure(key, new[] { expectedHash }, hash, failure);

        // Any of several audited sources (one per audited release).
        internal static string PinnedSourceFailure(string key, string[] expectedHashes, System.Func<string> hash, string failure)
        {
            if (!pinnedSourceFailures.TryGetValue(key, out string cached))
                pinnedSourceFailures[key] = cached = System.Array.IndexOf(expectedHashes, hash()) >= 0 ? null : failure;
            return cached;
        }

        public static SamplingDescription Describe(Material material, string property, bool allowUnsupportedShaders = false)
        {
            SamplingDescription result = null;
            foreach (var adapter in Adapters)
                if (adapter.Matches(material))
                {
                    result = MaterialInputs.Record(() => WithFallbackLookup(adapter, material, property, adapter.Describe(material, property)));
                    break;
                }
            // Unsupported Shaders covers only shaders no adapter recognizes. A field a recognized adapter rejects has a known reason (a decal, a
            // scrolling or rotated UV, a vertex-stage or data lookup, an unaudited version): guessing UV0 would clear texels the shader reads.
            bool recognized = result != null;
            if (result == null)
            {
                result = Unsupported("generic-v1", UnknownShader);
                result.MaterialInputs = new HashSet<string>(System.StringComparer.Ordinal);
            }
            if (!allowUnsupportedShaders || recognized || result.Supported || result.NotSampled || result.OverrideExcluded ||
                !(material.GetTexture(property) is Texture2D)) return result;
            // Unknown matcap fields must never inherit the mesh-UV assumption.
            int propertyIndex = material.shader.FindPropertyIndex(property);
            string label = propertyIndex >= 0 ? material.shader.GetPropertyDescription(propertyIndex) : "";
            if (IsMatcap(property) || IsMatcap(label) || IsMatcap(material.shader.name))
                return Unsupported("matcap-override-excluded-v1",
                    "Matcap fields are excluded from Unsupported Shaders; original texture retained.");
            var importer = UnityEditor.AssetImporter.GetAtPath(
                UnityEditor.AssetDatabase.GetAssetPath(material.GetTexture(property))) as UnityEditor.TextureImporter;
            // The override assumes UV0 plus this property's ST. Values that made the adapter reject the
            // field still matter: animating them could switch to a different verified sampling model.
            HashSet<string> inputs = null;
            if (result.MaterialInputs != null)
                inputs = new HashSet<string>(result.MaterialInputs, System.StringComparer.Ordinal) { property + "_ST" };
            return new SamplingDescription
            {
                AdapterId = "unsupported-uv0-override-v1/" + result.AdapterId,
                Supported = true, UnsafeOverride = true,
                Paths = new List<SamplingPath> { new SamplingPath { Scale = material.GetTextureScale(property),
                    Offset = material.GetTextureOffset(property), Label = "Assumed UV0" } },
                Semantics = importer && importer.textureType == UnityEditor.TextureImporterType.NormalMap
                    ? TextureSemantics.Normal : TextureSemantics.Data,
                MaterialInputs = inputs
            };
        }

        // Standard reads these slots only with the keyword; the main texture and occlusion map always.
        private static readonly Dictionary<string, string> FallbackKeywords = new Dictionary<string, string>
        {
            { "_BumpMap", "_NORMALMAP" }, { "_EmissionMap", "_EMISSION" }, { "_MetallicGlossMap", "_METALLICGLOSSMAP" }, { "_SpecGlossMap", "_SPECGLOSSMAP" },
            { "_ParallaxMap", "_PARALLAXMAP" }, { "_DetailMask", "_DETAIL_MULX2" }, { "_DetailAlbedoMap", "_DETAIL_MULX2" }, { "_DetailNormalMap", "_DETAIL_MULX2" }
        };

        // What VRChat draws for people who block the avatar's shaders takes textures over by name and reads them its own way: Standard most at UV0
        // with the main texture's tiling, Toon Standard each at its own. Read elsewhere by the shader: both places count. Not read by it at all: the
        // fallback's.
        private static SamplingDescription WithFallbackLookup(ITextureSamplingAdapter adapter, Material material, string property, SamplingDescription read)
        {
            if (!read.Supported || material.GetTag("VRCFallback", false, "").IndexOf("Hidden", System.StringComparison.OrdinalIgnoreCase) >= 0) return read;
            var names = StaleTextureCleaner.ToonStandardFallbackNames(material);
            bool toon = names == null || names.Count > 0;
            if (toon ? names != null && !names.Contains(property) : !StandardShaderAdapter.Reads(property) ||
                FallbackKeywords.TryGetValue(property, out string keyword) && System.Array.IndexOf(material.shaderKeywords, keyword) < 0) return read;
            if (!(material.GetTexture(property) is Texture map) || !map) return read; // Last: Unity logs an error for a slot the material never had.
            var shader = Shader.Find(toon ? StaleTextureCleaner.ToonStandardShaders[1] : "Standard"); // The one with an outline reads the most.
            SamplingDescription fallback = null;
            if (shader)
            {
                var shown = new Material(material) { shader = shader, shaderKeywords = material.shaderKeywords };
                if (toon) foreach (var (feature, _) in VRChatMobileAdapter.ToonStandardKeywordSlots) shown.EnableKeyword(feature); // Which ones VRChat turns on is unknown.
                try { fallback = toon ? new VRChatMobileAdapter().Describe(shown, property) : new StandardShaderAdapter().Describe(shown, property); }
                finally { Object.DestroyImmediate(shown); }
            }
            // Another Toon Standard version than the audited one.
            if (toon && (fallback == null || !fallback.Supported)) fallback = UvPath(read.AdapterId, read.Semantics, 0, material, property);
            if (!fallback.Supported) return Unsupported(read.AdapterId, "VRChat's shader fallback: " + fallback.Reason);
            if (fallback.NotSampled) return read;
            if (read.NotSampled)
            {
                // The lookup follows a crop only where the avatar's shader uses that tiling for lookups alone.
                bool Croppable(string basis) => basis != null && MaterialInputs.Record(() => adapter.Describe(material, basis)).GetPaths().Any(p => p.Basis == basis);
                foreach (var path in fallback.GetPaths()) (path.Basis, path.Label) = (Croppable(path.Basis) ? path.Basis : null, "Shader fallback: " + path.Label);
                (fallback.AdapterId, fallback.MaterialInputsUnknown) = (read.AdapterId, read.MaterialInputsUnknown);
                return fallback;
            }
            read.Channels |= fallback.Channels;
            foreach (var path in fallback.GetPaths())
                if (!read.GetPaths().Any(p => p.UvChannel == path.UvChannel && p.Scale.Equals(path.Scale) && p.Offset.Equals(path.Offset) && p.WrapU(map) == path.WrapU(map) && p.WrapV(map) == path.WrapV(map)))
                {
                    (path.Basis, path.Label) = (null, "Shader fallback: " + path.Label); // The avatar's shader may use that tiling for more than lookups.
                    read.Paths = read.GetPaths().Append(path).ToList();
                }
            return read;
        }

        private static bool IsMatcap(string value) =>
            !string.IsNullOrEmpty(value) &&
            value.Replace(" ", "").Replace("_", "").Replace("-", "")
                .IndexOf("matcap", System.StringComparison.OrdinalIgnoreCase) >= 0;

        // VRChat's fallback (seen with shaders blocked) reads main alpha when the fallback tag, or without one the shader name, asks for cutout or
        // transparency. Particle and Sprite fall back to alpha-blended shaders (creators.vrchat.com/avatars/shader-fallback-system/ supported-tag
        // list).
        internal static bool FallbackReadsAlpha(Material material)
        {
            string fallback = string.IsNullOrEmpty(material.GetTag("VRCFallback", false, "")) ? material.shader.name : material.GetTag("VRCFallback", false, "");
            // The shader name decides only when there is no tag (creators.vrchat.com/avatars/shader-fallback-system).
            return System.Array.Exists(new[] { "Cutout", "Transparent", "Fade", "Particle", "Sprite" },
                mode => fallback.IndexOf(mode, System.StringComparison.OrdinalIgnoreCase) >= 0);
        }

        internal static SamplingDescription Unsupported(string id, string reason) =>
            new SamplingDescription { AdapterId = id, Reason = reason };

        // Scaled by stProperty's tiling/offset, with the sampled texture's own sampler. croppable: audited that the shader reads stProperty's _ST
        // only for texture lookups.
        internal static SamplingDescription UvPath(string id, TextureSemantics semantics, int uv, Material material, string stProperty, bool croppable = false) =>
            new SamplingDescription { AdapterId = id, Supported = true, Semantics = semantics, Paths = new List<SamplingPath> {
                new SamplingPath { UvChannel = uv, Scale = MaterialInputs.Scale(material, stProperty),
                    Offset = MaterialInputs.Offset(material, stProperty), Label = "Mesh UV" + uv,
                    Basis = croppable ? stProperty : null, Dependencies = new[] { stProperty } } } };

        // Engine and AudioLink globals shader includes read without a material property.
        private static readonly HashSet<string> GlobalTextures = new HashSet<string>(System.StringComparer.Ordinal)
        {
            "_AudioTexture", "_CameraDepthTexture", "_CameraDepthNormalsTexture", "_GrabTexture",
            "_LightTexture0", "_LightTextureB0", "_ShadowMapTexture"
        };

        // For adapters pinned to an audited source: a slot saved from a previous shader (a stale _MainTex, say) is bound only to a uniform the source
        // reads, and these read no undeclared texture except engine/AudioLink globals. Null: describe the property normally.
        internal static SamplingDescription StaleProperty(string id, Material material, string property)
        {
            if (material.shader.FindPropertyIndex(property) >= 0 || GlobalTextures.Contains(property) ||
                property.StartsWith("unity_", System.StringComparison.Ordinal)) return null;
            return new SamplingDescription { AdapterId = id, Supported = true, NotSampled = true,
                Reason = "Not a property of this shader; the audited source never reads it." };
        }

        // The same for an adapter that also accepts unaudited versions, only for the names VRChat's fallback reads (other leftovers are cleared
        // before the scan). The Standard fallback always reads the occlusion map's green at the main UV; detail and height maps need a Standard
        // keyword and are refused while the material has it saved, even if this shader does not declare it: StaleTextureCleaner clears it, but does
        // not run in every build. A Toon Standard fallback copies whatever it declares. Null: describe the property normally.
        internal static SamplingDescription FallbackSlot(string id, Material material, string property, bool croppable)
        {
            if (!StaleTextureCleaner.FallbackSlots.Contains(property)) return null;
            var stale = StaleProperty(id, material, property);
            var toonStandard = StaleTextureCleaner.ToonStandardFallbackNames(material);
            if (stale == null || toonStandard == null || toonStandard.Contains(property)) return null;
            string keyword = property.StartsWith("_Detail", System.StringComparison.Ordinal) ? "_DETAIL_MULX2" : property == "_ParallaxMap" ? "_PARALLAXMAP" : null;
            if (keyword != null && System.Array.IndexOf(material.shaderKeywords, keyword) >= 0) return null; // IsKeywordEnabled knows declared ones only.
            if (property != "_OcclusionMap") return stale;
            var occlusion = UvPath(id, TextureSemantics.Data, 0, material, "_MainTex", croppable);
            occlusion.Channels = TextureChannels.G;
            return occlusion;
        }
    }

    // Records the animatable material values (floats, ints, vectors/colours, texture ST) an adapter reads. Texture references, keywords and
    // HasProperty are not float-animatable, so not recorded.
    internal static class MaterialInputs
    {
        [System.ThreadStatic] private static HashSet<string> active;

        // Read so far by the adapter call being recorded; empty outside one.
        internal static IEnumerable<string> Current => active ?? (IEnumerable<string>)System.Array.Empty<string>();

        internal static SamplingDescription Record(System.Func<SamplingDescription> describe)
        {
            var previous = active;
            var inputs = new HashSet<string>(System.StringComparer.Ordinal);
            active = inputs;
            try
            {
                var result = describe();
                if (result != null) result.MaterialInputs = result.MaterialInputsUnknown ? null : inputs;
                return result;
            }
            finally { active = previous; }
        }

        internal static float Float(Material material, string property) { active?.Add(property); return material.GetFloat(property); }
        internal static int Int(Material material, string property) { active?.Add(property); return material.GetInteger(property); }
        internal static Vector4 Vector(Material material, string property) { active?.Add(property); return material.GetVector(property); }
        // Scale/offset are animated through "<property>_ST".
        internal static Vector2 Scale(Material material, string property) { active?.Add(property + "_ST"); return material.GetTextureScale(property); }
        internal static Vector2 Offset(Material material, string property) { active?.Add(property + "_ST"); return material.GetTextureOffset(property); }
    }

    // Built-in Standard and Standard (Specular setup), per UnityStandardInput.cginc (Built-in RP).
    // TexCoords(): xy = TRANSFORM_TEX(uv0, _MainTex); zw = TRANSFORM_TEX(_UVSec == 0 ? uv0 : uv1, _DetailAlbedoMap).
    // Detail albedo and detail normal use zw; main, alpha, metallic/specular, normal, occlusion, emission and detail mask use xy. Every lookup is
    // tex2D: the texture's own sampler. Parallax offsets all coordinates by view direction, so those materials are retained.
    internal sealed class StandardShaderAdapter : ITextureSamplingAdapter
    {
        private const string Id = "unity-standard-v1";
        private static readonly Dictionary<string, TextureSemantics> MainUvFields = new Dictionary<string, TextureSemantics>
        {
            { "_MainTex", TextureSemantics.Color }, { "_EmissionMap", TextureSemantics.Color },
            { "_MetallicGlossMap", TextureSemantics.Data }, { "_SpecGlossMap", TextureSemantics.Data },
            { "_OcclusionMap", TextureSemantics.Data }, { "_DetailMask", TextureSemantics.Data },
            { "_BumpMap", TextureSemantics.Normal }
        };
        private static readonly Dictionary<string, TextureSemantics> DetailUvFields = new Dictionary<string, TextureSemantics>
        {
            { "_DetailAlbedoMap", TextureSemantics.Color }, { "_DetailNormalMap", TextureSemantics.Normal }
        };

        internal static bool Reads(string property) => MainUvFields.ContainsKey(property) || DetailUvFields.ContainsKey(property) || property == "_ParallaxMap";

        public bool Matches(Material material) => material.shader &&
            (material.shader.name == "Standard" || material.shader.name == "Standard (Specular setup)") &&
            UnityEditor.AssetDatabase.GetAssetPath(material.shader) == "Resources/unity_builtin_extra";

        public SamplingDescription Describe(Material material, string property)
        {
            // Parallax is the _PARALLAXMAP shader_feature: without it no variant declares a parallax lookup.
            if (material.IsKeywordEnabled("_PARALLAXMAP"))
                return ShaderAdapterRegistry.Unsupported(Id, "Standard parallax offsets every texture lookup by view direction; original retained.");
            if (property == "_ParallaxMap")
                return new SamplingDescription { AdapterId = Id, Supported = true, NotSampled = true,
                    Reason = "Standard reads the height map only with the _PARALLAXMAP keyword." };
            SamplingDescription result;
            if (MainUvFields.TryGetValue(property, out var semantics))
                result = ShaderAdapterRegistry.UvPath(Id, semantics, 0, material, "_MainTex", croppable: true);
            else if (DetailUvFields.TryGetValue(property, out semantics))
                result = ShaderAdapterRegistry.UvPath(Id, semantics, MaterialInputs.Float(material, "_UVSec") == 0 ? 0 : 1, material, "_DetailAlbedoMap", croppable: true);
            else return ShaderAdapterRegistry.Unsupported(Id, property == "_ParallaxMap"
                ? "Standard height maps drive view-dependent parallax; original retained."
                : "Unverified Standard texture property; original retained.");
            result.Channels = Channels(material, property);
            return result;
        }

        // Per UnityStandardInput.cginc and UnityStandardShadow.cginc (2022.3). Albedo alpha is read only for alpha test/blend/premultiply or as
        // smoothness source; opaque output is UNITY_OPAQUE_ALPHA. Keywords select the variant and cannot be animated.
        private static TextureChannels Channels(Material material, string property)
        {
            bool albedoSmoothness = material.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");
            switch (property)
            {
                case "_MainTex":
                    return albedoSmoothness || material.IsKeywordEnabled("_ALPHATEST_ON") || material.IsKeywordEnabled("_ALPHABLEND_ON") ||
                        material.IsKeywordEnabled("_ALPHAPREMULTIPLY_ON") || ShaderAdapterRegistry.FallbackReadsAlpha(material) ? TextureChannels.All : TextureChannels.RGB;
                // Gloss alpha is multiplied by _GlossMapScale: a zero scale reads nothing from it.
                case "_MetallicGlossMap": return albedoSmoothness || GlossScaleZero(material) ? TextureChannels.R : TextureChannels.R | TextureChannels.A;
                case "_SpecGlossMap": return albedoSmoothness || GlossScaleZero(material) ? TextureChannels.RGB : TextureChannels.All;
                case "_OcclusionMap": return TextureChannels.G;
                case "_EmissionMap": case "_DetailAlbedoMap": return TextureChannels.RGB;
                default: return TextureChannels.All; // _DetailMask reads alpha; normal maps keep their format.
            }
        }

        private static bool GlossScaleZero(Material material) =>
            material.HasProperty("_GlossMapScale") && MaterialInputs.Float(material, "_GlossMapScale") == 0;
    }

    internal sealed class KnownUnityShaderAdapter : ITextureSamplingAdapter
    {
        public bool Matches(Material material) => material.shader &&
            material.shader.name == "Unlit/Texture" &&
            UnityEditor.AssetDatabase.GetAssetPath(material.shader) == "Resources/unity_builtin_extra";

        public SamplingDescription Describe(Material material, string property)
        {
            if (property != "_MainTex") return ShaderAdapterRegistry.Unsupported("unity-unlit-v1", "Unverified texture property.");
            var result = ShaderAdapterRegistry.UvPath("unity-unlit-texture-v1", TextureSemantics.Color, 0, material, property, croppable: true);
            // The fragment ends with UNITY_OPAQUE_ALPHA.
            result.Channels = ShaderAdapterRegistry.FallbackReadsAlpha(material) ? TextureChannels.All : TextureChannels.RGB;
            return result;
        }
    }

}
