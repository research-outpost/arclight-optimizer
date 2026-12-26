using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The MeshRenderer counterpart of the skinned mesh merger. The first renderer in hierarchy order hosts; members' vertices move into its space,
    // their submeshes and slots are appended (identical materials then share a submesh), and their MeshRenderer and MeshFilter removed (their objects
    // stay). Only when provably the same:
    // - Neither the renderers nor anything up to the avatar root is toggled, or every toggle reaching them is provably identical (the skinned
    //   merger's ToggleSignature/EnabledSignature); no renderer is animated (material properties would reach the other part's materials) or
    //   referenced or required by another component.
    // - Host and member never move relative to each other and every scale between them is exactly 1 (what scales both, as the avatar's own size does,
    //   may be anything), so object-space distances stay the same; every material is an audited lilToon entry without object-space position effects,
    //   opaque (queue up to 2500), and reads no vertex or primitive IDs.
    // - Same renderer settings and same Animators that stop while nothing below them is visible; probes not sampled, or at the same anchor (never the
    //   bounds centre, which merging moves). Same vertex layout with 32-bit positions, normals and tangents; no blend shapes or bone weights; one
    //   slot per submesh, triangles only.
    internal sealed class StaticMeshMerger : Pass
    {
        internal override void Run(Edit edit)
        {
            var plan = Plan(edit.Avatar);
            foreach (var (host, members) in plan) Merge(edit, host, members);
            if (plan.Count > 0) edit.Say("Merged " + OptimizationLog.Plural(plan.Sum(p => p.Members.Count), "plain mesh renderer") + " into " + plan.Count + " that never move apart from them.");
        }

        // The renderers Run would merge (hosts and members); SkinnedMeshMerger leaves them to this pass.
        internal static HashSet<MeshRenderer> WouldMerge(AvatarAnalysis analysis) => !analysis.Complete ? new HashSet<MeshRenderer>()
            : new HashSet<MeshRenderer>(Plan(analysis).SelectMany(p => p.Members.Append(p.Host)));

        // Members have the host's key and never move relative to it.
        private static List<(MeshRenderer Host, List<MeshRenderer> Members)> Plan(AvatarAnalysis analysis)
        {
            var plan = new List<(MeshRenderer, List<MeshRenderer>)>();
            var swaps = analysis.SwappedMeshes;
            var leftAlone = RivalState.LeftAlone(analysis.Root); // Merged only with each other.
            if (leftAlone == null) return plan;
            var candidates = analysis.Root.GetComponentsInChildren<MeshRenderer>(true).Where(r => !Exclusions.Excluded(r) && Eligible(r, analysis, swaps)).ToList();
            foreach (var group in candidates.GroupBy(r => Key(r, analysis) + "#" + leftAlone.Contains(r.transform)))
            {
                var remaining = group.ToList();
                while (remaining.Count > 1)
                {
                    var host = remaining[0];
                    var members = remaining.Skip(1).Where(m => !analysis.MovesRelative(host.transform, m.transform) && SameScale(host.transform, m.transform)).ToList();
                    remaining = remaining.Skip(1).Except(members).ToList();
                    if (members.Count > 0) plan.Add((host, members));
                }
            }
            return plan;
        }

        private static bool SameScale(Transform a, Transform b)
        {
            bool Unit(Transform t) => t.localScale.x == 1 && t.localScale.y == 1 && t.localScale.z == 1;
            for (; !b.IsChildOf(a); a = a.parent) if (!Unit(a)) return false;
            for (; b != a; b = b.parent) if (!Unit(b)) return false;
            return true;
        }

        private static bool Eligible(MeshRenderer renderer, AvatarAnalysis analysis, HashSet<Mesh> swaps)
        {
            var filter = renderer.GetComponent<MeshFilter>();
            var mesh = filter ? filter.sharedMesh : null;
            if (!mesh || !mesh.isReadable || swaps.Contains(mesh) || renderer.additionalVertexStreams || TextureUsageScanner.HasPropertyBlock(renderer) || mesh.blendShapeCount > 0 || mesh.GetBonesPerVertex().Length > 0) return false;
            // One that starts hidden stays mergeable: Toggles() holds starting states and every curve that changes them.
            if (!renderer.enabled && !analysis.IsAnimated(renderer, p => p == "m_Enabled") || SkinnedMeshMerger.NeverActive(renderer, analysis)) return false;
            if (analysis.IsAnimated(renderer, p => p != "m_Enabled") || analysis.IsAnimated(filter) || analysis.ReferencesTo(renderer).Count > 0 || analysis.ReferencesTo(filter).Count > 0 ||
                UnusedObjectRemover.NeededBy(renderer) || UnusedObjectRemover.NeededBy(filter)) return false;
            var materials = renderer.sharedMaterials;
            if (materials.Length != mesh.subMeshCount || Enumerable.Range(0, mesh.subMeshCount).Any(s => mesh.GetTopology(s) != MeshTopology.Triangles)) return false;
            if (materials.Any(m => !SkinnedMeshMerger.OrderIndependent(m) || !RigidAccessoryConverter.ObjectSpaceSafe(m)) || SkinnedMeshMerger.ReadsVertexId(renderer, analysis)) return false;
            foreach (var attribute in new[] { VertexAttribute.Position, VertexAttribute.Normal, VertexAttribute.Tangent })
                if (mesh.HasVertexAttribute(attribute) && mesh.GetVertexAttributeFormat(attribute) != VertexAttributeFormat.Float32) return false;
            bool probes = RendererSettings.SamplesProbes(renderer);
            return !probes || renderer.probeAnchor;
        }

        // Every toggle reaching them must be provably identical (the skinned merger's signatures): after merging, the host's renderer carries the
        // parts together.
        private static string Toggles(MeshRenderer r, AvatarAnalysis analysis)
        {
            var toggles = new List<string>();
            for (var t = r.transform; t != analysis.Root.transform; t = t.parent)
                if (analysis.IsAnimated(t.gameObject, p => p == "m_IsActive")) toggles.Add(SkinnedMeshMerger.ToggleSignature(t.gameObject, analysis));
            if (analysis.IsAnimated(r, p => p == "m_Enabled")) toggles.Add("renderer " + SkinnedMeshMerger.EnabledSignature(r, analysis));
            toggles.Sort(StringComparer.Ordinal);
            return string.Join(";", toggles);
        }

        private static string Key(MeshRenderer r, AvatarAnalysis analysis)
        {
            var mesh = r.GetComponent<MeshFilter>().sharedMesh;
            string layout = string.Join(",", mesh.GetVertexAttributes().Select(d => d.attribute + ":" + d.format + ":" + d.dimension + ":" + d.stream));
            return string.Join("#", RendererSettings.Compared(r).Select(p => p.Value).Concat(new[] { layout, Toggles(r, analysis), r.motionVectorGenerationMode.ToString(),
                r.staticShadowCaster.ToString(), SkinnedMeshMerger.CulledAnimators(r, analysis.Root.transform), analysis.LeftOutOfImpostor(r.transform) }));
        }

        private static void Merge(Edit edit, MeshRenderer host, List<MeshRenderer> members)
        {
            var parts = new[] { host }.Concat(members).ToList();
            var meshes = parts.Select(p => p.GetComponent<MeshFilter>().sharedMesh).ToList();
            int total = meshes.Sum(m => m.vertexCount);
            var hostMesh = meshes[0];
            var copy = new Mesh { name = hostMesh.name, indexFormat = total > 65535 ? IndexFormat.UInt32 : hostMesh.indexFormat };
            var attributes = hostMesh.GetVertexAttributes();
            copy.SetVertexBufferParams(total, attributes);
            // Raw vertex data first (each attribute in its own format), then positions, normals and tangents moved.
            foreach (int stream in attributes.Select(d => d.stream).Distinct())
            {
                var bytes = new List<byte>();
                foreach (var mesh in meshes)
                    using (var array = UnityEditor.MeshUtility.AcquireReadOnlyMeshData(mesh))
                        bytes.AddRange(array[0].GetVertexData<byte>(stream).ToArray());
                copy.SetVertexBufferData(bytes.ToArray(), 0, 0, bytes.Count, stream, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
            }
            var positions = new List<Vector3>(); var normals = new List<Vector3>(); var tangents = new List<Vector4>();
            for (int i = 0; i < parts.Count; i++)
            {
                var m = host.transform.worldToLocalMatrix * parts[i].transform.localToWorldMatrix;
                var mesh = meshes[i];
                positions.AddRange(i == 0 ? mesh.vertices : mesh.vertices.Select(v => m.MultiplyPoint3x4(v)));
                if (mesh.HasVertexAttribute(VertexAttribute.Normal)) normals.AddRange(i == 0 ? mesh.normals : mesh.normals.Select(n => m.MultiplyVector(n)));
                if (mesh.HasVertexAttribute(VertexAttribute.Tangent))
                    tangents.AddRange(i == 0 ? mesh.tangents : mesh.tangents.Select(t => { var d = m.MultiplyVector(t); return new Vector4(d.x, d.y, d.z, t.w); }));
            }
            copy.SetVertices(positions);
            if (normals.Count == total) copy.SetNormals(normals);
            if (tangents.Count == total) copy.SetTangents(tangents);

            copy.subMeshCount = meshes.Sum(m => m.subMeshCount);
            int submesh = 0, offset = 0;
            foreach (var mesh in meshes)
            {
                for (int s = 0; s < mesh.subMeshCount; s++)
                    copy.SetIndices(mesh.GetIndices(s, true).Select(i => i + offset).ToArray(), MeshTopology.Triangles, submesh++, false, 0);
                offset += mesh.vertexCount;
            }
            copy.RecalculateBounds();
            MeshCopy.KeepUvDensity(copy, meshes);
            edit.Draw(host, copy, slots: parts.SelectMany(p => p.sharedMaterials).ToArray());
            foreach (var member in members)
            {
                edit.Replaced(member, host);
                edit.Remove(member);
                edit.Remove(member.GetComponent<MeshFilter>());
            }
        }
    }
}
