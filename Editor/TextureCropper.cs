using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Crops a texture whose sampled area plus margin fits an aligned power-of-two part, and rewrites the tiling/offset on build copies of the
    // materials, so every lookup reads the same texel of the same mip level. A crop of width w/2^k starting at a multiple of w/2^k lines up with
    // every mip level and compression block: its levels are the original's, cut. The last levels, where the part is a few texels or less, are
    // missing; the GPU then uses the crop's last. A lookup near the edge also blends in what lies past it once a texel of its level is wider than the
    // margin. That depends on how much texture one screen pixel covers, not angle or distance alone: with a margin of 1/16 of the side the picture is
    // the same while the part is more than about 7 pixels wide in its narrowest direction. A thinner strip can differ, also seen straight on.
    // Requirements, all checked:
    // - Every lookup of every texture involved uses an adapter-audited tiling/offset ("basis") that the shader reads only for texture lookups
    //   (lilToon, Standard, Unlit/Texture, audited Poiyomi/Sunao/Mochie paths), unanimated, UVs inside the crop. Or, on an axis where lookups wrap,
    //   every lookup samples with Repeat and every authored PNG (imported at its own size) repeats exactly every cell: cropped to cell 0,
    //   tiling/offset times 2^k, first and last cells both checked on the GPU. Every texture read through a rewritten basis is cropped the same way;
    //   no lookup also reads another rewritten basis. Exception, stays uncropped: a field audited to pass through no other texture's tiling/offset
    //   (SamplingDescription.ReadsNoOtherTransform).
    // - Power-of-two sources with box-filtered mipmaps. None of these, which all read beyond the crop: crunch, coverage-preserving or border mipmaps,
    //   height-to-normal conversion, alpha-is-transparency dilation. The crop's max size keeps the original's import scale; checked after import.
    //   Sources other than PNG (PSD, TGA, TIFF, BMP, JPEG; not a normal map, see below) are read as Unity flattens them (SourceImages.Flatten, as in
    //   texture generation); their crop is a PNG with the source's import settings, under the same GPU check. On PC, a texture whose import cannot be
    //   repeated on a part (all of the above, 16-bit sources, normal maps that are no PNG) is cut out of its compressed data, block by block at every
    //   mip level, where no lookup wraps (GenerateBlocks).
    // Textures and materials linked through shared textures or bases are decided together. Materials an animation swaps in keep their original
    // textures. Crops are cached by source content and crop.
    // A texture of one colour in the part without the margin becomes a 4 x 4 one-colour copy (counted as one-colour), also where the margin keeps the
    // others whole (in a set with a texture cut out of its blocks, the part has the margin already). Same shader and importer rules as the one-colour
    // collapse, checked on the GPU against the part at each of its levels. From far away or at a steep angle it differs where the original picks up
    // surrounding colours: accepted, the copy is the cleaner picture.
    internal static class TextureCropper
    {
        internal static Pass Step(BuildContext ctx, SubstitutionState state) => new Direct("Cropping", e =>
        {
            // Counted here as each crop is applied, so a cancelled run still says what it left on the avatar.
            var crops = new Result();
            bool cancelled = false;
            try
            {
                // As in the texture pass: inventory the committed clips (including NDMF marker clips) before
                // activating the virtual context, or the scan treats marker clips as opaque and keeps everything.
                var avatar = e.Avatar;
                var inventory = AnimationSnapshot.Inventory(avatar.Root);
                ControllerCommit.Around(ctx, controllers =>
                {
                    // A user cancel is no failure and undoes nothing: crops already applied are complete and stay, so go on to report them.
                    // state.Cancelled is left alone: it means the texture pass was cancelled before applying its replacements.
                    try
                    {
                        var scan = TextureUsageScanner.Scan(avatar.Root, controllers, inventory, allowUnsupportedShaders: e.Settings.AllowUnsupportedShaders);
                        // Rasterizes and PNG-decodes every component: same progress window and cancel button as the texture pass, so a cancel reaches
                        // the crop loop.
                        using (var progress = new OptimizationProgress())
                        {
                            progress.Overall("Cropping textures", .9f);
                            Run(avatar.Root, scan, avatar, state.Replaced, AutomaticTextureOptimizer.CacheFolder, state.Coverage ??= new UvCoverageCache(), progress, crops,
                                t => e.Settings.TextureSizeCap > 0 && !e.Settings.KeepSize.Contains(t) ? e.Settings.TextureSizeCap : int.MaxValue);
                        }
                    }
                    catch (OperationCanceledException) { cancelled = true; }
                });
                bool cropped = crops.Textures > 0 || crops.Uniform > 0;
                if (cropped)
                    e.Say((crops.Textures > 0 ? "Cropped " + OptimizationLog.Plural(crops.Textures, "texture") + " to the part " + (crops.Textures == 1 ? "its meshes show" : "their meshes show") : "") +
                        (crops.Textures > 0 && crops.Uniform > 0 ? "; " : "") +
                        (crops.Uniform > 0 ? "replaced " + OptimizationLog.Plural(crops.Uniform, "one-colour texture with a 4 x 4 copy", "one-colour textures with 4 x 4 copies") : "") +
                        " (" + (100 - 100 * crops.PixelsAfter / Math.Max(1, crops.PixelsBefore)) + "% fewer pixels), on " + OptimizationLog.Plural(crops.Materials, "material") + ".");
                e.WhyNot("material whose textures were not cropped", "materials whose textures were not cropped", crops.WhyNot);
                if (crops.Fault != null) e.Note(ReportStops.Prefix + "Texture cropping skipped a texture because of an error in Arclight. Please report this: " + crops.Fault);
                if (cancelled)
                    e.Say(ReportStops.Prefix + (cropped
                        ? "Texture cropping was cancelled part-way: the " + OptimizationLog.Plural(crops.Textures + crops.Uniform, "texture already cropped or replaced stays", "textures already cropped or replaced stay") +
                          " as they are, and no further textures were cropped."
                        : "Texture cropping was cancelled before any texture was cropped."));
            }
            catch (Exception x)
            {
                e.Note(ReportStops.Prefix + BuildWarnings.Stopped(ctx.AvatarRootObject, "Texture cropping stopped", "Texture cropping stopped (" + x.GetType().Name + ": " + x.Message + ")", x));
            }
            return true;
        });

        private const string TooMuchUsed = "the mesh uses too much of a texture, or it is already small", NotCuttable = "a texture's file, size or import settings do not allow it",
            Tied = "its textures share tiling settings, so they cannot be cropped one by one";
        internal const string CurvesInTheWay = "an animated UV transform is not cropped (its curves would have to be rewritten)";

        internal sealed class Result
        {
            public int Textures, Uniform, Materials; public long PixelsBefore, PixelsAfter;
            public string Fault; // The first one nobody planned.
            // Kept from cropping by an adapter's own gate (SamplingDescription.CropReason), by reason.
            public readonly Dictionary<string, List<string>> WhyNot = new Dictionary<string, List<string>>();
        }

        // Size 2^-k per axis, cell index j. Px/Py: the axis repeats every cell and lookups wrap across it. Blocks: cut out of compressed data, as
        // their import could not be repeated on a part.
        private sealed class Crop { public int Kx, Ky, Jx, Jy; public bool Px, Py; public readonly HashSet<Texture2D> Blocks = new HashSet<Texture2D>(); }

        // Whether an animation can move this path's window over the whole texture on both axes. Then no crop exists, which a report must not confuse
        // with "cropping animated transforms is not implemented". Common case: a 32-cell page atlas sampled page by page.
        private static bool ReachesWholeTexture(SamplingPath path)
        {
            float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue;
            foreach (var transform in path.AnimatedTransforms)
            {
                minU = Mathf.Min(minU, transform.z); maxU = Mathf.Max(maxU, transform.z + transform.x);
                minV = Mathf.Min(minV, transform.w); maxV = Mathf.Max(maxV, transform.w + transform.y);
            }
            return minU <= 0f && maxU >= 1f && minV <= 0f && maxV >= 1f;
        }

        // The read-only MeshData API ignores Read/Write in the Editor (Unity docs: "In the Editor, all meshes are readable, even when Mesh.isReadable
        // is set to false"), so no readability gate; VRChat-conformant avatars keep the flag off.
        // Cancel (OperationCanceledException from progress) is checked while planning and between components, never while applying: applied
        // components are complete and stay, the one under way is untouched. A caller's own result still holds the counts after the exception, for the
        // report.
        internal static Result Run(GameObject root, ScanResult scan, AvatarAnalysis analysis, Action<Object, Object> register, string folder, UvCoverageCache coverageCache, OptimizationProgress progress, Result result, Func<Texture2D, int> cap)
        {
            result = result ?? new Result();
            if (!analysis.Complete) return result;
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            var replaceable = new HashSet<Texture2D>(TextureSizeCapPass.Replaceable(root, analysis, out var audited, orKept: true));
            // A cut-out is a texture asset, which only some textures may become (see Rewritable).
            HashSet<Texture2D> rewritable = null;
            bool AsBlocks(Texture2D t) => GeneratedTargetValidator.IsStandalone && TextureRepacker.Movable(t) && (rewritable ??= new HashSet<Texture2D>(TextureSizeCapPass.Rewritable(root, analysis, out _))).Contains(t);
            var shared = new HashSet<Material>(renderers.Where(r => !(r is MeshRenderer) && !(r is SkinnedMeshRenderer)).SelectMany(r => r.sharedMaterials));
            var components = Linked(scan, replaceable, result.WhyNot, out var groups);
            var croppedSources = new HashSet<Texture>();
            // Textures of one material often share every sampling path (main and normal map): coverage is built once. The generation pass's cache can
            // be reused: keys pin content, not the pass.
            var coverage = coverageCache ?? new UvCoverageCache();
            bool android = EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android;
            foreach (var (textures, rewritten, componentPaths) in components)
            {
                progress?.CheckCancelled(); // Must not wait for the next rasterize/PNG decode.
                void Keep(string reason)
                {
                    if (rewritten.Count == 0) return; // Nothing samples these, so there is no material to name.
                    var names = result.WhyNot.At(reason);
                    names.AddRange(rewritten.Select(b => b.Item1.name).Distinct().Except(names).ToList());
                }
                if (rewritten.Any(b => shared.Contains(b.Item1))) { Keep("a particle system, trail or line uses it, or a material that shares its textures"); continue; } // Coverage does not know where a particle, trail or line reads it.
                // No lookup may also read another tiling/offset that is being rewritten.
                if (componentPaths.Any(p => (p.Path.Dependencies ?? new[] { p.Path.Basis }).Any(d => d != p.Path.Basis && rewritten.Contains((p.Use.Material, d))))) { Keep(Tied); continue; }
                if (rewritten.Any(b => renderers.Any(r => r.sharedMaterials.Contains(b.Item1) &&
                    analysis.AnimatedMaterialProperties(r).Any(p => p == b.Item2 + "_ST")))) { Keep(CurvesInTheWay); continue; }
                if (rewritten.Select(b => b.Item1).Distinct().Any(m => MovesInFallback(m, textures, rewritten))) { Keep("it, or a material that shares its textures, would look wrong to people who block your shaders"); continue; }
                Crop crop, tight;
                string why;
                try { crop = Plan(textures, groups, componentPaths, coverage, AsBlocks, cap, out tight, out why, progress == null ? null : (Action)progress.CheckCancelled); }
                catch (OperationCanceledException) { throw; } // Cancel must reach the pass, not hide as an unsupported texture.
                catch (Exception) { Keep(NotCuttable); continue; }
                // A texture that also ships whole (ScanResult.Kept) costs its crop; only the set's others save, by what the crop cuts off.
                bool Saves(Crop c) => c != null && textures.Sum(t => scan.Kept.Contains(t) ? CostHints.Bytes(t) : (1 - (1L << (c.Kx + c.Ky))) * CostHints.Bytes(t)) < 0;
                if (!Saves(tight)) { Keep(tight == null ? why : TooMuchUsed); continue; }
                if (!Saves(crop)) crop = null; // One-colour parts can still be replaced.

                var cropped = new Dictionary<Texture2D, Texture2D>();
                var uniform = new HashSet<Texture>();
                try
                {
                    foreach (var texture in crop == null ? textures.Where(t => !scan.Kept.Contains(t)) : textures)
                    {
                        // A one-colour part becomes the collapse's 4 x 4 copy, under the collapse's own rules.
                        var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture)) as TextureImporter;
                        bool collapsible = (GeneratedTargetValidator.IsStandalone || android) && importer && !importer.fadeout &&
                            AuditedForCollapse(groups[texture], texture, android);
                        if (collapsible && tight.Blocks.Contains(texture)) collapsible = MayBeUniform(importer);
                        if (Generate(texture, crop, tight, folder, collapsible, out bool flat) is Texture2D copy) cropped[texture] = copy;
                        if (flat) uniform.Add(texture);
                    }
                }
                catch (OperationCanceledException) { throw; } // A cancel must not downgrade to a skipped component.
                catch (Exception e)
                {
                    Debug.Log("Arclight Optimizer: texture crop skipped for " + string.Join(", ", textures.Select(t => t.name)) + ": " + e.Message);
                    if (ReportStops.Unexpected(e)) result.Fault ??= string.Join(", ", textures.Select(t => t.name)) + ", " + ReportStops.Reason(e);
                    continue;
                }

                if (cropped.Count == 0) { if (crop == null) Keep(why); continue; }
                result.Materials += TextureSizeCapPass.Repoint(root, audited, cropped, register, (material, copy) =>
                {
                    if (crop != null) foreach (var basis in rewritten.Where(b => b.Item1 == material).Select(b => b.Item2))
                    {
                        // New lookup = (old - o) / s per axis: scale / s, (offset - o) / s.
                        float sx = 1f / (1 << crop.Kx), sy = 1f / (1 << crop.Ky);
                        Vector2 scale = material.GetTextureScale(basis), offset = material.GetTextureOffset(basis);
                        copy.SetTextureScale(basis, new Vector2(scale.x / sx, scale.y / sy));
                        copy.SetTextureOffset(basis, new Vector2((offset.x - crop.Jx * sx) / sx, (offset.y - crop.Jy * sy) / sy));
                    }
                }, new HashSet<Material>(rewritten.Select(b => b.Item1)));
                foreach (var pair in cropped)
                {
                    register(pair.Key, pair.Value);
                    croppedSources.Add(pair.Key);
                    if (uniform.Contains(pair.Key)) result.Uniform++;
                    else result.Textures++;
                    result.PixelsBefore += (long)pair.Key.width * pair.Key.height;
                    result.PixelsAfter += (long)pair.Value.width * pair.Value.height;
                }
            }
            CollapseUniform(root, audited, scan, replaceable, croppedSources, register, folder, result, progress);
            progress?.CheckCancelled(); // A cancel during the collapse must reach the caller.
            return result;
        }

        // Whether the crop would shift a texture for viewers with the avatar's shaders off. VRChat's fallback reads the same slots its own way: Toon
        // Standard each at its own tiling/offset, the others all at the main texture's. Where the crop rewrites another one, the fallback would read
        // the wrong place.
        private static bool MovesInFallback(Material material, List<Texture2D> textures, HashSet<(Material, string)> rewritten)
        {
            var own = StaleTextureCleaner.ToonStandardFallbackNames(material);
            return material.GetTexturePropertyNames().Where(p => textures.Contains(material.GetTexture(p) as Texture2D)).Any(p =>
                own == null || own.Contains(p) ? !rewritten.Contains((material, p)) :
                own.Count == 0 && StaleTextureCleaner.FallbackSlots.Contains(p) && !rewritten.Contains((material, "_MainTex")));
        }

        // Textures that can only move together: linked through a material that samples both or a tiling/offset both are read through. Only sets whose
        // every lookup is audited and not animated, and whose every texture is replaceable (see TextureSizeCapPass; null: the caller checks).
        // TextureCropper cuts a set to one part, TextureRepacker moves its islands. whyNot gains materials an adapter's own gate kept out. anySource:
        // also textures whose source file or importer the crop could not redo, for a caller that only moves finished data.
        internal static List<(List<Texture2D> Textures, HashSet<(Material, string)> Bases, List<(TextureUsageRecord Use, SamplingPath Path)> Paths)> Linked(
            ScanResult scan, HashSet<Texture2D> replaceable, Dictionary<string, List<string>> whyNot, out Dictionary<Texture, TextureGroup> groups, bool anySource = false)
        {
            // Union-find over textures and (material, basis) pairs.
            var parent = new Dictionary<object, object>();
            object Find(object x) { if (!parent.TryGetValue(x, out var p)) { parent[x] = x; return x; } return p == x ? x : parent[x] = Find(p); }
            void Union(object a, object b) => parent[Find(a)] = Find(b);
            var bad = new HashSet<object>();
            groups = new Dictionary<Texture, TextureGroup>();
            var bases = new HashSet<(Material, string)>();
            var paths = new List<(TextureUsageRecord Use, SamplingPath Path)>();

            foreach (var group in scan.Groups)
            {
                groups[group.Source] = group;
                if (!(group.Source is Texture2D texture)) { bad.Add(group.Source); continue; } // A cubemap: never moves.
                Find(texture);
                if (group.Warning != null && !(anySource && group.Status == "Importer blocked") || scan.Duplicates.ContainsValue(texture) || replaceable != null && !replaceable.Contains(texture)) bad.Add(texture);
                foreach (var use in group.Uses)
                {
                    if (use.FromAnimation || use.Sampling.NotSampled) continue; // Swapped-in materials keep their textures.
                    if (!use.Sampling.Supported || use.Texture != group.Source || !use.Material) { bad.Add(group.Source); continue; }
                    foreach (var path in use.Sampling.GetPaths())
                    {
                        if (path.Basis == null)
                        {
                            bad.Add(group.Source);
                            if (use.Sampling.CropReason != null)
                            {
                                var named = whyNot.At(use.Sampling.CropReason);
                                if (!named.Contains(use.Material.name)) named.Add(use.Material.name);
                            }
                            // Name why an animated transform is dropped, or a report could only say "not cropped". Where the animation reaches every
                            // texel there is nothing to earn: not a missing feature.
                            else if (path.AnimatedTransforms?.Count > 1)
                            {
                                string why = ReachesWholeTexture(path)
                                    ? "an animated UV transform reaches every part of the texture, so a crop would keep all of it"
                                    : CurvesInTheWay;
                                var named = whyNot.At(why);
                                if (!named.Contains(use.Material.name)) named.Add(use.Material.name);
                            }
                            continue;
                        }
                        var node = (use.Material, path.Basis);
                        bases.Add(node);
                        Union(group.Source, node);
                        paths.Add((use, path));
                    }
                }
            }
            // An animated texture slot is never cropped: the curve restores a source texture through the slot's rewritten tiling/offset, which
            // changes what is drawn.
            foreach (var group in scan.Groups)
                foreach (var use in group.Uses)
                    if (use.FromAnimation && use.Material)
                    {
                        var own = bases.Where(b => b.Item1 == use.Material).ToList();
                        if (own.Any()) foreach (var node in own) bad.Add(node);
                        else bad.Add(group.Source);
                    }
            // Cropped only if every texture it holds takes part (unless never sampled).
            foreach (var material in bases.Select(b => b.Item1).Distinct())
                foreach (string property in material.GetTexturePropertyNames())
                {
                    var texture = material.GetTexture(property);
                    if (!texture) continue;
                    if (!groups.TryGetValue(texture, out var group)) { bad.Add(bases.First(b => b.Item1 == material)); continue; }
                    if (!group.ActiveUses.Any()) continue; // Never-sampled textures stay as they are.
                    // Read here only through an audited lookup no rewritten tiling/offset can move (lilToon matcaps, reflection cubemaps): stays
                    // without holding back the material's others.
                    var here = group.Uses.Where(u => u.Material == material && !u.Sampling.NotSampled).ToList();
                    if (here.Count > 0 && here.All(u => u.Sampling.ReadsNoOtherTransform && !u.Sampling.Supported)) continue;
                    Union(texture, bases.First(b => b.Item1 == material));
                }
            foreach (var x in bad.ToList()) bad.Add(Find(x));

            var linked = new List<(List<Texture2D>, HashSet<(Material, string)>, List<(TextureUsageRecord, SamplingPath)>)>();
            foreach (var component in parent.Keys.ToList().GroupBy(Find).Where(c => !bad.Contains(c.Key)))
            {
                var textures = component.OfType<Texture2D>().ToList();
                var rewritten = new HashSet<(Material, string)>(component.OfType<ValueTuple<Material, string>>());
                if (textures.Count > 0 && rewritten.Count > 0) linked.Add((textures, rewritten, paths.Where(p => rewritten.Contains((p.Use.Material, p.Path.Basis))).ToList()));
            }
            return linked;
        }

        // A texture of one colour everywhere (often what clearing leaves) reads that colour at every lookup, mip level and filter. A 4 x 4 copy with
        // the same import settings decodes to the same value at every level (probed for BC1, DXT5, BC4, BC5 and BC7, sRGB and linear; every copy is
        // checked on the GPU against its original), so it replaces the texture without a UV change. PC: only audited lilToon uses, lilSSAO excluded
        // (lilToon never reads a material texture's size). Android: only VRChat's pinned mobile shaders (no material texture's size is read: the
        // bicubic helper in VRChat.cginc reads only lightmaps, AudioLink only its global texture), and only uncompressed formats or square blocks of
        // the sizes the ASTC probe passed (4 x 4, 6 x 6, 8 x 8; UniformTextureTests). ETC2 and 4-bit PVRTC also use 4 x 4 blocks.
        private static readonly int[] ProbedAstcBlocks = { 1, 4, 6, 8 };
        private static void CollapseUniform(GameObject root, List<Renderer> audited, ScanResult scan, HashSet<Texture2D> replaceable, HashSet<Texture> cropped, Action<Object, Object> register, string folder, Result result, OptimizationProgress progress)
        {
            bool android = EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android;
            if (!GeneratedTargetValidator.IsStandalone && !android) return;
            var collapsed = new Dictionary<Texture2D, Texture2D>();
            foreach (var group in scan.Groups)
            {
                progress?.CheckCancelled(); // PNG decodes and GPU checks can run long; cancel must not wait.
                if (!(group.Source is Texture2D texture) || cropped.Contains(texture) || scan.Kept.Contains(texture) || !replaceable.Contains(texture) || group.Warning != null || scan.Duplicates.ContainsValue(texture)) continue;
                if (!AuditedForCollapse(group, texture, android)) continue;
                string path = AssetDatabase.GetAssetPath(texture);
                if (!SourceImages.IsSupported(path) || !(AssetImporter.GetAtPath(path) is TextureImporter importer)) continue;
                // Flattened sources (PSD, TGA...) are read as Unity's flattened pixels; the crop never touches a normal map.
                bool flattened = !SourceImages.IsPng(path);
                if (flattened && importer.textureType != TextureImporterType.Default) continue;
                // Each makes one colour differ between mip levels, or reads something other than the pixels.
                if (ChangesUniform(importer) || importer.fadeout) continue;
                var bytes = File.ReadAllBytes(LongPath.For(path));
                string hash;
                Color32[] pixels;
                PngInfo info;
                if (flattened)
                {
                    SourceImages.Size(importer, out int flatWidth, out int flatHeight);
                    if (flatWidth * flatHeight <= 16) continue;
                    // Flattening depends on the importer too (matte removal, alpha source), so the memo covers the .meta.
                    hash = NotUniform.Key("flat-v1:", bytes, File.ReadAllBytes(LongPath.For(path + ".meta")));
                    if (NotUniform.Known(hash)) continue;
                    try { pixels = SourceImages.Flatten(path, folder, out info); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { continue; } // Cannot be flattened: kept as it is.
                }
                else
                {
                    var header = PngPixels.InspectHeader(path);
                    if (header.BitDepth > 8 || header.Width * header.Height <= 16) continue;
                    hash = NotUniform.Key(bytes);
                    if (NotUniform.Known(hash)) continue; // Decoded before with this decoder: more than one colour.
                    pixels = PngPixels.Decode(bytes, out info);
                }
                if (pixels.Any(p => !p.Equals(pixels[0]))) { NotUniform.Add(hash); continue; }
                try { collapsed[texture] = GenerateUniform(texture, bytes, pixels[0], info, folder); }
                catch (OperationCanceledException) { throw; } // Cancel is not a reason to keep one more texture.
                catch (Exception e) { Debug.Log("Arclight Optimizer: one-colour texture kept for " + texture.name + ": " + e.Message); }
            }
            if (collapsed.Count == 0) return;
            result.Materials += TextureSizeCapPass.Repoint(root, audited, collapsed, register);
            foreach (var pair in collapsed)
            {
                register(pair.Key, pair.Value);
                result.Uniform++;
                result.PixelsBefore += (long)pair.Key.width * pair.Key.height;
                result.PixelsAfter += (long)pair.Value.width * pair.Value.height;
            }
        }

        // Shader half of the collapse rule above: only audited lilToon (PC, lilSSAO excluded) or VRChat mobile (Android) lookups; on Android also
        // probed square ASTC blocks.
        private static bool AuditedForCollapse(TextureGroup group, Texture2D texture, bool android)
        {
            if (group.Uses.Count == 0 || group.Uses.Any(u => !u.Material || !u.Sampling.Supported || (android
                    ? u.Sampling.AdapterId != VRChatMobileAdapter.Id
                    : !(u.Sampling.AdapterId ?? "").StartsWith(LilToonAdapter.Id + "/", StringComparison.Ordinal) || u.Sampling.AdapterId.Contains("/lilssao")))) return false;
            return !android || ProbedAstcBlocks.Contains((int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockWidth(texture.graphicsFormat)) &&
                UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockWidth(texture.graphicsFormat) == UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockHeight(texture.graphicsFormat);
        }

        // The one-colour copy was made and differs from its original.
        private sealed class RefusedCopyException : InvalidOperationException { internal RefusedCopyException(string message) : base(message) { } }

        // Cached; imported with the source's settings. crop: the copy stands for that part (one colour inside, not outside); keyed and checked by it.
        // cachedOnly: cached copy or null, decoding nothing.
        private static Texture2D GenerateUniform(Texture2D texture, byte[] bytes, Color32 colour, PngInfo info, string folder, Crop crop = null, bool cachedOnly = false)
        {
            string sourcePath = AssetDatabase.GetAssetPath(texture);
            string recipe = FingerprintService.Hash(bytes, System.Text.Encoding.UTF8.GetBytes(
                File.ReadAllText(LongPath.For(sourcePath + ".meta")) +
                (crop == null ? "|uniform-v2" : "|" + crop.Kx + "," + crop.Ky + "," + crop.Jx + "," + crop.Jy + "|uniform-crop-v1")));
            string userData = "ArclightCrop:" + recipe;
            folder += "/Crops";
            AutomaticTextureOptimizer.EnsureFolder(folder);
            string outPath = GenerationCoordinator.OutputPath(folder, texture.name, recipe);
            if (File.Exists(outPath) && AssetImporter.GetAtPath(outPath) is TextureImporter cachedImporter && cachedImporter.userData == userData)
            {
                var cached = AssetDatabase.LoadAssetAtPath<Texture2D>(outPath);
                if (cached && cached.width == 4 && cached.height == 4 && SameUniform(texture, cached, crop)) { TextureSafety.DropReadable(cachedImporter); CacheUsage.MarkUsed(outPath); return cached; } // Copies made before 1.1.13 lose Read/Write.
            }
            if (cachedOnly) return null;
            if (IsGenerated(outPath) && AssetImporter.GetAtPath(outPath).userData != userData) outPath = AssetDatabase.GenerateUniqueAssetPath(outPath); // Another recipe with the same eight digits.

            var small = Enumerable.Repeat(colour, 16).ToArray();
            var smallInfo = new PngInfo { Width = 4, Height = 4, BitDepth = info.BitDepth, ColorType = info.ColorType, Alpha = info.Alpha };
            smallInfo.ColourMetadata.AddRange(info.ColourMetadata);
            var png = PngPixels.Encode(small, smallInfo);
            if (!PngPixels.Decode(png, out _).SequenceEqual(small)) throw new InvalidOperationException("PNG round-trip changed the colour.");
            string meta = GenerationCoordinator.CopiedImporterMeta(sourcePath + ".meta", userData);
            if (meta == null) throw new InvalidOperationException("The source importer settings could not be copied.");
            meta = GeneratedFiles.KeepGuid(meta, outPath);
            File.WriteAllBytes(outPath, png);
            File.WriteAllText(outPath + ".meta", meta, new System.Text.UTF8Encoding(false));
            AssetDatabase.ImportAsset(outPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(outPath);
            if (!imported) throw new InvalidOperationException("The one-colour copy could not be imported.");
            if (imported.width != 4 || imported.height != 4 || imported.mipmapCount > 1 != texture.mipmapCount > 1 ||
                imported.format != texture.format || imported.wrapModeU != texture.wrapModeU || imported.wrapModeV != texture.wrapModeV ||
                imported.filterMode != texture.filterMode || imported.anisoLevel != texture.anisoLevel)
            {
                AssetDatabase.DeleteAsset(outPath);
                throw new RefusedCopyException("The one-colour copy did not import with the original's settings.");
            }
            bool same = false;
            try { same = SameUniform(texture, imported, crop); }
            finally { if (!same) AssetDatabase.DeleteAsset(outPath); }
            if (!same) throw new RefusedCopyException("The one-colour copy decodes to a different value.");
            TextureSafety.DropReadable((TextureImporter)AssetImporter.GetAtPath(outPath));
            CacheUsage.MarkUsed(outPath);
            return imported;
        }

        // GPU comparison with the original (for a crop, with its part). A cached copy that fails stays where it is, so the one made again takes over
        // its GUID.
        private static bool SameUniform(Texture2D original, Texture2D copy, Crop crop) =>
            crop == null ? SameDecoded(original, copy) : SameRegion(original, copy, crop, original.width >> crop.Kx, original.height >> crop.Ky);

        // GPU decode of the crop against the same part of the original, texel for texel at level 0 and each level whose part is at least 4 texels on
        // both axes (the levels a crop keeps exact). Target pixels land on texel centres. width/height: the part's imported size, when the copy is
        // not the crop itself (a 4 x 4 copy of a one-colour part, read magnified at each of the part's levels).
        private static bool SameRegion(Texture2D original, Texture2D cropped, Crop crop, int width = 0, int height = 0)
        {
            var scale = new Vector2(1f / (1 << crop.Kx), 1f / (1 << crop.Ky));
            var offset = new Vector2(crop.Jx * scale.x, crop.Jy * scale.y);
            int levels = width > 0 ? original.mipmapCount : cropped.mipmapCount;
            if (width <= 0) { width = cropped.width; height = cropped.height; }
            for (int level = 0; level < levels; level++)
            {
                int w = width >> level, h = height >> level;
                if (w < 4 || h < 4) break;
                if (!Read(original, w, h, scale, offset).SequenceEqual(Read(cropped, w, h, Vector2.one, Vector2.zero))) return false;
            }
            return true;
        }

        private static Color[] Read(Texture texture, int w, int h, Vector2 scale, Vector2 offset)
        {
            var target = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var previous = RenderTexture.active;
            var read = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
            try
            {
                Graphics.Blit(texture, target, scale, offset);
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                read.Apply();
                return read.GetPixels();
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(read);
            }
        }

        // As the GPU reads it at full resolution (8 bits), bottom row first.
        internal static byte[] ReadAlpha(Texture2D texture)
        {
            int w = texture.width, h = texture.height;
            var target = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var previous = RenderTexture.active;
            var read = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                var pixels = read.GetRawTextureData<Color32>();
                var alpha = new byte[w * h];
                for (int i = 0; i < alpha.Length; i++) alpha[i] = pixels[i].a;
                return alpha;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(read);
            }
        }

        // Whether the GPU decodes alpha 1 everywhere: level 0 in 512-texel tiles at 1:1, then the whole texture into 64, 4, 2 and 1 pixels for the
        // coarser levels. Guards DXT1 replacements a shader reads alpha from.
        internal static bool OpaqueOnGpu(Texture2D texture)
        {
            const int tile = 512;
            for (int y = 0; y < texture.height; y += tile)
                for (int x = 0; x < texture.width; x += tile)
                {
                    int w = Math.Min(tile, texture.width - x), h = Math.Min(tile, texture.height - y);
                    var scale = new Vector2((float)w / texture.width, (float)h / texture.height);
                    if (Read(texture, w, h, scale, new Vector2((float)x / texture.width, (float)y / texture.height)).Any(c => c.a != 1f)) return false;
                }
            return new[] { 64, 4, 2, 1 }.All(size => Sampled(texture, size).All(c => c.a == 1f));
        }

        // Compares GPU reads in float targets at every level of a: a 64-texel part at 1:1 (level 0), parts of 128, 256 and so on into 64 pixels, then
        // the whole texture into 64, 32 and so on down to 1 pixel.
        internal static bool SameDecoded(Texture a, Texture b)
        {
            for (int part = 64; part < Math.Max(a.width, a.height); part *= 2)
                if (!Sampled(a, 64, part).SequenceEqual(Sampled(b, 64, part))) return false;
            for (int size = 64; size > 0; size /= 2)
                if (!Sampled(a, size).SequenceEqual(Sampled(b, size))) return false;
            return true;
        }

        // part: texels of each side to draw, from the lower left corner; default: the whole texture.
        private static Color[] Sampled(Texture texture, int size, int part = int.MaxValue)
        {
            var target = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var previous = RenderTexture.active;
            var read = new Texture2D(size, size, TextureFormat.RGBAFloat, false, true);
            try
            {
                Graphics.Blit(texture, target, new Vector2(Math.Min(1f, (float)part / texture.width), Math.Min(1f, (float)part / texture.height)), Vector2.zero);
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                read.Apply();
                return read.GetPixels();
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(read);
            }
        }

        // Largest k per axis for which the PNG repeats every width >> k columns (height >> k rows). Remembered for the session by file content
        // (SessionState under FingerprintService.Version, like PixelSignature).
        private static (int X, int Y) Periodicity(string path, Action cancel)
        {
            var bytes = File.ReadAllBytes(LongPath.For(path));
            string key = "Arclight.Optimizer.Periodic." + FingerprintService.Version + "." + NotUniform.Key(bytes);
            string known = SessionState.GetString(key, "");
            if (known.Length > 0) { var parts = known.Split(','); return (int.Parse(parts[0]), int.Parse(parts[1])); }
            cancel?.Invoke();
            var pixels = PngPixels.Decode(bytes, out var info);
            int w = info.Width, h = info.Height;
            bool RepeatsX(int p) { for (int y = 0; y < h; y++) for (int x = p; x < w; x++) if (!pixels[y * w + x].Equals(pixels[y * w + x - p])) return false; return true; }
            bool RepeatsY(int p) { for (int i = p * w; i < w * h; i++) if (!pixels[i].Equals(pixels[i - p * w])) return false; return true; }
            int kx = 0, ky = 0;
            while (w >> (kx + 1) >= 1 && RepeatsX(w >> (kx + 1))) kx++;
            while (h >> (ky + 1) >= 1 && RepeatsY(h >> (ky + 1))) ky++;
            SessionState.SetString(key, kx + "," + ky);
            return (kx, ky);
        }

        // A crop of a repeating axis stands for every cell along it, so the last cell is compared too.
        private static bool SameCells(Texture2D original, Texture2D cropped, Crop crop) =>
            SameRegion(original, cropped, crop) && (!crop.Px && !crop.Py || SameRegion(original, cropped, new Crop { Kx = crop.Kx, Ky = crop.Ky,
                Jx = crop.Px ? (1 << crop.Kx) - 1 : crop.Jx, Jy = crop.Py ? (1 << crop.Ky) - 1 : crop.Jy }));

        private const double Margin = 1 / 16.0; // Of the texture's side, kept around every UV (see the top).

        // Deepest aligned crop holding every texture's protected texels and every lookup's UVs plus margin, or null. tight: without the margin, for
        // one-colour parts, where cutting blocks does not need it. Null only when both are.
        private static Crop Plan(List<Texture2D> textures, Dictionary<Texture, TextureGroup> groups, List<(TextureUsageRecord Use, SamplingPath Path)> paths,
            UvCoverageCache coverage, Func<Texture2D, bool> asBlocks, Func<Texture2D, int> cap, out Crop tight, out string why, Action cancel = null)
        {
            tight = null;
            why = NotCuttable;
            var blocks = new List<Texture2D>();
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            void Include(double ax, double ay, double bx, double by) { x0 = Math.Min(x0, ax); y0 = Math.Min(y0, ay); x1 = Math.Max(x1, bx); y1 = Math.Max(y1, by); }
            foreach (var (use, path) in paths)
            {
                var snapshot = use.ReadMesh(path.UvChannel);
                foreach (int index in snapshot.Indices)
                {
                    var uv = Vector2.Scale(snapshot.Uvs[index], path.Scale) + path.Offset;
                    Include(uv.x, uv.y, uv.x, uv.y);
                }
            }
            // Wrapping lookups move only on an axis every lookup samples with Repeat and every texture repeats exactly at the crop's cell (probed
            // below): cell 0 with tiling/offset times 2^k reads the same texel, and box-filtered mips of a periodic image are periodic too.
            bool wrapX = x0 < 0 || x1 > 1, wrapY = y0 < 0 || y1 > 1;
            if (paths.Any(p => wrapX && p.Path.WrapU(p.Use.Texture) != TextureWrapMode.Repeat || wrapY && p.Path.WrapV(p.Use.Texture) != TextureWrapMode.Repeat))
                return null;
            // Both halves are read on both axes: no crop to find. Asked again whenever the box grows, as padded coverage of a large texture takes
            // seconds.
            bool Spans(double a, double b) => Math.Floor(a * 2) != Math.Floor((b - 1e-9) * 2);
            bool Whole() => !wrapX && !wrapY && Spans(x0, x1) && Spans(y0, y1);
            if (Whole()) { why = TooMuchUsed; return null; }
            double u0 = x0, v0 = y0, u1 = x1, v1 = y1;
            // Past the texture's edge a repeating lookup reads the other side; the others stop there. A wrapping axis keeps every cell.
            bool repeatX = paths.Any(p => p.Path.WrapU(p.Use.Texture) == TextureWrapMode.Repeat), repeatY = paths.Any(p => p.Path.WrapV(p.Use.Texture) == TextureWrapMode.Repeat);
            void Widen() => Include(wrapX ? x0 : repeatX ? u0 - Margin : Math.Max(0, u0 - Margin), wrapY ? y0 : repeatY ? v0 - Margin : Math.Max(0, v0 - Margin),
                wrapX ? x1 : repeatX ? u1 + Margin : Math.Min(1, u1 + Margin), wrapY ? y1 : repeatY ? v1 + Margin : Math.Min(1, v1 + Margin));
            int periodX = 12, periodY = 12;
            var sizes = new List<(int W, int H)>();
            // Imported size and the smallest size any use allows (SamplingDescription.MinCropSize).
            var limits = new List<(int W, int H, int MinW, int MinH)>();
            foreach (var texture in textures)
            {
                string path = AssetDatabase.GetAssetPath(texture);
                if (!SourceImages.IsSupported(path) || !(AssetImporter.GetAtPath(path) is TextureImporter importer)) return null;
                // Flattened sources (PSD, TGA...) are cropped from Unity's flattened pixels, except normal maps.
                bool flattened = !SourceImages.IsPng(path);
                PngInfo info;
                if (flattened)
                {
                    SourceImages.Size(importer, out int flatWidth, out int flatHeight);
                    info = new PngInfo { Width = flatWidth, Height = flatHeight, BitDepth = 8 };
                }
                else info = PngPixels.InspectHeader(path);
                // Cannot be imported again from a part: a flattened normal map, a step reading beyond the crop's edge (wider mip kernels,
                // height-to-normal, alpha dilation), 16-bit sources (only proven equal once rounded for whole images, see
                // PngPixels.RoundedImportMatches). The finished blocks can still be cut, on an axis that does not repeat.
                if (flattened && importer.textureType != TextureImporterType.Default || ReadsBeyondTexels(importer) || info.BitDepth > 8)
                {
                    if (wrapX || wrapY || !asBlocks(texture)) return null;
                    blocks.Add(texture);
                    Widen();
                    if (Whole()) { why = TooMuchUsed; return null; }
                }
                if (!Mathf.IsPowerOfTwo(info.Width) || !Mathf.IsPowerOfTwo(info.Height) || !Mathf.IsPowerOfTwo(texture.width) || !Mathf.IsPowerOfTwo(texture.height)) return null;
                // Crops keep 4 x 4 blocks whole. ASTC's other sizes (5 to 12 texels, on Android) do not divide a power-of-two crop: every block would
                // be encoded again from different texels.
                int blockW = (int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockWidth(texture.graphicsFormat);
                int blockH = (int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockHeight(texture.graphicsFormat);
                if (blockW != 1 && blockW != 4 || blockH != 1 && blockH != 4) return null;
                // PVRTC also uses 4-texel blocks but blends neighbouring ones, so a crop is never exact there.
                if (UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsPVRTCFormat(texture.graphicsFormat)) return null;
                if (wrapX || wrapY)
                {
                    // Probed on the authored PNG at its imported size: a resampled import need not stay periodic.
                    if (flattened || texture.width != info.Width || texture.height != info.Height) return null;
                    var period = Periodicity(path, cancel);
                    periodX = Math.Min(periodX, period.X); periodY = Math.Min(periodY, period.Y);
                }
                var mask = UvCoverageRasterizer.Build(groups[texture], info.Width, info.Height, out _, coverage, cancel);
                int mx0 = int.MaxValue, my0 = int.MaxValue, mx1 = -1, my1 = -1;
                for (int y = 0; y < info.Height; y++)
                    for (int x = 0; x < info.Width; x++)
                        if (mask[y * info.Width + x]) { mx0 = Math.Min(mx0, x); mx1 = Math.Max(mx1, x); my0 = Math.Min(my0, y); my1 = Math.Max(my1, y); }
                if (mx1 < 0) return null;
                // A repeating axis has every texel in each cell: its coverage box does not narrow the crop.
                Include(wrapX ? x0 : (double)mx0 / info.Width, wrapY ? y0 : (double)my0 / info.Height,
                    wrapX ? x1 : (double)(mx1 + 1) / info.Width, wrapY ? y1 : (double)(my1 + 1) / info.Height);
                if (Whole()) { why = TooMuchUsed; return null; }
                sizes.Add((info.Width, info.Height));
                sizes.Add((texture.width, texture.height)); // The imported size must also divide.
                var minimum = groups[texture].Uses.Aggregate(Vector2Int.zero, (size, use) => Vector2Int.Max(size, use.Sampling.MinCropSize));
                // A file larger than its import keeps that scale through its max size, 32 or more in Unity.
                if (texture.width != info.Width || texture.height != info.Height) minimum = Vector2Int.Max(minimum, new Vector2Int(32, 32));
                limits.Add((texture.width, texture.height, minimum.x, minimum.y));
            }
            // Every texture keeps 4-texel blocks and its uses' minimum size on that axis.
            bool Fits(int k, bool x) => sizes.All(s => (x ? s.W : s.H) >> k >= 4) && limits.All(l => (x ? l.W >> k >= l.MinW : l.H >> k >= l.MinH));
            int Depth(double a, double b, bool x)
            {
                int k = 0;
                // Deeper while [a, b] stays in one cell and every texture fits.
                while (k < 12 && Math.Floor(a * (1 << (k + 1))) == Math.Floor((b - 1e-9) * (1 << (k + 1))) && Fits(k + 1, x)) k++;
                return k;
            }
            // As deep as every texture repeats and fits; cell 0.
            int Periodic(int period, bool x)
            {
                int k = 0;
                while (k < period && Fits(k + 1, x)) k++;
                return k;
            }
            bool capped = false;
            Crop Cell()
            {
                var crop = new Crop { Kx = wrapX ? Periodic(periodX, true) : Depth(x0, x1, true), Ky = wrapY ? Periodic(periodY, false) : Depth(y0, y1, false),
                    Px = wrapX, Py = wrapY };
                // A wrapping axis that does not repeat keeps the whole texture (no crop of the other axis alone).
                if (crop.Kx == 0 && crop.Ky == 0 || wrapX && crop.Kx == 0 || wrapY && crop.Ky == 0) return null;
                // The margin can reach past the texture's edge on an axis that stays whole.
                crop.Jx = wrapX || crop.Kx == 0 ? 0 : (int)Math.Floor(x0 * (1 << crop.Kx));
                crop.Jy = wrapY || crop.Ky == 0 ? 0 : (int)Math.Floor(y0 * (1 << crop.Ky));
                // The size cap works on image files: a cut-out it would still shrink stays whole for it.
                if (blocks.Any(t => Math.Max(t.width >> crop.Kx, t.height >> crop.Ky) > cap(t))) { capped = true; return null; }
                crop.Blocks.UnionWith(blocks);
                return crop;
            }
            why = TooMuchUsed;
            tight = Cell();
            Widen();
            var wide = Cell();
            if (capped) why = "Texture Size Cap makes a texture smaller instead";
            return wide;
        }

        // Cached; imported with the texture's settings and a max size keeping its import scale. collapsible: a texture of one colour in the tight
        // part becomes a 4 x 4 copy instead (uniform); without a crop that is all it can become, null otherwise.
        private static Texture2D Generate(Texture2D texture, Crop crop, Crop tight, string folder, bool collapsible, out bool uniform)
        {
            uniform = false;
            if (crop == null && !collapsible) return null;
            string sourcePath = AssetDatabase.GetAssetPath(texture);
            var bytes = File.ReadAllBytes(LongPath.For(sourcePath));
            if (collapsible && GenerateUniform(texture, bytes, default, null, folder, tight, cachedOnly: true) is Texture2D flat) { uniform = true; return flat; }
            string cacheFolder = folder; // Flattening's temporary copy lives here, where the cache cleanup knows its name.
            PngInfo info = null;
            Color32[] pixels = null;
            Color32[] Cut(Crop part)
            {
                pixels = pixels ?? (SourceImages.IsPng(sourcePath) ? PngPixels.Decode(bytes, out info) : SourceImages.Flatten(sourcePath, cacheFolder, out info));
                int cw = info.Width >> part.Kx, ch = info.Height >> part.Ky, ox = part.Jx * cw, oy = part.Jy * ch;
                var cut = new Color32[cw * ch];
                for (int y = 0; y < ch; y++) Array.Copy(pixels, (oy + y) * info.Width + ox, cut, y * cw, cw);
                return cut;
            }
            // One colour is decided before any cached plain crop is used, and a no is remembered (NotUniform, keyed by source, importer and part), so
            // a later build reuses the plain crop undecoded.
            string partKey = collapsible ? NotUniform.Key("part-v1:" + tight.Kx + "," + tight.Ky + "," + tight.Jx + "," + tight.Jy + ":",
                bytes, File.ReadAllBytes(LongPath.For(sourcePath + ".meta"))) : null;
            // A copy that compared worse is not made again until something the comparison depends on changes: source, importer, part, how Unity
            // imports it (for this platform), what decodes it.
            string refusedKey = collapsible ? NotUniform.Key("refused-v1:" + tight.Kx + "," + tight.Ky + "," + tight.Jx + "," + tight.Jy + ":", bytes, File.ReadAllBytes(LongPath.For(sourcePath + ".meta")),
                System.Text.Encoding.UTF8.GetBytes(string.Join("|", FingerprintService.Version, AssetDatabase.GetAssetDependencyHash(sourcePath), EditorUserBuildSettings.activeBuildTarget, Application.unityVersion,
                    SystemInfo.graphicsDeviceType, SystemInfo.graphicsDeviceName, SystemInfo.graphicsDeviceVersion))) : null;
            if (collapsible && !NotUniform.Known(partKey) && !NotUniform.Known(refusedKey))
            {
                var cut = Cut(tight);
                if (!cut.All(p => p.Equals(cut[0]))) NotUniform.Add(partKey);
                else
                {
                    try { var small = GenerateUniform(texture, bytes, cut[0], info, cacheFolder, tight); uniform = true; return small; }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e)
                    {
                        if (e is RefusedCopyException) NotUniform.Add(refusedKey); // Any other failure, such as a locked file, may be gone in the next build.
                        Debug.Log("Arclight Optimizer: one-colour crop kept as a crop for " + texture.name + ": " + e.Message);
                    }
                }
            }
            if (crop == null) return null;
            if (crop.Blocks.Contains(texture)) return GenerateBlocks(texture, crop, cacheFolder);
            string recipe = FingerprintService.Hash(bytes, System.Text.Encoding.UTF8.GetBytes(
                File.ReadAllText(LongPath.For(sourcePath + ".meta")) + "|" + crop.Kx + "," + crop.Ky + "," + crop.Jx + "," + crop.Jy + "|crop-v2"));
            string userData = "ArclightCrop:" + recipe;
            int importedW = texture.width >> crop.Kx, importedH = texture.height >> crop.Ky;
            folder += "/Crops";
            AutomaticTextureOptimizer.EnsureFolder(folder);
            string outPath = GenerationCoordinator.OutputPath(folder, texture.name, recipe);
            if (File.Exists(outPath) && AssetImporter.GetAtPath(outPath) is TextureImporter cachedImporter && cachedImporter.userData == userData)
            {
                // A cached crop passes the same import and GPU checks as a new one (it may have been edited, or imported for another platform), or is
                // made again.
                var cached = AssetDatabase.LoadAssetAtPath<Texture2D>(outPath);
                // A passed GPU comparison is remembered for the session. The key pins source bytes, importer and crop (the recipe), the cached file
                // and its importer as they are now, and the build target, so an edited or re-imported crop is compared again. The cheap import check
                // runs on every hit. A failure is never remembered.
                string verifiedKey = "Arclight.Optimizer.CropVerified." + FingerprintService.Version + "." + EditorUserBuildSettings.activeBuildTarget + "." + recipe + "." +
                    FingerprintService.FileHash(outPath) + "." + FingerprintService.FileHash(outPath + ".meta") + (crop.Px || crop.Py ? ".periodic" + crop.Px + crop.Py : "");
                if (cached && SameImport(cached, texture, importedW, importedH) && (SessionState.GetBool(verifiedKey, false) || SameCells(texture, cached, crop)))
                {
                    // Copies made before 1.1.13 lose Read/Write, which rewrites the .meta: set the memo under the key read above only when the .meta
                    // is unchanged.
                    if (!TextureSafety.DropReadable(cachedImporter)) SessionState.SetBool(verifiedKey, true);
                    CacheUsage.MarkUsed(outPath);
                    return cached;
                }
            }
            if (IsGenerated(outPath) && AssetImporter.GetAtPath(outPath).userData != userData) outPath = AssetDatabase.GenerateUniqueAssetPath(outPath); // Another recipe with the same eight digits.

            var kept = Cut(crop);
            int w = info.Width >> crop.Kx, h = info.Height >> crop.Ky;
            var cutInfo = new PngInfo { Width = w, Height = h, BitDepth = info.BitDepth, ColorType = info.ColorType, Alpha = info.Alpha };
            cutInfo.ColourMetadata.AddRange(info.ColourMetadata);
            var png = PngPixels.Encode(kept, cutInfo);
            if (!PngPixels.Decode(png, out _).SequenceEqual(kept)) throw new InvalidOperationException("PNG round-trip changed the cropped pixels.");

            string meta = GenerationCoordinator.CopiedImporterMeta(sourcePath + ".meta", userData);
            if (meta == null) throw new InvalidOperationException("The source importer settings could not be copied.");
            // Max size caps the longer side: keep the original's import scale for the part. 32 is Unity's smallest; a smaller part was not scaled
            // (see Plan).
            int maxSize = Math.Max(32, Math.Max(importedW, importedH));
            meta = System.Text.RegularExpressions.Regex.Replace(meta, @"(?m)^(\s*maxTextureSize: )\d+", "${1}" + maxSize);
            meta = GeneratedFiles.KeepGuid(meta, outPath);
            File.WriteAllBytes(outPath, png);
            File.WriteAllText(outPath + ".meta", meta, new System.Text.UTF8Encoding(false));
            AssetDatabase.ImportAsset(outPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(outPath);
            if (!imported || !SameImport(imported, texture, importedW, importedH))
            {
                AssetDatabase.DeleteAsset(outPath);
                throw new InvalidOperationException("The cropped texture did not import with the original's settings and scale.");
            }
            // Known causes of a mismatch (block alignment, import scale) are covered by the size and format checks; this covers the rest.
            bool same = false;
            try { same = SameCells(texture, imported, crop); }
            finally { if (!same) AssetDatabase.DeleteAsset(outPath); }
            if (!same) throw new InvalidOperationException("The cropped texture decodes differently from that part of the original.");
            TextureSafety.DropReadable((TextureImporter)AssetImporter.GetAtPath(outPath));
            CacheUsage.MarkUsed(outPath); // Starts its 30 days for the cache cleanup.
            return imported;
        }

        internal const string BlockMarker = "ArclightCropBlocks:", ColourBlockMarker = BlockMarker + "colour:"; // Colour: later texture passes may edit it.
        internal static string BlockFolder(string folder) => folder + "/CropBlocks";
        internal static bool IsBlockCopy(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, BlockMarker);

        // Cut-out of the texture's own compressed data (cached by everything it is made from): every level's blocks in the part. Levels where the
        // part is less than a block are encoded from the texels the original shows there.
        private static Texture2D GenerateBlocks(Texture2D source, Crop crop, string folder)
        {
            var raw = source.GetRawTextureData();
            if (!TextureRepacker.Movable(source, raw)) throw new InvalidOperationException("Its compressed data cannot be cut.");
            string hash = TexturePass.Hash(raw, "crop-blocks-v1", string.Join("|", crop.Kx, crop.Ky, crop.Jx, crop.Jy, source.width, source.height), TexturePass.Kept(source));
            var copy = TexturePass.Cached(source, BlockFolder(folder), hash, "_crop.asset", (TextureCompactor.Eligible(source) ? ColourBlockMarker : BlockMarker) + hash, (output, mark) =>
            {
                int w = source.width >> crop.Kx, h = source.height >> crop.Ky, mips = source.mipmapCount == 1 ? 1 : Mathf.RoundToInt(Mathf.Log(Math.Max(w, h), 2)) + 1;
                var made = TextureCompactor.Save(source, w, h, mips, CutBlocks(source, raw, crop, w, h, mips), output, mark);
                bool same = false;
                try { same = !made || SameCells(source, made, crop); }
                finally { if (!same) AssetDatabase.DeleteAsset(output); }
                return same ? made : throw new InvalidOperationException("The cropped texture decodes differently from that part of the original.");
            });
            if (!copy) throw new InvalidOperationException("The cut-out could not be saved.");
            CacheUsage.MarkUsed(AssetDatabase.GetAssetPath(copy));
            SourceTexels.Derive(copy, source, levels => levels.Take(copy.mipmapCount).Select((texels, level) => CutTexels(texels, source.width >> level, source.height >> level, crop)).ToArray());
            return copy;
        }

        private static byte[] CutBlocks(Texture2D source, byte[] raw, Crop crop, int w, int h, int mips)
        {
            int size = (int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockSize(source.graphicsFormat), start = 0;
            Color32[][] decoded = null;
            using (var data = new MemoryStream())
            {
                for (int level = 0; level < mips; level++)
                {
                    int sw = Math.Max(1, source.width >> level), sh = Math.Max(1, source.height >> level), cw = Math.Max(1, w >> level), ch = Math.Max(1, h >> level);
                    int row = (sw + 3) / 4, columns = (cw + 3) / 4, lines = (ch + 3) / 4;
                    if (cw >= 4 && ch >= 4)
                        for (int y = 0; y < lines; y++) data.Write(raw, start + ((crop.Jy * lines + y) * row + crop.Jx * columns) * size, columns * size);
                    else
                    {
                        decoded = decoded ?? TextureCompactor.Decode(source, raw) ?? throw new InvalidOperationException("Its compressed data cannot be read.");
                        var part = new Color32[columns * 4 * lines * 4];
                        int rowTexels = row * 4; // Unity returns a level under 4 texels as its whole block.
                        // Where the level has fewer texels than there are parts, the one covering this part. A level under 4 texels repeats its last
                        // ones to fill the block.
                        int At(int i, int count, int cell, int k, int side) => Math.Min(side - 1, (int)((cell + (Math.Min(i, count - 1) + .5) / count) * side / (1 << k)));
                        for (int i = 0; i < part.Length; i++)
                            part[i] = decoded[level][At(i / (columns * 4), ch, crop.Jy, crop.Ky, sh) * rowTexels + At(i % (columns * 4), cw, crop.Jx, crop.Kx, sw)];
                        var small = new Texture2D(columns * 4, lines * 4, TextureFormat.RGBA32, false, !source.isDataSRGB);
                        try
                        {
                            small.SetPixels32(part);
                            small.Apply(false);
                            EditorUtility.CompressTexture(small, source.format, UnityEditor.TextureCompressionQuality.Best);
                            if (small.format != source.format) throw new InvalidOperationException("Its smallest levels could not be encoded.");
                            var encoded = small.GetRawTextureData();
                            data.Write(encoded, 0, encoded.Length);
                        }
                        finally { Object.DestroyImmediate(small); }
                    }
                    start += row * ((sh + 3) / 4) * size;
                }
                return data.ToArray();
            }
        }

        // Uncompressed texels (RGBA32); null where the part is less than a texel.
        private static byte[] CutTexels(byte[] texels, int width, int height, Crop crop)
        {
            int w = width >> crop.Kx, h = height >> crop.Ky;
            if (texels == null || w == 0 || h == 0) return null;
            var part = new byte[w * h * 4];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(texels, ((crop.Jy * h + y) * width + crop.Jx * w) * 4, part, y * w * 4, w * 4);
            return part;
        }

        private static bool SameImport(Texture2D crop, Texture2D texture, int width, int height) =>
            crop.width == width && crop.height == height && crop.mipmapCount > 1 == texture.mipmapCount > 1 && crop.format == texture.format &&
            crop.graphicsFormat == texture.graphicsFormat && crop.wrapModeU == texture.wrapModeU && crop.wrapModeV == texture.wrapModeV &&
            crop.filterMode == texture.filterMode && crop.anisoLevel == texture.anisoLevel;

        // Mip levels or pixels depend on more than each texel's own value (coverage-preserving, border or non-box mips, crunch on any platform,
        // height-to-normal, alpha dilation).
        private static bool ReadsBeyondTexels(TextureImporter importer) =>
            ChangesUniform(importer) || importer.mipmapFilter != TextureImporterMipFilter.BoxFilter || importer.alphaIsTransparency;

        // Those that can also change an image of one colour: a mip filter averages equal texels, dilation copies them.
        private static bool ChangesUniform(TextureImporter importer) =>
            importer.mipMapsPreserveCoverage || importer.borderMipmap || importer.crunchedCompression || importer.convertToNormalmap ||
            new[] { "Standalone", "Android" }.Select(importer.GetPlatformTextureSettings).Any(s => s.overridden && s.crunchedCompression);

        // See CollapseUniform.
        private static bool MayBeUniform(TextureImporter importer) => !ChangesUniform(importer) &&
            (SourceImages.IsPng(importer.assetPath) ? PngPixels.InspectHeader(importer.assetPath).BitDepth <= 8 : importer.textureType == TextureImporterType.Default);

        internal static bool IsGenerated(string path) =>
            path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && GeneratedFiles.HasMarker<TextureImporter>(path, "ArclightCrop:");
    }

    // PNGs already found to hold more than one colour, so repeat builds skip the decode. Keyed by file bytes and decoder; only that negative answer
    // is kept, so every texture that might collapse is still checked in full.
    internal static class NotUniform
    {
        internal const string FileName = "Library/AvatarTextureOptimizer/not-uniform.txt";
        internal static HashSet<string> known; // Null: not read yet.

        // png-v1: Arclight's PngPixels decoder. Other prefixes name other readers (flat-v1: Unity's flattening of a PSD, TGA...).
        internal static string Key(byte[] bytes, string reader = "png-v1:")
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return reader + BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        // Same key for the parts' concatenation, without copying them into one array.
        internal static string Key(string reader, params byte[][] parts) =>
            reader + BitConverter.ToString(FingerprintService.Sha256(parts)).Replace("-", "");

        // Ends the entries for a copy that measured no smaller. Entries up to 1.9.1 lack it: chance decided between sizes a few bytes apart.
        internal const string NotSmaller = "|size-v2";

        internal static bool Known(string key) => Load().Contains(key);

        internal static void Add(string key)
        {
            if (!Load().Add(key)) return;
            try { Directory.CreateDirectory(Path.GetDirectoryName(FileName)); File.AppendAllText(FileName, key + "\n"); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { } // A cache only: the next build decodes again.
        }

        private static HashSet<string> Load()
        {
            if (known != null) return known;
            known = new HashSet<string>(StringComparer.Ordinal);
            try { if (File.Exists(FileName)) known.UnionWith(File.ReadAllLines(FileName).Where(l => l.Length > 0)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return known;
        }
    }
}
