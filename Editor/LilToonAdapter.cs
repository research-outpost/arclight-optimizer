using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal static class LilToonSourceGuard
    {
        internal static string ShaderFolder = "ac0a8f602b5e72f458f4914bf08f0269"; // GUID of lilToon's folder "Shader", by which lilToon finds it too.
        // Under Assets when installed from its unitypackage. Looked up once per build; a lilToon that comes, goes or moves between builds makes Unity
        // reload all scripts, which forgets it too.
        internal static string Root => root ??= Find();
        private static string root;
        private static string Find()
        {
            string shaders = AssetDatabase.GUIDToAssetPath(ShaderFolder);
            return shaders.EndsWith("/Shader", StringComparison.Ordinal) && AssetDatabase.IsValidFolder(shaders) ? shaders.Substring(0, shaders.Length - "/Shader".Length) : "Packages/jp.lilxyzw.liltoon";
        }
        // From its package.json; null when that cannot be read.
        internal static string Version => version ??= ReadVersion();
        private static string version;
        private static string ReadVersion()
        {
            try { return Read(DiskRoot) is PackageVersion package && package.name == "jp.lilxyzw.liltoon" ? package.version : null; }
            catch (Exception) { return null; }
        }
        private static string DiskRoot => UnityEditor.PackageManager.PackageInfo.FindForAssetPath(Root + "/package.json")?.resolvedPath ?? Root;
        private static PackageVersion Read(string diskRoot) => JsonUtility.FromJson<PackageVersion>(File.ReadAllText(LongPath.For(Path.GetFullPath(diskRoot).Replace('\\', '/').TrimEnd('/') + "/package.json")));
        private static bool checkedSources;
        private static string failure;
        internal static string SourceFingerprint { get; private set; }
        // The installed release is one of Audited1x.
        internal static bool Installed1x { get; private set; }
        public static void BeginScan() { root = version = null; checkedSources = false; failure = null; SourceFingerprint = null; Installed1x = false; }

        public static string Validate()
        {
            if (checkedSources) return failure;
            checkedSources = true;
            failure = ValidatePackage(DiskRoot, out var fingerprint, out string version);
            SourceFingerprint = fingerprint;
            Installed1x = failure == null && Audited1x.Contains(version);
            return failure;
        }

        internal const string NoPackageFile = "lilToon is in Assets without its package.json, so Arclight cannot tell its version. Install lilToon through the Creator Companion or ALCOM.";

        // 1.x releases compared whole with 2.4.1 (2026-12-25; every include and entry). Same textures but _Ramp, and every line that samples one or
        // makes a UV is the same, except:
        // - _BacklightColorTex: .rgb, without alpha (as in 2.0). 1.8.x reads _ShadowStrengthMask as .rg, 1.9 on as the whole texel. The channel
        //   tables name at least as much.
        // - A matcap's UV1 blend is not clamped (as in 2.0), and a layer's Meta lookup skips the sprite sheet: neither is modeled at values where
        //   that matters.
        // - Fur has a second mesh type, Shrink (_FurMeshType 1, their default; 2.x keeps the file but never includes it). It reads _FurLengthMask,
        //   and its strands' UVs lie on lines from a triangle's corners to its middle: inside what the triangle covers.
        // - GTAvaCrypt support (off unless installed) moves vertices by UV6 and UV7. No UV changes.
        // - Before 1.8.4 fur never reads _RimShadeMask, and opaque shadows ignore UV tile discard.
        // All else that reads UV0, a texture at a given level or its size, and every step that decides alpha, is as in 2.4.1. So what the crop,
        // one-colour copies, Shrink Smooth Textures, Repack Textures and Remove Transparent Triangles know about 2.x holds. Not checked for
        // VertexStreamStripper.AuditedLilToonVersions (vertices): those answers come from compiling. Named one by one: any other 1.x release is
        // unread and keeps every texture.
        internal static readonly HashSet<string> Audited1x = new HashSet<string>(
            "1.8.0 1.8.1 1.8.2 1.8.3 1.8.4 1.8.5 1.9.0 1.10.0 1.10.1 1.10.2 1.10.3".Split(' '), StringComparer.Ordinal);

        internal static bool IsCompatibleVersion(string version) => version != null && (Audited1x.Contains(version) ||
            System.Text.RegularExpressions.Regex.IsMatch(version,
                @"\A2\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z"));

        // Hashes invalidate generated outputs; they never reject a modified package.
        internal static string ValidatePackage(string diskRoot, out string fingerprint, out string version)
        {
            fingerprint = version = null;
            try
            {
                string normalizedRoot = Path.GetFullPath(diskRoot).Replace('\\', '/').TrimEnd('/');
                if (Directory.Exists(LongPath.For(normalizedRoot + "/Shader")) && !File.Exists(LongPath.For(normalizedRoot + "/package.json")))
                    return NoPackageFile;
                var package = Read(diskRoot);
                if (package == null || package.name != "jp.lilxyzw.liltoon")
                    return "Could not identify the installed lilToon package; original texture retained.";
                version = package.version;
                if (!IsCompatibleVersion(version))
                    return "Only lilToon 1.8.0 to 1.10.3 and 2.x.x are supported; installed version is " + (package.version ?? "unknown") + ". Original texture retained.";
                var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { ".shader", ".hlsl", ".lilblock", ".lilcontainer", ".lilinternal", ".cs" };
                var lines = Directory.GetFiles(normalizedRoot, "*", SearchOption.AllDirectories)
                    .Where(p => extensions.Contains(Path.GetExtension(p))).Select(p =>
                        p.Replace('\\', '/').Substring(normalizedRoot.Length + 1) + "=" + FingerprintService.Hash(
                            Encoding.UTF8.GetBytes(File.ReadAllText(LongPath.For(p)).Replace("\r\n", "\n"))))
                    .OrderBy(s => s, StringComparer.Ordinal);
                fingerprint = FingerprintService.Hash(Encoding.UTF8.GetBytes(package.version + "\n" + string.Join("\n", lines)));
                return null;
            }
            catch (Exception e) { return "Cannot read lilToon package information: " + e.Message; }
        }
        [Serializable] private sealed class PackageVersion { public string name; public string version; }
    }

    internal sealed class LilToonAdapter : ITextureSamplingAdapter
    {
        internal const string Id = "liltoon-2.x-static-v9";
        // Every material entry in the package's Shader folder (not the ltspass_/ltsother helper passes). Standard, one/two-pass transparent, overlay
        // and outline-only (_oo) entries share the ltspass_opaque/cutout/transparent passes; tessellation (lts_tess*) adds only barycentric UV
        // interpolation and position displacement. Lite, fur, gem, refraction and fake-shadow entries use the same field macros with the differences
        // modeled below.
        internal static readonly HashSet<string> Variants = new HashSet<string>(
            ("lts lts_o lts_oo lts_cutout lts_cutout_o lts_cutout_oo lts_trans lts_trans_o lts_trans_oo " +
             "lts_onetrans lts_onetrans_o lts_twotrans lts_twotrans_o lts_overlay lts_overlay_one " +
             "lts_tess lts_tess_o lts_tess_cutout lts_tess_cutout_o lts_tess_trans lts_tess_trans_o " +
             "lts_tess_onetrans lts_tess_onetrans_o lts_tess_twotrans lts_tess_twotrans_o " +
             "ltsl ltsl_o ltsl_cutout ltsl_cutout_o ltsl_trans ltsl_trans_o ltsl_onetrans ltsl_onetrans_o " +
             "ltsl_twotrans ltsl_twotrans_o ltsl_overlay ltsl_overlay_one " +
             "lts_fur lts_fur_cutout lts_fur_two lts_furonly lts_furonly_cutout lts_furonly_two " +
             "lts_gem lts_ref lts_ref_blur lts_fakeshadow " +
             "ltsmulti ltsmulti_o ltsmulti_fur ltsmulti_gem ltsmulti_ref")
            .Split(' ').Select(name => name + ".shader"));

        // Standard lilSSAO entries only; no blanket custom-shader acceptance.
        internal static bool TryGetStandardVariant(string assetPath, string shaderName, out string file)
        {
            file = Path.GetFileName(assetPath);
            if (assetPath == LilToonSourceGuard.Root + "/Shader/" + file && Variants.Contains(file))
                return true;
            if (string.IsNullOrEmpty(assetPath) ||
                !(assetPath.StartsWith("Assets/", StringComparison.Ordinal) || assetPath.StartsWith("Packages/", StringComparison.Ordinal)) ||
                Path.GetExtension(assetPath) != ".lilcontainer")
                return false;
            string entry = Path.GetFileNameWithoutExtension(assetPath);
            // lilSSAO builds each container from the templates of the lilToon entry of that file name, plus an insert (custom.hlsl) that only reads
            // _SSAOMask and changes fd.col before fog. The container's own Shader line must match, with lilSSAO's shader name. ltsmulti_o uses
            // lilSSAO's own Multi outline block, which is not audited.
            if (!Variants.Contains(entry + ".shader") || entry == "ltsmulti_o") return false;
            // Under Packages/ it is the real lilSSAO package: require its audited folder fingerprint, as the vertex-stream passes do (shortcut: user
            // copies under Assets/ stay name-gated; close fully with the Unity 6 overhaul).
            if (assetPath.StartsWith("Packages/", StringComparison.Ordinal) &&
                !VertexStreamStripper.IsAuditedLilSsaoFolder(Path.GetDirectoryName(assetPath))) return false;
            string container;
            try { container = File.ReadAllText(assetPath); } catch (IOException) { return false; }
            var declared = System.Text.RegularExpressions.Regex.Match(container, @"Shader\s+""([^""]+)""");
            if (!declared.Success || declared.Groups[1].Value.Replace("*LIL_SHADER_NAME*", "lilToon/lilSSAO") != shaderName) return false;
            file = entry + ".shader";
            return true;
        }

        // Classifies every texture declaration in the standard entries. Unknown/custom additions are still discovered by
        // Material.GetTexturePropertyNames().
        internal enum Coordinates { Main, MainThenOwn, RawOwn, SelectedRawOwn, SelectedRawFixed, SelectedMainOwn, EmissionMask, FixedMain, Outline, Alias, Unsupported }
        internal sealed class Field
        {
            public Coordinates Coordinates;
            public TextureSemantics Semantics;
            public string Reason;
        }
        internal static readonly Dictionary<string, Field> Fields = CreateFields();
        private static Dictionary<string, Field> CreateFields()
        {
            var fields = new Dictionary<string, Field>(StringComparer.Ordinal);
            void Add(Coordinates coordinates, TextureSemantics semantics, string names, string reason = null)
            {
                foreach (string name in names.Split(' '))
                    fields.Add(name, new Field { Coordinates = coordinates, Semantics = semantics, Reason = reason });
            }
            Add(Coordinates.Main, TextureSemantics.Color, "_MainTex _ShadowColorTex _Shadow2ndColorTex _Shadow3rdColorTex");
            Add(Coordinates.Main, TextureSemantics.Data, "_MainColorAdjustMask _Main2ndBlendMask _Main3rdBlendMask _RimShadeMask _TriMask _FurMask");
            Add(Coordinates.MainThenOwn, TextureSemantics.Color, "_RimColorTex _BacklightColorTex _ReflectionColorTex");
            Add(Coordinates.MainThenOwn, TextureSemantics.Data, "_AlphaMask _MatCapBlendMask _MatCap2ndBlendMask _Bump2ndScaleMask _AnisotropyScaleMask _AnisotropyShiftNoiseMask _SmoothnessTex _MetallicGlossMap");
            Add(Coordinates.FixedMain, TextureSemantics.Data, "_OutlineWidthMask _ShadowStrengthMask _ShadowBorderMask _ShadowBlurMask _FurLengthMask");
            // lilSSAO only (custom_insert.hlsl lilSSAO_ApplySSAO): LIL_SAMPLE_2D(_SSAOMask, lil_sampler_linear_repeat, fd.uvMain).r, in every
            // BEFORE_FOG pass; in outline passes fd.uvMain is the outline UV (see the outline path below).
            Add(Coordinates.FixedMain, TextureSemantics.Data, "_SSAOMask");
            Add(Coordinates.SelectedRawOwn, TextureSemantics.Color, "_Main2ndTex _Main3rdTex _EmissionMap _Emission2ndMap");
            Add(Coordinates.SelectedMainOwn, TextureSemantics.Color, "_GlitterColorTex");
            Add(Coordinates.SelectedMainOwn, TextureSemantics.Data, "_AudioLinkMask");
            Add(Coordinates.EmissionMask, TextureSemantics.Data, "_EmissionBlendMask _Emission2ndBlendMask");
            Add(Coordinates.RawOwn, TextureSemantics.Data, "_DissolveMask _DissolveNoiseMask _Main2ndDissolveMask _Main2ndDissolveNoiseMask _Main3rdDissolveMask _Main3rdDissolveNoiseMask _FurNoiseMask");
            Add(Coordinates.Outline, TextureSemantics.Color, "_OutlineTex");
            Add(Coordinates.Alias, TextureSemantics.Color, "_BaseMap _BaseColorMap");
            Add(Coordinates.MainThenOwn, TextureSemantics.Normal, "_BumpMap");
            // lil_common_frag.hlsl: LIL_SAMPLE_2D_ST at fd.uvMain with sampler_MainTex (anisotropy, line 606; matcaps through OVERRIDE_MATCAP, lines
            // 1529 and 1597), the same coordinates as _BumpMap.
            Add(Coordinates.MainThenOwn, TextureSemantics.Normal, "_AnisotropyTangentMap _MatCapBumpMap _MatCap2ndBumpMap");
            Add(Coordinates.SelectedRawFixed, TextureSemantics.Normal, "_Bump2ndMap");
            Add(Coordinates.Unsupported, TextureSemantics.Data, "_OutlineVectorTex _FurVectorTex",
                "Outline and fur vector fields are read in the vertex stage and need separate validation; original retained.");
            Add(Coordinates.Unsupported, TextureSemantics.Color, "_MatCapTex _MatCap2ndTex",
                "Matcap images use view/normal-dependent sampling rather than static mesh UV coverage; original retained. Matcap blend masks are supported separately.");
            Add(Coordinates.Unsupported, TextureSemantics.Color, "_MainGradationTex _EmissionGradTex _Emission2ndGradTex _Ramp",
                "Colour/lighting lookup texture: coordinates come from colour, lighting or time rather than mesh UVs; original retained.");
            Add(Coordinates.Unsupported, TextureSemantics.Data, "_AudioLinkLocalMap",
                "AudioLink lookup data uses time/signal coordinates rather than mesh UVs; original retained.");
            Add(Coordinates.Unsupported, TextureSemantics.Data, "_DitherTex",
                "Dither texture uses screen-space coordinates; original retained.");
            Add(Coordinates.Unsupported, TextureSemantics.Color, "_ReflectionCubeTex",
                "Environment cubemap uses directional sampling and cannot be represented as an ordinary replacement PNG; original retained.");
            Add(Coordinates.Unsupported, TextureSemantics.Color, "_GlitterShapeTex",
                "Glitter shape uses procedural randomized/atlas coordinates rather than direct mesh UV coverage; original retained.");
            Add(Coordinates.Unsupported, TextureSemantics.Data, "_ParallaxMap",
                "Parallax/POM lookup and displaced sampling are outside the static coverage model; original retained.");
            return fields;
        }

        public bool Matches(Material material) => material.shader &&
            material.shader.name.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0;

        public SamplingDescription Describe(Material material, string property) =>
            DescribeWithSourceShader(material, property, material.shader);

        internal SamplingDescription DescribeWithSourceShader(Material material, string property, Shader sourceShader)
        {
            string path = AssetDatabase.GetAssetPath(sourceShader);
            if (!TryGetStandardVariant(path, sourceShader.name, out string file))
                return Unsupported("Unsupported lilToon shader entry. Standard opaque, cutout and transparent entries, standard Multi entries and recognized lilSSAO containers, are supported.");
            bool inferredSsao = Path.GetExtension(path) == ".lilcontainer";
            if (inferredSsao && !SpsLilToonAdapter.HasLilToonInventory(material))
                return Unsupported("The lilSSAO container does not expose the expected lilToon property inventory; original retained.");
            string inference = inferredSsao
                ? "lilSSAO container recognized; assumes standard lilToon static UV conventions for inherited fields. "
                : "";
            bool multi = file.StartsWith("ltsmulti", StringComparison.Ordinal);
            if (multi)
            {
                float mode = MaterialInputs.Float(material, "_TransparentMode");
                // Opaque|Cutout|Transparent|Refraction|Fur|FurCutout|Gem. The entry file selects the sampling family.
                if (float.IsNaN(mode) || mode < 0 || mode > 6 || mode != Mathf.Floor(mode))
                    return Unsupported("lilToon Multi has an invalid rendering mode; original retained.");
                // Multi compiles these from keywords, which override the _Use toggles. Guard stale/animated keywords even when the stored toggle is
                // zero.
                if (material.IsKeywordEnabled("_PARALLAXMAP") || material.IsKeywordEnabled("PIXELSNAP_ON"))
                    return Unsupported("lilToon Multi parallax/POM keywords enable sampling outside the static UV model; original retained.");
            }
            if (GraphicsSettings.currentRenderPipeline) return Unsupported("This lilToon adapter supports the Built-in Render Pipeline only.");
            string failure = LilToonSourceGuard.Validate();
            if (failure != null) return Unsupported(failure);
            // lilSSAO was read against lilToon 2.x's templates only.
            if (inferredSsao && LilToonSourceGuard.Installed1x) return Unsupported("lilSSAO is supported with lilToon 2.x only; original retained.");
            string compatibilityId = Id + (inferredSsao ? "/lilssao-inventory-v1" : "") + "/" + LilToonSourceGuard.SourceFingerprint;
            if (!Fields.TryGetValue(property, out var field))
                return (inferredSsao ? null : ShaderAdapterRegistry.FallbackSlot(compatibilityId, material, property, true)) ??
                    Unsupported("Custom or unrecognized lilToon texture field " + property + "; discovered, but its sampling is not modeled.");
            if (property == "_SSAOMask" && !inferredSsao) return Unsupported("_SSAOMask is read only by lilSSAO containers; original retained.");
            if (field.Coordinates == Coordinates.Alias)
                return new SamplingDescription { AdapterId = compatibilityId, Supported = true, NotSampled = true,
                    Reason = inference + "Compatibility alias; treated as unused by the standard lilToon Built-in sampling model." };
            if (field.Coordinates == Coordinates.Unsupported)
            {
                var unsupported = Unsupported(field.Reason);
                // 2.4.1 sources: both matcap images are read only at lilCalcMatCapUV(uv1, N, V, headV, own _ST, ...) (lil_common_functions.hlsl
                // 550-565; lil_common_frag.hlsl 1537-1542, 1605-1610; Lite computes the same per vertex, lil_common_vert.hlsl 206, read at 1571). N
                // can come from a matcap normal map read at fd.uvMain, which returns the same texel after a crop, so no mesh-UV tiling/offset reaches
                // the lookup.
                // Emission gradients read time + fd.audioLinkValue * k (lil_common_frag.hlsl 1845-1853, 1929-1937), and audioLinkValue comes from raw
                // uv0, nv, positionOS or an _AudioLinkMask texel (640-663). The reflection cube reads view and normal directions
                // (lil_common_macro.hlsl 969). The glitter shape reads raw fd.uv0/uv1 times its params, then its own _ST and atlas
                // (lil_common_frag.hlsl 1781-1783, lil_common_functions.hlsl 1222-1265). _Ramp is declared but never sampled.
                // Left out: gradation map (looked up by colour), dither (screen position), AudioLink local map (also read in the vertex stage),
                // parallax and the vertex-stage vector fields.
                unsupported.ReadsNoOtherTransform = property == "_MatCapTex" || property == "_MatCap2ndTex" || property == "_EmissionGradTex" ||
                    property == "_Emission2ndGradTex" || property == "_ReflectionCubeTex" || property == "_GlitterShapeTex" || property == "_Ramp";
                return unsupported;
            }
            // lil_common_frag.hlsl 1073-1085: LUT mode samples the shadow colour textures by surface colour.
            if (property.StartsWith("_Shadow", StringComparison.Ordinal) && property.EndsWith("ColorTex", StringComparison.Ordinal) &&
                Enabled(material, "_ShadowColorType"))
                return Unsupported("Shadow colour LUT mode looks textures up by colour, not mesh UVs; original retained.");
            bool outline = file.EndsWith("_o.shader", StringComparison.Ordinal) || file.EndsWith("_oo.shader", StringComparison.Ordinal);
            // Gem reads _SmoothnessTex at the main UV only; refraction blur with a fixed Repeat sampler.
            bool gem = file == "lts_gem.shader" || file == "ltsmulti_gem.shader";
            bool refractionBlur = file == "lts_ref_blur.shader";

            // AudioLink's value only scales second/third layer and emission alpha, moves gradient lookups and displaces vertices
            // (lil_common_frag.hlsl 794, 890, 1849-1857, 1933-1941; lil_vert_audiolink.hlsl 57): no ordinary map's UV moves. Its own lookup maps
            // (local map, gradients) stay unsupported by field classification.
            if (Enabled(material, "_UseParallax") || Enabled(material, "_UsePOM"))
                return Unsupported("Parallax/POM can move texture sampling outside static mesh UVs.");
            // Backface shifting and main/outline scrolling change only fd.uvMain (lil_common_frag.hlsl 256-282). Fields read at a raw mesh UV picked
            // by their own UV mode (fd.uv0-fd.uv3, own transform: _Bump2ndMap 586-592, _Main2ndTex 742-746, ...) never see it.
            bool rawUv = field.Coordinates == Coordinates.SelectedRawOwn || field.Coordinates == Coordinates.SelectedRawFixed;
            // Modeled below as a second path for every lookup through the main transform.
            bool shiftBackface = !rawUv && Enabled(material, "_ShiftBackfaceUV");
            // FakeShadow has no scroll/rotate properties.
            if (!rawUv && material.HasProperty("_MainTex_ScrollRotate") && NonZero(MaterialInputs.Vector(material, "_MainTex_ScrollRotate")))
                return Unsupported("Main UV scrolling/rotation is outside this static lilToon subset.");
            if (!rawUv && outline && NonZero(MaterialInputs.Vector(material, "_OutlineTex_ScrollRotate")))
                return Unsupported("Outline UV scrolling/rotation is outside this static lilToon subset.");

            // Every mask type (strength, flat, SDF) reads the mask at fd.uvMain with lil_sampler_linear_repeat; SDF only uses the channels
            // differently (lil_common_frag.hlsl 936-966). A forced gradient (LOD) reads coarse mips up close, where clearing is not exact:
            // unsupported.
            if (property == "_ShadowStrengthMask" && Enabled(material, "_ShadowStrengthMaskLOD"))
                return Unsupported("Shadow mask forced gradients read coarse mip levels up close; retained.");

            if ((property == "_ShadowBorderMask" || property == "_ShadowBlurMask") && Enabled(material, property + "LOD"))
                return Unsupported("Shadow mask forced gradients are not yet modeled; original retained.");

            int channel = 0;
            if (field.Coordinates == Coordinates.SelectedRawOwn || field.Coordinates == Coordinates.SelectedRawFixed || field.Coordinates == Coordinates.SelectedMainOwn)
            {
                float mode = MaterialInputs.Float(material, property + "_UVMode");
                if (float.IsNaN(mode) || mode < 0 || mode > 3 || mode != Mathf.Floor(mode))
                    return Unsupported(property + " requires static mesh UV0-UV3; view/rim/matcap and invalid UV modes are retained.");
                channel = (int)mode;
                if (material.HasProperty(property + "_ScrollRotate") && NonZero(MaterialInputs.Vector(material, property + "_ScrollRotate")))
                    return Unsupported(property + " UV scrolling/rotation is outside the static sampling model.");
            }
            if ((property == "_EmissionMap" && Enabled(material, "_EmissionParallaxDepth")) ||
                (property == "_Emission2ndMap" && Enabled(material, "_Emission2ndParallaxDepth")))
                return Unsupported("Emission parallax can move texture sampling outside static mesh UVs.");
            if ((field.Coordinates == Coordinates.EmissionMask || property.EndsWith("DissolveNoiseMask", StringComparison.Ordinal)) &&
                NonZero(MaterialInputs.Vector(material, property + "_ScrollRotate")))
                return Unsupported("Mask UV scrolling/rotation is outside the static sampling model.");
            if (property == "_Main2ndTex" || property == "_Main3rdTex")
            {
                foreach (string suffix in new[] { "Angle", "IsLeftOnly", "IsRightOnly", "ShouldCopy",
                    "ShouldFlipMirror", "ShouldFlipCopy", "IsMSDF" })
                    if (Enabled(material, property + suffix))
                        return Unsupported("Main layer texture uses rotation, mirror/copy or MSDF settings outside the static subset.");
                // The atlas can be sampled even when IsDecal is false. Only the default identity atlas is modeled.
                if (MaterialInputs.Vector(material, property + "DecalAnimation") != new Vector4(1, 1, 1, 30) ||
                    MaterialInputs.Vector(material, property + "DecalSubParam") != new Vector4(1, 1, 0, 1))
                    return Unsupported("Main layer texture has non-default atlas/animation settings; original retained.");
                Vector2 layerScale = MaterialInputs.Scale(material, property);
                if (layerScale.x == 0 || layerScale.y == 0)
                    return Unsupported("Main layer texture has a zero tiling axis; decal shader variants divide by this scale.");
            }

            var result = new SamplingDescription { AdapterId = compatibilityId, Supported = true,
                Semantics = field.Semantics, Reason = inference,
                Paths = new List<SamplingPath>() };
            var source = material.GetTexture(property);
            var mainSampler = material.GetTexture("_MainTex");
            if (!source) return Unsupported("A concrete assigned texture is required.");

            // Cropping may rewrite an _ST only where the shader uses it for texture lookups alone; a decal's _ST also positions its clipping, so
            // decals are never cropped.
            string own = (property == "_Main2ndTex" || property == "_Main3rdTex") && Enabled(material, property + "IsDecal") ? null : property;
            if (field.Coordinates == Coordinates.SelectedRawOwn)
                Add(result, MaterialInputs.Scale(material, property), MaterialInputs.Offset(material, property), source,
                    "Selected raw mesh UV / own sampler", channel: channel, basis: own, dependencies: new[] { property });
            else if (field.Coordinates == Coordinates.SelectedRawFixed)
            {
                // OVERRIDE_NORMAL_2ND uses raw UV0-UV3, never the main transform.
                Vector2 scale = MaterialInputs.Scale(material, property);
                Vector2 offset = MaterialInputs.Offset(material, property);
                Add(result, scale, offset, null, "Second bump / fixed Repeat", true, channel, own, new[] { property });
                Add(result, scale, offset, source, "Second bump / legacy sampler", channel: channel, basis: own, dependencies: new[] { property });
            }
            else if (field.Coordinates == Coordinates.SelectedMainOwn)
            {
                var samplers = property == "_AudioLinkMask" ? new[] { source } : new[] { mainSampler, source }.Distinct();
                foreach (var sampler in samplers)
                    if (channel == 0)
                        AddComposed(result, material, "_MainTex", own, property, sampler, "Selected main UV0 / property ST");
                    else
                        Add(result, MaterialInputs.Scale(material, property), MaterialInputs.Offset(material, property),
                            sampler, "Selected raw UV / property ST", channel: channel, basis: own, dependencies: new[] { property });
                // lil_vert_audiolink.hlsl 22-29: vertex mask mode reads the same coordinates with lil_sampler_linear_repeat at LOD 0.
                if (property == "_AudioLinkMask" && Enabled(material, "_AudioLink2Vertex") &&
                    MaterialInputs.Float(material, "_AudioLinkVertexUVMode") == 3)
                {
                    if (channel == 0)
                        AddComposed(result, material, "_MainTex", own, property, null, "AudioLink vertex mask / fixed Repeat", true);
                    else
                        Add(result, MaterialInputs.Scale(material, property), MaterialInputs.Offset(material, property),
                            null, "AudioLink vertex mask / fixed Repeat", true, channel, own, new[] { property });
                }
            }
            else if (field.Coordinates == Coordinates.RawOwn)
            {
                foreach (var sampler in new[] { mainSampler, source }.Distinct())
                    Add(result, MaterialInputs.Scale(material, property), MaterialInputs.Offset(material, property),
                        sampler, "Dissolve raw UV0 / property ST", basis: own, dependencies: new[] { property });
            }
            else if (field.Coordinates == Coordinates.EmissionMask)
            {
                // ANIMATE_EMISSION_MASK_UV changes the basis even with zero scroll/rotation. Union both compiled paths rather than rely on project
                // shader settings.
                foreach (var sampler in new[] { mainSampler, source }.Distinct())
                {
                    Add(result, MaterialInputs.Scale(material, property), MaterialInputs.Offset(material, property), sampler,
                        "Emission mask / raw UV0 feature path", basis: own, dependencies: new[] { property });
                    AddComposed(result, material, "_MainTex", own, property, sampler, "Emission mask / main UV feature path");
                }
            }
            else if (field.Coordinates == Coordinates.FixedMain)
            {
                // lil_common_vert computes uvMain from _MainTex_ST only. lilGetOutlineWidth samples LOD 0 with lil_sampler_linear_repeat, NOT
                // applying _OutlineWidthMask_ST. ShadowStrengthMask also uses main UVs and fixed Repeat, ignoring its own ST.
                Add(result, MaterialInputs.Scale(material, "_MainTex"), MaterialInputs.Offset(material, "_MainTex"), null,
                    property == "_OutlineWidthMask" ? "Outline vertex LOD0 / fixed Repeat" : "Shadow mask / fixed Repeat", true, basis: "_MainTex", dependencies: new[] { "_MainTex" });
                Add(result, MaterialInputs.Scale(material, "_MainTex"), MaterialInputs.Offset(material, "_MainTex"), source,
                    "Legacy sampler fallback", basis: "_MainTex", dependencies: new[] { "_MainTex" });
                if (property == "_SSAOMask" && outline)
                    Add(result, MaterialInputs.Scale(material, "_OutlineTex"), MaterialInputs.Offset(material, "_OutlineTex"), null,
                        "SSAO mask in outline passes / fixed Repeat", true, dependencies: new[] { "_OutlineTex" });
            }
            else if (property == "_OutlineTex")
                Add(result, MaterialInputs.Scale(material, property), MaterialInputs.Offset(material, property), source, "Outline passes",
                    basis: property, dependencies: new[] { property });
            else
            {
                // Rim shade samples uvMain directly; unlike reflection colour, it ignores its own ST.
                string extra = field.Coordinates == Coordinates.Main ? null : property;
                AddComposed(result, material, "_MainTex", own, extra, mainSampler, "Main / shadow / meta");
                // Legacy texture macros can ignore the named sampler: add the source's own.
                if (source != mainSampler) AddComposed(result, material, "_MainTex", own, extra, source, "Legacy sampler fallback");
                if (property == "_SmoothnessTex" && gem)
                    foreach (var sampler in new[] { mainSampler, source }.Distinct())
                        AddComposed(result, material, "_MainTex", own, null, sampler, "Gem smoothness / main UV");
                if (property == "_SmoothnessTex" && refractionBlur)
                    AddComposed(result, material, "_MainTex", own, extra, null, "Refraction blur smoothness / fixed Repeat", true);
                // The outline's shadow and depth passes also read the second and third layer's blend mask, at the outline UV, while that layer writes
                // alpha; opaque entries never do. With equal transforms and _OutlineTex assigned the path adds nothing: same area, and _OutlineTex's
                // own path ties its _ST to the crop.
                bool layerMask = property == "_Main2ndBlendMask" && Enabled(material, "_Main2ndTexAlphaMode") ||
                    property == "_Main3rdBlendMask" && Enabled(material, "_Main3rdTexAlphaMode");
                if (outline && (property == "_AlphaMask" || layerMask && !OpaqueEntries.Contains(file) &&
                    !(material.GetTexture("_OutlineTex") && SameTransform(material, "_MainTex", "_OutlineTex"))))
                {
                    AddComposed(result, material, "_OutlineTex", own, extra, mainSampler, "Outline alpha / shadow");
                    if (source != mainSampler) AddComposed(result, material, "_OutlineTex", own, extra, source, "Outline legacy sampler fallback");
                }
            }
            // Backface UV shift (lil_common_functions.hlsl 467-470, applied in lil_common_frag.hlsl 256-268 before the main transform): back faces
            // read fd.uvMain = (uv0 + (1, 0)) * _MainTex_ST.xy + _MainTex_ST.zw, so every lookup through the main transform also exists at its offset
            // plus its own x scale (main x scale times any further x tiling). Paths not through _MainTex_ST (raw UVs, the outline transform, whose
            // passes do not shift) are unaffected; vertex-stage and fur lookups do not shift but get the extra path anyway, which only protects more
            // texels.
            if (shiftBackface)
                foreach (var p in result.Paths.Where(q => q.Dependencies != null && q.Dependencies.Contains("_MainTex")).ToList())
                    result.Paths.Add(new SamplingPath { UvChannel = p.UvChannel, Scale = p.Scale, Offset = p.Offset + new Vector2(p.Scale.x, 0),
                        SamplerTexture = p.SamplerTexture, FixedRepeat = p.FixedRepeat, Label = p.Label + " / backface shift",
                        Basis = p.Basis, Dependencies = p.Dependencies });
            // Without a main texture, lilToon's main sampler is the default texture's, which repeats (as the other adapters assume). Such paths keep
            // the source's own wrap mode too: coverage is the union.
            if (!mainSampler)
                foreach (var p in result.Paths.Where(q => !q.SamplerTexture && !q.FixedRepeat).ToList())
                    result.Paths.Add(new SamplingPath { UvChannel = p.UvChannel, Scale = p.Scale, Offset = p.Offset, FixedRepeat = true,
                        Label = p.Label + " / default main sampler", Basis = p.Basis, Dependencies = p.Dependencies });
            result.Reason = inference + "lilToon static mesh-UV compatibility model; disabled feature paths are conservatively retained in coverage.";
            result.Channels = Channels(material, property, file);
            return result;
        }

        // Every read in every pass takes .r alone (a fallback can read more: see Channels). Audited in the 2.3.4 sources; other 2.x versions are
        // assumed the same (1.x: Audited1x).
        internal static readonly HashSet<string> RedOnlyFields = new HashSet<string>(
            ("_MainColorAdjustMask _Main2ndBlendMask _Main3rdBlendMask _RimShadeMask _FurMask _FurLengthMask _AlphaMask " +
             "_Bump2ndScaleMask _AnisotropyScaleMask _AnisotropyShiftNoiseMask _SmoothnessTex _MetallicGlossMap _SSAOMask " +
             // lil_common_functions.hlsl 277 (lilGetOutlineWidth), 645/692/694 (lilCalcDissolve*, every dissolve mask and noise),
             // lil_common_frag.hlsl 432 (fur noise).
             "_OutlineWidthMask _FurNoiseMask _DissolveMask _DissolveNoiseMask _Main2ndDissolveMask _Main2ndDissolveNoiseMask " +
             "_Main3rdDissolveMask _Main3rdDissolveNoiseMask").Split(' '), StringComparer.Ordinal);
        // .rgb or single r, g, b: matcap blend masks (lil_common_frag.hlsl 1557, 1625), shadow blur and border masks (991-1025), the Lite triple mask
        // (1572, 1740, 1881), the AudioLink mask (662-705; lil_vert_audiolink.hlsl 30, 57).
        internal static readonly HashSet<string> RgbOnlyFields = new HashSet<string>(
            "_MatCapBlendMask _MatCap2ndBlendMask _ShadowBlurMask _ShadowBorderMask _TriMask _AudioLinkMask".Split(' '), StringComparer.Ordinal);
        // Built only from the ltspass_opaque, ltspass_tess_opaque and ltspass_lite_opaque passes (LIL_RENDER 0), which set fd.col.a = 1 before the
        // main alpha can affect colour; their shadow-caster and depth passes compile the alpha path only for LIL_RENDER > 0.
        internal static readonly HashSet<string> OpaqueEntries = new HashSet<string>(
            "lts lts_o lts_oo lts_tess lts_tess_o ltsl ltsl_o".Split(' ').Select(name => name + ".shader"), StringComparer.Ordinal);

        private static TextureChannels Channels(Material material, string property, string file)
        {
            // lilToon Multi sets this for its rim light; VRChat's Standard fallback then reads the map's alpha as smoothness.
            if (property == "_MetallicGlossMap" && Array.IndexOf(material.shaderKeywords, "_METALLICGLOSSMAP") >= 0 &&
                Array.IndexOf(material.shaderKeywords, "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A") < 0) return TextureChannels.R | TextureChannels.A;
            if (RedOnlyFields.Contains(property)) return TextureChannels.R;
            if (RgbOnlyFields.Contains(property)) return TextureChannels.RGB;
            // SDF mask type (2) reads all four channels (lil_common_frag.hlsl 957-970); every other type .r alone (1060, 1064).
            if (property == "_ShadowStrengthMask")
                return MaterialInputs.Float(material, "_ShadowMaskType") == 2 ? TextureChannels.All : TextureChannels.R;
            // Lite emission takes .rgb only (lilEmission under LIL_LITE); full entries read alpha as blend.
            if (property == "_EmissionMap" && file.StartsWith("ltsl", StringComparison.Ordinal)) return TextureChannels.RGB;
            // Outline passes of LIL_RENDER 0 entries set fd.col.a = 1 before any use (lil_pass_forward_normal.hlsl 226-228).
            if (property == "_OutlineTex" && OpaqueEntries.Contains(file)) return TextureChannels.RGB;
            if (property == "_MainTex" && OpaqueEntries.Contains(file) && !ShaderAdapterRegistry.FallbackReadsAlpha(material))
                return TextureChannels.RGB;
            return TextureChannels.All;
        }

        private static bool Enabled(Material material, string property) => material.HasProperty(property) && MaterialInputs.Float(material, property) != 0;
        private static SamplingDescription Unsupported(string reason) => ShaderAdapterRegistry.Unsupported(Id, reason);
        // Exact: Unity's Vector4 != treats tiny values (a slow scroll) as zero.
        private static bool NonZero(Vector4 v) => v.x != 0 || v.y != 0 || v.z != 0 || v.w != 0;
        private static bool SameTransform(Material material, string a, string b) =>
            MaterialInputs.Scale(material, a).Equals(MaterialInputs.Scale(material, b)) && MaterialInputs.Offset(material, a).Equals(MaterialInputs.Offset(material, b));

        // Basis transform, then the extra property's own _ST (none when extra is null). Croppable through the basis only when the extra transform is
        // the identity and own is not null (null: property excluded).
        private static void AddComposed(SamplingDescription result, Material material, string basis, string own, string extra, Texture sampler, string label, bool repeat = false)
        {
            Vector2 scale = extra == null ? Vector2.one : MaterialInputs.Scale(material, extra);
            Vector2 offset = extra == null ? Vector2.zero : MaterialInputs.Offset(material, extra);
            bool identity = scale.x == 1 && scale.y == 1 && offset.x == 0 && offset.y == 0; // Exact: Unity's == allows a small error.
            Add(result, Vector2.Scale(MaterialInputs.Scale(material, basis), scale), Vector2.Scale(MaterialInputs.Offset(material, basis), scale) + offset, sampler, label, repeat,
                basis: own != null && identity ? basis : null, dependencies: extra == null ? new[] { basis } : new[] { basis, extra });
        }
        private static void Add(SamplingDescription result, Vector2 scale, Vector2 offset, Texture sampler, string label, bool repeat = false, int channel = 0,
            string basis = null, string[] dependencies = null) =>
            result.Paths.Add(new SamplingPath { UvChannel = channel, Scale = scale, Offset = offset, SamplerTexture = sampler, FixedRepeat = repeat, Label = label,
                Basis = basis, Dependencies = dependencies });
    }
}
