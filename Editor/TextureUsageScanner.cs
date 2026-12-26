using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    public sealed class TextureUsageRecord
    {
        public Renderer Renderer;
        public Material Material;
        public int Slot;
        public string Property;
        public Texture Texture;
        public Mesh Mesh;
        public int Submesh;
        public SamplingDescription Sampling;
        public string Warning;
        public string RendererPath;
        public bool FromAnimation;
        internal MeshSnapshotCache MeshCache;

        internal MeshSnapshot ReadMesh(int channel) =>
            MeshCache != null ? MeshCache.Read(Mesh, Submesh, channel) : MeshSnapshot.Read(Mesh, Submesh, channel);
    }

    public sealed class TextureGroup
    {
        public Texture Source;
        public readonly List<TextureUsageRecord> Uses = new List<TextureUsageRecord>();
        public string Warning;
        public string Status;
        internal bool RepairsPadding => TextureUsageScanner.RepairMipmapPadding && ActiveUses.Any() &&
            ActiveUses.All(use => use.Sampling.Semantics == TextureSemantics.Color);
        // Computed once per scan by FingerprintService.
        internal string CachedRecipe;
        internal string CachedSourceHash;
        public IEnumerable<TextureUsageRecord> ActiveUses => Uses.Where(u => !u.Sampling.NotSampled);
    }

    public sealed class ScanResult
    {
        public readonly List<TextureGroup> Groups = new List<TextureGroup>();
        public readonly List<string> Warnings = new List<string>();
        // Duplicate texture to the texture whose group holds its uses (see MergeDuplicates).
        public readonly Dictionary<Texture, Texture> Duplicates = new Dictionary<Texture, Texture>();
        // Textures a particle, trail or line shows, also through a clip, and those any other component holds. No pass rewrites those: the original
        // ships whole, and a copy for a mesh only adds to it.
        internal readonly HashSet<Texture> Kept = new HashSet<Texture>();
        internal AnimationSnapshot Animation;
        internal readonly MeshSnapshotCache Meshes = new MeshSnapshotCache();
    }

    public static class TextureUsageScanner
    {
        // Always rebuilt for colour textures: smallest downloads on every avatar measured. The switch exists only for tests of the plain-padding
        // path.
        internal const bool RepairMipmapPaddingByDefault = true;
        internal static bool RepairMipmapPadding = RepairMipmapPaddingByDefault;

        public static ScanResult Scan(GameObject root) => Scan(root, null);

        // The NDMF overload reads the active virtual controller context; the no-context one is for editor tooling and deliberately cannot rewrite
        // source clips.
        internal static ScanResult Scan(GameObject root, VirtualControllerContext animationContext,
            AnimationSnapshot serializedSnapshot = null, OptimizationProgress progress = null, bool allowUnsupportedShaders = false)
        {
            if (!root) throw new ArgumentNullException(nameof(root));
            ShaderAdapterRegistry.BeginScan();
            var result = new ScanResult();
            var groups = new Dictionary<Texture, TextureGroup>();
            var seenUses = new HashSet<string>(StringComparer.Ordinal);
            var config = root.GetComponent<AvatarTextureOptimizer>();
            allowUnsupportedShaders |= config && config.allowUnsupportedShaders; // The texture pass removes the component: later scans pass it on.
            progress?.Scanning(null, "Scanning animation data");
            var animation = AnimationSnapshot.Analyze(root, animationContext, result.Warnings, serializedSnapshot);
            progress?.CheckCancelled();
            result.Animation = animation;

            progress?.Scanning(null, "Scanning renderer uses");
            var renderers = root.GetComponentsInChildren<Renderer>(true)
                .Where(r => r is MeshRenderer || r is SkinnedMeshRenderer)
                .ToArray();
            result.Kept.UnionWith(root.GetComponentsInChildren<Renderer>(true).Except(renderers).SelectMany(r => r.sharedMaterials)
                .Concat(animation.OnOtherRenderers.OfType<Material>()).Where(m => m)
                .SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)).Concat(animation.OnOtherRenderers.OfType<Texture>()).Where(t => t));
            result.Kept.UnionWith(HeldByComponents(root));
            string orderingWarning = RivalState.OrderingWarning(renderers);
            if (orderingWarning != null) result.Warnings.Add(orderingWarning);
            foreach (var renderer in renderers)
            {
                progress?.CheckCancelled();
                var mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh :
                    renderer.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
                string path = AnimationUtility.CalculateTransformPath(renderer.transform, root.transform);
                if (!mesh) result.Warnings.Add($"{path}: renderer has no mesh.");
                if (Exclusions.Excluded(renderer)) result.Warnings.Add($"{path}: excluded from Arclight; its textures are retained.");

                animation.Renderers.TryGetValue(path, out var state);
                var currentMaterials = renderer.sharedMaterials;
                int slotCount = currentMaterials.Length;
                if (state != null && state.SlotMaterials.Count > 0)
                    slotCount = Math.Max(slotCount, state.SlotMaterials.Keys.Max() + 1);
                for (int slot = 0; slot < slotCount; slot++)
                {
                    progress?.CheckCancelled();
                    var material = slot < currentMaterials.Length ? currentMaterials[slot] : null;
                    AddMaterialUses(renderer, path, mesh, slot, material, false, null,
                        allowUnsupportedShaders, groups, result, seenUses, progress);

                    if (state != null && state.SlotMaterials.TryGetValue(slot, out var candidates))
                    {
                        foreach (var candidate in candidates.OrderBy(m => MaterialIdentity(m), StringComparer.Ordinal))
                            AddMaterialUses(renderer, path, mesh, slot, candidate, true, state,
                                allowUnsupportedShaders, groups, result, seenUses, progress);
                    }
                }

                // A texture object curve is evaluated by the renderer's current material: include every direct property value on every possible
                // material.
                if (state != null)
                {
                    var candidateMaterials = new List<Material>();
                    for (int slot = 0; slot < slotCount; slot++)
                    {
                        if (slot < currentMaterials.Length && currentMaterials[slot]) candidateMaterials.Add(currentMaterials[slot]);
                        if (state.SlotMaterials.TryGetValue(slot, out var candidates)) candidateMaterials.AddRange(candidates.Where(m => m));
                    }
                    foreach (var property in state.TextureValues.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        foreach (var material in candidateMaterials.Distinct())
                        {
                            if (!material || !material.shader || !material.HasProperty(property.Key)) continue;
                            foreach (var texture in property.Value.Where(t => t).OrderBy(t => TextureIdentity(t), StringComparer.Ordinal))
                            {
                                progress?.Scanning(texture, "Scanning animated texture uses");
                                var sampling = DescribeAnimated(material, property.Key, texture, allowUnsupportedShaders);
                                progress?.CheckCancelled();
                                for (int slot = 0; slot < slotCount; slot++)
                                {
                                    bool present = slot < currentMaterials.Length && currentMaterials[slot] == material;
                                    if (!present && (!state.SlotMaterials.TryGetValue(slot, out var slotCandidates) || !slotCandidates.Contains(material))) continue;
                                    AddUsage(renderer, path, mesh, slot, material, property.Key, texture, sampling,
                                        true, groups, result, seenUses);
                                }
                            }
                        }
                    }
                    progress?.Scanning(null, "Checking animations");
                    state.ComplexTextureCrossProduct = HasBorrowedSamplerDependency(state, groups, path,
                        allowUnsupportedShaders, progress);
                }
            }

            if (config && config.optimizeTextures && config.mergeDuplicates)
            {
                progress?.Scanning(null, "Merging duplicate textures");
                MergeDuplicates(result, progress);
            }
            progress?.Scanning(null, "Checking animation safety");
            ApplyAnimationSafety(result, animation, allowUnsupportedShaders, progress);
            progress?.Scanning(null, "Checking texture uses");
            ValidateGroups(result, progress);
            var assumed = result.Groups.SelectMany(g => g.Uses).Where(u => u.Sampling.UnsafeOverride)
                .Select(u => u.Material.shader.name + " [" + u.Property + "]").Distinct().OrderBy(s => s, StringComparer.Ordinal).ToArray();
            if (assumed.Length > 0)
                result.Warnings.Add("Unsupported Shaders is on, so Arclight guessed how these shaders place their textures. Look at the avatar before uploading. Shaders and texture slots: " + string.Join(", ", assumed));
            result.Groups.Sort((a, b) => string.CompareOrdinal(AssetDatabase.GetAssetPath(a.Source), AssetDatabase.GetAssetPath(b.Source)));
            return result;
        }

        // Textures a component names itself, not through a renderer's materials: a particle system's Shape, a light's cookie, a projector's material.
        // Components the upload drops (build tools' lists) hold nothing.
        internal static HashSet<Texture> HeldByComponents(GameObject root)
        {
            var held = new HashSet<Texture>();
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component || component is Transform || component is Renderer || component is MeshFilter || AnimationSnapshot.IsStrippedBeforeUpload(component)) continue;
                using (var serialized = new SerializedObject(component))
                {
                    var iterator = serialized.GetIterator();
                    while (iterator.Next(true))
                    {
                        if (iterator.propertyType != SerializedPropertyType.ObjectReference) continue;
                        if (iterator.objectReferenceValue is Texture texture && texture) held.Add(texture);
                        else if (iterator.objectReferenceValue is Material material && material)
                            held.UnionWith(material.GetTexturePropertyNames().Select(material.GetTexture).Where(t => t));
                    }
                }
            }
            return held;
        }

        // A byte-identical file with identical import settings imports to an identical texture, so all uses can share one and the copies are not
        // uploaded. The merged uses go to one that ships anyway (ScanResult.Kept), else the first by asset path, so coverage covers them together.
        // Only main-asset Texture2Ds with a TextureImporter (not textures embedded in models). Textures of excluded renderers are left out: their
        // materials keep their own copy.
        private sealed class DuplicateCandidate
        {
            public TextureGroup Group;
            public string Path, Settings;
            public int Width, Height;
            public bool NormalMap;
        }

        // A stat failure (file moved since the exists check, or a path past MAX_PATH) keeps the candidate separate, like an unreadable file in
        // MergeDuplicates; next build retries.
        private static long TryFileLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is PathTooLongException) { return -1; }
        }

        // Byte-identical files take the cheap path. Differently encoded PNGs pass a header/importer bucket, then a memoized pixel signature; only
        // signature matches are decoded again, holding one candidate and one representative pixel array.
        private static void MergeDuplicates(ScanResult result, OptimizationProgress progress)
        {
            var candidates = result.Groups
                .Select(group => (Group: group, Path: AssetDatabase.GetAssetPath(group.Source)))
                .Where(c => c.Group.Source is Texture2D && AssetDatabase.IsMainAsset(c.Group.Source) &&
                            AssetImporter.GetAtPath(c.Path) is TextureImporter && File.Exists(c.Path) &&
                            !c.Group.Uses.Any(u => Exclusions.Excluded(u.Renderer)))
                .Select(c => (Group: c.Group, Path: c.Path, Size: TryFileLength(c.Path)))
                .Where(c => c.Size >= 0)
                .OrderByDescending(c => result.Kept.Contains(c.Group.Source)).ThenBy(c => c.Path, StringComparer.Ordinal)
                .ToArray();

            foreach (var bucket in candidates
                .GroupBy(c => c.Size + "|" +
                    TextureSafety.DuplicateKey((TextureImporter)AssetImporter.GetAtPath(c.Path), EditorUserBuildSettings.activeBuildTarget))
                .Where(bucket => bucket.Count() > 1))
            {
                var byFileHash = new Dictionary<string, List<(TextureGroup Group, string Path)>>(StringComparer.Ordinal);
                var copiesByHash = new List<List<(TextureGroup Group, string Path)>>();
                foreach (var candidate in bucket)
                {
                    progress?.Scanning(candidate.Group.Source, "Comparing duplicate texture files");
                    string hash;
                    // Unreadable right now (e.g. locked by an import): stays separate; the next build tries again.
                    try { hash = FingerprintService.FileHash(candidate.Path); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { continue; }
                    progress?.CheckCancelled();
                    if (!byFileHash.TryGetValue(hash, out var copies))
                    {
                        copies = new List<(TextureGroup Group, string Path)>();
                        byFileHash.Add(hash, copies);
                        copiesByHash.Add(copies);
                    }
                    copies.Add((candidate.Group, candidate.Path));
                }
                foreach (var copies in copiesByHash)
                {
                    if (copies.Count < 2) continue;
                    var keep = copies[0].Group;
                    for (int i = 1; i < copies.Count; i++)
                        MergeDuplicate(result, keep, copies[i].Group);
                }
            }

            var possible = result.Groups
                .Select(group => (Group: group, Path: AssetDatabase.GetAssetPath(group.Source)))
                .Where(c => c.Group.Source is Texture2D && AssetDatabase.IsMainAsset(c.Group.Source) &&
                            c.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                            AssetImporter.GetAtPath(c.Path) is TextureImporter && File.Exists(c.Path) &&
                            !c.Group.Uses.Any(u => Exclusions.Excluded(u.Renderer)))
                .Select(c => (Group: c.Group, Path: c.Path, Size: TryFileLength(c.Path)))
                .Where(c => c.Size >= 0 && c.Size <= 128L * 1024 * 1024)
                .Select(c => new DuplicateCandidate
                {
                    Group = c.Group,
                    Path = c.Path,
                    Settings = TextureSafety.DuplicateKey((TextureImporter)AssetImporter.GetAtPath(c.Path), EditorUserBuildSettings.activeBuildTarget),
                    NormalMap = ((TextureImporter)AssetImporter.GetAtPath(c.Path)).textureType == TextureImporterType.NormalMap
                })
                .OrderBy(c => c.Path, StringComparer.Ordinal)
                .GroupBy(c => c.Group.Source.width + "|" + c.Group.Source.height + "|" + c.Settings)
                .Where(bucket => bucket.Count() > 1);

            foreach (var coarseBucket in possible)
            {
                var structural = new List<DuplicateCandidate>();
                foreach (var candidate in coarseBucket)
                {
                    try
                    {
                        progress?.Scanning(candidate.Group.Source, "Inspecting duplicate PNG");
                        var header = PngPixels.InspectHeader(candidate.Path);
                        candidate.Width = header.Width;
                        candidate.Height = header.Height;
                        if (candidate.NormalMap && (header.BitDepth != 8 ||
                            (header.ColorType != 2 && header.ColorType != 6))) continue;
                        // Pixels are compared after rounding 16-bit samples, which proves nothing for a format that keeps 16 bits.
                        if (header.BitDepth == 16) continue;
                        structural.Add(candidate);
                    }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                        error is InvalidOperationException || error is OverflowException || error is ArgumentException)
                    {
                        // Unsupported or malformed: stays separate; the normal safety checks handle it.
                    }
                }

                foreach (var bucket in structural
                    .GroupBy(c => c.Width + "|" + c.Height + "|" + c.Settings)
                    .Where(bucket => bucket.Count() > 1))
                    MergeDecodedDuplicates(result, bucket, progress);
            }
        }

        private static void MergeDecodedDuplicates(ScanResult result, IEnumerable<DuplicateCandidate> candidates, OptimizationProgress progress)
        {
            var bySignature = new Dictionary<string, List<DuplicateCandidate>>(StringComparer.Ordinal);
            foreach (var candidate in candidates.OrderByDescending(c => result.Kept.Contains(c.Group.Source)).ThenBy(c => c.Path, StringComparer.Ordinal))
            {
                progress?.Scanning(candidate.Group.Source, "Comparing duplicate PNG pixels");
                string signature = PixelSignature(candidate, progress);
                if (signature == null) continue;
                if (!bySignature.TryGetValue(signature, out var representatives))
                {
                    bySignature.Add(signature, new List<DuplicateCandidate> { candidate });
                    continue;
                }

                // Verify matching signatures pixel by pixel.
                if (!TryDecode(candidate, out var pixels, out var info)) continue;
                bool merged = false;
                foreach (var representative in representatives)
                {
                    progress?.CheckCancelled();
                    if (!TryDecode(representative, out var otherPixels, out var otherInfo)) continue;
                    progress?.CheckCancelled();
                    if (info.Alpha != otherInfo.Alpha || !SameColourMetadata(info, otherInfo) ||
                        !pixels.SequenceEqual(otherPixels)) continue;
                    MergeDuplicate(result, representative.Group, candidate.Group);
                    merged = true;
                    break;
                }
                if (!merged) representatives.Add(candidate);
            }
        }

        // Decoded size, alpha, colour metadata and pixel hash; null if the PNG cannot be decoded. Memoized per file content in SessionState (survives
        // Play Mode domain reloads). Failures are not memoized.
        private static string PixelSignature(DuplicateCandidate candidate, OptimizationProgress progress)
        {
            string key;
            try { key = "Arclight.Optimizer.PixelSignature." + FingerprintService.Version + "." + FingerprintService.FileHash(candidate.Path); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
            string signature = SessionState.GetString(key, "");
            if (signature.Length > 0) return signature;
            progress?.CheckCancelled();
            if (!TryDecode(candidate, out var pixels, out var info)) return null;
            progress?.CheckCancelled();
            signature = info.Width + "x" + info.Height + "|" + info.Alpha + "|" +
                FingerprintService.Hash(info.ColourMetadata.SelectMany(chunk => chunk).ToArray()) + "|" + HashPixels(pixels, progress);
            SessionState.SetString(key, signature);
            return signature;
        }

        // For passes outside the scan (expression menu icons): whether two PNG files decode to the same image by the duplicate texture rules: 8-bit,
        // same size, alpha kind, colour metadata and pixels (memoized signature first, then every pixel). The caller compares import settings.
        // Unreadable or undecodable: false (fail closed).
        internal static bool SameDecodedPng(string first, string second)
        {
            var candidates = new List<DuplicateCandidate>();
            foreach (string path in new[] { first, second })
            {
                if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
                long size = TryFileLength(path);
                if (size < 0 || size > 128L * 1024 * 1024) return false;
                try
                {
                    var header = PngPixels.InspectHeader(path);
                    if (header.BitDepth == 16) return false;
                    candidates.Add(new DuplicateCandidate { Path = path, Width = header.Width, Height = header.Height });
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidOperationException ||
                    error is OverflowException || error is ArgumentException) { return false; }
            }
            if (candidates[0].Width != candidates[1].Width || candidates[0].Height != candidates[1].Height) return false;
            string a = PixelSignature(candidates[0], null), b = PixelSignature(candidates[1], null);
            return a != null && a == b;
        }

        private static bool TryDecode(DuplicateCandidate candidate, out Color32[] pixels, out PngInfo info)
        {
            try
            {
                pixels = PngPixels.Decode(File.ReadAllBytes(LongPath.For(candidate.Path)), out info);
                if (info.Width == candidate.Width && info.Height == candidate.Height)
                    return true;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is InvalidOperationException || error is OverflowException || error is ArgumentException ||
                error is UnityException)
            {
            }
            pixels = null;
            info = null;
            return false;
        }

        private static bool SameColourMetadata(PngInfo a, PngInfo b)
        {
            if (a.ColourMetadata.Count != b.ColourMetadata.Count) return false;
            for (int i = 0; i < a.ColourMetadata.Count; i++)
                if (!a.ColourMetadata[i].SequenceEqual(b.ColourMetadata[i])) return false;
            return true;
        }

        private static string HashPixels(Color32[] pixels, OptimizationProgress progress)
        {
            using (var sha = SHA256.Create())
            {
                byte[] block = new byte[64 * 1024];
                for (int first = 0; first < pixels.Length;)
                {
                    progress?.CheckCancelled();
                    int count = Math.Min(pixels.Length - first, block.Length / 4);
                    for (int i = 0; i < count; i++)
                    {
                        var color = pixels[first + i];
                        int offset = i * 4;
                        block[offset] = color.r;
                        block[offset + 1] = color.g;
                        block[offset + 2] = color.b;
                        block[offset + 3] = color.a;
                    }
                    int bytes = count * 4;
                    sha.TransformBlock(block, 0, bytes, block, 0);
                    first += count;
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void MergeDuplicate(ScanResult result, TextureGroup keep, TextureGroup duplicate)
        {
            keep.Uses.AddRange(duplicate.Uses);
            if (keep.Warning == null) keep.Warning = duplicate.Warning;
            result.Groups.Remove(duplicate);
            foreach (var alias in result.Duplicates.Where(pair => pair.Value == duplicate.Source)
                .Select(pair => pair.Key).ToArray())
                result.Duplicates[alias] = keep.Source;
            result.Duplicates.Add(duplicate.Source, keep.Source);
            ChannelFormats.ListAlso(duplicate.Source, keep.Source);
        }
        private static void AddMaterialUses(Renderer renderer, string path, Mesh mesh, int slot,
            Material material, bool fromAnimation, AnimationRendererState state,
            bool allowUnsupportedShaders, Dictionary<Texture, TextureGroup> groups, ScanResult result,
            HashSet<string> seenUses, OptimizationProgress progress)
        {
            if (!material || !material.shader)
            {
                if (!fromAnimation) result.Warnings.Add($"{path} slot {slot}: missing material or shader.");
                return;
            }
            foreach (string property in material.GetTexturePropertyNames())
            {
                progress?.CheckCancelled();
                var texture = material.GetTexture(property);
                if (!texture) continue;
                var sampling = ShaderAdapterRegistry.Describe(material, property, allowUnsupportedShaders);
                AddUsage(renderer, path, mesh, slot, material, property, texture, sampling, fromAnimation,
                    groups, result, seenUses);
            }
        }

        // Property blocks are never serialized: Instantiate, prefab saves and asset bundles all drop them (checked in Unity 2022.3). An uploaded
        // avatar has none; one found during an upload build is editor state (e.g. a preview tool). Only Play Mode keeps and honours them. Tests set
        // the override.
        internal static bool? HonourPropertyBlocks;
        internal static bool HasPropertyBlock(Renderer renderer) =>
            (HonourPropertyBlocks ?? EditorApplication.isPlayingOrWillChangePlaymode) && renderer.HasPropertyBlock();

        // A property block only matters when it sets a texture slot, its "<texture>_ST" (also covers borrowed samplers and swapped textures) or a
        // material input the adapter recorded. Anything else (e.g. a tint colour) cannot change which texels are sampled, as animated float curves
        // already assume. Unknown inputs keep the blanket rule.
        internal static bool PropertyBlockMayOverrideSampling(Renderer renderer, int slot, Material material,
            string property, SamplingDescription sampling, out string overridden)
        {
            overridden = null;
            if (!HasPropertyBlock(renderer)) return false;
            if (sampling.MaterialInputs == null) { overridden = "an unmodeled input"; return true; }
            // One block for every material and one per slot; either may apply.
            var blocks = new System.Collections.Generic.List<MaterialPropertyBlock> { new MaterialPropertyBlock() };
            renderer.GetPropertyBlock(blocks[0]);
            if (slot >= 0 && slot < renderer.sharedMaterials.Length)
            {
                blocks.Add(new MaterialPropertyBlock());
                renderer.GetPropertyBlock(blocks[1], slot);
            }
            foreach (var block in blocks)
            {
                if (block.isEmpty) continue;
                if (block.HasProperty(property)) { overridden = property; return true; }
                foreach (string texture in material.GetTexturePropertyNames())
                {
                    if (block.HasProperty(texture)) { overridden = texture; return true; }
                    if (block.HasProperty(texture + "_ST")) { overridden = texture + "_ST"; return true; }
                }
                foreach (string input in sampling.MaterialInputs)
                    if (block.HasProperty(input)) { overridden = input; return true; }
            }
            return false;
        }

        private static void AddUsage(Renderer renderer, string path, Mesh mesh, int slot, Material material,
            string property, Texture texture, SamplingDescription sampling, bool fromAnimation,
            Dictionary<Texture, TextureGroup> groups,
            ScanResult result, HashSet<string> seenUses)
        {
            if (!texture || !material || sampling == null) return;
            string useKey = renderer.GetInstanceID() + "|" + slot + "|" + material.GetInstanceID() + "|" +
                property + "|" + texture.GetInstanceID();
            if (!seenUses.Add(useKey)) return;
            int submesh = mesh && mesh.subMeshCount > 0 ? Math.Min(Math.Max(slot, 0), mesh.subMeshCount - 1) : -1;
            string warning = !sampling.Supported ? sampling.Reason : null;
            if (!(texture is Texture2D)) warning = "Only ordinary Texture2D assets are supported.";
            if (PropertyBlockMayOverrideSampling(renderer, slot, material, property, sampling, out string blockInput))
                warning = "Material property block may override sampling: it sets " + blockInput + ".";
            if (renderer is MeshRenderer plain && plain.additionalVertexStreams) warning = "The renderer's additional vertex streams may replace the mesh's UVs.";
            if (Exclusions.Excluded(renderer)) warning = "Excluded from Arclight.";
            if (!mesh || submesh < 0) warning = "Missing mesh or submesh.";
            else if (mesh.GetTopology(submesh) != MeshTopology.Triangles) warning = "Non-triangle topology.";
            if (!groups.TryGetValue(texture, out var group))
            {
                group = new TextureGroup { Source = texture };
                groups.Add(texture, group);
                result.Groups.Add(group);
            }
            group.Uses.Add(new TextureUsageRecord
            {
                Renderer = renderer, RendererPath = path, Material = material, Slot = slot,
                Property = property, Texture = texture, Mesh = mesh, Submesh = submesh,
                Sampling = sampling, Warning = warning, FromAnimation = fromAnimation,
                MeshCache = result.Meshes
            });
            if (warning != null && !sampling.NotSampled) group.Warning = warning;
        }

        private static SamplingDescription DescribeAnimated(Material material, string property,
            Texture animatedValue, bool allowUnsupportedShaders)
        {
            if (!material.HasProperty(property) || !animatedValue) return ShaderAdapterRegistry.Describe(material, property, allowUnsupportedShaders);
            // Adapters often inspect the assigned texture (importer semantics, wrap mode, optional feature paths). Describe each curve value on a
            // short-lived copy so borrowed samplers and their UV models are unioned conservatively.
            var copy = new Material(material);
            try
            {
                copy.SetTexture(property, animatedValue);
                return ShaderAdapterRegistry.Describe(copy, property, allowUnsupportedShaders);
            }
            finally { UnityEngine.Object.DestroyImmediate(copy); }
        }

        private static bool HasBorrowedSamplerDependency(AnimationRendererState state,
            Dictionary<Texture, TextureGroup> groups, string path, bool allowUnsupportedShaders,
            OptimizationProgress progress)
        {
            // Only for texture-property curves: material swaps do not change the material's own texture dependency model and stay eligible.
            if (state == null || !state.HasTextureSwap || state.TextureValues.Count == 0) return false;

            var materials = groups.Values.SelectMany(g => g.Uses)
                .Where(u => u.RendererPath == path && u.Material)
                .Select(u => u.Material)
                .Distinct()
                .ToArray();
            if (materials.Length == 0) return false;

            foreach (var material in materials)
            {
                progress?.CheckCancelled();
                if (!material.shader) return true;
                var changed = state.TextureValues.Keys.Where(material.HasProperty)
                    .OrderBy(p => p, StringComparer.Ordinal).ToArray();
                if (changed.Length == 0) continue;
                // Uses record each animated property with only its own texture swapped, but curves in different clips and layers combine freely:
                // every property may hold its authored texture or any keyframed value (an empty key or missing reference is null). Check that no
                // combination changes any property's sampling from what the uses describe.
                var options = changed.Select(p => state.TextureValues[p].Select(t => t ? t : null)
                    .Concat(new[] { material.GetTexture(p) }).Distinct().ToArray()).ToArray();
                long combinations = options.Aggregate(1L, (n, o) => n * o.Length);
                if (combinations > MaxTextureSwapCombinations) return true;
                var properties = material.GetTexturePropertyNames();
                var authored = properties.Distinct().ToDictionary(p => p,
                    p => ShaderAdapterRegistry.Describe(material, p, allowUnsupportedShaders));
                var swappedAlone = new Dictionary<(string, Texture), SamplingDescription>();
                var assignment = new Texture[changed.Length];
                for (long n = 0; n < combinations; n++)
                {
                    progress?.CheckCancelled();
                    long rest = n;
                    for (int i = 0; i < changed.Length; i++)
                    {
                        assignment[i] = options[i][(int)(rest % options[i].Length)];
                        rest /= options[i].Length;
                    }
                    using (var combination = new TemporaryMaterialScope(material, changed, assignment))
                    {
                        foreach (string property in authored.Keys)
                        {
                            int slot = Array.IndexOf(changed, property);
                            SamplingDescription expected;
                            if (slot < 0) expected = authored[property];
                            else
                            {
                                var value = assignment[slot];
                                if (!value) continue; // An empty slot has no use to check.
                                if (!swappedAlone.TryGetValue((property, value), out expected))
                                    swappedAlone.Add((property, value),
                                        expected = DescribeAnimated(material, property, value, allowUnsupportedShaders));
                            }
                            var actual = ShaderAdapterRegistry.Describe(combination.Material, property, allowUnsupportedShaders);
                            if (!EquivalentSampling(expected, actual, combination.Material.GetTexture(property))) return true;
                        }
                    }
                }
            }
            return false;
        }

        private const int MaxTextureSwapCombinations = 256;

        private sealed class TemporaryMaterialScope : IDisposable
        {
            internal readonly Material Material;

            internal TemporaryMaterialScope(Material source, string[] properties, Texture[] values)
            {
                Material = new Material(source);
                for (int i = 0; i < properties.Length; i++) Material.SetTexture(properties[i], values[i]);
            }

            public void Dispose() => UnityEngine.Object.DestroyImmediate(Material);
        }

        // Coverage depends on a borrowed sampler only through its wrap modes, so with the sampled texture known, one with the same wrap modes samples
        // identically.
        internal static bool EquivalentSampling(SamplingDescription left, SamplingDescription right, Texture sampled = null)
        {
            if (left == null || right == null) return left == right;
            if (left.AdapterId != right.AdapterId || left.Supported != right.Supported ||
                left.UnsafeOverride != right.UnsafeOverride || left.OverrideExcluded != right.OverrideExcluded ||
                left.NotSampled != right.NotSampled || left.Semantics != right.Semantics) return false;
            var leftPaths = left.GetPaths().ToArray();
            var rightPaths = right.GetPaths().ToArray();
            if (leftPaths.Length != rightPaths.Length) return false;
            for (int i = 0; i < leftPaths.Length; i++)
            {
                var a = leftPaths[i];
                var b = rightPaths[i];
                if (a.UvChannel != b.UvChannel || a.Scale != b.Scale || a.Offset != b.Offset) return false;
                // Without the sampled texture compare sampler identity; with it only wrap modes matter.
                bool sameSampler = sampled
                    ? a.WrapU(sampled) == b.WrapU(sampled) && a.WrapV(sampled) == b.WrapV(sampled)
                    : a.FixedRepeat == b.FixedRepeat && a.SamplerTexture == b.SamplerTexture;
                if (!sameSampler) return false;
            }
            return true;
        }

        private static string MaterialIdentity(Material material) => material
            ? AssetDatabase.GetAssetPath(material) + "|" + material.name
            : "<null>";

        private static string TextureIdentity(Texture texture) => texture
            ? AssetDatabase.GetAssetPath(texture) + "|" + texture.name
            : "<null>";

        private static void ApplyAnimationSafety(ScanResult result, AnimationSnapshot animation,
            bool allowUnsupportedShaders, OptimizationProgress progress)
        {
            foreach (var pair in animation.Renderers)
            {
                progress?.CheckCancelled();
                var state = pair.Value;
                // Without a virtual controller context, known swaps still add coverage here; TemporaryMaterialSubstituter.IsUnsafeStandaloneSwap
                // blocks their substitution.
                string warning = null;
                if (animation.Uninspectable)
                    warning = "Animation references could not be inspected. Skipped; original texture retained.";
                else if (state.HasMeshBinding)
                    warning = "Mesh animation exists on this renderer. Skipped; original texture retained.";
                else if (state.UnsupportedObjectCurve)
                    warning = "Animated material or texture assignment exceeded the supported safety limits. Skipped; original texture retained.";
                else if (state.ComplexTextureCrossProduct)
                    warning = "Animated texture properties change a borrowed sampler or adapter dependency in some combination, or have more than " +
                        MaxTextureSwapCombinations + " combinations. Skipped; original texture retained.";

                if (warning == null)
                {
                    ApplyFloatAnimationSafety(result, pair.Key, state, allowUnsupportedShaders, progress);
                    continue;
                }
                foreach (var group in result.Groups)
                {
                    progress?.CheckCancelled();
                    var uses = group.Uses.Where(u => u.RendererPath == pair.Key).ToArray();
                    if (uses.Length == 0) continue;
                    // A use already rejected keeps its more specific reason (mirrors ApplyFloatAnimationSafety).
                    bool noted = false;
                    foreach (var use in uses) if (use.Warning == null) { use.Warning = warning; noted = true; }
                    if (noted && (group.Warning == null || warning.StartsWith("Animation", StringComparison.Ordinal) ||
                        warning.StartsWith("Material", StringComparison.Ordinal))) group.Warning = warning;
                }
            }

            if (animation.Uninspectable)
            {
                const string warning = "Animation references could not be inspected. Skipped; original texture retained.";
                foreach (var group in result.Groups)
                {
                    // As above: a rejection already on record keeps its reason.
                    foreach (var use in group.Uses) if (use.Warning == null) use.Warning = warning;
                    if (group.Warning == null) group.Warning = warning;
                }
            }
        }

        // A float curve only changes coverage through a material value the adapter read, so colour/strength animation is safe. Animation of a read
        // value is modeled when its range is bounded and it only moves UV transforms (see AnimatedSampling); otherwise, and with unknown material
        // inputs, the texture is retained.
        private static void ApplyFloatAnimationSafety(ScanResult result, string path, AnimationRendererState state,
            bool allowUnsupportedShaders, OptimizationProgress progress)
        {
            if (state.FloatProperties.Count == 0) return;
            foreach (var group in result.Groups)
            {
                progress?.CheckCancelled();
                foreach (var use in group.Uses)
                {
                    // An adapter's rejection keeps its reason (matcap, unmodeled field, ...); the animation note is less specific and would point at
                    // the wrong fix.
                    if (use.RendererPath != path || use.Warning != null) continue;
                    var inputs = use.Sampling.MaterialInputs;
                    var affecting = state.FloatProperties.Where(p => inputs == null || inputs.Contains(p))
                        .OrderBy(p => p, StringComparer.Ordinal).ToArray();
                    if (affecting.Length == 0) continue;
                    SamplingDescription expanded = null;
                    string reason = inputs == null ? "the shader adapter does not report its inputs"
                        : use.Sampling.NotSampled || !use.Sampling.Supported ? "the texture is not sampled through a modeled path"
                        // Swap combinations are checked at current values only: not combined with animated ranges.
                        : state.TextureValues.Keys.Any(p => p != use.Property && use.Material.HasProperty(p))
                            ? "texture swaps on other properties of this material are not modeled together with it"
                        : AnimatedSampling.TryExpand(use, state, affecting, allowUnsupportedShaders, out expanded);
                    if (reason == null)
                    {
                        use.Sampling = expanded;
                        continue;
                    }
                    use.Warning = "Material animation of " + string.Join(", ", affecting) +
                        " can change how this texture is sampled on this renderer (" + reason + "). Skipped; original texture retained.";
                    if (group.Warning == null) group.Warning = use.Warning;
                }
            }
        }

        private static void ValidateGroups(ScanResult result, OptimizationProgress progress)
        {
            var faults = new List<string>();
            foreach (var group in result.Groups)
            {
                progress?.Scanning(group.Source, "Checking texture uses");
                group.Status = "Unsupported";
                if (!group.ActiveUses.Any())
                {
                    group.Warning = "Assigned only to verified unused compatibility aliases.";
                    group.Status = "Not sampled";
                    continue;
                }
                if (group.Warning == null)
                {
                    try
                    {
                        foreach (var use in group.ActiveUses)
                        {
                            if (use.Sampling.Semantics != TextureSemantics.Color && use.Sampling.Semantics != TextureSemantics.Data && use.Sampling.Semantics != TextureSemantics.Normal)
                                throw new InvalidOperationException("Unknown data semantics are not yet certified.");
                            if (!use.Sampling.GetPaths().Any()) throw new InvalidOperationException("Adapter supplied no sampling paths.");
                            foreach (var samplingPath in use.Sampling.GetPaths())
                            {
                                progress?.CheckCancelled();
                                use.ReadMesh(samplingPath.UvChannel);
                                if (samplingPath.WrapU(group.Source) == TextureWrapMode.MirrorOnce ||
                                    samplingPath.WrapV(group.Source) == TextureWrapMode.MirrorOnce)
                                    throw new InvalidOperationException("Mirror Once sampler equivalence is not yet certified on PC/Android.");
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { group.Warning = Refused(group, e); }
                    if (group.Warning == null)
                    {
                        try { TextureSafety.ValidateUsage(group); group.Status = "Eligible"; }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception e) { group.Warning = Refused(group, e); group.Status = "Importer blocked"; }
                    }
                }
            }
            if (faults.Count > 0) result.Warnings.Add(ReportStops.Faults(faults));
            string Refused(TextureGroup group, Exception e)
            {
                if (ReportStops.Unexpected(e)) faults.Add(group.Source.name + ", " + ReportStops.Reason(e));
                return ReportStops.Reason(e);
            }
            foreach (var group in result.Groups)
            {
                if (group.Warning == null) continue;
                var details = group.ActiveUses.Where(u => u.Warning != null)
                    .GroupBy(u => new { u.Material, u.Warning })
                    .Select(uses =>
                    {
                        var material = uses.Key.Material;
                        var shader = material ? material.shader : null;
                        return uses.Key.Warning +
                            "\nMaterial: " + (material ? material.name : "(missing)") +
                            "\nShader: " + (shader ? shader.name : "(missing)") +
                            "\nShader asset: " + (shader ? AssetDatabase.GetAssetPath(shader) : "(missing)") +
                            "\nTexture properties: " + string.Join(", ", uses.Select(u => u.Property).Distinct().OrderBy(p => p, StringComparer.Ordinal));
                    }).ToArray();
                if (details.Length > 0)
                    group.Warning = OptimizationLog.SkippedPrefix + "\n" + string.Join("\n\n", details);
            }
        }
    }
}
