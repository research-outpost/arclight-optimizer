using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Opt-in (Repack Textures, PC only): moves the used parts of a set of textures (TextureCropper.Linked) closer together, into
    // half or three quarters of the size, and the meshes' UVs with them. Cropping can only cut a texture whose used parts
    // already lie in one corner; this handles the ones that are half empty all over.
    //  - The texture is a grid of Cells x Cells. A part is a connected area of cells the meshes read, with a cell of padding
    //    around it, and moves by whole cells without turning or scaling. The mip levels where a cell is whole compression blocks
    //    are moved as compressed blocks, so nothing is encoded again and those levels show the same texels exactly. A texture
    //    under 1024 texels has none; its texels are moved and encoded again, under 256 texels enlarged first.
    //  - The smaller levels are averaged from them and encoded, as on import. They blend neighbouring parts, which are different
    //    neighbours now: that can show as a faint line on a seam from a distance, so this is not lossless.
    //  - Only lilToon's plain entries and Standard, where every lookup of a material is UV0 through the same tiling and
    //    offset (a crop leaves one), nothing else in the shader reads UV0, and every renderer that draws those triangles does so
    //    with a material of the set. The tiling and offset move into the UVs.
    internal static class TextureRepacker
    {
        internal sealed class Result { public int Textures, Materials, Meshes; public long PixelsBefore, PixelsAfter; }

        internal static string Folder => AutomaticTextureOptimizer.CacheFolder + "/Repacked";
        internal const string Marker = "ArclightRepacked:", ColourMarker = Marker + "colour:"; // Colour: later texture passes may edit it.
        internal static bool IsGenerated(string path) => GeneratedFiles.HasMarker<AssetImporter>(path, Marker);

        private const string Version = "repack-v1";
        private const int Cells = 256, Raster = 4; // Raster: samples per cell that find which cells the meshes read.
        private const int Side = Cells + 2; // One ring of cells outside the texture: what filtering reads past its edge.
        private const float Outside = .25f / Cells;

        // A connected area of cells. Its mask is Width x Height from (X, Y), and it moves to (ToX, ToY).
        internal sealed class Part { public int X, Y, Width, Height, ToX, ToY; public bool[] Mask; public int Area; }

        internal static Result Run(GameObject root, ScanResult scan, AvatarAnalysis analysis, Action<Object, Object> register, OptimizationProgress progress = null)
        {
            var result = new Result();
            if (!GeneratedTargetValidator.IsStandalone || !analysis.Complete) return result;
            var icons = MenuIconMerger.Textures(root);
            if (icons == null) return result; // The menu cannot be read, so an icon could be among the textures.
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            var replaceable = new HashSet<Texture2D>(TextureSizeCapPass.Replaceable(root, analysis, out var audited));
            var rebuildable = MeshUsers.Rebuildable(analysis, null).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var (textures, bases, paths) in TextureCropper.Linked(renderers, scan, new Dictionary<string, List<string>>(), out _, anySource: true))
            {
                progress?.CheckCancelled();
                if (textures.Any(t => !replaceable.Contains(t) || icons.Contains(t))) continue;
                var materials = new HashSet<Material>(bases.Select(b => b.Item1));
                if (paths.Any(p => p.Path.UvChannel != 0)) continue;
                var transforms = paths.GroupBy(p => p.Use.Material, p => new Vector4(p.Path.Scale.x, p.Path.Scale.y, p.Path.Offset.x, p.Path.Offset.y)).ToDictionary(g => g.Key, g => g.Distinct().ToList());
                if (materials.Any(m => !transforms.TryGetValue(m, out var used) || used.Count != 1)) continue;
                if (materials.Any(m => !ReadsUvOnlyForTextures(m))) continue;
                var targets = Targets(audited, materials, analysis, transforms);
                if (targets == null || targets.Keys.Any(m => !rebuildable.TryGetValue(m, out var users) || users.Any(u => !audited.Contains(u)))) continue;
                // A one-colour texture shows the same wherever it is read, so it stays, whatever its size.
                var raws = textures.ToDictionary(t => t, t => t.GetRawTextureData());
                var moving = textures.Where(t => !OneBlock(t, raws[t])).ToList();
                if (moving.Count == 0 || moving.Any(t => !Movable(t, raws[t])) ||
                    materials.Any(m => !m.GetTexturePropertyNames().Any(p => moving.Contains(m.GetTexture(p) as Texture2D)))) continue;

                var positions = new Dictionary<Mesh, Dictionary<int, Vector2>>();
                var parts = Parts(targets, positions, progress);
                if (parts == null) continue;
                var smallest = paths.Aggregate(Vector2Int.zero, (size, p) => Vector2Int.Max(size, p.Use.Sampling.MinCropSize));
                var layout = new[] { (W: Cells / 2, H: Cells), (W: Cells, H: Cells / 2), (W: Cells * 3 / 4, H: Cells), (W: Cells, H: Cells * 3 / 4) }
                    .Where(l => moving.All(t => PerCell(t.width) * l.W >= smallest.x && PerCell(t.height) * l.H >= smallest.y) &&
                        moving.Sum(t => (long)PerCell(t.width) * l.W * PerCell(t.height) * l.H) <= moving.Sum(t => (long)t.width * t.height) * 4 / 5) // Less is not worth it.
                    .Select(l => (Size: l, Fits: Pack(parts, l.W, l.H))).FirstOrDefault(l => l.Fits);
                if (!layout.Fits) continue;

                // Everything is made before anything on the avatar changes.
                var copies = new Dictionary<Texture2D, Texture2D>();
                foreach (var texture in moving)
                {
                    progress?.CheckCancelled();
                    var copy = Make(texture, raws[texture], parts, layout.Size.W, layout.Size.H);
                    if (!copy) break;
                    copies[texture] = copy;
                }
                if (copies.Count < moving.Count) continue;
                foreach (var target in targets)
                {
                    var copy = Move(target.Key, positions[target.Key], parts, layout.Size.W, layout.Size.H);
                    register(target.Key, copy);
                    MeshUsers.Assign(rebuildable[target.Key], copy);
                    // Another set can move other submeshes of the same mesh.
                    rebuildable[copy] = rebuildable[target.Key];
                    result.Meshes++;
                }
                foreach (var pair in copies)
                {
                    register(pair.Key, pair.Value);
                    result.Textures++;
                    result.PixelsBefore += (long)pair.Key.width * pair.Key.height;
                    result.PixelsAfter += (long)pair.Value.width * pair.Value.height;
                }
                result.Materials += TextureSizeCapPass.Repoint(root, audited, copies, register, (material, copy) =>
                {
                    foreach (string basis in paths.Where(p => p.Use.Material == material).SelectMany(p => (p.Path.Dependencies ?? new string[0]).Append(p.Path.Basis)).Distinct())
                    {
                        copy.SetTextureScale(basis, Vector2.one);
                        copy.SetTextureOffset(basis, Vector2.zero);
                    }
                });
            }
            return result;
        }

        private static readonly HashSet<string> Entries = new HashSet<string>(
            "lts lts_o lts_cutout lts_cutout_o lts_trans lts_trans_o lts_onetrans lts_onetrans_o lts_twotrans lts_twotrans_o".Split(' ').Select(n => n + ".shader"), StringComparer.Ordinal);
        // lilToon 2.4.1's uses of UV0 beyond the texture lookups the adapter lists: glitter cells, AudioLink's UV mode, the dissolve
        // modes, and hiding by UDIM tile or by an ID kept in the UVs.
        private static readonly string[] OtherReaders = { "_UseGlitter", "_UseAudioLink", "_UDIMDiscardMode", "_UDIMDiscardCompile" };
        private static readonly string[] Dissolves = { "_DissolveParams", "_Main2ndDissolveParams", "_Main3rdDissolveParams" };

        private static bool ReadsUvOnlyForTextures(Material material)
        {
            if (!material.shader || SkinnedMeshMerger.Broken(material.shader)) return false;
            if (material.shader.name == "Standard" || material.shader.name == "Standard (Specular setup)")
                return AssetDatabase.GetAssetPath(material.shader) == "Resources/unity_builtin_extra";
            string path = AssetDatabase.GetAssetPath(material.shader), file = Path.GetFileName(path);
            if (path != LilToonSourceGuard.Root + "/Shader/" + file || !Entries.Contains(file)) return false;
            bool Off(string name) => !material.HasProperty(name) || material.GetFloat(name) == 0;
            float from = material.HasProperty("_IDMaskFrom") ? material.GetFloat("_IDMaskFrom") : 8;
            return OtherReaders.All(Off) && Dissolves.All(name => !material.HasProperty(name) || material.GetVector(name).x == 0) && from == 8;
        }

        private static bool ChangesReading(string property) => property.EndsWith("_ST", StringComparison.Ordinal) || property == "_IDMaskFrom" ||
            OtherReaders.Contains(property) || Dissolves.Any(d => property.StartsWith(d, StringComparison.Ordinal));

        // The submeshes the set's materials draw, by mesh, with the tiling (xy) and offset (zw) they are drawn with; null when one
        // is also drawn with another material or tiling, shares a vertex with a submesh that is, or can change what it reads.
        private static Dictionary<Mesh, Dictionary<int, Vector4>> Targets(List<Renderer> renderers, HashSet<Material> materials, AvatarAnalysis analysis, Dictionary<Material, List<Vector4>> transforms)
        {
            var targets = new Dictionary<Mesh, Dictionary<int, Vector4>>();
            foreach (var renderer in renderers)
            {
                var slots = renderer.sharedMaterials;
                if (!slots.Any(materials.Contains)) continue;
                var mesh = MeshUsers.Of(renderer);
                if (!mesh || slots.Length != mesh.subMeshCount || TextureUsageScanner.HasPropertyBlock(renderer) ||
                    analysis.SwappedMaterials(renderer).Any() || analysis.AnimatedMaterialProperties(renderer).Any(ChangesReading)) return null;
                if (!targets.TryGetValue(mesh, out var submeshes)) targets[mesh] = submeshes = new Dictionary<int, Vector4>();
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

        // Compressed data that repeats one block is one colour at every level.
        private static bool OneBlock(Texture2D texture, byte[] raw)
        {
            if (!Blocks(texture.format)) return false;
            int size = (int)GraphicsFormatUtility.GetBlockSize(texture.graphicsFormat);
            for (int i = size; i < raw.Length; i++) if (raw[i] != raw[i - size]) return false;
            return raw.Length > 0;
        }

        private static bool Blocks(TextureFormat format) => format == TextureFormat.BC7 || format == TextureFormat.DXT5 || format == TextureFormat.DXT1 ||
            format == TextureFormat.BC4 || format == TextureFormat.BC5;

        // Texels of a texture's side in one cell: at least one, for which a smaller texture is enlarged.
        private static int PerCell(int side) => Math.Max(1, side / Cells);

        private static bool Movable(Texture2D texture, byte[] raw) => Blocks(texture.format) && Mathf.IsPowerOfTwo(texture.width) && Mathf.IsPowerOfTwo(texture.height) &&
            Math.Min(texture.width, texture.height) >= 4 && raw.Length > 0 && texture.filterMode != FilterMode.Point &&
            (texture.mipmapCount == 1 || texture.mipmapCount == Levels(texture.width, texture.height));

        private static int Levels(int width, int height) => Mathf.FloorToInt(Mathf.Log(Math.Max(width, height), 2) + 1e-4f) + 1;

        // The connected areas of cells the meshes read, with their padding, and where on the texture each vertex reads; null when
        // that is outside the texture, or in two places.
        private static List<Part> Parts(Dictionary<Mesh, Dictionary<int, Vector4>> targets, Dictionary<Mesh, Dictionary<int, Vector2>> positions, OptimizationProgress progress)
        {
            const int size = Side * Raster;
            var mask = new bool[size * size];
            var budget = new CoverageBudget { CheckCancelled = progress == null ? null : (Action)progress.CheckCancelled };
            try
            {
                foreach (var target in targets)
                {
                    var read = positions[target.Key] = new Dictionary<int, Vector2>();
                    foreach (var submesh in target.Value)
                    {
                        var snapshot = MeshSnapshot.Read(target.Key, submesh.Key, 0);
                        foreach (int i in snapshot.Indices)
                        {
                            var at = Vector2.Scale(snapshot.Uvs[i], new Vector2(submesh.Value.x, submesh.Value.y)) + new Vector2(submesh.Value.z, submesh.Value.w);
                            if (!Inside(at.x) || !Inside(at.y) || read.TryGetValue(i, out var other) && !other.Equals(at)) return null;
                            read[i] = at;
                        }
                        Vector2 At(int i) => (read[snapshot.Indices[i]] * Cells + Vector2.one) / Side;
                        for (int i = 0; i < snapshot.Indices.Length; i += 3)
                            UvCoverageRasterizer.Rasterize(mask, size, size, At(i), At(i + 1), At(i + 2), TextureWrapMode.Clamp, TextureWrapMode.Clamp, budget);
                    }
                }
            }
            catch (InvalidOperationException) { return null; } // No UV0, or past the analysis budget.
            mask = UvCoverageRasterizer.Pad(mask, size, size, Raster, TextureWrapMode.Clamp, TextureWrapMode.Clamp);
            var cells = new bool[Side * Side];
            for (int i = 0; i < mask.Length; i++) if (mask[i]) cells[i / size / Raster * Side + i % size / Raster] = true;
            return Connected(cells);
        }

        private static bool Inside(float value) => value >= -Outside && value <= 1 + Outside; // False for NaN.

        internal static List<Part> Connected(bool[] cells)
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
                    int x = members[i] % Side, y = members[i] / Side;
                    void Visit(int nx, int ny)
                    {
                        int n = ny * Side + nx;
                        if (nx < 0 || ny < 0 || nx >= Side || ny >= Side || !cells[n] || seen[n]) return;
                        seen[n] = true;
                        members.Add(n);
                    }
                    Visit(x - 1, y); Visit(x + 1, y); Visit(x, y - 1); Visit(x, y + 1);
                }
                int x0 = members.Min(m => m % Side), x1 = members.Max(m => m % Side), y0 = members.Min(m => m / Side), y1 = members.Max(m => m / Side);
                var part = new Part { X = x0, Y = y0, Width = x1 - x0 + 1, Height = y1 - y0 + 1, Area = members.Count };
                part.Mask = new bool[part.Width * part.Height];
                foreach (int m in members) part.Mask[(m / Side - y0) * part.Width + m % Side - x0] = true;
                parts.Add(part);
            }
            return parts;
        }

        // Places every part without overlap, in the first order (largest area, height, width or box first) that fits.
        internal static bool Pack(List<Part> parts, int width, int height)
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
            // Along the longer side first, so the parts fill the area from one end.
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

        private static Mesh Move(Mesh mesh, Dictionary<int, Vector2> positions, List<Part> parts, int width, int height)
        {
            var owner = new Part[Side * Side];
            foreach (var part in parts)
                for (int i = 0; i < part.Mask.Length; i++) if (part.Mask[i]) owner[(part.Y + i / part.Width) * Side + part.X + i % part.Width] = part;
            // UV0 can hold more than two values per vertex.
            var all = new List<Vector4>();
            mesh.GetUVs(0, all);
            foreach (var pair in positions)
            {
                int v = pair.Key;
                double x = (double)pair.Value.x * Cells + 1, y = (double)pair.Value.y * Cells + 1;
                var part = owner[Math.Min(Side - 1, (int)y) * Side + Math.Min(Side - 1, (int)x)];
                all[v] = new Vector4((float)((x - part.X + part.ToX) / width), (float)((y - part.Y + part.ToY) / height), all[v].z, all[v].w);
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

        // The repacked copy, cached by everything it is made from; null when it could not be written as it should be.
        private static Texture2D Make(Texture2D source, byte[] raw, List<Part> parts, int width, int height)
        {
            string layout = string.Join(";", parts.Select(p => p.X + "," + p.Y + "," + p.ToX + "," + p.ToY + "," + p.Width + "," + string.Concat(p.Mask.Select(m => m ? '1' : '0'))));
            string hash = FingerprintService.Hash(raw, System.Text.Encoding.UTF8.GetBytes(string.Join("|", Version, layout, width, height, source.width, source.height, source.graphicsFormat, source.mipmapCount,
                source.wrapModeU, source.wrapModeV, source.filterMode, source.anisoLevel, source.mipMapBias, source.streamingMipmaps, source.streamingMipmapsPriority)));
            string output = GeneratedFiles.OutputPath(Folder, GeneratedFiles.SafeName(source.name), hash, "_repacked.asset"), mark = (TextureCompactor.Eligible(source) ? ColourMarker : Marker) + hash;
            if (output == null) return null;
            AutomaticTextureOptimizer.EnsureFolder(Folder);
            var copy = AssetDatabase.LoadAssetAtPath<Texture2D>(output);
            if (!copy || AssetImporter.GetAtPath(output).userData != mark)
            {
                if (File.Exists(LongPath.For(output)) && !AssetDatabase.DeleteAsset(output)) return null;
                int w = PerCell(source.width) * width, h = PerCell(source.height) * height, mips = source.mipmapCount == 1 ? 1 : Levels(w, h);
                var data = Compose(source, raw, parts, width, height, w, h, mips);
                copy = data == null ? null : TextureCompactor.Save(source, w, h, mips, data, output, mark);
                if (!copy) return null;
            }
            CacheUsage.MarkUsed(output);
            return copy;
        }

        private static int Wrapped(int at, int size, TextureWrapMode mode) => mode == TextureWrapMode.Repeat ? (at + size) % size : Math.Max(0, Math.Min(size - 1, at));

        private static byte[] Compose(Texture2D source, byte[] raw, List<Part> parts, int width, int height, int w, int h, int mips)
        {
            int block = (int)GraphicsFormatUtility.GetBlockSize(source.graphicsFormat);
            // Every moved cell: from (texture cells, wrapped in from the ring) to.
            var cells = parts.SelectMany(p => Enumerable.Range(0, p.Mask.Length).Where(i => p.Mask[i]).Select(i => (
                FromX: Wrapped(p.X + i % p.Width - 1, Cells, source.wrapModeU), FromY: Wrapped(p.Y + i / p.Width - 1, Cells, source.wrapModeV),
                X: p.ToX + i % p.Width, Y: p.ToY + i / p.Width))).ToArray();
            using (var stream = new MemoryStream())
            {
                int level = 0, offset = 0;
                for (; level < mips; level++)
                {
                    int cw = (source.width >> level) / Cells / 4, ch = (source.height >> level) / Cells / 4; // Blocks per cell.
                    if (cw == 0 || ch == 0 || (source.width >> level) % (Cells * 4) != 0 || (source.height >> level) % (Cells * 4) != 0) break;
                    int from = cw * Cells, to = cw * width;
                    var data = new byte[to * ch * height * block];
                    foreach (var c in cells)
                        for (int row = 0; row < ch; row++)
                            Buffer.BlockCopy(raw, offset + ((c.FromY * ch + row) * from + c.FromX * cw) * block, data, ((c.Y * ch + row) * to + c.X * cw) * block, cw * block);
                    stream.Write(data, 0, data.Length);
                    offset += from * ch * Cells * block;
                }
                if (level < mips)
                {
                    var tail = Tail(source, raw, cells, width, height, w, h, level, mips);
                    if (tail == null) return null;
                    stream.Write(tail, 0, tail.Length);
                }
                return stream.ToArray();
            }
        }

        // The levels from first on, averaged from the one above the way an import does (colour in linear light), without the
        // cells no part fills: those take the colour around them, so they do not darken their neighbours.
        private static byte[] Tail(Texture2D source, byte[] raw, (int FromX, int FromY, int X, int Y)[] cells, int width, int height, int w, int h, int first, int mips)
        {
            var decoded = TextureCompactor.Decode(source, raw);
            if (decoded == null) return null;
            bool srgb = source.isDataSRGB;
            float In(byte v) => srgb ? Mathf.GammaToLinearSpace(v / 255f) : v / 255f;
            byte Out(float v) => (byte)Mathf.RoundToInt(Mathf.Clamp01(srgb ? Mathf.LinearToGammaSpace(v) : v) * 255);
            int start = Math.Max(0, first - 1); // With no moved level, full resolution is moved as texels and encoded too.
            var levels = new List<(int W, int H, Vector4[] Sum, float[] Weight)>();
            {
                int lw = w >> start, lh = h >> start, sw = source.width >> start, sh = source.height >> start, cw = PerCell(sw), ch = PerCell(sh);
                // An enlarged side reads between its texels, as the GPU does between two of them.
                Vector4 Texel(int x, int y)
                {
                    var p = decoded[start][Wrapped(y, sh, source.wrapModeV) * sw + Wrapped(x, sw, source.wrapModeU)];
                    return new Vector4(In(p.r), In(p.g), In(p.b), p.a / 255f);
                }
                Vector4 Read(int x, int y)
                {
                    float u = (x + .5f) * sw / (cw * Cells) - .5f, v = (y + .5f) * sh / (ch * Cells) - .5f;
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
                    // Encoded at a whole number of blocks: a level under 4 texels repeats its last ones.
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
