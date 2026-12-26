using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Fewer submeshes and material slots, so fewer draw calls, with the same pixels:
    // - Empty submeshes (no indices) and their slots go. Not the first slot while an animation changes a material property: Unity takes the
    //   property's rest value from that slot's material (SkinnedMeshMerger.MustHost).
    // - Submeshes beyond the slot count have no material and are never drawn; they go.
    // - A submesh whose material equals an earlier slot's in everything Unity serializes (the same, or a copy) joins it when every slot drawn between
    //   them is order-independent too (opaque state, see SkinnedMeshMerger.OrderIndependent) and none is swapped: among such materials drawing its
    //   triangles earlier changes nothing. Not when the shader reads the triangle's number, which starts again in every submesh.
    // Slots an animation swaps are never merged; animations of the remaining slots are renumbered. Only meshes one renderer uses, nothing else
    // references or swaps, with no more slots than submeshes and triangle topology. Nothing changes when the avatar's animation cannot be read.
    internal sealed class SubmeshCleaner : Pass
    {
        internal sealed class Result { public int Removed, Merged; }

        internal Action<Edit, Result> Tell = (edit, done) => edit.Say("Removed " + OptimizationLog.Plural(done.Removed, "empty or undrawn submesh", "empty or undrawn submeshes") + " and merged " +
            OptimizationLog.Plural(done.Merged, "submesh", "submeshes") + " into others drawn with an identical opaque material (fewer draw calls).");
        internal bool KeepAnimatedSlots; // Leaves a renderer alone when an animation swaps one of its materials.

        internal override void Run(Edit edit)
        {
            var avatar = edit.Avatar;
            var done = new Result();
            foreach (var users in edit.Meshes(Tie.VertexStreams).Where(u => u.Count() == 1))
            {
                var mesh = users.Key;
                var renderer = users.First();
                var materials = renderer.sharedMaterials;
                // Submeshes beyond the slot count are never drawn; they go. More slots than submeshes draws the last submesh again, so those
                // renderers are left alone.
                if (materials.Length > mesh.subMeshCount || materials.Length == 0 || mesh.subMeshCount < 2) continue;
                if (Enumerable.Range(0, mesh.subMeshCount).Any(s => mesh.GetTopology(s) != MeshTopology.Triangles)) continue;
                var curves = avatar.BindingsOn(renderer).ToList();
                var swaps = curves.Where(b => SlotCurve.Is(b.Property)).Select(b => (Curve: b, Slot: SlotCurve.Slot(b.Property) ?? -1)).ToList();
                if (swaps.Any(s => s.Slot < 0)) continue;
                if (swaps.Count > 0 && (KeepAnimatedSlots || curves.Any(b => b.Fixed || b.Owner != avatar.Root.transform) ||
                    AvatarAnalysis.ResolveSingle(avatar.Root.transform, AnimationUtility.CalculateTransformPath(renderer.transform, avatar.Root.transform)) == null)) continue;

                var target = Plan(mesh, materials, new HashSet<int>(swaps.Select(s => s.Slot)), avatar.AnimatedMaterialProperties(renderer).Any(), out var kept, out int removed, out int merged);
                removed += mesh.subMeshCount - materials.Length;
                if (removed + merged == 0) continue;
                var indices = kept.Select(_ => new List<int>()).ToList();
                for (int s = 0; s < materials.Length; s++)
                    if (target[s] >= 0) indices[target[s]].AddRange(mesh.GetIndices(s, true));
                // A 16-bit mesh can reach vertices past 65535 through a submesh base vertex; rebuilt with base vertex 0 those indices would not fit,
                // so it keeps its submeshes.
                if (mesh.indexFormat == UnityEngine.Rendering.IndexFormat.UInt16 && indices.Any(list => list.Any(i => i >= ushort.MaxValue))) continue;
                var copy = MeshCopy.Edited(mesh, edited =>
                {
                    edited.subMeshCount = kept.Count;
                    for (int s = 0; s < kept.Count; s++) edited.SetIndices(indices[s].ToArray(), MeshTopology.Triangles, s, false, 0);
                });
                edit.Draw(renderer, copy, slots: kept.Select(s => materials[s]).ToArray());
                foreach (var (curve, slot) in swaps)
                    if (slot < target.Length && target[slot] != slot) edit.MoveCurve(curve, SlotCurve.At(curve.Curve, target[slot]));
                done.Removed += removed;
                done.Merged += merged;
            }
            if (done.Removed + done.Merged > 0) Tell(edit, done);
        }

        // New slot of each old one, -1 when it goes. swapped: slots an animation changes. keptSlots: old number of each new slot.
        private static int[] Plan(Mesh mesh, Material[] materials, HashSet<int> swapped, bool firstRests, out List<int> keptSlots, out int removed, out int merged)
        {
            var signatures = materials.Select(m => m ? DuplicateMaterialMerger.Signature(m) : null).ToArray();
            var target = new int[materials.Length];
            keptSlots = new List<int>();
            // Drawing opaque triangles earlier only changes the picture where two surfaces overlap at exactly equal depth, so in one plane (triangles
            // sharing an edge never cover the same pixel). Each kept slot holds its triangles' planes, quantized, both ways round; queries probe
            // neighbouring keys so rounding never splits a plane.
            // ponytail: bind-pose planes only; a blend shape or skinning bringing two surfaces into one plane is not modeled (takes exact
            // coincidence).
            var keptPlanes = new List<HashSet<(int, int, int, int)>>();
            Vector3[] vertices = null;
            List<(int, int, int, int)> Planes(int slot, bool bothWays)
            {
                if (vertices == null) vertices = mesh.vertices;
                var planes = new List<(int, int, int, int)>();
                var used = mesh.GetIndices(slot, true);
                (int, int, int, int) Key(Vector3 n, float d) => (Mathf.FloorToInt(n.x * 1000), Mathf.FloorToInt(n.y * 1000), Mathf.FloorToInt(n.z * 1000), Mathf.FloorToInt(d * 10000));
                for (int i = 0; i + 2 < used.Length; i += 3)
                {
                    var a = vertices[used[i]];
                    var normal = Vector3.Cross(vertices[used[i + 1]] - a, vertices[used[i + 2]] - a);
                    float length = normal.magnitude;
                    if (length == 0 || float.IsNaN(length) || float.IsInfinity(length)) continue; // No area, nothing drawn.
                    normal /= length;
                    planes.Add(Key(normal, Vector3.Dot(normal, a)));
                    if (bothWays) planes.Add(Key(-normal, -Vector3.Dot(normal, a)));
                }
                return planes;
            }
            bool SharesPlane(HashSet<(int, int, int, int)> kept, List<(int, int, int, int)> mine)
            {
                foreach (var (x, y, z, w) in mine)
                    for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++) for (int dw = -1; dw <= 1; dw++)
                        if (kept.Contains((x + dx, y + dy, z + dz, w + dw))) return true;
                return false;
            }
            removed = merged = 0;
            for (int s = 0; s < materials.Length; s++)
            {
                if (mesh.GetIndexCount(s) == 0 && !swapped.Contains(s) && !(s == 0 && firstRests)) { target[s] = -1; removed++; continue; }
                int into = -1;
                // Nearest earlier identical slot, provided every slot drawn between is order-independent and never swapped too: drawing these
                // triangles earlier then changes nothing.
                if (!swapped.Contains(s) && SkinnedMeshMerger.OrderIndependent(materials[s]) && signatures[s] != null)
                {
                    List<(int, int, int, int)> mine = null;
                    for (int previous = keptSlots.Count - 1; previous >= 0; previous--)
                    {
                        int k = keptSlots[previous];
                        if (swapped.Contains(k) || !materials[k]) break;
                        if (signatures[k] != null && signatures[k].SequenceEqual(signatures[s])) { if (!ReadsTriangleNumber(materials[s])) into = previous; break; }
                        // Drawing before slot k changes nothing only if no triangle lies in a plane of k's.
                        if (!SkinnedMeshMerger.OrderIndependent(materials[k]) || SharesPlane(keptPlanes[previous], mine ?? (mine = Planes(s, false)))) break;
                    }
                }
                if (into >= 0)
                {
                    target[s] = into; merged++;
                    keptPlanes[into].UnionWith(Planes(s, true));
                    continue;
                }
                target[s] = keptSlots.Count;
                keptSlots.Add(s);
                keptPlanes.Add(new HashSet<(int, int, int, int)>(Planes(s, true)));
            }
            return target;
        }

        // Whether any pass can read SV_PrimitiveID (Poiyomi's particle and geometric dissolve entries seed their pattern with it). Poiyomi's
        // tessellated shaders count too although most only declare it: the name does not tell the two apart. Asked of the preprocessed source, which
        // holds every stage: no compile, and unlike SkinnedMeshMerger.ReadsVertexId it ignores the vertex number, which moving triangles does not
        // change and every Poiyomi shader declares.
        private static bool ReadsTriangleNumber(Material material)
        {
            if (VertexStreamStripper.IsAuditedLilToonShader(material.shader, out _)) return false;
            bool hadError = ShaderUtil.ShaderHasError(material.shader);
            try
            {
                var sub = ShaderUtil.GetShaderData(material.shader).ActiveSubshader;
                for (int p = 0; p < sub.PassCount; p++)
                {
                    var source = sub.GetPass(p).PreprocessVariant(ShaderType.Fragment, material.shaderKeywords, ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64, true);
                    if (!source.Success || source.PreprocessedCode.IndexOf("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
                return false;
            }
            catch (Exception) { return true; }
            // As in SkinnedMeshMerger.ReadsVertexId: clear an error this recorded.
            finally { if (!hadError && ShaderUtil.ShaderHasError(material.shader)) ShaderUtil.ClearShaderMessages(material.shader); }
        }
    }
}
