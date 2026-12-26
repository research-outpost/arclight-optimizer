using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Runs on the build avatar among the avatar-wide passes and rewrites object references on components. What the animator names itself (animation
    // curves, Play Audio behaviours) is not rewritten and stays in the build, so nothing takes its place on a component: both would be uploaded.
    // - Duplicate meshes: identical vertex and index buffers, vertex layout, submeshes, bounds, bind poses, bone weights and blend shapes; the first
    //   found keeps every use. Read/Write off (the norm on VRChat avatars) cannot be compared that way: those merge by source file (see
    //   MeshFileSignature).
    // - Duplicate audio: byte-identical source files with identical import settings import to identical audio.
    // - Index compaction: a mesh whose 32-bit indices all fit in 16 bits gets a copy with a 16-bit index buffer, same submeshes, triangles compared
    //   with the original first.
    // Source assets are never edited; copies live in memory and NDMF saves them with the build.
    internal static class MeshAndAudioOptimizer
    {
        internal static Pass Step(Result totals) => new Direct(nameof(MeshAndAudioOptimizer), e =>
        {
            var monoVetoed = AudioSettingsAnimated(e.Avatar);
            bool mono = e.Settings.Audio && monoVetoed != null;
            Run(e.Avatar.Root, e.Settings.MergeDuplicates, e.Settings.Meshes, ReplacementRegistry.Register, e.Avatar.HeldByAnimator, mono, monoVetoed, e.Settings.CompressAudio, e.Settings.AudioQuality, totals);
            if (mono || e.Settings.CompressAudio) BuildWarnings.Try("schedule the cleanup of the cache", () => CacheCleanup.Schedule(AutomaticTextureOptimizer.CacheFolder));
            return totals.Meshes + totals.AudioClips + totals.Compacted + totals.MonoAudio + totals.CompressedAudio > 0;
        }, Needs.Nothing, s => true);

        // Mono +3 dB matches stereo only for the source settings it was measured with: animation of an AudioSource or VRC Spatial Audio Source
        // setting other than volume, pitch, mute, enabling the AudioSource or the clip itself turns the conversion off for every clip a source on
        // that object holds, not for other sources. NDMF marker clips stand for the platform's proxy motions, which hold no audio bindings. Null when
        // the animation cannot be read: nothing is converted.
        private static readonly HashSet<string> NeutralAudioProperties = new HashSet<string>(StringComparer.Ordinal)
            { "m_Volume", "m_Pitch", "m_Mute", "m_Enabled", "m_audioClip", "Gain" };

        private static HashSet<GameObject> AudioSettingsAnimated(AvatarAnalysis analysis)
        {
            bool Changes(EditorCurveBinding binding) => binding.type != null &&
                (typeof(AudioSource).IsAssignableFrom(binding.type) || AudioMonoConverter.IsVrcSpatialSource(binding.type)) &&
                (!NeutralAudioProperties.Contains(binding.propertyName ?? "") || binding.propertyName == "m_Enabled" && AudioMonoConverter.IsVrcSpatialSource(binding.type));
            if (!analysis.Complete) return null;
            // A binding whose path reaches no object drives nothing.
            return new HashSet<GameObject>(analysis.Bindings.Where(b => Changes(b.Curve) && b.Target is Component c && c).Select(b => ((Component)b.Target).gameObject));
        }

        internal sealed class Result
        {
            public int Meshes, AudioClips, Compacted, MonoAudio, CompressedAudio, Stripped, FrozenShapes, MergedSkinned, MergedInto;
            // Plain MeshRenderers merged into skinned meshes (SkinnedMeshMerger rigid members); not counted in MergedSkinned.
            public int MergedRigid;
            // Mesh: uncompressed vertex and index data. Audio: estimated bundle sizes.
            public long MeshBytes, AudioBytes;
            public int AudioUnmeasured;
            // Material contacts that followed a skinned merge.
            public int Contacts;
            // Other passes that save mesh data, told in the same line.
            internal void Add(BlendShapeFreezer.Result frozen) { FrozenShapes += frozen.Frozen + frozen.Removed; MeshBytes += frozen.Bytes; }
            internal void Add(SkinnedMeshMerger.Result merged)
            {
                MergedRigid += merged.Rigid;
                MergedSkinned += merged.Merged - merged.Rigid;
                MergedInto += merged.Into;
                Contacts += merged.Contacts;
            }
            internal void Add(VertexStreamStripper.Result stripped) { Stripped += stripped.Meshes; MeshBytes += stripped.Bytes; }
            internal string MergedRenderers => OptimizationLog.Plural(MergedSkinned, "skinned mesh", "skinned meshes") +
                (MergedRigid > 0 ? " and " + OptimizationLog.Plural(MergedRigid, "static mesh", "static meshes") : "");
            public bool Changed => Meshes + AudioClips + Compacted + MonoAudio + CompressedAudio + Stripped + FrozenShapes + MergedSkinned + MergedRigid > 0;
            public override string ToString() =>
                string.Join("; ", new[]
                {
                    Meshes > 0 ? "merged " + OptimizationLog.Plural(Meshes, "duplicate mesh", "duplicate meshes") : null,
                    AudioClips > 0 ? "merged " + OptimizationLog.Plural(AudioClips, "duplicate audio clip") : null,
                    Compacted > 0 ? "gave " + OptimizationLog.Plural(Compacted, "mesh", "meshes") + " a smaller index format (16-bit)" : null,
                    MonoAudio > 0 ? "made " + OptimizationLog.Plural(MonoAudio, "stereo clip") + " mono" : null,
                    CompressedAudio > 0 ? "compressed " + OptimizationLog.Plural(CompressedAudio, "audio clip") : null,
                    Stripped > 0 ? "removed unused vertex data from " + OptimizationLog.Plural(Stripped, "mesh", "meshes") : null,
                    FrozenShapes > 0 ? "baked or removed " + OptimizationLog.Plural(FrozenShapes, "blend shape") : null,
                    MergedSkinned + MergedRigid > 0 ? "merged " + MergedRenderers + " into " + MergedInto : null,
                }.Where(part => part != null));
        }

        // monoAudio: convert qualifying identical-channel stereo clips. Callers pass false when animation can change
        // an AudioSource's or VRC Spatial Audio Source's playback settings, since sources are judged on stored values.
        // held: what the animator names itself (AvatarAnalysis.HeldByAnimator).
        // compressAudio: opt-in Vorbis re-encode of uncompressed clips (AudioCompressor); audioQuality is 0..1.
        internal static Result Run(GameObject root, bool merge, bool compact, Action<UnityEngine.Object, UnityEngine.Object> register, HashSet<UnityEngine.Object> held,
            bool monoAudio = false, ICollection<GameObject> monoVetoed = null, bool compressAudio = false, float audioQuality = .7f, Result result = null)
        {
            result = result ?? new Result();
            // Components under an Arclight Exclude keep their own meshes and clips (identical copies stay identical); one they share with other
            // components is left alone for those too.
            var all = root.GetComponentsInChildren<Component>(true).Where(c => c && !(c is Transform)).ToArray();
            var components = all.Where(c => !Exclusions.Excluded(c)).ToArray();
            var excluded = new HashSet<UnityEngine.Object>(Named(all.Where(Exclusions.Excluded).ToArray()));
            // Of identical ones the first stays, so what the animator holds comes first.
            var references = Named(components).Where(r => !excluded.Contains(r)).OrderBy(r => held.Contains(r) ? 0 : 1).ToList();
            var replace = new Dictionary<UnityEngine.Object, UnityEngine.Object>();
            if (merge)
            {
                BuildTimings.Step("Duplicate meshes");
                // Signatures read vertex data: a non-readable mesh's reads come back empty, so different meshes would merge as identical.
                result.Meshes = MergeIdentical(references.OfType<Mesh>().Where(m => m.isReadable), MeshSignature, replace, held, MeshCopy.Shape);
                // Read/Write-off meshes: by source file identity, never by reading a vertex stream. Kept apart from the readable set: a readable and
                // a non-readable mesh never replace each other.
                var fileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                result.Meshes += MergeIdentical(references.OfType<Mesh>().Where(m => !m.isReadable), m => MeshFileSignature(m, fileHashes), replace, held, MeshFileShape);
                BuildTimings.Step("Duplicate audio");
                result.AudioClips = MergeIdentical(references.OfType<AudioClip>(), AudioSignature, replace, held, AudioShape);
                foreach (var dropped in replace.Keys)
                    if (dropped is Mesh mesh) result.MeshBytes += MeshCopy.Bytes(mesh);
                    else if (dropped is AudioClip clip)
                    {
                        if (TryMeasure(clip, out long bytes)) result.AudioBytes += bytes;
                        else result.AudioUnmeasured++;
                    }
            }
            BuildTimings.Step("Index compaction");
            if (compact)
                foreach (var mesh in references.OfType<Mesh>().Where(m => !replace.ContainsKey(m) && !held.Contains(m)).ToArray())
                {
                    var copy = Compact(mesh);
                    if (!copy) continue;
                    result.MeshBytes += 2 * MeshCopy.Indices(mesh);
                    // Duplicates already pointed at this mesh follow it to the compact copy.
                    foreach (var key in replace.Where(p => p.Value == mesh).Select(p => p.Key).ToArray()) replace[key] = copy;
                    replace.Add(mesh, copy);
                    result.Compacted++;
                }
            if (replace.Count > 0)
            {
                foreach (var pair in replace) register(pair.Key, pair.Value);
                Rewrite(components, replace);
            }
            if (monoAudio)
            {
                BuildTimings.Step("Mono audio");
                // Judged after merging, on the clips the components now hold.
                var mono = AudioMonoConverter.Convert(ClipReferences(components).Where(r => !excluded.Contains(r.Item2) && !held.Contains(r.Item2)).ToList(), monoVetoed);
                result.MonoAudio = Swap(mono);
            }
            if (compressAudio)
            {
                BuildTimings.Step("Audio compression");
                // Judged after mono, on the clips the components hold by then: a mono copy of an uncompressed clip is uncompressed too. Excluded
                // objects keep their clips.
                var clips = ClipReferences(components).Where(r => !excluded.Contains(r.Item2) && !held.Contains(r.Item2)).ToList();
                var compressed = AudioCompressor.Convert(clips, audioQuality);
                result.CompressedAudio = Swap(compressed);
            }
            return result;

            int Swap(Dictionary<AudioClip, AudioClip> copies)
            {
                foreach (var pair in copies)
                {
                    if (TryMeasure(pair.Key, out long before) && TryMeasure(pair.Value, out long after)) result.AudioBytes += before - after;
                    else result.AudioUnmeasured++;
                    register(pair.Key, pair.Value);
                }
                if (copies.Count > 0) Rewrite(components, copies.ToDictionary(p => (UnityEngine.Object)p.Key, p => (UnityEngine.Object)p.Value));
                return copies.Count;
            }
        }

        private static bool TryMeasure(AudioClip clip, out long bytes)
        {
            bytes = 0;
            string path = AssetDatabase.GetAssetPath(clip);
            return !string.IsNullOrEmpty(path) && BundleSizeEstimator.TryMeasure(path, out bytes);
        }

        private static List<(Component, AudioClip)> ClipReferences(Component[] components) =>
            components.SelectMany(c => References.In(c).Select(f => (c, f.objectReferenceValue as AudioClip))).Where(r => r.Item2).ToList();

        private static List<UnityEngine.Object> Named(Component[] components) => components.SelectMany(References.In).Select(f => f.objectReferenceValue).Distinct().ToList();

        private static void Rewrite(Component[] components, Dictionary<UnityEngine.Object, UnityEngine.Object> replace)
        {
            foreach (var field in components.SelectMany(References.In))
                if (replace.TryGetValue(field.objectReferenceValue, out var keeper)) field.objectReferenceValue = keeper;
        }

        // Points each object at the first identical one, except those that stay in the build anyway (held); returns how many. Null signatures never
        // merge. shape: a cheap key identical items always share; an item with a unique shape skips its full signature (for a mesh, every vertex and
        // blend shape delta).
        private static int MergeIdentical<T>(IEnumerable<T> items, Func<T, byte[]> signature,
            Dictionary<UnityEngine.Object, UnityEngine.Object> replace, HashSet<UnityEngine.Object> held, Func<T, string> shape = null) where T : UnityEngine.Object
        {
            if (shape != null)
            {
                var list = items.ToList();
                string Shape(T item) { try { return shape(item); } catch (Exception) { return null; } } // Unknown: compared in full.
                var shapes = list.Distinct().ToDictionary(item => item, Shape);
                var shared = new HashSet<string>(shapes.Values.Where(s => s != null).GroupBy(s => s, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key), StringComparer.Ordinal);
                items = list.Where(item => shapes[item] == null || shared.Contains(shapes[item]));
            }
            byte[] Signature(T item) { try { return signature(item); } catch (Exception) { return null; } }
            int merged = 0;
            foreach (var pair in Duplicates.Of(items, Signature).Where(p => !held.Contains(p.Key))) { replace.Add(pair.Key, pair.Value); merged++; }
            return merged;
        }

        internal static byte[] MeshSignature(Mesh mesh)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            using (var array = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = array[0];
                writer.Write((int)MeshUtility.GetMeshCompression(mesh)); writer.Write((int)data.indexFormat); writer.Write(data.vertexCount); writer.Write(data.vertexBufferCount);
                foreach (var attribute in mesh.GetVertexAttributes())
                {
                    writer.Write((int)attribute.attribute); writer.Write((int)attribute.format);
                    writer.Write(attribute.dimension); writer.Write(attribute.stream);
                }
                for (int s = 0; s < data.vertexBufferCount; s++) writer.Write(data.GetVertexData<byte>(s).ToArray());
                writer.Write(data.GetIndexData<byte>().ToArray());
                WriteShape(writer, mesh);
                writer.Write(mesh.GetBonesPerVertex().ToArray());
                foreach (var weight in mesh.GetAllBoneWeights()) { writer.Write(weight.boneIndex); writer.Write(weight.weight); }
                writer.Write(mesh.blendShapeCount);
                foreach (var (shape, frame, positions, normals, tangents) in MeshCopy.Frames(mesh))
                {
                    writer.Write(mesh.GetBlendShapeName(shape)); writer.Write(mesh.GetBlendShapeFrameWeight(shape, frame));
                    foreach (var set in new[] { positions, normals, tangents }) foreach (var v in set) { writer.Write(v.x); writer.Write(v.y); writer.Write(v.z); }
                }
                writer.Flush();
                return stream.ToArray();
            }
        }

        // For a mesh with Read/Write off: source file length, import settings and the mesh's identity inside the file. Null (compared in full, which
        // then returns no signature) for meshes that are not imported files.
        internal static string MeshFileShape(Mesh mesh)
        {
            string path = AssetDatabase.GetAssetPath(mesh);
            if (string.IsNullOrEmpty(path) || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long localId) || string.IsNullOrEmpty(guid)) return null;
            return new FileInfo(LongPath.For(path)).Length + "|" + localId + "|" + FingerprintService.Hash(System.Text.Encoding.UTF8.GetBytes(AudioSettingsLines(path)));
        }

        // Byte-identical model (or mesh asset) files with identical import settings import to identical meshes, and the same local file ID names the
        // same mesh in each: proof without reading a vertex (Read/Write-off getters come back empty). The counts, layout, bounds, bind poses and
        // blend shape names Unity keeps for every mesh are compared too. Null (never merged) for generated, scene and built-in meshes and anything
        // not a model or mesh asset file; fileHashes holds each file's hash for the run.
        internal static byte[] MeshFileSignature(Mesh mesh, Dictionary<string, string> fileHashes = null)
        {
            string path = AssetDatabase.GetAssetPath(mesh);
            if (mesh.isReadable || string.IsNullOrEmpty(path) || !File.Exists(LongPath.For(path)) || !File.Exists(LongPath.For(path + ".meta"))) return null;
            if (!(AssetImporter.GetAtPath(path) is ModelImporter) && !path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase)) return null;
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh, out string guid, out long localId) || string.IsNullOrEmpty(guid)) return null;
            string hash = null;
            if (fileHashes == null || !fileHashes.TryGetValue(path, out hash))
            {
                hash = FingerprintService.FileHash(path);
                if (fileHashes != null) fileHashes[path] = hash;
            }
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write("file-v1"); writer.Write(localId); writer.Write(hash); writer.Write(AudioSettingsLines(path));
                writer.Write(mesh.name); writer.Write(MeshCopy.Shape(mesh));
                WriteShape(writer, mesh);
                for (int shape = 0; shape < mesh.blendShapeCount; shape++) writer.Write(mesh.GetBlendShapeName(shape));
                writer.Flush();
                return stream.ToArray();
            }
        }

        // What Unity keeps for every mesh, readable or not.
        private static void WriteShape(BinaryWriter writer, Mesh mesh)
        {
            writer.Write(mesh.subMeshCount);
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                var d = mesh.GetSubMesh(i);
                writer.Write((int)d.topology); writer.Write(d.indexStart); writer.Write(d.indexCount); writer.Write(d.baseVertex);
                writer.Write(d.firstVertex); writer.Write(d.vertexCount); Write(writer, d.bounds);
            }
            Write(writer, mesh.bounds);
            var bindposes = mesh.bindposes;
            writer.Write(bindposes.Length);
            foreach (var pose in bindposes) for (int k = 0; k < 16; k++) writer.Write(pose[k]);
            // Texture streaming picks mips from the UV distribution metrics: meshes that differ only there stay apart.
            using (var serialized = new SerializedObject(mesh))
                for (int channel = 0; channel < 2; channel++) writer.Write(serialized.FindProperty("m_MeshMetrics[" + channel + "]")?.floatValue ?? -1);
        }

        private static void Write(BinaryWriter writer, Bounds bounds)
        {
            writer.Write(bounds.center.x); writer.Write(bounds.center.y); writer.Write(bounds.center.z);
            writer.Write(bounds.extents.x); writer.Write(bounds.extents.y); writer.Write(bounds.extents.z);
        }

        // Source file length and import settings: clips that could import identically always share this cheap shape; only shape collisions get the
        // full read in AudioSignature.
        internal static string AudioShape(AudioClip clip)
        {
            string path = AssetDatabase.GetAssetPath(clip);
            if (string.IsNullOrEmpty(path)) return null;
            return new FileInfo(path).Length + "|" + FingerprintService.Hash(System.Text.Encoding.UTF8.GetBytes(AudioSettingsLines(path)));
        }

        // The .meta without the lines that differ per clip (GUID, user data, asset-bundle assignment): the import settings.
        private static string AudioSettingsLines(string path) => string.Join("\n",
            File.ReadAllText(LongPath.For(path + ".meta")).Replace("\r\n", "\n").Split('\n')
                .Where(line => !line.StartsWith("guid:", StringComparison.Ordinal) && !line.StartsWith("  userData:", StringComparison.Ordinal) &&
                               !line.StartsWith("  assetBundleName:", StringComparison.Ordinal) && !line.StartsWith("  assetBundleVariant:", StringComparison.Ordinal)));

        // Null for clips that are not imported audio files (generated clips have nothing to compare).
        internal static byte[] AudioSignature(AudioClip clip)
        {
            string path = AssetDatabase.GetAssetPath(clip);
            if (string.IsNullOrEmpty(path) || !AssetDatabase.IsMainAsset(clip) || !(AssetImporter.GetAtPath(path) is AudioImporter) ||
                !File.Exists(LongPath.For(path)) || !File.Exists(LongPath.For(path + ".meta"))) return null;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(AudioSettingsLines(path));
                writer.Write(File.ReadAllBytes(LongPath.For(path)));
                writer.Flush();
                return stream.ToArray();
            }
        }

        // A copy with a 16-bit index buffer; null when the mesh already has one, an index does not fit, or the copy's triangles differ from the
        // original's.
        internal static Mesh Compact(Mesh mesh)
        {
            if (!mesh || !mesh.isReadable || mesh.indexFormat != IndexFormat.UInt32) return null;
            ushort[] indices;
            SubMeshDescriptor[] submeshes;
            using (var array = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = array[0];
                var source = data.GetIndexData<uint>();
                indices = new ushort[source.Length];
                for (int i = 0; i < source.Length; i++)
                {
                    if (source[i] >= ushort.MaxValue) return null; // 65535 is the strip-restart value some graphics APIs skip.
                    indices[i] = (ushort)source[i];
                }
                submeshes = Enumerable.Range(0, data.subMeshCount).Select(data.GetSubMesh).ToArray();
            }
            const MeshUpdateFlags keep = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontResetBoneBounds |
                MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontRecalculateBounds;
            var copy = MeshCopy.Edited(mesh, edited =>
            {
                edited.SetIndexBufferParams(indices.Length, IndexFormat.UInt16);
                edited.SetIndexBufferData(indices, 0, 0, indices.Length, keep);
                edited.subMeshCount = submeshes.Length;
                for (int i = 0; i < submeshes.Length; i++) edited.SetSubMesh(i, submeshes[i], keep);
            });
            bool same = copy.indexFormat == IndexFormat.UInt16 && copy.subMeshCount == mesh.subMeshCount && copy.bounds == mesh.bounds;
            for (int i = 0; same && i < submeshes.Length; i++)
            {
                var a = copy.GetSubMesh(i);
                same = a.topology == submeshes[i].topology && a.indexStart == submeshes[i].indexStart && a.indexCount == submeshes[i].indexCount &&
                    a.baseVertex == submeshes[i].baseVertex && a.bounds == submeshes[i].bounds &&
                    copy.GetIndices(i, true).SequenceEqual(mesh.GetIndices(i, true));
            }
            if (same) return copy;
            UnityEngine.Object.DestroyImmediate(copy);
            return null;
        }
    }
}
