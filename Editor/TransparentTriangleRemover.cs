using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Remove Transparent Triangles): removes triangles the shader discards whole, because the texture is fully transparent everywhere they
    // read it. They count towards the avatar's triangles and are drawn, but show nothing.
    // Not lossless: from a distance smaller mips blend nearby visible texels into them, a faint edge a pixel or two wide that goes too; and where a
    // collapsed outline has no texture, lilToon's shadow pass reads alpha 1, so the invisible surface casts a shadow that also goes.
    // - Only lilToon's own cutout and transparent entries (not Lite, Multi, fur, gem, refraction or overlay), whose passes all clip at the alpha of
    //   _MainTex times a colour. Outline passes clip at _OutlineTex, which must be as transparent, unless the outline has no width and is deleted.
    //   Nothing that can raise a zero alpha or move the lookup may be on or animated (Properties), and VRChat's fallback shader must read the alpha
    //   too.
    // - Every material the slot can show, swapped-in ones included, must qualify.
    // - Alpha must be zero at full resolution on every texel the triangle covers and Band texels around it.
    // Triangle numbers restart with every submesh, and none of these entries has a geometry or tessellation stage or reads SV_PrimitiveID, so nothing
    // else in the submesh can notice. Vertices are never touched, so their numbering stays (a later optimizer's merge drops unused ones and
    // renumbers: a mesh lilToon's ID mask hides parts of is then left alone; fur strands, whose random direction comes from the numbers too, only
    // fall differently); UnusedVertexRemover drops the ones left over.
    internal sealed class TransparentTriangleRemover : Pass
    {
        private const int Band = 4;

        internal override bool On(Settings settings) => settings.RemoveTransparentTriangles;

        internal override void Run(Edit edit)
        {
            int meshes = 0, triangles = 0;
            var kept = new Dictionary<string, List<string>>(); // Renderers whose triangles could not be judged, by reason.
            var alphas = new Dictionary<(Texture2D, TextureWrapMode, TextureWrapMode), bool[]>();
            foreach (var users in edit.Meshes(Tie.MeshSwap | Tie.PropertyBlock))
            {
                void Why(string reason)
                {
                    var names = kept.At(reason);
                    names.AddRange(users.Select(r => r.name).Except(names));
                }
                if (!edit.MeshesFinal && users.Any(r => HidesByVertexNumber(r, edit.Avatar))) { Why("lilToon's ID mask hides parts of it by number, and the later optimizer renumbers them"); continue; }
                var mesh = users.Key;
                var left = new Dictionary<int, int[]>();
                int removed = 0;
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                    var lookups = Lookups(users, s, mesh.subMeshCount, edit.Avatar);
                    if (lookups == null)
                    {
                        if (users.Any(r => r.sharedMaterials.ElementAtOrDefault(s) is Material m && m && m.renderQueue >= 2450)) // Opaque ones have none to remove.
                            Why("a part of it that draws late does not use just one material Arclight can judge (plain lilToon cutout or transparent, its textures set, that nothing changes)");
                        continue;
                    }
                    var index = mesh.GetIndices(s, false);
                    var visible = Visible(mesh, s, index, lookups, alphas);
                    if (visible.Length == index.Length) continue;
                    left[s] = visible;
                    removed += (index.Length - visible.Length) / 3;
                }
                if (removed == 0) continue;
                edit.Draw(users, MeshCopy.Edited(mesh, copy =>
                {
                    foreach (var pair in left) copy.SetIndices(pair.Value, MeshTopology.Triangles, pair.Key, false, (int)mesh.GetBaseVertex(pair.Key));
                }));
                meshes++;
                triangles += removed;
            }
            edit.WhyNot("mesh not checked for transparent triangles", "meshes not checked for transparent triangles", kept);
            if (triangles == 0) edit.Nothing("Remove Transparent Triangles", kept.Count > 0 ? null : "It found no fully transparent triangle.");
            else edit.Say("Removed " + OptimizationLog.Plural(triangles, "fully transparent triangle") + " from " + OptimizationLog.Plural(meshes, "mesh", "meshes") + ".");
        }

        // Whether lilToon's ID mask hides, or can be animated to hide, vertices by number.
        private static bool HidesByVertexNumber(Renderer renderer, AvatarAnalysis analysis)
        {
            bool Mask(string property) => property.StartsWith("_IDMask", StringComparison.Ordinal);
            return analysis.AnimatedMaterialProperties(renderer).Any(Mask) || analysis.ShownMaterials(renderer).Any(m => m && m.HasProperty("_IDMask1") &&
                m.GetFloat("_IDMaskFrom") == 8 && Enumerable.Range(1, 8).Any(i => m.GetFloat("_IDMask" + i) != 0 || m.GetFloat("_IDMaskPrior" + i) != 0));
        }

        // Can raise a zero alpha, move the lookup or change where the shader clips: none may be animated.
        private static readonly string[] Properties = { "_Cutoff", "_PreCutoff", "_MainTex", "_MainTex_ST", "_MainTex_ScrollRotate", "_OutlineTex", "_OutlineTex_ST", "_OutlineTex_ScrollRotate",
            "_ShiftBackfaceUV", "_AlphaMaskMode", "_UseMain2ndTex", "_UseMain3rdTex", "_Main2ndTexAlphaMode", "_Main3rdTexAlphaMode", "_UseDither", "_UseParallax", "_UsePOM", "_OutlineWidth", "_OutlineDeleteMesh" };
        private static readonly HashSet<string> Entries = new HashSet<string>(
            "lts_cutout lts_cutout_o lts_trans lts_trans_o lts_onetrans lts_onetrans_o lts_twotrans lts_twotrans_o".Split(' ').Select(n => n + ".shader"), StringComparer.Ordinal);

        // Lookups that decide this submesh's alpha, for every material it can be drawn with; null when one does not qualify.
        private static List<(Texture2D Texture, SamplingPath Path)> Lookups(IEnumerable<Renderer> renderers, int submesh, int submeshes, AvatarAnalysis analysis)
        {
            var lookups = new List<(Texture2D, SamplingPath)>();
            foreach (var renderer in renderers)
            {
                var slots = renderer.sharedMaterials;
                // Extra slots draw the last submesh again; an animation can swap any slot.
                if (slots.Length < submeshes || slots.Length > submeshes && submesh == submeshes - 1) return null;
                if (analysis.AnimatedMaterialProperties(renderer).Any(Properties.Contains) || TextureUsageScanner.HasPropertyBlock(renderer) ||
                    analysis.ReferencesTo(renderer).Any(c => c.GetType().Name == MaterialContacts.ReceiverTypeName)) return null;
                foreach (var material in analysis.SwappedMaterials(renderer).Prepend(slots[submesh]).Distinct())
                {
                    if (!material || !ClipsAtZeroAlpha(material, out bool outline)) return null;
                    foreach (string property in outline ? new[] { "_MainTex", "_OutlineTex" } : new[] { "_MainTex" })
                    {
                        if (!(material.GetTexture(property) is Texture2D texture)) return null;
                        var sampling = ShaderAdapterRegistry.Describe(material, property);
                        if (!sampling.Supported || sampling.NotSampled) return null;
                        lookups.AddRange(sampling.GetPaths().Select(path => (texture, path)));
                    }
                }
            }
            return lookups.Count == 0 ? null : lookups;
        }

        // lil_pass_forward_normal.hlsl and lil_common_frag_alpha.hlsl (2.4.1): alpha = texture * colour, then the layers' and mask's alpha modes (1
        // replaces, 3 adds; 2 and 4 keep a zero), dissolve (multiplies), then the clip.
        private static bool ClipsAtZeroAlpha(Material material, out bool outline)
        {
            outline = false;
            if (!material.shader || SkinnedMeshMerger.Broken(material.shader)) return false;
            string path = AssetDatabase.GetAssetPath(material.shader), file = Path.GetFileName(path);
            if (path != LilToonSourceGuard.Root + "/Shader/" + file || !Entries.Contains(file)) return false;
            float Value(string name) => material.HasProperty(name) ? material.GetFloat(name) : 0;
            bool Raises(string mode) => Value(mode) != 0 && Value(mode) != 2 && Value(mode) != 4;
            outline = file.EndsWith("_o.shader", StringComparison.Ordinal) && !(Value("_OutlineWidth") == 0 && Value("_OutlineDeleteMesh") != 0);
            string fallback = material.GetTag("VRCFallback", false, "");
            return Value("_Cutoff") >= .001f && (!file.Contains("twotrans") || Value("_PreCutoff") >= .001f) && !Raises("_AlphaMaskMode") && Value("_UseDither") == 0 &&
                !(Value("_UseMain2ndTex") != 0 && Raises("_Main2ndTexAlphaMode")) && !(Value("_UseMain3rdTex") != 0 && Raises("_Main3rdTexAlphaMode")) &&
                (ShaderAdapterRegistry.FallbackReadsAlpha(material) || fallback.IndexOf("Hidden", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static int[] Visible(Mesh mesh, int submesh, int[] index, List<(Texture2D Texture, SamplingPath Path)> lookups, Dictionary<(Texture2D, TextureWrapMode, TextureWrapMode), bool[]> alphas)
        {
            var hidden = Enumerable.Repeat(true, index.Length / 3).ToArray();
            // Differing only in label or sampler: same texels.
            foreach (var lookup in lookups.GroupBy(l => (l.Texture, l.Path.UvChannel, l.Path.Scale, l.Path.Offset, U: l.Path.WrapU(l.Texture), V: l.Path.WrapV(l.Texture))).Select(g => g.First()))
            {
                var (texture, path) = lookup;
                var wrap = (texture, path.WrapU(texture), path.WrapV(texture));
                if (!alphas.TryGetValue(wrap, out var seen)) alphas[wrap] = seen = Alpha(texture, wrap.Item2, wrap.Item3);
                if (seen == null) return index;
                MeshSnapshot snapshot;
                try { snapshot = MeshSnapshot.Read(mesh, submesh, path.UvChannel); }
                catch (InvalidOperationException) { return index; }
                Vector2 At(int corner) => Vector2.Scale(snapshot.Uvs[snapshot.Indices[corner]], path.Scale) + path.Offset;
                for (int t = 0; t < hidden.Length; t++)
                    if (hidden[t]) hidden[t] = !UvCoverageRasterizer.Touches(seen, texture.width, texture.height, At(t * 3), At(t * 3 + 1), At(t * 3 + 2), wrap.Item2, wrap.Item3);
                if (!hidden.Any(h => h)) return index;
            }
            var left = new List<int>(index.Length);
            for (int i = 0; i < hidden.Length * 3; i++) if (!hidden[i / 3]) left.Add(index[i]);
            return left.ToArray();
        }

        // Within Band of a texel whose alpha the GPU decodes above zero; null when no texel is see-through.
        private static bool[] Alpha(Texture2D texture, TextureWrapMode u, TextureWrapMode v)
        {
            if (!UnityEngine.Experimental.Rendering.GraphicsFormatUtility.HasAlphaChannel(texture.graphicsFormat) || (long)texture.width * texture.height > UvCoverageRasterizer.MaxPixels) return null;
            var seen = TextureCropper.ReadAlpha(texture).Select(a => a != 0).ToArray();
            return seen.All(s => s) ? null : UvCoverageRasterizer.Pad(seen, texture.width, texture.height, Band, u, v);
        }
    }
}
