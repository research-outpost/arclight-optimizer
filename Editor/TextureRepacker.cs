using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Repack Textures, PC only): moves the used parts of a set of textures (TextureCropper.Linked), and the meshes' UVs, into the smallest
    // size (in eighths of each side) that holds them. Cropping only cuts textures whose used parts already lie in one corner; this handles those half
    // empty all over.
    // - Grid of Coarse x Coarse cells. A part is a connected area of cells the meshes read plus a cell of padding, and moves by whole cells without
    //   turning or scaling. Mip levels where a cell is whole compression blocks are moved as blocks: nothing encoded again, same texels exactly. A
    //   texture under 1024 texels has none; its texels are moved and encoded again, under 256 texels enlarged first.
    // - A grid of Fine x Fine cells separates parts closer together, with half the padding. Used where it saves clearly more, on a set with a texture
    //   of 2048 texels or more and none of 1024, which would no longer move as blocks.
    // - A triangle in another whole tile of a repeating texture is read in the first tile, where it shows the same.
    // - Smaller levels are averaged from them and encoded, whatever mip filter the import used. They blend neighbouring parts, which are different
    //   neighbours now: possibly a faint line on a seam from a distance, so not lossless.
    // - Only lilToon's plain and Multi entries, lilSSAO's and Standard, where every lookup of a material is UV0 through the same tiling and offset (a
    //   crop leaves one), nothing else in the shader reads UV0, and every renderer drawing those triangles uses a material of the set. Tiling and
    //   offset move into the UVs.
    internal static class TextureRepacker
    {
        internal static Pass Step(BuildContext ctx, Action<Object, Object> register) => new Direct(nameof(TextureRepacker), e =>
        {
            var done = new Result(); // Counted set by set: those finished before a cancel stay repacked.
            bool finished = TexturePass.Run(ctx, e, "Texture repacking", "the textures it had not reached stay as they are", .94f, (scan, progress) =>
                Run(e, scan, register, progress, done));
            e.WhyNot("material whose textures were not repacked", "materials whose textures were not repacked", done.WhyNot);
            if (done.Textures > 0)
                e.Say("Repacked " + OptimizationLog.Plural(done.Textures, "texture") + " (" + (100 - 100 * done.PixelsAfter / Math.Max(1, done.PixelsBefore)) +
                    "% fewer pixels) and moved the UVs of " + OptimizationLog.Plural(done.Meshes, "mesh", "meshes") + " to match.");
            else if (finished) e.Nothing("Repack Textures");
            return done.Changed;
        }, on: s => s.RepackTextures);

        // WhyNot: materials whose textures stay, by reason.
        internal sealed class Result { public bool Changed; public int Textures, Materials, Meshes; public long PixelsBefore, PixelsAfter; public readonly Dictionary<string, List<string>> WhyNot = new Dictionary<string, List<string>>(); }

        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Repacked";
        internal const string Marker = "ArclightRepacked:", ColourMarker = Marker + "colour:"; // Colour: later texture passes may edit it.
        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        private const string Version = "repack-v2";
        private const int Coarse = 256, Fine = 512, Steps = 8, Raster = 4; // Raster: samples per cell that find which cells the meshes read.
        private const float FineGain = 1f / 16; // Of the old size: what the finer grid must save beyond the coarse one.

        // Cells x Cells grid, the packed size in cells, and where on the texture each vertex reads.
        private sealed class Layout
        {
            public readonly int Cells, Side; // Side: with one ring of cells outside the texture, which filtering reads past its edge.
            public readonly Dictionary<Mesh, Dictionary<int, Vector2>> Positions = new Dictionary<Mesh, Dictionary<int, Vector2>>();
            public List<Part> Parts;
            public int Width, Height;
            public Layout(int cells) { Cells = cells; Side = cells + 2; }
            public float Share => (float)Width * Height / (Cells * Cells);

            // At least one, for which a smaller texture is enlarged.
            public int PerCell(int side) => Math.Max(1, side / Cells);
            public bool Inside(float value) => value >= -.25f / Cells && value <= 1 + .25f / Cells; // False for NaN.
        }

        // A connected area of cells. Mask is Width x Height from (X, Y); moves to (ToX, ToY).
        internal sealed class Part { public int X, Y, Width, Height, ToX, ToY; public bool[] Mask; public int Area; }

        private static void Run(Edit edit, ScanResult scan, Action<Object, Object> register, OptimizationProgress progress, Result result)
        {
            var analysis = edit.Avatar;
            var root = analysis.Root;
            if (!GeneratedTargetValidator.IsStandalone || !analysis.Complete) return;
            var icons = MenuIconMerger.Textures(root);
            if (icons == null) return; // The menu cannot be read, so an icon could be among the textures.
            var replaceable = new HashSet<Texture2D>(TextureSizeCapPass.Rewritable(root, analysis, out var audited));
            // Mesh Compression would round a moved UV to another step.
            var rebuildable = edit.Meshes(Tie.MeshSwap | Tie.PropertyBlock).Where(g => !MeshCopy.Compressed(g.Key)).ToDictionary(g => g.Key, g => g.ToList());
            var made = new HashSet<Mesh>();
            // Linked's reasons are about cropping; a set with a texture no copy can replace is told below.
            foreach (var (textures, bases, paths) in TextureCropper.Linked(scan, null, new Dictionary<string, List<string>>(), out _, anySource: true))
            {
                progress.CheckCancelled();
                var materials = new HashSet<Material>(bases.Select(b => b.Item1));
                void Why(string reason)
                {
                    var names = result.WhyNot.At(reason);
                    names.AddRange(materials.Select(m => m.name).Except(names));
                }
                if (textures.Any(t => !replaceable.Contains(t) || icons.Contains(t))) { Why("a menu icon, an animation, a particle system, an excluded object or a later optimizer needs a texture of theirs as it is"); continue; }
                if (paths.Any(p => p.Path.UvChannel != 0)) { Why("a texture of theirs is read through another UV map than the first"); continue; }
                if (paths.Any(p => HasOwnMips(p.Use))) { Why("a texture of theirs is imported with Preserve Coverage, Replicate Border or Fadeout to Gray"); continue; }
                var transforms = paths.GroupBy(p => p.Use.Material, p => new Vector4(p.Path.Scale.x, p.Path.Scale.y, p.Path.Offset.x, p.Path.Offset.y)).ToDictionary(g => g.Key, g => g.Distinct().ToList());
                if (materials.Any(m => !transforms.TryGetValue(m, out var used) || used.Count != 1)) { Why("their textures do not all share one tiling and offset"); continue; }
                if (materials.Any(m => !ReadsUvOnlyForTextures(m))) { Why("the shader is not plain lilToon, lilSSAO or Standard, or one of its effects reads the UVs too"); continue; }
                var targets = Targets(audited, materials, analysis, transforms);
                if (targets == null || targets.Keys.Any(m => !rebuildable.TryGetValue(m, out var users) || users.Any(u => !audited.Contains(u)))) { Why("their UVs cannot be moved: another material reads the same part of a mesh, or an animation, another component or an excluded object changes or needs it"); continue; }
                // A one-colour texture shows the same wherever it is read, so it stays.
                var raws = textures.ToDictionary(t => t, t => t.GetRawTextureData());
                var moving = textures.Where(t => !OneColour(t, raws[t])).ToList();
                if (moving.Any(t => !Movable(t, raws[t]))) { Why("a texture of theirs is uncompressed or crunched, or its sides are not powers of two"); continue; }
                if (moving.Count == 0 || materials.Any(m => !m.GetTexturePropertyNames().Any(p => moving.Contains(m.GetTexture(p) as Texture2D)))) continue;

                var smallest = paths.Aggregate(Vector2Int.zero, (size, p) => Vector2Int.Max(size, p.Use.Sampling.MinCropSize));
                bool repeatU = moving.All(t => t.wrapModeU == TextureWrapMode.Repeat) && paths.All(p => p.Path.WrapU(p.Use.Texture) == TextureWrapMode.Repeat),
                    repeatV = moving.All(t => t.wrapModeV == TextureWrapMode.Repeat) && paths.All(p => p.Path.WrapV(p.Use.Texture) == TextureWrapMode.Repeat);
                var layout = Arrange(Coarse, targets, moving, smallest, repeatU, repeatV, progress, out string why);
                if (moving.Any(t => Math.Min(t.width, t.height) >= 2048) && moving.All(t => Math.Min(t.width, t.height) != 1024))
                {
                    var fine = Arrange(Fine, targets, moving, smallest, repeatU, repeatV, progress, out _);
                    if (fine != null && (layout == null || fine.Share <= layout.Share - FineGain)) layout = fine;
                }
                if (layout == null) { Why(why); continue; }

                // Make and register everything before changing the avatar: moved UVs with the old textures would show.
                var copies = new Dictionary<Texture2D, Texture2D>();
                foreach (var texture in moving)
                {
                    progress.CheckCancelled();
                    var copy = Make(texture, raws[texture], layout);
                    if (!copy) break;
                    copies[texture] = copy;
                }
                if (copies.Count < moving.Count) continue;
                var moved = targets.Keys.ToDictionary(m => m, m => Move(m, layout));
                foreach (var pair in moved) register(pair.Key, pair.Value);
                foreach (var pair in copies) register(pair.Key, pair.Value);
                result.Changed = true;
                Journal.Whole(journal =>
                {
                    int materials = Repoint(journal);
                    foreach (var pair in moved)
                        foreach (var renderer in rebuildable[pair.Key]) new Edit.Look { Mesh = pair.Value }.On(renderer, journal);
                    result.Materials += materials;
                });
                foreach (var (mesh, copy) in moved.Select(p => (p.Key, p.Value)))
                {
                    // Another set can move other submeshes of the same mesh.
                    rebuildable[copy] = rebuildable[mesh];
                    if (!made.Contains(mesh)) result.Meshes++;
                    made.Add(copy);
                }
                foreach (var pair in copies)
                {
                    result.Textures++;
                    result.PixelsBefore += (long)pair.Key.width * pair.Key.height;
                    result.PixelsAfter += (long)pair.Value.width * pair.Value.height;
                }
                int Repoint(Journal journal) => TextureSizeCapPass.Repoint(root, audited, copies, register, (material, copy) =>
                {
                    if (!materials.Contains(material)) return; // Holds a texture of the set in a slot nothing reads; its UVs did not move.
                    // Also where the shader reads neither tiling: VRChat's fallback shader does.
                    foreach (string basis in paths.Where(p => p.Use.Material == material).SelectMany(p => (p.Path.Dependencies ?? new string[0]).Append(p.Path.Basis).Append(p.Use.Property))
                        .Append("_MainTex").Distinct().Where(material.HasProperty))
                    {
                        copy.SetTextureScale(basis, Vector2.one);
                        copy.SetTextureOffset(basis, Vector2.zero);
                    }
                }, journal: journal);
            }
        }

        private static readonly HashSet<string> Entries = new HashSet<string>(
            "lts lts_o lts_cutout lts_cutout_o lts_trans lts_trans_o lts_onetrans lts_onetrans_o lts_twotrans lts_twotrans_o ltsmulti ltsmulti_o".Split(' ').Select(n => n + ".shader"), StringComparer.Ordinal);
        // lilToon 2.4.1's uses of UV0 beyond the adapter's texture lookups: glitter cells, AudioLink's UV mode, dissolve modes, hiding by UDIM tile
        // or by an ID kept in the UVs. lilSSAO adds noise in UV space (custom_insert.hlsl 107).
        private static readonly string[] OtherReaders = { "_UseGlitter", "_UseAudioLink", "_UDIMDiscardMode", "_UDIMDiscardCompile", "_SSAONoiseSpace" };
        // lilToon Multi asks a keyword instead of the switch (lil_replace_keywords.hlsl; lil_common.hlsl 29 sets every switch): glitter, AudioLink,
        // dissolve and the layers' dissolve.
        private static readonly string[] OtherReaderKeywords = { "_SPECGLOSSMAP", "_MAPPING_6_FRAMES_LAYOUT", "GEOM_TYPE_BRANCH_DETAIL", "GEOM_TYPE_FROND" };
        private static readonly string[] Dissolves = { "_DissolveParams", "_Main2ndDissolveParams", "_Main3rdDissolveParams" };
        // As Decal cuts a second or third layer to a rectangle of UV0, even without a texture.
        private static readonly (string Layer, string Decal, string Keyword)[] Decals =
            { ("_UseMain2ndTex", "_Main2ndTexIsDecal", "_COLORADDSUBDIFF_ON"), ("_UseMain3rdTex", "_Main3rdTexIsDecal", "_COLORCOLOR_ON") };

        internal static bool ReadsUvOnlyForTextures(Material material)
        {
            if (!material.shader || SkinnedMeshMerger.Broken(material.shader)) return false;
            if (material.shader.name == "Standard" || material.shader.name == "Standard (Specular setup)")
                return AssetDatabase.GetAssetPath(material.shader) == "Resources/unity_builtin_extra";
            string path = AssetDatabase.GetAssetPath(material.shader), file = Path.GetFileName(path);
            // A lilSSAO container counts as the lilToon entry it is built from, when its folder holds the audited files.
            if (path != LilToonSourceGuard.Root + "/Shader/" + file &&
                !(LilToonAdapter.TryGetStandardVariant(path, material.shader.name, out file) && VertexStreamStripper.IsAuditedLilSsaoFolder(Path.GetDirectoryName(path)))) return false;
            if (!Entries.Contains(file)) return false;
            return !EffectsReadUvs(material, file.StartsWith("ltsmulti", StringComparison.Ordinal));
        }

        internal static bool EffectsReadUvs(Material material, bool multi)
        {
            bool Off(string name) => !On(material, name);
            var keywords = multi ? material.shaderKeywords : new string[0];
            float from = material.HasProperty("_IDMaskFrom") ? material.GetFloat("_IDMaskFrom") : 8;
            return !(OtherReaders.All(Off) && !OtherReaderKeywords.Any(keywords.Contains) && Decals.All(d => Off(d.Layer) && !keywords.Contains(d.Keyword) || Off(d.Decal)) && Dissolves.All(name => !material.HasProperty(name) || material.GetVector(name).x == 0) && from == 8);
        }

        private static bool On(Material material, string name) => material.HasProperty(name) && material.GetFloat(name) != 0;

        private static bool ChangesReading(string property, HashSet<Material> materials) => property.EndsWith("_ST", StringComparison.Ordinal) || property == "_IDMaskFrom" ||
            OtherReaders.Contains(property) || Dissolves.Any(d => property.StartsWith(d, StringComparison.Ordinal)) ||
            Decals.Any(d => property == d.Decal || property == d.Layer && materials.Any(m => On(m, d.Decal)));

        // Whether averaging cannot reproduce the import's smaller mips: alpha scaled to keep the whole image's coverage, a border kept, or a fade to
        // grey.
        private static bool HasOwnMips(TextureUsageRecord use) => ((Texture2D)use.Texture).mipmapCount > 1 && SourceTexels.Importer((Texture2D)use.Texture) is TextureImporter importer &&
            (importer.borderMipmap || importer.fadeout || importer.mipMapsPreserveCoverage && (use.Sampling.Channels & TextureChannels.A) != 0);

        // Submeshes the set's materials draw, by mesh, with tiling (xy) and offset (zw); null when one is also drawn with another material or tiling,
        // shares a vertex with a submesh that is, or can change what it reads.
        private static Dictionary<Mesh, Dictionary<int, Vector4>> Targets(List<Renderer> renderers, HashSet<Material> materials, AvatarAnalysis analysis, Dictionary<Material, List<Vector4>> transforms)
        {
            var targets = new Dictionary<Mesh, Dictionary<int, Vector4>>();
            foreach (var renderer in renderers)
            {
                var slots = renderer.sharedMaterials;
                if (!slots.Any(materials.Contains)) continue;
                var mesh = MeshUsers.Of(renderer);
                if (!mesh || slots.Length != mesh.subMeshCount || TextureUsageScanner.HasPropertyBlock(renderer) ||
                    analysis.SwappedMaterials(renderer).Any() || analysis.AnimatedMaterialProperties(renderer).Any(p => ChangesReading(p, materials))) return null;
                var submeshes = targets.At(mesh);
                for (int i = 0; i < slots.Length; i++) if (materials.Contains(slots[i])) submeshes[i] = transforms[slots[i]][0];
            }
            if (targets.Count == 0) return null;
            foreach (var renderer in renderers)
            {
                var mesh = MeshUsers.Of(renderer);
                if (!mesh || !targets.TryGetValue(mesh, out var submeshes)) continue;
                var slots = renderer.sharedMaterials;
                if (slots.Length != mesh.subMeshCount || submeshes.Any(s => !materials.Contains(slots[s.Key]) || transforms[slots[s.Key]][0] != s.Value)) return null;
            }
            foreach (var target in targets)
            {
                var moved = new HashSet<int>();
                foreach (int s in target.Value.Keys)
                {
                    if (target.Key.GetTopology(s) != MeshTopology.Triangles) return null;
                    moved.UnionWith(target.Key.GetIndices(s));
                }
                for (int s = 0; s < target.Key.subMeshCount; s++)
                    if (!target.Value.ContainsKey(s) && target.Key.GetIndices(s).Any(moved.Contains)) return null;
            }
            return targets;
        }

        // Compressed data repeating one block of one colour is that colour at every level.
        private static bool OneColour(Texture2D texture, byte[] raw)
        {
            if (!Blocks(texture.format)) return false;
            int size = (int)GraphicsFormatUtility.GetBlockSize(texture.graphicsFormat);
            if (raw.Length < size) return false;
            for (int i = size; i < raw.Length; i++) if (raw[i] != raw[i - size]) return false;
            var block = new Texture2D(4, 4, texture.format, false, !texture.isDataSRGB);
            try
            {
                block.LoadRawTextureData(raw.Take(size).ToArray());
                var texels = block.GetPixels32();
                return texels.All(t => t.Equals(texels[0]));
            }
            finally { Object.DestroyImmediate(block); }
        }

        private static bool Blocks(TextureFormat format) => format == TextureFormat.BC7 || format == TextureFormat.DXT5 || format == TextureFormat.DXT1 ||
            format == TextureFormat.BC4 || format == TextureFormat.BC5;

        internal static bool Movable(Texture2D texture, byte[] raw = null) => Blocks(texture.format) && Mathf.IsPowerOfTwo(texture.width) && Mathf.IsPowerOfTwo(texture.height) &&
            Math.Min(texture.width, texture.height) >= 4 && (raw == null || raw.Length > 0) &&
            (texture.mipmapCount == 1 || texture.mipmapCount == Levels(texture.width, texture.height));

        private static int Levels(int width, int height) => Mathf.FloorToInt(Mathf.Log(Math.Max(width, height), 2) + 1e-4f) + 1;

        // Null (and why): cannot be done or is not worth it.
        private static Layout Arrange(int cells, Dictionary<Mesh, Dictionary<int, Vector4>> targets, List<Texture2D> moving, Vector2Int smallest, bool repeatU, bool repeatV, OptimizationProgress progress, out string why)
        {
            var layout = new Layout(cells);
            layout.Parts = Parts(layout, targets, repeatU, repeatV, progress, out why);
            if (layout.Parts == null) return null;
            why = "moving their parts together would save too little";
            if (layout.Parts.Count == 0) return null;
            // A cell past the edge is a copy of the one on the other side. A texture that does not repeat shows its own edge there, which
            // is not a cell.
            if (!repeatU && layout.Parts.Any(p => p.X == 0 || p.X + p.Width == layout.Side) || !repeatV && layout.Parts.Any(p => p.Y == 0 || p.Y + p.Height == layout.Side))
            {
                why = "their UVs touch the edge of a texture that does not repeat";
                return null;
            }
            long before = moving.Sum(t => (long)t.width * t.height), perCell = moving.Sum(t => (long)layout.PerCell(t.width) * layout.PerCell(t.height));
            var sizes = from a in Enumerable.Range(1, Steps) from b in Enumerable.Range(1, Steps) orderby a * b, Math.Abs(a - b) select (W: cells / Steps * a, H: cells / Steps * b);
            foreach (var (w, h) in sizes.Where(s => perCell * s.W * s.H <= before * 4 / 5)) // Less is not worth it.
            {
                progress?.CheckCancelled();
                if (moving.Any(t => layout.PerCell(t.width) * w < smallest.x || layout.PerCell(t.height) * h < smallest.y) || !Pack(layout.Parts, w, h)) continue;
                layout.Width = w;
                layout.Height = h;
                return layout;
            }
            return null;
        }

        // Connected areas of cells the meshes read, padded; null (and why) when a vertex reads outside the texture or in two places. Fills in where
        // each vertex reads.
        private static List<Part> Parts(Layout layout, Dictionary<Mesh, Dictionary<int, Vector4>> targets, bool repeatU, bool repeatV, OptimizationProgress progress, out string why)
        {
            why = "their UVs run past the edge of the texture";
            int side = layout.Side, size = side * Raster;
            var mask = new bool[size * size];
            var budget = new CoverageBudget { CheckCancelled = progress == null ? null : (Action)progress.CheckCancelled };
            try
            {
                foreach (var target in targets)
                {
                    var read = layout.Positions[target.Key] = new Dictionary<int, Vector2>();
                    foreach (var submesh in target.Value)
                    {
                        var snapshot = MeshSnapshot.Read(target.Key, submesh.Key, 0);
                        Vector2 At(int i) => Vector2.Scale(snapshot.Uvs[snapshot.Indices[i]], new Vector2(submesh.Value.x, submesh.Value.y)) + new Vector2(submesh.Value.z, submesh.Value.w);
                        float Tile(float a, float b, float c, bool repeats) => !repeats || layout.Inside(a) && layout.Inside(b) && layout.Inside(c) ? 0 : Mathf.Floor((a + b + c) / 3);
                        bool Reads(int i, Vector2 at)
                        {
                            if (!layout.Inside(at.x) || !layout.Inside(at.y) || read.TryGetValue(snapshot.Indices[i], out var other) && !other.Equals(at)) return false;
                            read[snapshot.Indices[i]] = at;
                            return true;
                        }
                        Vector2 OnGrid(Vector2 at) => (at * layout.Cells + Vector2.one) / side;
                        for (int i = 0; i < snapshot.Indices.Length; i += 3)
                        {
                            Vector2 a = At(i), b = At(i + 1), c = At(i + 2), tile = new Vector2(Tile(a.x, b.x, c.x, repeatU), Tile(a.y, b.y, c.y, repeatV));
                            a -= tile;
                            b -= tile;
                            c -= tile;
                            if (!Reads(i, a) || !Reads(i + 1, b) || !Reads(i + 2, c)) return null;
                            UvCoverageRasterizer.Rasterize(mask, size, size, OnGrid(a), OnGrid(b), OnGrid(c), TextureWrapMode.Clamp, TextureWrapMode.Clamp, budget);
                        }
                    }
                }
            }
            catch (InvalidOperationException) { why = "a mesh has no UVs, or too many triangles to check"; return null; }
            mask = UvCoverageRasterizer.Pad(mask, size, size, Raster, TextureWrapMode.Clamp, TextureWrapMode.Clamp);
            var cells = new bool[side * side];
            for (int i = 0; i < mask.Length; i++) if (mask[i]) cells[i / size / Raster * side + i % size / Raster] = true;
            return Connected(cells, side);
        }

        private static List<Part> Connected(bool[] cells, int side)
        {
            var parts = new List<Part>();
            var seen = new bool[cells.Length];
            for (int start = 0; start < cells.Length; start++)
            {
                if (!cells[start] || seen[start]) continue;
                var members = new List<int> { start };
                seen[start] = true;
                for (int i = 0; i < members.Count; i++)
                {
                    int x = members[i] % side, y = members[i] / side;
                    void Visit(int nx, int ny)
                    {
                        int n = ny * side + nx;
                        if (nx < 0 || ny < 0 || nx >= side || ny >= side || !cells[n] || seen[n]) return;
                        seen[n] = true;
                        members.Add(n);
                    }
                    Visit(x - 1, y); Visit(x + 1, y); Visit(x, y - 1); Visit(x, y + 1);
                }
                int x0 = members.Min(m => m % side), x1 = members.Max(m => m % side), y0 = members.Min(m => m / side), y1 = members.Max(m => m / side);
                var part = new Part { X = x0, Y = y0, Width = x1 - x0 + 1, Height = y1 - y0 + 1, Area = members.Count };
                part.Mask = new bool[part.Width * part.Height];
                foreach (int m in members) part.Mask[(m / side - y0) * part.Width + m % side - x0] = true;
                parts.Add(part);
            }
            return parts;
        }

        // Without overlap, in the first order that fits (largest area, height, width or box first).
        private static bool Pack(List<Part> parts, int width, int height)
        {
            if (parts.Sum(p => p.Area) > width * height || parts.Any(p => p.Width > width || p.Height > height)) return false;
            foreach (var key in new Func<Part, int>[] { p => p.Area, p => p.Height, p => p.Width, p => p.Width * p.Height })
            {
                var taken = new bool[width * height];
                if (parts.OrderByDescending(key).All(part => Place(part, taken, width, height))) return true;
            }
            return false;
        }

        private static bool Place(Part part, bool[] taken, int width, int height)
        {
            var offsets = Enumerable.Range(0, part.Mask.Length).Where(i => part.Mask[i]).Select(i => i / part.Width * width + i % part.Width).ToArray();
            // Along the longer side first: parts fill the area from one end.
            int columns = width - part.Width + 1, rows = height - part.Height + 1;
            for (int i = 0; i < columns * rows; i++)
            {
                int x = width <= height ? i % columns : i / rows, y = width <= height ? i / columns : i % rows, at = y * width + x;
                bool free = true;
                foreach (int offset in offsets) if (taken[at + offset]) { free = false; break; }
                if (!free) continue;
                foreach (int offset in offsets) taken[at + offset] = true;
                part.ToX = x;
                part.ToY = y;
                return true;
            }
            return false;
        }

        private static Mesh Move(Mesh mesh, Layout layout)
        {
            int side = layout.Side;
            var owner = new Part[side * side];
            foreach (var part in layout.Parts)
                for (int i = 0; i < part.Mask.Length; i++) if (part.Mask[i]) owner[(part.Y + i / part.Width) * side + part.X + i % part.Width] = part;
            // UV0 can hold more than two values per vertex.
            var all = new List<Vector4>();
            mesh.GetUVs(0, all);
            foreach (var pair in layout.Positions[mesh])
            {
                int v = pair.Key;
                double x = (double)pair.Value.x * layout.Cells + 1, y = (double)pair.Value.y * layout.Cells + 1;
                var part = owner[Math.Min(side - 1, (int)y) * side + Math.Min(side - 1, (int)x)];
                all[v] = new Vector4((float)((x - part.X + part.ToX) / layout.Width), (float)((y - part.Y + part.ToY) / layout.Height), all[v].z, all[v].w);
            }
            var copy = Object.Instantiate(mesh);
            copy.name = mesh.name;
            switch (mesh.GetVertexAttributeDimension(UnityEngine.Rendering.VertexAttribute.TexCoord0))
            {
                case 2: copy.SetUVs(0, all.Select(v => (Vector2)v).ToArray()); break;
                case 3: copy.SetUVs(0, all.Select(v => (Vector3)v).ToArray()); break;
                default: copy.SetUVs(0, all); break;
            }
            return copy;
        }

        // Cached by everything it is made from; null when it could not be written correctly.
        private static Texture2D Make(Texture2D source, byte[] raw, Layout layout)
        {
            string parts = string.Join(";", layout.Parts.Select(p => p.X + "," + p.Y + "," + p.ToX + "," + p.ToY + "," + p.Width + "," + string.Concat(p.Mask.Select(m => m ? '1' : '0'))));
            string hash = TexturePass.Hash(raw, Version, string.Join("|", layout.Cells, parts, layout.Width, layout.Height, source.width, source.height), TexturePass.Kept(source));
            var copy = TexturePass.Cached(source, Folder, hash, "_repacked.asset", (TextureCompactor.Eligible(source) ? ColourMarker : Marker) + hash, (output, mark) =>
            {
                int w = layout.PerCell(source.width) * layout.Width, h = layout.PerCell(source.height) * layout.Height, mips = source.mipmapCount == 1 ? 1 : Levels(w, h);
                var data = Compose(source, raw, layout, w, h, mips);
                return data == null ? null : TextureCompactor.Save(source, w, h, mips, data, output, mark);
            });
            if (!copy) return null;
            CacheUsage.MarkUsed(AssetDatabase.GetAssetPath(copy));
            SourceTexels.Derive(copy, source, levels => Enumerable.Range(0, copy.mipmapCount).Select(level => level < levels.Length ? MoveTexels(source, levels[level], layout, level) : null).ToArray());
            return copy;
        }

        // Moved like the level's blocks; null for a level not moved as whole blocks.
        private static byte[] MoveTexels(Texture2D source, byte[] texels, Layout layout, int level)
        {
            int grid = layout.Cells, cw = (source.width >> level) / grid, ch = (source.height >> level) / grid;
            if (texels == null || !MovesBlocks(source, grid, level)) return null;
            int from = cw * grid, to = cw * layout.Width;
            var moved = new byte[to * ch * layout.Height * 4];
            foreach (var c in MovedCells(source, layout))
                for (int row = 0; row < ch; row++)
                    Buffer.BlockCopy(texels, ((c.FromY * ch + row) * from + c.FromX * cw) * 4, moved, ((c.Y * ch + row) * to + c.X * cw) * 4, cw * 4);
            return moved;
        }

        // Whether a cell is whole compression blocks at this level.
        private static bool MovesBlocks(Texture2D source, int grid, int level) =>
            source.width >> level >= grid * 4 && source.height >> level >= grid * 4 && (source.width >> level) % (grid * 4) == 0 && (source.height >> level) % (grid * 4) == 0;

        // From texture cells (wrapped in from the ring) to packed ones.
        private static (int FromX, int FromY, int X, int Y)[] MovedCells(Texture2D source, Layout layout) =>
            layout.Parts.SelectMany(p => Enumerable.Range(0, p.Mask.Length).Where(i => p.Mask[i]).Select(i => (
                Wrapped(p.X + i % p.Width - 1, layout.Cells, source.wrapModeU), Wrapped(p.Y + i / p.Width - 1, layout.Cells, source.wrapModeV),
                p.ToX + i % p.Width, p.ToY + i / p.Width))).ToArray();

        private static int Wrapped(int at, int size, TextureWrapMode mode) => mode == TextureWrapMode.Repeat ? (at + size) % size : Math.Max(0, Math.Min(size - 1, at));

        private static byte[] Compose(Texture2D source, byte[] raw, Layout layout, int w, int h, int mips)
        {
            int grid = layout.Cells, block = (int)GraphicsFormatUtility.GetBlockSize(source.graphicsFormat);
            var cells = MovedCells(source, layout);
            using (var stream = new MemoryStream())
            {
                int level = 0, offset = 0;
                for (; level < mips; level++)
                {
                    if (!MovesBlocks(source, grid, level)) break;
                    int cw = (source.width >> level) / grid / 4, ch = (source.height >> level) / grid / 4; // Blocks per cell.
                    int from = cw * grid, to = cw * layout.Width;
                    var data = new byte[to * ch * layout.Height * block];
                    foreach (var c in cells)
                        for (int row = 0; row < ch; row++)
                            Buffer.BlockCopy(raw, offset + ((c.FromY * ch + row) * from + c.FromX * cw) * block, data, ((c.Y * ch + row) * to + c.X * cw) * block, cw * block);
                    stream.Write(data, 0, data.Length);
                    offset += from * ch * grid * block;
                }
                if (level < mips)
                {
                    var tail = Tail(source, raw, layout, cells, w, h, level, mips);
                    if (tail == null) return null;
                    stream.Write(tail, 0, tail.Length);
                }
                return stream.ToArray();
            }
        }

        // Levels from first on, averaged from the one above as an import does (colour in linear light). Cells no part fills take the colour around
        // them, so they do not darken their neighbours.
        private static byte[] Tail(Texture2D source, byte[] raw, Layout layout, (int FromX, int FromY, int X, int Y)[] cells, int w, int h, int first, int mips)
        {
            var decoded = TextureCompactor.Decode(source, raw);
            if (decoded == null) return null;
            bool srgb = source.isDataSRGB;
            float In(byte v) => srgb ? Mathf.GammaToLinearSpace(v / 255f) : v / 255f;
            byte Out(float v) => (byte)Mathf.RoundToInt(Mathf.Clamp01(srgb ? Mathf.LinearToGammaSpace(v) : v) * 255);
            int start = Math.Max(0, first - 1); // With no moved level, full resolution is moved as texels and encoded too.
            var levels = new List<(int W, int H, Vector4[] Sum, float[] Weight)>();
            {
                int lw = w >> start, lh = h >> start, sw = source.width >> start, sh = source.height >> start, cw = layout.PerCell(sw), ch = layout.PerCell(sh);
                int across = cw * layout.Cells, down = ch * layout.Cells;
                // An enlarged side reads between its texels, as the GPU does.
                Vector4 Texel(int x, int y)
                {
                    var p = decoded[start][Wrapped(y, sh, source.wrapModeV) * sw + Wrapped(x, sw, source.wrapModeU)];
                    return new Vector4(In(p.r), In(p.g), In(p.b), p.a / 255f);
                }
                Vector4 Read(int x, int y)
                {
                    if (source.filterMode == FilterMode.Point) return Texel(x * sw / across, y * sh / down);
                    float u = (x + .5f) * sw / across - .5f, v = (y + .5f) * sh / down - .5f;
                    int x0 = Mathf.FloorToInt(u), y0 = Mathf.FloorToInt(v);
                    return Vector4.Lerp(Vector4.Lerp(Texel(x0, y0), Texel(x0 + 1, y0), u - x0), Vector4.Lerp(Texel(x0, y0 + 1), Texel(x0 + 1, y0 + 1), u - x0), v - y0);
                }
                var sum = new Vector4[lw * lh];
                var weight = new float[lw * lh];
                foreach (var c in cells)
                    for (int y = 0; y < ch; y++)
                        for (int x = 0; x < cw; x++)
                        {
                            int at = (c.Y * ch + y) * lw + c.X * cw + x;
                            sum[at] = Read(c.FromX * cw + x, c.FromY * ch + y);
                            weight[at] = 1;
                        }
                levels.Add((lw, lh, sum, weight));
            }
            for (int level = start + 1; level < mips; level++)
            {
                var (pw, ph, from, weights) = levels[levels.Count - 1];
                int lw = Math.Max(1, w >> level), lh = Math.Max(1, h >> level);
                var sum = new Vector4[lw * lh];
                var weight = new float[lw * lh];
                for (int y = 0; y < ph; y++)
                    for (int x = 0; x < pw; x++)
                    {
                        int at = Math.Min(lh - 1, y * lh / ph) * lw + Math.Min(lw - 1, x * lw / pw);
                        sum[at] += from[y * pw + x] * weights[y * pw + x];
                        weight[at] += weights[y * pw + x];
                    }
                for (int i = 0; i < sum.Length; i++) if (weight[i] > 0) { sum[i] /= weight[i]; weight[i] = 1; }
                levels.Add((lw, lh, sum, weight));
            }
            using (var stream = new MemoryStream())
            {
                for (int l = levels.Count - 2; l >= 0; l--) // Smallest first: an empty texel takes the colour of the level below it.
                    for (int i = 0; i < levels[l].Sum.Length; i++)
                        if (levels[l].Weight[i] == 0)
                        {
                            var below = levels[l + 1];
                            levels[l].Sum[i] = below.Sum[Math.Min(below.H - 1, i / levels[l].W * below.H / levels[l].H) * below.W + Math.Min(below.W - 1, i % levels[l].W * below.W / levels[l].W)];
                        }
                foreach (var (lw, lh, sum, _) in levels.Skip(first - start))
                {
                    // Whole blocks: a level under 4 texels repeats its last ones.
                    int bw = (lw + 3) / 4 * 4, bh = (lh + 3) / 4 * 4;
                    var work = new Texture2D(bw, bh, TextureFormat.RGBA32, false, !srgb);
                    try
                    {
                        var pixels = new Color32[bw * bh];
                        for (int y = 0; y < bh; y++)
                            for (int x = 0; x < bw; x++)
                            {
                                var v = sum[Math.Min(lh - 1, y) * lw + Math.Min(lw - 1, x)];
                                pixels[y * bw + x] = new Color32(Out(v.x), Out(v.y), Out(v.z), (byte)Mathf.RoundToInt(Mathf.Clamp01(v.w) * 255));
                            }
                        work.SetPixels32(pixels);
                        work.Apply(false);
                        EditorUtility.CompressTexture(work, source.format, UnityEditor.TextureCompressionQuality.Best);
                        if (work.format != source.format) return null;
                        var data = work.GetRawTextureData();
                        stream.Write(data, 0, data.Length);
                    }
                    finally { Object.DestroyImmediate(work); }
                }
                return stream.ToArray();
            }
        }
    }
}
