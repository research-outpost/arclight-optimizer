using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A skinned mesh whose every vertex follows one bone at full weight becomes a plain MeshRenderer on a new object under that bone, baked into the
    // bone's space; the original object stays (nothing is reparented). Not with an optimizer that merges skinned meshes later: it leaves plain ones
    // apart. Only when provably the same:
    // - One bone, weight exactly 1 everywhere; no blend shapes; no Cloth; nothing references, requires or animates the renderer; neither its object
    //   nor the bone can be toggled; neither the bind pose nor the root bone, whatever plays, mirrors.
    // - The new object, and the probe anchor below, is not inside a PhysBone chain: that simulates every transform below its root, and by default a
    //   bone with two children no longer swings.
    // - Object space: a skinned mesh is drawn in its root bone's frame with scale removed, a plain one in the bone's frame. Shaders see the same
    //   distances only when the bone's world scale is exactly 1 and cannot change (no scale animation or constraint above it). Shader effects that
    //   read the object's own frame must be off (ObjectSpaceSafe), so only audited lilToon standard entries qualify.
    // - Probes and sorting: probes are sampled at the anchor, or else the bounds centre. With bounds updated every frame that is the same mesh box
    //   either way; with fixed bounds an anchor object at the old centre (under the root bone) keeps the sample point, and transparent materials,
    //   which sort by that centre, keep the mesh skinned.
    internal sealed class RigidAccessoryConverter : Pass
    {
        internal override Needs Needs => Needs.Animation | Needs.FinalMeshes;

        internal override void Run(Edit edit)
        {
            int converted = 0;
            foreach (var renderer in edit.Avatar.Root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (Exclusions.Excluded(renderer) || !Eligible(renderer, edit.Avatar, out var bone) || Exclusions.Excluded(bone)) continue;
                Convert(edit, renderer, bone);
                converted++;
            }
            if (converted > 0) edit.Say("Converted " + OptimizationLog.Plural(converted, "single-bone skinned mesh", "single-bone skinned meshes") + " into plain meshes under their bone (no skinning).");
        }

        private static bool Eligible(SkinnedMeshRenderer renderer, AvatarAnalysis analysis, out Transform bone)
        {
            bone = null;
            var mesh = renderer.sharedMesh;
            if (!mesh || !mesh.isReadable || !renderer.enabled || mesh.blendShapeCount > 0 || analysis.SwappedMeshes.Contains(mesh) || renderer.GetComponent<Cloth>() || TextureUsageScanner.HasPropertyBlock(renderer)) return false;
            if (analysis.BindingsOn(renderer).Any() || analysis.ReferencesTo(renderer).Any() || UnusedObjectRemover.NeededBy(renderer)) return false;
            if (analysis.ReferencesTo(mesh).Any(c => c != renderer)) return false;
            var perVertex = mesh.GetBonesPerVertex();
            var weights = mesh.GetAllBoneWeights();
            if (mesh.vertexCount == 0 || perVertex.Length != mesh.vertexCount || perVertex.Any(c => c != 1) || weights.Any(w => w.weight != 1) || !StoredWeights.Plain(mesh) || !SkinningKeepsDirections(mesh)) return false;
            int index = weights[0].boneIndex;
            if (weights.Any(w => w.boneIndex != index) || index >= renderer.bones.Length || !renderer.bones[index]) return false;
            bone = renderer.bones[index];
            // New object under the bone, probe anchor under the root bone: both must be in the build copy.
            var root = analysis.Root.transform;
            if (!bone.IsChildOf(root) || renderer.rootBone && !renderer.rootBone.IsChildOf(root)) return false;
            if (analysis.PhysBones.InChain(bone) || analysis.LeftOutOfImpostor(renderer.transform) != analysis.LeftOutOfImpostor(bone, newChild: true)) return false;
            if (mesh.bindposes[index].determinant <= 0) return false;
            if (analysis.ActivenessAnimated(renderer.gameObject) || analysis.ActivenessAnimated(bone.gameObject)) return false;
            // A skinned mesh draws whatever its bones' activeness; a plain one under an inactive bone would not. A mesh hidden for good would show
            // under an active bone.
            if (!analysis.StartsActive(bone.gameObject) || !analysis.StartsActive(renderer.gameObject)) return false;
            if (!UnitScaleForever(bone, analysis)) return false;
            var rootBone = renderer.rootBone ? renderer.rootBone : renderer.transform;
            if (!BoundsUnifier.SameSide(rootBone, bone, analysis)) return false; // A mirrored root bone turns the mesh's faces round; the bone would not.
            bool fixedBounds = !renderer.updateWhenOffscreen;
            bool probes = RendererSettings.SamplesProbes(renderer);
            if (fixedBounds && !renderer.probeAnchor && probes && (!UnitScaleForever(rootBone, analysis) || analysis.PhysBones.InChain(rootBone))) return false;
            // With Update When Offscreen the centre is the box of the vertices in root-bone space, which no anchor or plain mesh reproduces once the
            // bone turns relative to the root bone: only unsampled or anchored probes.
            if (!fixedBounds && probes && !renderer.probeAnchor) return false;
            // Transparent materials sort by that centre too.
            var drawn = analysis.ShownMaterials(renderer).ToList(); // Swapped-in materials too.
            if (drawn.Any(m => !SkinnedMeshMerger.OrderIndependent(m))) return false;
            // lilToon pushes outline vertices out in object space. A plain mesh's object frame carries VRChat's avatar scaling, a skinned one's does
            // not, so outline widths would change: no outline entries.
            return drawn.All(m => m && ObjectSpaceSafe(m) &&
                VertexStreamStripper.IsAuditedLilToonShader(m.shader, out bool outline) && !outline);
        }

        internal static bool UnitScaleForever(Transform transform, AvatarAnalysis analysis)
        {
            // Exactly 1 at every level: a tolerance on the world scale would let a tiny scale through.
            for (var t = transform; t; t = t == analysis.Root.transform ? null : t.parent)
            {
                if (t.localScale.x != 1 || t.localScale.y != 1 || t.localScale.z != 1) return false;
                if (analysis.IsAnimated(t, p => p.StartsWith("m_LocalScale", StringComparison.Ordinal)) || analysis.ScaleChanges(t)) return false;
                if (t.GetComponents<Component>().Any(Constraints.Is)) return false;
            }
            return true;
        }

        // lilToon reads the object's own frame only for: positions in the position dissolves and AudioLink's position modes (lil_common_frag.hlsl,
        // 2.3.4; AudioLink also moves vertices along its axes, lil_vert_audiolink.hlsl); axes in the Flat and SDF shadow mask types
        // (lil_common_frag.hlsl 953-960 and 1053-1055 in 2.4.1, both inside if(_UseShadow)) and a Light Direction Override that follows the object
        // (its w, lil_common_functions.hlsl 799-803); origin in Distance Fade measured from the object (lil_common_frag.hlsl 2016 and 2030). Drawing
        // from another object's frame (a merge host, a bone, a new root bone) changes these even when every vertex lands in the same place.
        // animated: the values animation can write into a material property ("_AudioLinkUVMode", or "_DissolveParams.x" for a component); null when
        // no curve binds it. A switch is judged over the whole range from its stored value to those (states blend), so a clip that turns an effect on
        // counts as on. Omit it only for callers that already refuse animated renderers.
        internal static bool ObjectSpaceSafe(Material material, Func<string, (float Min, float Max)?> animated = null)
        {
            if (!VertexStreamStripper.IsAuditedLilToonShader(material.shader, out _)) return false;
            float Get(string p) => material.HasProperty(p) ? material.GetFloat(p) : 0;
            Vector4 Vec(string p) => material.HasProperty(p) ? material.GetVector(p) : Vector4.zero;
            (float Min, float Max) Range(string p, float stored)
            {
                var written = animated?.Invoke(p);
                return written == null ? (stored, stored) : (Mathf.Min(stored, written.Value.Min), Mathf.Max(stored, written.Value.Max));
            }
            bool Reaches(string p, float stored, float value) { var range = Range(p, stored); return range.Min <= value && value <= range.Max; }
            if (Reaches("_DissolveParams.x", Vec("_DissolveParams").x, 3)) return false;
            if (Reaches("_Main2ndDissolveParams.x", Vec("_Main2ndDissolveParams").x, 3) ||
                Reaches("_Main3rdDissolveParams.x", Vec("_Main3rdDissolveParams").x, 3)) return false;
            bool On(string p, float stored) { var range = Range(p, stored); return range.Min != 0 || range.Max != 0; }
            // Shadow mask type 1 (Flat) or 2 (SDF) with shadows on, or when animation can make them so.
            var maskType = Range("_ShadowMaskType", Get("_ShadowMaskType"));
            if (On("_UseShadow", Get("_UseShadow")) && maskType.Min <= 2 && maskType.Max >= 1) return false;
            if (On("_UseAudioLink", Get("_UseAudioLink")) &&
                (Reaches("_AudioLinkUVMode", Get("_AudioLinkUVMode"), 5) || On("_AudioLink2Vertex", Get("_AudioLink2Vertex")))) return false;
            if (On("_LightDirectionOverride.w", Vec("_LightDirectionOverride").w)) return false;
            return !On("_DistanceFadeMode", Get("_DistanceFadeMode")) || !On("_DistanceFade.z", Vec("_DistanceFade").z);
        }

        // Skinning hands a shader tangents only when stored as 32-bit floats, else zeros; a plain mesh shows them all. Normals are held to the same.
        internal static bool SkinningKeepsDirections(Mesh mesh) => new[] { VertexAttribute.Normal, VertexAttribute.Tangent }
            .All(a => !mesh.HasVertexAttribute(a) || mesh.GetVertexAttributeFormat(a) == VertexAttributeFormat.Float32);

        private static void Convert(Edit edit, SkinnedMeshRenderer renderer, Transform bone)
        {
            var mesh = renderer.sharedMesh;
            var bindpose = mesh.bindposes[mesh.GetAllBoneWeights()[0].boneIndex];
            var baked = Object.Instantiate(mesh);
            baked.name = mesh.name;
            baked.vertices = mesh.vertices.Select(v => bindpose.MultiplyPoint3x4(v)).ToArray();
            if (mesh.HasVertexAttribute(VertexAttribute.Normal))
                baked.normals = mesh.normals.Select(n => bindpose.MultiplyVector(n).normalized).ToArray(); // As skinning does.
            if (mesh.HasVertexAttribute(VertexAttribute.Tangent))
                baked.tangents = mesh.tangents.Select(t => { var d = bindpose.MultiplyVector(t).normalized; return new Vector4(d.x, d.y, d.z, t.w); }).ToArray();
            baked.boneWeights = null;
            baked.bindposes = new Matrix4x4[0];
            baked.RecalculateBounds();
            MeshUtility.SetMeshCompression(baked, ModelImporterMeshCompression.Off); // The numbers are new, so it would round them again.

            var made = new List<GameObject>();
            GameObject New(string name, Transform parent) { var o = new GameObject(name); made.Add(o); o.transform.SetParent(parent, false); return o; }
            edit.Replaced(mesh, baked);
            edit.Do(bone, () =>
            {
                var holder = New(renderer.name + " (Static)", bone);
                holder.layer = renderer.gameObject.layer;
                holder.tag = renderer.gameObject.tag;
                holder.AddComponent<MeshFilter>().sharedMesh = baked;
                var target = holder.AddComponent<MeshRenderer>();
                RendererSettings.Read(renderer)(target);
                if (!target.probeAnchor && !renderer.updateWhenOffscreen && RendererSettings.SamplesProbes(renderer))
                {
                    // Keep sampling at the fixed bounds' old centre, under the root bone.
                    var anchor = New(renderer.name + " (Probe Anchor)", renderer.rootBone ? renderer.rootBone : renderer.transform).transform;
                    anchor.localPosition = renderer.localBounds.center;
                    target.probeAnchor = anchor;
                }
                ReplacementRegistry.Register(renderer, target);
            }, () => made.ForEach(Object.DestroyImmediate));
            edit.Remove(renderer);
        }
    }
}
