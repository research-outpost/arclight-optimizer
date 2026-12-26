using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Removes tangents, vertex colours and UV1-UV7 no material that can ever render the mesh uses. On PC a stripped channel reads as Unity's default
    // value, verified on Direct3D 11. On Android only channels no pass declares for Vulkan or OpenGL ES 3 go, so no default is ever read.
    // - lilToon 2.3.4 standard entries (opaque, cutout, transparent, one/two-pass, overlay, outline and outline-only): tangents only feed normal
    //   maps, anisotropy, parallax, matcap custom normals, emission parallax, decals and layers (mirror/left/right handling) and the outline vector,
    //   so outline entries keep them. Outline entries read vertex colour only when Vertex Color is used for the outline. Every entry reads UV1-UV3
    //   and the ID mask may read UV4-UV7, so lilToon UVs are kept.
    // - Other shaders: a channel is kept if any pass that can render declares it as a vertex input, for the material's keywords alone, with each
    //   global keyword, and with all of them (Meta and Never passes excepted).
    // Kept regardless: tangents with a normal map assigned; vertex colours when the VRChat fallback (what others see with shaders blocked) can be a
    // particle or sprite shader; everything for missing or broken shaders. Left alone: meshes that anything other than a MeshFilter or
    // SkinnedMeshRenderer references, that Cloth simulates, or that an animation swaps in. With d4rkAvatarOptimizer the pass waits for the late
    // stage: its merge fills missing tangents with zeros, so streams go only after it, on its final meshes (PostOptimizerMerge). Animated lilToon
    // switches count as on.
    internal sealed class VertexStreamStripper : Pass
    {
        // Shader sources match 2.3.4 at every audited point in the Built-in pipeline.
        // - 2.3.2 (diffed 2026-10-03): only a URP-only additional-light mode, URP probe-volume skip_variants pragmas and two decal property
        //   declarations differ. No vertex input, object-space read, ID mask, render state or sampling guard changes.
        // - 2.4.0 (diffed 2026-10-19): only URP probe-volume sampling (under PROBE_VOLUMES_L1/L2), which passes include VRC Light Volumes (global
        //   uniforms and textures, no material data) and the multi outline entry's queue tag. Every other shader file is identical.
        // - 2.4.1 (diffed 2026-10-20): only the light direction for the SH9 view vector in openlit_core.hlsl.
        internal static readonly HashSet<string> AuditedLilToonVersions = new HashSet<string>(StringComparer.Ordinal) { "2.4.1", "2.4.0", "2.3.4", "2.3.2" };
        internal static readonly VertexAttribute[] Optional =
        {
            VertexAttribute.Tangent, VertexAttribute.Color, VertexAttribute.TexCoord1, VertexAttribute.TexCoord2, VertexAttribute.TexCoord3,
            VertexAttribute.TexCoord4, VertexAttribute.TexCoord5, VertexAttribute.TexCoord6, VertexAttribute.TexCoord7
        };
        private static readonly HashSet<string> LilToonEntries = new HashSet<string>(
            ("lts lts_o lts_oo lts_cutout lts_cutout_o lts_cutout_oo lts_trans lts_trans_o lts_trans_oo " +
             "lts_onetrans lts_onetrans_o lts_twotrans lts_twotrans_o lts_overlay lts_overlay_one")
            .Split(' ').Select(name => name + ".shader"), StringComparer.Ordinal);
        // Non-zero makes a lilToon material read tangents.
        private static readonly string[] TangentSwitches = { "_UseBumpMap", "_UseBump2ndMap", "_UseAnisotropy", "_UseParallax" };
        private static readonly (string Toggle, string Value)[] TangentPairs =
        {
            ("_UseMatCap", "_MatCapCustomNormal"), ("_UseMatCap2nd", "_MatCap2ndCustomNormal"),
            ("_UseEmission", "_EmissionParallaxDepth"), ("_UseEmission2nd", "_Emission2ndParallaxDepth"),
            ("_UseMain2ndTex", "_Main2ndTexIsDecal"), ("_UseMain3rdTex", "_Main3rdTexIsDecal"),
            // Read whether or not the layer is a decal (lilCalcDecalUV).
            ("_UseMain2ndTex", "_Main2ndTexIsLeftOnly"), ("_UseMain2ndTex", "_Main2ndTexIsRightOnly"), ("_UseMain2ndTex", "_Main2ndTexShouldFlipMirror"),
            ("_UseMain3rdTex", "_Main3rdTexIsLeftOnly"), ("_UseMain3rdTex", "_Main3rdTexIsRightOnly"), ("_UseMain3rdTex", "_Main3rdTexShouldFlipMirror")
        };
        private static readonly Dictionary<string, HashSet<VertexAttribute>> CompiledInputs = new Dictionary<string, HashSet<VertexAttribute>>();

        // In-memory compile results last one build: shaders without a disk key (made in memory or by an importer) can change without their key
        // changing, and a result from a failed compile is for that build only.
        internal static void NewBuild()
        {
            CompiledInputs.Clear();
            CompiledUniforms.Clear();
            SkinnedMeshMerger.VertexIdReaders.Clear();
            DegenerateTriangleRemover.Safe.Clear();
            LilSsaoFolders.Clear();
            optimizedInEditor = null;
            ShaderFacts.NewBuild();
        }

        // Meta is drawn only by lightmap baking; lilToon's LightMode Never pass (a property list) is never drawn and does not compile on its own.
        internal static bool Drawn(ShaderData.Pass pass)
        {
            string mode = pass.FindTagValue(new ShaderTagId("LightMode")).name ?? "";
            return !mode.Equals("Meta", StringComparison.OrdinalIgnoreCase) && mode != "Never";
        }

        internal sealed class Result { public int Meshes; public long Bytes; }

        internal Action<Edit, Result> Tell = (edit, done) => { };

        internal override Needs Needs => Needs.Animation | Needs.FinalMeshes;
        internal override bool On(Settings settings) => base.On(settings) && (GeneratedTargetValidator.IsStandalone || Android);

        internal override void Run(Edit edit)
        {
            var done = new Result();
            // A property block holds the mesh: it can switch on a feature (and its inputs) the material stores as off.
            foreach (var users in edit.Meshes(Tie.VertexStreams | Tie.MeshSwap))
            {
                var mesh = users.Key;
                var materials = users.SelectMany(r => edit.Avatar.ShownMaterials(r)).Distinct().ToArray();
                var animated = new HashSet<string>(users.SelectMany(edit.Avatar.AnimatedMaterialProperties), StringComparer.Ordinal);
                var strip = Optional.Where(a => mesh.HasVertexAttribute(a) && materials.All(m => !Reads(m, a, animated.Contains))).ToArray();
                // lilToon declares every UV input as float2 (lil_common_appdata.hlsl), and VRChat's non-particle fallbacks read UVs as float2 too: on
                // a mesh only audited lilToon entries draw, components three and four of a 32-bit UV channel are never read.
                var narrow = !Android && materials.Length > 0 && materials.All(m => m && m.shader && IsAuditedLilToon(m.shader, out _) && !ParticleOrSpriteFallback(m))
                    ? Enumerable.Range(0, 8).Select(i => VertexAttribute.TexCoord0 + i).Where(a => !strip.Contains(a) && mesh.HasVertexAttribute(a) &&
                        mesh.GetVertexAttributeDimension(a) > 2 && mesh.GetVertexAttributeFormat(a) == VertexAttributeFormat.Float32).ToArray()
                    : new VertexAttribute[0];
                var unread = Unread(mesh, users, edit.Avatar, animated.Contains, strip);
                if (strip.Length == 0 && narrow.Length == 0 && unread.Count == 0) continue;
                var copy = Strip(mesh, strip, narrow, unread);
                if (!copy && MeshCopy.Compressed(mesh)) // All UVs are rounded together, so without one the rest can come out differently.
                {
                    strip = strip.Where(a => a == VertexAttribute.Tangent || a == VertexAttribute.Color).ToArray();
                    if (strip.Length > 0) copy = Strip(mesh, strip, new VertexAttribute[0], unread);
                }
                if (!copy) continue;
                edit.Draw(users, copy);
                if (strip.Length + narrow.Length > 0) done.Meshes++;
                done.Bytes += MeshCopy.Bytes(mesh) - MeshCopy.Bytes(copy);
            }
            if (done.Meshes > 0) Tell(edit, done);
        }

        // Channels only some submeshes need: vertices only the others use take what a missing channel reads as. The mesh stays as large; one value
        // repeated costs next to nothing in the download.
        private static Dictionary<VertexAttribute, bool[]> Unread(Mesh mesh, IEnumerable<Renderer> renderers, AvatarAnalysis analysis, Func<string, bool> animated, VertexAttribute[] strip)
        {
            var unread = new Dictionary<VertexAttribute, bool[]>();
            if (MeshCopy.Compressed(mesh)) return unread; // Other values could change the steps the ones that are read are rounded to.
            foreach (var channel in new[] { VertexAttribute.Tangent, VertexAttribute.Color })
            {
                if (!mesh.HasVertexAttribute(channel) || strip.Contains(channel) || mesh.GetVertexAttributeDimension(channel) != 4) continue;
                // Unity writes these formats back as they are.
                var format = mesh.GetVertexAttributeFormat(channel);
                if (format != VertexAttributeFormat.Float32 && !(format == VertexAttributeFormat.UNorm8 && channel == VertexAttribute.Color)) continue;
                // A shape's tangent offset could turn a missing one's value into zero, which no shader can normalize.
                if (channel == VertexAttribute.Tangent && MeshCopy.Frames(mesh).Any(f => f.Tangents.Any(d => d != Vector3.zero))) continue;
                var read = new bool[mesh.vertexCount];
                foreach (var renderer in renderers)
                {
                    var slots = renderer.sharedMaterials;
                    for (int i = 0; i < slots.Length && mesh.subMeshCount > 0; i++)
                    {
                        string swap = "m_Materials.Array.data[" + i + "]";
                        if (analysis.BindingsOn(renderer, p => p == swap).SelectMany(b => b.Values ?? Array.Empty<UnityEngine.Object>()).OfType<Material>().Append(slots[i]).Any(m => Reads(m, channel, animated)))
                            foreach (int v in mesh.GetIndices(Math.Min(i, mesh.subMeshCount - 1))) read[v] = true; // Slots past the last submesh draw it again.
                    }
                }
                if (channel == VertexAttribute.Tangent ? mesh.tangents.Where((t, v) => !read[v]).Any(t => t != MissingTangent) : mesh.colors.Where((c, v) => !read[v]).Any(c => c != Color.white))
                    unread[channel] = read.Select(r => !r).ToArray();
            }
            return unread;
        }

        private static readonly Vector4 MissingTangent = new Vector4(1, 0, 0, 1);
        private static Vector4[] Tangents(Mesh mesh, Dictionary<VertexAttribute, bool[]> unread) => unread.TryGetValue(VertexAttribute.Tangent, out var none) ? mesh.tangents.Select((t, v) => none[v] ? MissingTangent : t).ToArray() : mesh.tangents;
        private static Color[] Colours(Mesh mesh, Dictionary<VertexAttribute, bool[]> unread) => unread.TryGetValue(VertexAttribute.Color, out var none) ? mesh.colors.Select((c, v) => none[v] ? Color.white : c).ToArray() : mesh.colors;

        // animated: material properties an animation can change on a renderer drawing this material.
        internal static bool Reads(Material material, VertexAttribute attribute, Func<string, bool> animated)
        {
            if (!material) return false;
            var shader = material.shader;
            if (!shader || !shader.isSupported || shader.name == "Hidden/InternalErrorShader") return true;
            // Unity's Standard reads tangents for both maps, in its shadow pass (BorrowsShadow) and as VRChat's fallback.
            if (attribute == VertexAttribute.Tangent && new[] { "_BumpMap", "_ParallaxMap" }.Any(map => material.HasProperty(map) &&
                (material.GetTexture(map) || animated(map)))) return true;
            if (attribute == VertexAttribute.Color && ParticleOrSpriteFallback(material)) return true;
            // A Toon Standard fallback reads COLOR when its copied _VertexColor is on (ToonStandard VertexFragment.cginc); VRChat's mobile Toon Lit
            // always tints with it.
            if (attribute == VertexAttribute.Color && new[] { "toonstandard", "mobiletoon" }.Any(tag => material.GetTag("VRCFallback", false, "").IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            // The lilToon rules rely on a stripped channel reading as Unity's default, verified on Direct3D 11 only. On Android (no lilToon uploads
            // anyway) only channels no compiled pass declares go.
            if (!Android && IsAuditedLilToon(shader, out bool outline))
            {
                bool On(string property) => material.HasProperty(property) &&
                    (material.GetFloat(property) != 0 || animated(property));
                switch (attribute)
                {
                    case VertexAttribute.Tangent:
                        // An outline builds its direction from the tangent even at Vector Scale 0, where one along the normal makes the position not
                        // a number.
                        return outline || TangentSwitches.Any(On) || TangentPairs.Any(p => On(p.Toggle) && On(p.Value));
                    case VertexAttribute.Color:
                        return outline && On("_OutlineVertexR2Width");
                    // UV4 to UV7 are read only by the ID mask's source switch (lil_common_vert.hlsl and lil_common_vert_fur.hlsl,
                    // "switch(_IDMaskFrom)"; the LightMode Never pass listing every input is never drawn); VRChat's fallback shaders read UV0 and UV1
                    // at most.
                    case VertexAttribute.TexCoord4: case VertexAttribute.TexCoord5: case VertexAttribute.TexCoord6: case VertexAttribute.TexCoord7:
                        if (!material.HasProperty("_IDMaskFrom") || animated("_IDMaskFrom")) return true;
                        float from = material.GetFloat("_IDMaskFrom");
                        return from != Mathf.Round(from) || (int)from == attribute - VertexAttribute.TexCoord0;
                    default:
                        return true;
                }
            }
            return Inputs(material).Contains(attribute);
        }

        private static bool ParticleOrSpriteFallback(Material material)
        {
            string fallback = (material.GetTag("VRCFallback", false, "") + " " + material.shader.name).ToLowerInvariant();
            return fallback.Contains("particle") || fallback.Contains("sprite");
        }

        internal static bool IsAuditedLilToonShader(Shader shader, out bool outline) => IsAuditedLilToon(shader, out outline);

        // lilSSAO (GekikaraStore) builds its shaders from lilToon's own pass templates (lilSubShaderBRP "Default", "DefaultUsePass" and friends, same
        // entry names) plus one block: custom.hlsl declares the SSAO uniforms and _SSAOMask, custom_insert.hlsl's BEFORE_FOG darkens fd.col from the
        // camera depth texture. That reads only fd.N, fd.uvMain, positionCS/SS and depth, which lilToon already reads: no new vertex input,
        // object-space read, ID mask or texture other than _SSAOMask, sampled only while _SSAO is on (lilSSAO_ApplySSAO returns before the sample).
        // Its "_o" entries list their passes in their own block; the outline flag still comes from the file name, which keeps outline textures.
        // Hashes of every non-meta file of the audited folders; any other version is compiled instead. The second (2026-10-13 update) adds a
        // vertex-to-fragment member computed from positionWS and positionCS, reads camera depth through its own point sampler and no longer injects
        // SSAO into the fur entries: the above still holds.
        private static readonly HashSet<string> LilSsaoFingerprints = new HashSet<string>(StringComparer.Ordinal)
        {
            "cf52f8810ecc6f980c3566cc4586ddb166184af32da3d78c3484e68e5c62219d",
            "e35681be90382a8d1ecf1445a6063f8150729ec56bb0a926effbf51457c6a0ff",
        };
        private static readonly Dictionary<string, bool> LilSsaoFolders = new Dictionary<string, bool>(StringComparer.Ordinal);

        internal static bool IsAuditedLilSsaoFolder(string folder) => AuditedLilSsao(folder);

        private static bool AuditedLilSsao(string folder)
        {
            folder = folder.Replace('\\', '/');
            if (LilSsaoFolders.TryGetValue(folder, out bool known)) return known;
            bool audited = false;
            try
            {
                var files = System.IO.Directory.GetFiles(folder).Select(System.IO.Path.GetFileName)
                    .Where(f => !f.EndsWith(".meta", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var stream = new System.IO.MemoryStream())
                {
                    foreach (string f in files)
                    {
                        string text = System.IO.File.ReadAllText(System.IO.Path.Combine(folder, f)).Replace("\r\n", "\n");
                        var bytes = System.Text.Encoding.UTF8.GetBytes(f + "\n" + text + "\n");
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    string hash = string.Concat(sha.ComputeHash(stream.ToArray()).Select(b => b.ToString("x2")));
                    audited = LilSsaoFingerprints.Contains(hash);
                }
            }
            catch (Exception) { audited = false; }
            return LilSsaoFolders[folder] = audited;
        }

        private static bool IsAuditedLilToon(Shader shader, out bool outline)
        {
            outline = false;
            string path = AssetDatabase.GetAssetPath(shader);
            string file = System.IO.Path.GetFileName(path);
            if (path.EndsWith(".lilcontainer", StringComparison.Ordinal))
            {
                file = System.IO.Path.ChangeExtension(file, ".shader");
                if (!LilToonEntries.Contains(file) || !AuditedLilSsao(System.IO.Path.GetDirectoryName(path))) return false;
            }
            else if (path != LilToonSourceGuard.Root + "/Shader/" + file || !LilToonEntries.Contains(file)) return false;
            if (!(LilToonSourceGuard.Version is string version) || !AuditedLilToonVersions.Contains(version)) return false;
            outline = file.EndsWith("_o.shader", StringComparison.Ordinal) || file.EndsWith("_oo.shader", StringComparison.Ordinal);
            return true;
        }

        // Returns extra keyword sets to compile with the material's own, so every variant a world or the lighting can pick is seen: none, each global
        // alone, and the lighting sets (not all globals at once: exclusive light keywords together fail to compile in some shaders, which logs an
        // error). clean turns false when the shader's keyword space could not be read (BuiltInGlobals alone are used).
        internal static string[][] VariantSets(Shader shader, ref bool clean)
        {
            string[] globals;
            try { globals = shader.keywordSpace.keywords.Where(k => k.isOverridable).Select(k => k.name).Union(BuiltInGlobals).ToArray(); }
            catch (Exception) { globals = BuiltInGlobals; clean = false; }
            return new[] { new string[0] }.Concat(globals.Select(g => new[] { g })).Concat(LightingSets).ToArray();
        }

        // lilToon cuts features an avatar does not use out of its shader files during the upload. After a crash they stay cut, but the next upload
        // makes them again for its own avatar, so what they read meanwhile says nothing. Only files lilToon makes: another shader with this mark
        // (written on top of lilToon's includes) keeps what it reads.
        internal static bool CutDown(Shader shader) => WithPassSources(shader).Any(source =>
        {
            string path = AssetDatabase.GetAssetPath(source);
            if (!path.StartsWith(LilToonSourceGuard.Root + "/Shader/", StringComparison.Ordinal) && !path.EndsWith(".lilcontainer", StringComparison.OrdinalIgnoreCase)) return false;
            if (OptimizedInEditor) return true;
            var subshader = ShaderUtil.GetShaderData(source).ActiveSubshader;
            return subshader != null && Enumerable.Range(0, subshader.PassCount).Any(p => subshader.GetPass(p).SourceCode?.Contains("#define LIL_INPUT_OPTIMIZED") == true) ||
                InputsCut(LilToonSourceGuard.Root + "/Shader/Includes/lil_common_input_");
        });

        // With lilToon's "[Debug] Optimize in editor" its files always hold only what some scene's materials use, not necessarily this avatar's, and
        // carry no mark. The upload makes them again here too. lilToon reads the lock file after the project's settings, so the first readable of the
        // two decides.
        internal static string[] LilToonSettings; // Null: lilToon's own. For tests.
        private static bool? optimizedInEditor; // Read once per build.
        private static bool OptimizedInEditor => optimizedInEditor ??= (LilToonSettings ?? new[] { LilToonSourceGuard.Root + "/SettingLock.json", "ProjectSettings/lilToonSetting.json" }).Select(path =>
        {
            try { return File.Exists(path) ? JsonUtility.FromJson<LilToonSetting>(File.ReadAllText(path))?.isDebugOptimize : null; }
            catch (Exception) { return null; }
        }).FirstOrDefault(on => on != null) ?? false;
        [Serializable] private sealed class LilToonSetting { public bool isDebugOptimize; }

        // Early lilToon versions leave no mark in the shader file, but all write the baked values into the _opt include, otherwise a copy of _base.
        internal static bool InputsCut(string include) => File.Exists(include + "opt.hlsl") && File.Exists(include + "base.hlsl") &&
            File.ReadAllText(include + "opt.hlsl").Replace("\r", "") != File.ReadAllText(include + "base.hlsl").Replace("\r", "");

        // When the subshader in use has no shadow pass, Unity takes one from the shader's other subshaders, then from its Fallback. The checks
        // compile only the subshader in use, so that pass could read anything. Unity's built-in shaders end the search: what their shadow passes read
        // by name is kept for VRChat's fallback anyway.
        internal static bool BorrowsShadow(Shader shader)
        {
            bool Casts(ShaderData.Subshader subshader) => subshader != null && Enumerable.Range(0, subshader.PassCount)
                .Any(p => "ShadowCaster".Equals(subshader.GetPass(p).FindTagValue(new ShaderTagId("LightMode")).name, StringComparison.OrdinalIgnoreCase));
            if (Casts(ShaderUtil.GetShaderData(shader).ActiveSubshader)) return false;
            for (var seen = new HashSet<Shader>(); shader && seen.Add(shader);)
            {
                string path = AssetDatabase.GetAssetPath(shader);
                if (path.StartsWith("Resources/", StringComparison.Ordinal) || path.StartsWith("Library/", StringComparison.Ordinal)) return false;
                var data = ShaderUtil.GetShaderData(shader);
                if (Enumerable.Range(0, data.SerializedSubshaderCount).Any(s => Casts(data.GetSerializedSubshader(s)))) return true; // Its own, without its fallback's.
                using (var serialized = new SerializedObject(shader))
                    shader = Shader.Find(serialized.FindProperty("m_ParsedForm.m_FallbackName")?.stringValue ?? "");
            }
            return false;
        }

        // The shader and every shader it takes passes from.
        private static List<Shader> WithPassSources(Shader shader)
        {
            var shaders = new List<Shader>();
            void Add(Shader next)
            {
                if (!next || shaders.Contains(next)) return;
                shaders.Add(next);
                foreach (var (name, _) in ShaderFacts.UsePasses(next)) Add(Shader.Find(name));
            }
            Add(shader);
            return shaders;
        }

        // A variant that fails to compile leaves an error on the shader its pass comes from (this one, or one a UsePass names) until it is imported
        // again, and other tools then take the material for broken (VRCFury's upload check). A check that compiles first asks which of these shaders
        // have none, and afterwards clears the errors it made there (with any earlier warnings, which change nothing).
        internal static List<Shader> WithoutError(Shader shader) => WithPassSources(shader).Where(s => !ShaderUtil.ShaderHasError(s)).ToList();

        internal static void ClearErrors(List<Shader> clean)
        {
            foreach (var shader in clean.Where(ShaderUtil.ShaderHasError)) ShaderUtil.ClearShaderMessages(shader);
        }

        // Global keywords the Built-in pipeline turns on together (forward base and add lights with shadows, probes, vertex lights and fog), for
        // uniforms and inputs declared only when two or more are on.
        private static readonly string[][] LightingSets =
        {
            new[] { "DIRECTIONAL", "LIGHTPROBE_SH" }, new[] { "DIRECTIONAL", "SHADOWS_SCREEN" }, new[] { "DIRECTIONAL", "LIGHTPROBE_SH", "SHADOWS_SCREEN" },
            new[] { "DIRECTIONAL", "LIGHTPROBE_SH", "VERTEXLIGHT_ON" }, new[] { "DIRECTIONAL", "LIGHTPROBE_SH", "SHADOWS_SCREEN", "VERTEXLIGHT_ON" },
            new[] { "DIRECTIONAL", "LIGHTPROBE_SH", "FOG_LINEAR" }, new[] { "DIRECTIONAL", "LIGHTPROBE_SH", "FOG_EXP2" },
            new[] { "POINT", "SHADOWS_CUBE" }, new[] { "SPOT", "SHADOWS_DEPTH" }, new[] { "POINT_COOKIE", "SHADOWS_CUBE" }, new[] { "DIRECTIONAL_COOKIE", "SHADOWS_SCREEN" },
        };

        // Global keywords the Built-in render pipeline sets on avatars in VRChat (lights, shadows, probes, lightmaps, fog, instancing, stereo
        // rendering).
        private static readonly string[] BuiltInGlobals =
            ("DIRECTIONAL DIRECTIONAL_COOKIE POINT POINT_COOKIE SPOT SHADOWS_SCREEN SHADOWS_DEPTH SHADOWS_CUBE SHADOWS_SOFT " +
             "LIGHTPROBE_SH VERTEXLIGHT_ON LIGHTMAP_ON DIRLIGHTMAP_COMBINED DYNAMICLIGHTMAP_ON LIGHTMAP_SHADOW_MIXING SHADOWS_SHADOWMASK " +
             "FOG_LINEAR FOG_EXP FOG_EXP2 INSTANCING_ON UNITY_SINGLE_PASS_STEREO STEREO_INSTANCING_ON STEREO_MULTIVIEW_ON UNITY_HDR_ON").Split(' ');

        internal static bool Android => ForceAndroid ?? EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android;
        internal static bool? ForceAndroid; // Tests: compile for Android without switching the build target.

        // Direct3D on PC; Vulkan and OpenGL ES 3 on Android (a channel is kept if either declares it).
        private static (ShaderCompilerPlatform, BuildTarget)[] Targets => Android
            ? new[] { (ShaderCompilerPlatform.Vulkan, BuildTarget.Android), (ShaderCompilerPlatform.GLES3x, BuildTarget.Android) }
            : new[] { (ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64) };

        // Declared by any pass that can draw this material on the build's graphics APIs.
        internal static HashSet<VertexAttribute> Inputs(Material material)
        {
            var shader = material.shader;
            string key = CacheKey(material);
            if (CompiledInputs.TryGetValue(key, out var cached)) return cached;
            var inputs = new HashSet<VertexAttribute>();
            if (SkinnedMeshMerger.Broken(shader) || CutDown(shader) || BorrowsShadow(shader)) { inputs.UnionWith(Optional); return CompiledInputs[key] = inputs; } // Keep everything.
            string fact = ShaderFacts.Key(material, Android ? "android" : "d3d", "inputs|" + CompileTables);
            if (ShaderFacts.TryGet("inputs", fact, out string known))
                return CompiledInputs[key] = new HashSet<VertexAttribute>(known.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => (VertexAttribute)int.Parse(s)));
            bool clean = true; // Only a result from a complete, normal compile is kept on disk.
            var cleanShaders = WithoutError(shader);
            try
            {
                var subshader = ShaderUtil.GetShaderData(shader).ActiveSubshader;
                // Globals come from the shader's whole keyword space, a superset of each pass's own (a pass ignores undeclared keywords). Asking per
                // pass (ShaderUtil.GetPassKeywords) logs "Invalid pass identifier" for passes taken from other shaders, and "Snippet not found" when
                // keyword data is not loaded. The Built-in pipeline's globals are always added, so a space that comes back short (data not loaded)
                // cannot hide a variant. The lighting sets cover combinations (a shadowed point light) one global alone misses.
                var sets = VariantSets(shader, ref clean).ToList();
                var globals = sets.Where(s => s.Length == 1).Select(s => s[0]).ToArray();
                sets.Add(globals);
                for (int p = 0; p < subshader.PassCount; p++)
                {
                    var pass = subshader.GetPass(p);
                    if (!Drawn(pass) || !pass.HasShaderStage(ShaderType.Vertex)) continue;
                    var results = new Dictionary<string, ShaderData.VariantCompileInfo>(StringComparer.Ordinal);
                    foreach (var extra in sets)
                    {
                        var keywords = material.shaderKeywords.Concat(extra).ToArray();
                        foreach (var (platform, target) in Targets)
                        {
                            // Same text as an earlier variant: same variant, so reuse its result (a failure too).
                            string text = Preprocessed(pass, ShaderType.Vertex, keywords, platform, target);
                            string variant = platform + "|" + (text != null ? Hash128.Compute(text).ToString() : string.Join(" ", extra));
                            if (!results.TryGetValue(variant, out var info)) results[variant] = info = pass.CompileVariant(ShaderType.Vertex, keywords, platform, target);
                            // Without Position the list may be incomplete (a reflection gap would strip every channel).
                            if (info.Success && info.Attributes != null && info.Attributes.Contains(VertexAttribute.Position)) inputs.UnionWith(info.Attributes);
                            else if (info.Success) { inputs.UnionWith(Optional); clean = false; }
                            else if (!ReferenceEquals(extra, globals)) { inputs.UnionWith(Optional); clean = false; } // All globals at once may conflict.
                        }
                    }
                }
            }
            catch (Exception) { inputs.UnionWith(Optional); clean = false; }
            finally { ClearErrors(cleanShaders); }
            if (clean) ShaderFacts.Put("inputs", fact, string.Join(" ", inputs.Select(a => ((int)a).ToString())));
            CompiledInputs[key] = inputs;
            return inputs;
        }

        // What a material's variants read. Read: names seen in compiled variants (all there are when All is set). Unread: groups of names (see
        // Uniforms) no variant reads. Compiled: variants compiled so far.
        private sealed class KnownUniforms
        {
            public readonly HashSet<string> Read = new HashSet<string>(StringComparer.Ordinal), Unread = new HashSet<string>(StringComparer.Ordinal), Compiled = new HashSet<string>(StringComparer.Ordinal);
            public string Fact;
        }
        private static readonly Dictionary<string, KnownUniforms> CompiledUniforms = new Dictionary<string, KnownUniforms>(); // Null: cannot be told.
        private const string FailedCompile = "<failed>";

        // Code tables the compiled facts depend on; part of their disk key, so changing one recompiles.
        private static string compileTables;
        internal static string CompileTables => compileTables ?? (compileTables = FingerprintService.Hash(System.Text.Encoding.UTF8.GetBytes(
            string.Join(" ", BuiltInGlobals) + "|" + string.Join(";", LightingSets.Select(s => string.Join(" ", s))) + "|" + string.Join(" ", Optional) +
            "|vertex-inputs: no meta or never, shader and built-in globals each alone, all at once and each lighting set|uniforms and texture bindings: no meta or never, vertex fragment geometry hull domain, each global alone and each lighting set, synthetic failures skipped")));

        // The dependency hash covers includes: only a shader edited since the last build is compiled again. Keywords the shader does not declare
        // (left from an earlier one) change no variant and are left out.
        internal static string CacheKey(Material material) => (Android ? "android|" : "") + material.shader.GetInstanceID() + "|" +
            AssetDatabase.GetAssetDependencyHash(AssetDatabase.GetAssetPath(material.shader)) + "|" +
            string.Join(" ", material.shaderKeywords.Where(k => material.shader.keywordSpace.FindKeyword(k).isValid).OrderBy(k => k, StringComparer.Ordinal));

        // Which of the asked names any stage of any drawn pass reads, in each variant the material can draw with on PC (its keywords alone, with each
        // global keyword, and with the lighting sets); null when unknown because a variant does not compile or the shadow pass comes from elsewhere
        // (BorrowsShadow). needed: groups of names, each a texture and the values stored with it, or one value. A group is read when one of its names
        // is in the result, which can hold other names too.
        // A shader has over a hundred variants; compiling one can take seconds, preprocessing milliseconds: a variant is compiled only when its text
        // is new and can read a group no earlier one read.
        internal static HashSet<string> Uniforms(Material material, List<string[]> needed)
        {
            var shader = material.shader;
            string key = CacheKey(material);
            string[] Names(string text) => text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (!CompiledUniforms.TryGetValue(key, out var known))
            {
                known = new KnownUniforms { Fact = ShaderFacts.Key(material, "d3d", "uniforms|" + CompileTables) };
                CompiledUniforms[key] = known = ShaderFacts.TryGet("uniforms-failed", known.Fact, out _) || CutDown(shader) || BorrowsShadow(shader) ? null : known;
            }
            if (known == null) return null;
            string Id(string[] group) => string.Join(",", group);
            bool Read(string[] group) => group.Any(known.Read.Contains);
            var open = needed.Where(g => !Read(g) && !known.Unread.Contains(Id(g))).ToList();
            // Kept on disk under the names asked about, which the next build asks again: holds the names read, so groups without one are unread.
            // ("uniforms-partial" entries hold a name of every group.)
            string asked = string.Join(";", needed.Select(Id).OrderBy(s => s, StringComparer.Ordinal));
            string AskedKey(string names) => known.Fact == null ? null : known.Fact + "|asked:" + names;
            string answer = AskedKey(FingerprintService.Hash(System.Text.Encoding.UTF8.GetBytes(asked)));
            void Keep() => ShaderFacts.Put("uniforms-asked", answer, string.Join(" ", needed.Where(Read).Select(g => g.First(known.Read.Contains)).Distinct()));
            if (open.Count == 0)
            {
                if (!ShaderFacts.TryGet("uniforms-asked", answer, out _)) Keep(); // From memory: the next build asks before that memory exists.
                return known.Read;
            }
            if (ShaderFacts.TryGet("uniforms-asked", answer, out string stored) || ShaderFacts.TryGet("uniforms-partial", AskedKey(asked), out stored))
            {
                known.Read.UnionWith(Names(stored));
                known.Unread.UnionWith(needed.Where(g => !Read(g)).Select(Id));
                return known.Read;
            }
            var cleanShaders = WithoutError(shader);
            try
            {
                var subshader = ShaderUtil.GetShaderData(shader).ActiveSubshader;
                void Add(ShaderData.ConstantInfo[] fields)
                {
                    foreach (var field in fields ?? Array.Empty<ShaderData.ConstantInfo>())
                    {
                        known.Read.Add(field.Name);
                        Add(field.StructFields);
                    }
                }
                // The material's keywords alone and the fragment stage first: they read the most names. Then the Built-in pipeline's globals one at a
                // time (asking each stage for its own list logs errors; all at once defines conflicting light textures, an error Unity keeps on the
                // shader).
                var variants = from extra in new[] { new string[0] }.Concat(BuiltInGlobals.Select(g => new[] { g })).Concat(LightingSets)
                               from stage in new[] { ShaderType.Fragment, ShaderType.Vertex, ShaderType.Geometry, ShaderType.Hull, ShaderType.Domain }
                               from p in Enumerable.Range(0, subshader.PassCount)
                               let pass = subshader.GetPass(p)
                               where Drawn(pass) && pass.HasShaderStage(stage)
                               select (extra, stage, p, pass);
                foreach (var (extra, stage, p, pass) in variants)
                {
                    if (open.Count == 0) break;
                    var keywords = material.shaderKeywords.Concat(extra).ToArray();
                    string text = Preprocessed(pass, stage, keywords, ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                    string variant = p + "|" + stage + "|" + (text != null ? Hash128.Compute(text).ToString() : string.Join(" ", extra));
                    if (known.Compiled.Contains(variant) || text != null && !CanRead(text, open.SelectMany(g => g))) continue;
                    known.Compiled.Add(variant);
                    ShaderData.VariantCompileInfo Compile() => pass.CompileVariant(stage, keywords, ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                    bool Wrong(ShaderData.VariantCompileInfo compiled) => compiled.Messages != null && compiled.Messages.Any(m => m.severity == ShaderCompilerMessageSeverity.Error && SourceError(m.message, m.line));
                    var info = Compile();
                    if (!info.Success && !Wrong(info)) info = Compile();
                    if (info.Success)
                    {
                        foreach (var buffer in info.ConstantBuffers ?? Array.Empty<ShaderData.ConstantBufferInfo>()) Add(buffer.Fields);
                        // A saved texture no variant binds is never read.
                        foreach (var texture in info.TextureBindings ?? Array.Empty<ShaderData.TextureBindingInfo>()) known.Read.Add(texture.Name);
                        open.RemoveAll(Read);
                    }
                    // A pipeline keyword added here can make a variant Unity never builds (e.g. SHADOWS_SHADOWMASK alone in a pass that only lists
                    // light types); its failure is skipped. With the material's keywords alone Unity built the variant, so a failure is real: every
                    // value stays, and it is kept on disk so later builds do not compile the same shader again (the key changes with the shader).
                    // When the compiler failed, not the shader, nobody knows what the variant reads: every value stays in this build only.
                    else if (extra.Length == 0 || !Wrong(info))
                    {
                        if (Wrong(info)) ShaderFacts.Put("uniforms-failed", known.Fact, FailedCompile);
                        CompiledUniforms[key] = null;
                        return null;
                    }
                }
            }
            catch (Exception)
            {
                CompiledUniforms[key] = null;
                return null;
            }
            finally { ClearErrors(cleanShaders); }
            known.Unread.UnionWith(open.Select(Id));
            Keep();
            return known.Read;
        }

        // Whether the error is about the shader's source and so comes back at every try. The compiler can also run out of memory or lose its process.
        internal static bool SourceError(string message, int line) => line > 0 &&
            message.IndexOf("out of memory", StringComparison.OrdinalIgnoreCase) < 0 && message.IndexOf("internal error", StringComparison.OrdinalIgnoreCase) < 0;

        // Includes and macros resolved; null when it cannot be had.
        private static string Preprocessed(ShaderData.Pass pass, ShaderType stage, string[] keywords, ShaderCompilerPlatform platform, BuildTarget target)
        {
            var result = pass.PreprocessVariant(stage, keywords, platform, target, true);
            return result.Success && !string.IsNullOrEmpty(result.PreprocessedCode) ? result.PreprocessedCode : null;
        }

        // Whether a variant with this text can read any of these names. Not if a name is absent, or there only once outside a function and a struct:
        // that is an unused declaration.
        internal static bool CanRead(string text, IEnumerable<string> names)
        {
            var wanted = new HashSet<string>(names, StringComparer.Ordinal);
            var first = new HashSet<char>(wanted.Where(n => n.Length > 0).Select(n => n[0]));
            var declared = new HashSet<string>(StringComparer.Ordinal);
            int depth = 0;
            bool buffer = false; // The next brace opens a constant buffer, whose members are declared like globals.
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '{') { if (buffer) buffer = false; else depth++; }
                else if (text[i] == '}' && depth > 0) depth--;
                int start = i;
                while (i < text.Length && (text[i] == '_' || char.IsLetterOrDigit(text[i]))) i++;
                if (i == start) continue;
                int length = i-- - start;
                if (length == 7 && string.CompareOrdinal(text, start, "cbuffer", 0, 7) == 0) buffer = true;
                if (!first.Contains(text[start])) continue;
                string name = text.Substring(start, length);
                if (wanted.Contains(name) && (depth > 0 || !declared.Add(name))) return true;
            }
            return false;
        }

        // Null if any other data changed. narrow: UV channels kept with their first two components only. unread: see Unread.
        private static Mesh Strip(Mesh mesh, VertexAttribute[] channels, VertexAttribute[] narrow, Dictionary<VertexAttribute, bool[]> unread)
        {
            var copy = MeshCopy.Edited(mesh, edited =>
            {
                foreach (var channel in channels)
                {
                    if (channel == VertexAttribute.Tangent) edited.tangents = null;
                    else if (channel == VertexAttribute.Color) edited.colors32 = null;
                    else edited.SetUVs(channel - VertexAttribute.TexCoord0, (Vector2[])null);
                }
                foreach (var channel in narrow)
                {
                    var uvs = new List<Vector2>();
                    mesh.GetUVs(channel - VertexAttribute.TexCoord0, uvs);
                    edited.SetUVs(channel - VertexAttribute.TexCoord0, uvs);
                }
                if (unread.ContainsKey(VertexAttribute.Tangent)) edited.tangents = Tangents(mesh, unread);
                if (!unread.ContainsKey(VertexAttribute.Color)) return;
                if (mesh.GetVertexAttributeFormat(VertexAttribute.Color) == VertexAttributeFormat.UNorm8) edited.colors32 = Colours(mesh, unread).Select(c => (Color32)c).ToArray();
                else edited.colors = Colours(mesh, unread);
            });
            if (SameExcept(mesh, copy, channels, narrow, unread) && MeshCopy.SameSteps(mesh, copy)) return copy;
            UnityEngine.Object.DestroyImmediate(copy);
            return null;
        }

        private static bool SameExcept(Mesh a, Mesh b, VertexAttribute[] removed, VertexAttribute[] narrowed, Dictionary<VertexAttribute, bool[]> unread)
        {
            var expected = a.GetVertexAttributes().Where(d => !removed.Contains(d.attribute)).Select(d => (d.attribute, d.format, narrowed.Contains(d.attribute) ? 2 : d.dimension));
            var actual = b.GetVertexAttributes().Select(d => (d.attribute, d.format, d.dimension));
            if (!new HashSet<(VertexAttribute, VertexAttributeFormat, int)>(expected).SetEquals(actual) || b.vertexCount != a.vertexCount) return false;
            if (removed.Any(b.HasVertexAttribute)) return false;
            if (!a.vertices.SequenceEqual(b.vertices) || !a.normals.SequenceEqual(b.normals) || a.bounds != b.bounds) return false;
            if (!removed.Contains(VertexAttribute.Tangent) && !Tangents(a, unread).SequenceEqual(b.tangents)) return false;
            if (!removed.Contains(VertexAttribute.Color) && !Colours(a, unread).SequenceEqual(b.colors)) return false;
            for (int i = 0; i < 8; i++)
            {
                if (removed.Contains(VertexAttribute.TexCoord0 + i)) continue;
                List<Vector4> x = new List<Vector4>(), y = new List<Vector4>();
                a.GetUVs(i, x); b.GetUVs(i, y);
                if (narrowed.Contains(VertexAttribute.TexCoord0 + i) ? !x.Select(v => (Vector2)v).SequenceEqual(y.Select(v => (Vector2)v)) : !x.SequenceEqual(y)) return false;
            }
            if (!a.GetBonesPerVertex().SequenceEqual(b.GetBonesPerVertex()) || !a.GetAllBoneWeights().SequenceEqual(b.GetAllBoneWeights()) ||
                !a.bindposes.SequenceEqual(b.bindposes)) return false;
            if (a.indexFormat != b.indexFormat || a.subMeshCount != b.subMeshCount) return false;
            for (int i = 0; i < a.subMeshCount; i++)
            {
                var x = a.GetSubMesh(i); var y = b.GetSubMesh(i);
                if (x.topology != y.topology || x.indexStart != y.indexStart || x.indexCount != y.indexCount || x.baseVertex != y.baseVertex ||
                    !a.GetIndices(i, false).SequenceEqual(b.GetIndices(i, false))) return false;
            }
            return MeshCopy.SameShapes(a, b, tangents: !removed.Contains(VertexAttribute.Tangent));
        }
    }
}
