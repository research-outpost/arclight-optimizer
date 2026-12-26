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
    // Merges skinned meshes that always render together, so the avatar skins and counts one mesh. Every frame stays identical, except: Unity picks a
    // renderer's realtime lights by its bounds, so in a world with more of them than the pixel light count the parts of a merged mesh share one
    // choice. Rules:
    // - Same toggles: the objects an animation can switch on each renderer's path to the root are the same, or animated identically (same starting
    //   state, clips and curves; see ToggleSignature); an animated enabled flag likewise, and the host keeps its curve; nothing else on the path is
    //   hidden. The merged renderer lives on the first renderer's object.
    // - Untouched renderers: only movable blend shape, material and enabled curves bind to it, nothing else references it, no component on its object
    //   requires it, no Cloth, no mesh swap, no material slot that draws a submesh again.
    // - Same frame: skinned vertices are rendered in the root bone's space and culled by a box that hangs on it. The host's root bone, or another
    //   only when the materials can read no object-space positions or axes (FrameSafe), both frames are mirrored or neither is, whatever plays, probe
    //   lighting uses no bounds centre in that frame, and the bounds can be given in the host's frame so that they hold it in every pose (Joins).
    // - Same renderer settings (shadows, probes, anchors, layers, motion vectors, quality, sorting). Light and reflection probes are sampled at the
    //   anchor, or at the bounds centre without one: without a shared anchor the centres must already coincide.
    // - Opaque only: every material in a queue up to 2500, where draw order between renderers does not change the image. Transparent materials sort
    //   by renderer, and merging would fix their order.
    // - Joinable vertex layouts: shared attributes have the same format and dimension. One some members lack is filled, but for a second or later UV
    //   with what Unity hands a shader for a missing channel (MissingIsOne; a tangent in a 32-bit float format only), when no material that can
    //   render those members reads it (VertexStreamStripper.Reads, which fails closed for unknown shaders). Blend shape names must not collide.
    // - One host: the first source keeps its vertex numbers, slot 0 and shape names, so at most one source may need any of them (MustHost); all else
    //   is checked against it.
    // - Same material contacts: the same set of VRChat receivers that drive material properties aims at both; their target lists are repointed at the
    //   host (see MaterialContacts).
    // Bones and bind poses are concatenated per source (a bone may repeat with a different bind pose), so every vertex is skinned by exactly the same
    // matrices; identical (bone, bind pose) pairs are shared.
    // Rigid members: a plain MeshRenderer joins as a skinned piece whose one bone and root bone is its own object (bind pose identity, every weight
    // 1), vertex bytes unchanged. Only when that is the same picture:
    // - its object's scale is 1 up to the root forever (RigidAccessoryConverter.UnitScaleForever);
    // - every material is order-independent and reads no object-space position or axis (ObjectSpaceSafe: audited lilToon only), because a skinned
    //   mesh is drawn in its root bone's frame;
    // - probes are off or sampled at an anchor;
    // - nothing animates or references the renderer, its filter or its mesh.
    // It takes the skinned-only settings of the candidate it matches; one that merges with nothing is put back as it was (serialized settings,
    // materials, enabled flag, probe usage, anchors). Left out: plain meshes the static merger, which runs later, would join with each other
    // (StaticMeshMerger.WouldMerge), and renderers with extra vertex streams.
    internal static class SkinnedMeshMerger
    {
        internal static Pass Step(BuildContext ctx, MeshAndAudioOptimizer.Result totals) => new Direct(nameof(SkinnedMeshMerger), e =>
        {
            var done = Run(e.Avatar, ReplacementRegistry.Register, AnimationRewriter.For(ctx));
            totals.Add(done);
            e.WhyNot("skinned mesh not merged", "skinned meshes not merged", done.WhyNot);
            AnalyzerBuildNotes.SkinnedWhyNot = done.WhyNot;
            foreach (string hint in done.Hints) e.Note("You could: " + hint);
            return done.Changed;
        }, Needs.Nothing);

        internal sealed class Result
        {
            public int Merged, Into, Contacts;
            public bool Changed; // Also when a plain mesh was only tried: its renderer is another component now.
            // Of Merged, plain MeshRenderers that joined as rigid members.
            public int Rigid;
            // Reason to the renderers it kept apart.
            public readonly Dictionary<string, List<string>> WhyNot = new Dictionary<string, List<string>>();
            public readonly List<string> Hints = new List<string>();
        }

        internal static Result Run(AvatarAnalysis analysis, Action<Object, Object> register, AnimationRewriter rewriter = null,
            Action<Object, Object> save = null, Func<Mesh, bool> savable = null)
        {
            var result = new Result();
            if (!analysis.Complete) return result;
            var root = analysis.Root;
            var leftAlone = RivalState.LeftAlone(root);
            if (leftAlone == null) return result;
            var contacts = MaterialContacts.Build(root);
            var meshSwaps = analysis.SwappedMeshes;
            var all = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).ToList();
            var candidates = all.Where(r => Eligible(r, analysis, meshSwaps, rewriter != null, contacts)).ToList();
            (string Name, string Value)[] Parts(Renderer r, SkinnedMeshRenderer skin) => KeyParts(r, skin, analysis, contacts, leftAlone);
            string Key(Renderer r, SkinnedMeshRenderer skin) => string.Join("#", Parts(r, skin).Select(p => p.Value));
            var rigid = AdmitRigid(analysis, candidates, meshSwaps, contacts, rewriter != null, Key, result);
            candidates.AddRange(rigid.Keys);
            var distances = new Lazy<Func<Transform, Transform, float?>>(() => BoundsUnifier.Distances(analysis));
            // What VRChat's performance rank measures: the box around the avatar's origin and every mesh, shown or not.
            var whole = new Bounds(root.transform.position, Vector3.zero);
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                if (r is SkinnedMeshRenderer s ? s.sharedMesh : r is MeshRenderer && r.TryGetComponent<MeshFilter>(out var f) && f.sharedMesh) whole.Encapsulate(r.bounds);
            // Excellent allows one skinned mesh: an avatar that comes with more has no such rank to lose.
            var limits = RankLimits.Skip(all.Count > 1 ? 1 : 0).ToList();
            var moves = new Dictionary<GameObject, Move>();
            var mergedAway = new HashSet<SkinnedMeshRenderer>();
            void Why(string reason, SkinnedMeshRenderer r, string what = null) => result.WhyNot.At(reason).Add(what == null ? r.name : r.name + ": " + what);
            foreach (var r in all.Except(candidates)) Why(WhyNot(r, analysis, meshSwaps, rewriter != null, contacts, out string what), r, what);
            var singles = candidates.GroupBy(r => Key(r, r)).Where(g => g.Count() == 1).SelectMany(g => g).ToList();
            // For a renderer no other shares a key with: the nearest candidate (fewest differing parts), and whether a single part
            // is all that keeps them apart.
            var parts = candidates.ToDictionary(r => r, r => Parts(r, r));
            var only = new HashSet<string>();
            foreach (var r in singles)
            {
                var differing = candidates.Where(o => o != r).Select(o => parts[r].Where((p, i) => p.Value != parts[o][i].Value).Select(p => p.Name).ToList())
                    .OrderBy(d => d.Count).FirstOrDefault();
                if (differing == null) Why("no other mesh can merge at all", r);
                else if (differing.Count == 1) { Why("only the " + differing[0] + " differs from its nearest partner", r); only.Add(differing[0]); }
                else Why("several settings differ from its nearest partner", r);
            }
            if (only.Contains("Update When Offscreen setting"))
                result.Hints.Add("Some meshes differ from a partner only by Update When Offscreen. Turn it off on them, or use Unified Bounds or VRCFury's Bounding Box Fix, so Arclight can merge them; that changes culling slightly, so it is your choice.");
            if (only.Contains("probe anchor"))
                result.Hints.Add("Some meshes differ from a partner only by their probe anchor. Give them the same Anchor Override, by hand or with Modular Avatar's Mesh Settings, so Arclight can merge them; that changes their lighting slightly, so it is your choice.");

            // No member goes before all groups are merged and the animation has moved; until then a failure takes everything back: a member that
            // stays beside its merge is drawn twice.
            var journal = new Journal();
            var made = new List<Mesh>();
            var apart = new Dictionary<SkinnedMeshRenderer, string>(); // Why a mesh and the one it was measured against stayed apart, in words true for both.
            bool done = false;
            void TakeBack()
            {
                foreach (var e in journal.TakeBack()) Debug.LogException(e);
                foreach (var mesh in made) Object.DestroyImmediate(mesh, true); // The late stage has saved them by now.
                made.Clear();
                mergedAway.Clear();
            }
            try
            {
            foreach (var group in candidates.GroupBy(r => Key(r, r)).Where(g => g.Count() > 1))
            {
                // Within a key, meshes also differ in what only a host may have (see MustHost), vertex layout, probe sampling and animated material
                // properties: each is measured against the host. Greedy and deterministic.
                var hosts = new HashSet<SkinnedMeshRenderer>(group.Where(r => MustHost(r, analysis)));
                // MMD worlds animate shapes on the root "Body" by name: it hosts its merge and keeps its names.
                bool Body(SkinnedMeshRenderer r) => r.name == "Body" && r.transform.parent == root.transform;
                bool Saves(SkinnedMeshRenderer r) => savable == null || savable(r.sharedMesh);
                var remaining = group.OrderBy(r => Body(r) ? 0 : hosts.Contains(r) ? 1 : Saves(r) ? 2 : 3)
                    .ThenBy(r => Depth(Frame(r))) // The box of a mesh on the head can hang on the Hips, not the other way round (Joins).
                    .ThenBy(r => AnimationUtility.CalculateTransformPath(r.transform, root.transform), StringComparer.Ordinal).ToList();
                while (remaining.Count > 1)
                {
                    var host = remaining[0];
                    remaining.RemoveAt(0);
                    // The late stage can only persist a merged mesh into the host's existing build-owned asset. An in-memory mesh
                    // would be lost in the upload.
                    if (!Saves(host)) { foreach (var r in remaining.Append(host)) apart[r] = "the merged mesh could not be saved"; continue; }
                    var members = new List<SkinnedMeshRenderer> { host };
                    var bounds = host.localBounds;
                    foreach (var r in remaining)
                    {
                        string why = "face tracking, an animation or a shader needs one of the two meshes to stay as it is";
                        if (!hosts.Contains(r) && Joins(members, r, analysis, distances, limits, ref bounds, ref whole, out why)) members.Add(r);
                        else
                        {
                            apart[r] = why;
                            if (!apart.ContainsKey(host)) apart[host] = why;
                        }
                    }
                    remaining.RemoveAll(members.Contains);
                    if (members.Count < 2) continue;
                    Merge(members, bounds, register, root, moves, Body(host), analysis, contacts, result, save, journal, made);
                    result.Changed = true; result.Merged += members.Count; result.Into++; mergedAway.UnionWith(members);
                }
            }
                if (moves.Count > 0) rewriter?.Open((clips, _) =>
                {
                    var paths = new PathCache();
                    try { AnimationRewriter.Move(clips, (owner, binding) => Retarget(owner, binding, root, moves, paths), journal); }
                    catch { TakeBack(); throw; } // While the clips are open.
                    done = true;
                });
                done = true;
            }
            catch when (!done) { TakeBack(); throw; }
            finally
            {
                foreach (var member in moves.Keys.Where(_ => done).Select(m => m.GetComponent<SkinnedMeshRenderer>())) Object.DestroyImmediate(member);
                foreach (var pair in rigid.Where(p => !mergedAway.Contains(p.Key))) Restore(pair.Key, pair.Value);
            }
            foreach (var r in candidates.Except(singles).Where(r => !mergedAway.Contains(r) && !rigid.ContainsKey(r)))
                Why(apart[r], r);
            result.Rigid = rigid.Keys.Count(mergedAway.Contains);
            return result;
        }

        // A rigid member before it became skinned, to put back when it merged with nothing. Json holds every setting but does not bring back
        // in-memory materials; Settings does.
        private sealed class RigidSource
        {
            public Mesh Mesh; public string Json; public Action<Renderer> Settings;
        }

        // Plain MeshRenderers that may join a skinned group (class comment), converted in place, each matching some skinned
        // candidate's merge key; any other is left as it was.
        private static Dictionary<SkinnedMeshRenderer, RigidSource> AdmitRigid(AvatarAnalysis analysis, List<SkinnedMeshRenderer> candidates,
            HashSet<Mesh> meshSwaps, MaterialContacts contacts, bool canMoveAnimation, Func<Renderer, SkinnedMeshRenderer, string> key, Result result)
        {
            var admitted = new Dictionary<SkinnedMeshRenderer, RigidSource>();
            if (candidates.Count == 0) return admitted;
            var root = analysis.Root;
            var keys = candidates.ToDictionary(c => c, c => key(c, c));
            // Plain meshes the static merger (which runs later) would join with each other stay for it: no skinning cost. Ones that start hidden cost
            // none until shown: they try the skinned meshes first, the static merger gets the rest.
            var staticMerges = StaticMeshMerger.WouldMerge(analysis);
            foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (staticMerges.Contains(renderer) && analysis.StartsActive(renderer.gameObject) || renderer.additionalVertexStreams || renderer.enlightenVertexStream) continue;
                var filter = renderer.GetComponent<MeshFilter>();
                var mesh = filter ? filter.sharedMesh : null;
                if (!mesh || !mesh.isReadable || !renderer.enabled || Exclusions.Excluded(renderer) || TextureUsageScanner.HasPropertyBlock(renderer) ||
                    UnusedObjectRemover.NeededBy(renderer) || UnusedObjectRemover.NeededBy(filter)) continue;
                if (mesh.blendShapeCount > 0 || mesh.bindposes.Length > 0 || mesh.HasVertexAttribute(VertexAttribute.BlendWeight) || meshSwaps.Contains(mesh) || !RigidAccessoryConverter.SkinningKeepsDirections(mesh)) continue;
                if (analysis.BindingsOn(renderer).Any() || analysis.BindingsOn(filter).Any() || analysis.ReferencesTo(renderer).Any() ||
                    analysis.ReferencesTo(mesh).Any(c => c != filter)) continue;
                if ((RendererSettings.SamplesProbes(renderer)) && !renderer.probeAnchor) continue;
                if (!RigidAccessoryConverter.UnitScaleForever(renderer.transform, analysis)) continue;
                // lilToon's outline width follows the object's scale, which is VRChat's avatar scale on a plain mesh only (RigidAccessoryConverter).
                if (renderer.sharedMaterials.Any(m => !OrderIndependent(m) || !RigidAccessoryConverter.ObjectSpaceSafe(m) ||
                    VertexStreamStripper.IsAuditedLilToonShader(m.shader, out bool outline) && outline)) continue;
                // The skinned candidate it matches once it takes that candidate's skinned-only settings.
                var like = candidates.FirstOrDefault(c => key(renderer, c) == keys[c]);
                if (!like) continue;
                var source = new RigidSource { Mesh = mesh, Json = EditorJsonUtility.ToJson(renderer), Settings = RendererSettings.Read(renderer) };
                result.Changed = true;
                var skinned = ToSkinned(renderer, filter, like, source.Settings);
                if (Eligible(skinned, analysis, meshSwaps, canMoveAnimation, contacts)) admitted[skinned] = source;
                else Restore(skinned, source);
            }
            return admitted;
        }

        private static SkinnedMeshRenderer ToSkinned(MeshRenderer renderer, MeshFilter filter, SkinnedMeshRenderer like, Action<Renderer> settings)
        {
            var go = renderer.gameObject;
            var mesh = Object.Instantiate(filter.sharedMesh);
            mesh.name = filter.sharedMesh.name;
            using (var perVertex = new Unity.Collections.NativeArray<byte>(Enumerable.Repeat((byte)1, mesh.vertexCount).ToArray(), Unity.Collections.Allocator.Temp))
            using (var weights = new Unity.Collections.NativeArray<BoneWeight1>(Enumerable.Repeat(new BoneWeight1 { boneIndex = 0, weight = 1 }, mesh.vertexCount).ToArray(), Unity.Collections.Allocator.Temp))
                mesh.SetBoneWeights(perVertex, weights);
            mesh.bindposes = new[] { Matrix4x4.identity };
            Object.DestroyImmediate(renderer);
            Object.DestroyImmediate(filter);
            var skinned = go.AddComponent<SkinnedMeshRenderer>();
            // A plain mesh is drawn and culled in its own object's frame.
            skinned.sharedMesh = mesh; skinned.bones = new[] { go.transform }; skinned.rootBone = go.transform; skinned.localBounds = mesh.bounds;
            settings(skinned);
            skinned.quality = like.quality; skinned.updateWhenOffscreen = like.updateWhenOffscreen; skinned.skinnedMotionVectors = like.skinnedMotionVectors;
            return skinned;
        }

        private static void Restore(SkinnedMeshRenderer skinned, RigidSource source)
        {
            var go = skinned.gameObject;
            var copy = skinned.sharedMesh;
            Object.DestroyImmediate(skinned);
            if (copy) Object.DestroyImmediate(copy);
            go.AddComponent<MeshFilter>().sharedMesh = source.Mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            EditorJsonUtility.FromJsonOverwrite(source.Json, renderer);
            renderer.enabled = true; // AdmitRigid takes only enabled ones.
            source.Settings(renderer);
        }

        // Where one merged renderer's animation goes: the host's path, renamed blend shapes, shifted material slots.
        private sealed class Move
        {
            public string HostPath;
            public Dictionary<string, string> Shapes;
            public int SlotOffset;
        }

        private static EditorCurveBinding? Retarget(Transform owner, EditorCurveBinding binding, GameObject root, Dictionary<GameObject, Move> moves, PathCache paths)
        {
            // m_Enabled stays where it is: the host's identical curve already switches the merged renderer.
            if (owner != root.transform || binding.type != typeof(SkinnedMeshRenderer) || binding.propertyName == "m_Enabled") return null;
            var target = paths.Single(owner, binding.path);
            if (target == null || !moves.TryGetValue(target.gameObject, out var move)) return null;
            string property = binding.propertyName ?? "";
            const string shape = "blendShape.";
            if (property.StartsWith(shape, StringComparison.Ordinal) && move.Shapes.TryGetValue(property.Substring(shape.Length), out var renamed))
                property = shape + renamed;
            binding.path = move.HostPath;
            binding.propertyName = property;
            return SlotCurve.Slot(property) is int slot ? SlotCurve.At(binding, slot + move.SlotOffset) : binding;
        }

        // Whether this renderer can only be the first of a merge:
        // - it reads vertex IDs: only the first mesh keeps its numbering;
        // - an animation changes a property of its first material: Unity takes the value such a property returns to (Write Defaults, or no state
        //   writing it) from slot 0 of the renderer alone, and 0 when that material lacks it;
        // - VRChat's face tracking drives it: finds the mesh through the descriptor and its shapes by name.
        private static bool MustHost(SkinnedMeshRenderer renderer, AvatarAnalysis analysis)
        {
            var first = renderer.sharedMaterials.FirstOrDefault();
            return analysis.IsNativeFaceTrackingMesh(renderer) || first && analysis.AnimatedMaterialProperties(renderer).Any(first.HasProperty) || ReadsVertexId(renderer, analysis);
        }

        // Animated material properties apply to every material of a renderer: members must not share a property another member animates.
        private static bool PropertiesDisjoint(List<SkinnedMeshRenderer> members, SkinnedMeshRenderer candidate, AvatarAnalysis analysis)
        {
            bool Touches(SkinnedMeshRenderer animated, SkinnedMeshRenderer other) =>
                analysis.AnimatedMaterialProperties(animated).Any(p => analysis.ShownMaterials(other).Any(m => m && m.HasProperty(p)));
            return members.All(m => !Touches(m, candidate) && !Touches(candidate, m));
        }

        // Animation of these renderer properties can be moved to the merged renderer exactly. A swap of a slot the renderer does not have
        // does nothing, but would reach another member's slot.
        private static bool Movable(AvatarAnalysis.Binding binding, GameObject root, int slots) =>
            !binding.Legacy && binding.Owner == root.transform && (binding.Property.StartsWith("blendShape.", StringComparison.Ordinal) ||
            binding.Property.StartsWith("material.", StringComparison.Ordinal) || SlotCurve.Slot(binding.Property) < slots ||
            // Merged only with renderers whose own on/off animation is identical (see KeyParts): the host's curve already does it.
            binding.Property == "m_Enabled" && binding.FloatCurve != null);

        private static bool UniquePath(Transform transform, Transform root)
        {
            for (var t = transform; t != root; t = t.parent)
                if (t.parent.Cast<Transform>().Count(sibling => sibling.name == t.name) != 1) return false;
            return true;
        }

        private static bool Eligible(SkinnedMeshRenderer renderer, AvatarAnalysis analysis, HashSet<Mesh> meshSwaps, bool canMoveAnimation, MaterialContacts contacts) =>
            WhyNot(renderer, analysis, meshSwaps, canMoveAnimation, contacts, out _) == null;

        // Why this renderer cannot merge with any other; null when it can. what: the component or material it is about.
        private static string WhyNot(SkinnedMeshRenderer renderer, AvatarAnalysis analysis, HashSet<Mesh> meshSwaps, bool canMoveAnimation, MaterialContacts contacts, out string what)
        {
            what = null;
            var mesh = renderer.sharedMesh;
            if (!mesh) return "it has no mesh";
            if (Exclusions.Excluded(renderer)) return "it is excluded from Arclight";
            if (!mesh.isReadable) return "its mesh has Read/Write off, so its vertices cannot be copied";
            if (!renderer.enabled && !analysis.IsAnimated(renderer, p => p == "m_Enabled")) return "the renderer is disabled";
            if (meshSwaps.Contains(mesh)) return "an animation swaps its mesh";
            if (renderer.GetComponent<Cloth>()) return "Cloth simulates it";
            if (UnusedObjectRemover.NeededBy(renderer) is Component needs)
            {
                what = needs.GetType().Name;
                return "another component on its object needs the renderer";
            }
            if (TextureUsageScanner.HasPropertyBlock(renderer)) return "a material property block sets values on it";
            var bindings = analysis.BindingsOn(renderer).ToList();
            if (bindings.Count > 0 && (!canMoveAnimation || !UniquePath(renderer.transform, analysis.Root.transform) ||
                bindings.Any(b => !Movable(b, analysis.Root, renderer.sharedMaterials.Length)))) return "an animation on the renderer cannot be moved to the merged one";
            // Material contacts aim at renderers, but matching aim sets merge (see MaterialContacts); a receiver that cannot be checked, or sits in
            // Exclude Objects, keeps its renderers apart.
            foreach (var c in analysis.ReferencesTo(renderer))
            {
                if (Descriptor.Is(c)) continue;
                string contactWhy = contacts.Blocking(c);
                if (contactWhy == null) continue;
                what = c.GetType().Name + " on " + c.name;
                return contactWhy;
            }
            if (analysis.ReferencesTo(mesh).Any(c => !(c is SkinnedMeshRenderer))) return "another component uses its mesh";
            // Submeshes past the last slot are never drawn; slots past the last submesh draw it again.
            if (renderer.sharedMaterials.Length == 0 || renderer.sharedMaterials.Length > mesh.subMeshCount) return "its material slots do not match its submeshes";
            foreach (var m in analysis.ShownMaterials(renderer))
            {
                if (OrderIndependent(m)) continue;
                what = m ? m.name.Replace("(Clone)", "") : "an empty slot";
                return "a material that is transparent, uses a stencil or has a shader Arclight does not know, so its draw order can matter";
            }
            // No check for one-component UV channels: layouts join by format AND dimension, and LayoutsJoin refuses a mesh that differs in dimension.
            if (Enumerable.Range(0, mesh.subMeshCount).Any(i => mesh.GetTopology(i) != MeshTopology.Triangles)) return "a submesh that is not triangles";
            if (mesh.GetBonesPerVertex().Length != mesh.vertexCount) return "it has no bone weights";
            if (!StoredWeights.Plain(mesh)) return "bone weights that do not add up to 1 or are out of order";
            var bones = renderer.bones;
            if (mesh.bindposes.Length != bones.Length || bones.Any(b => !b) && mesh.GetAllBoneWeights().Any(w => w.weight > 0 && !bones[w.boneIndex])) return "missing bones";
            return NeverActive(renderer, analysis) ? "it is never shown" : null;
        }

        internal static bool NeverActive(Renderer renderer, AvatarAnalysis analysis)
        {
            for (var t = renderer.transform; t != analysis.Root.transform; t = t.parent)
                if (!t.gameObject.activeSelf && !analysis.IsAnimated(t.gameObject, p => p == "m_IsActive")) return true;
            return false;
        }

        // What decides an object's activation at every moment: starting state and, per controller clip that animates it, the clip and exact curve.
        // Two curves in one clip share its layer, weight and time; avatar masks never filter activation (MaskFilteringTests). Equal signatures are
        // therefore always active together. Anything else (a legacy Animation clip) keeps the object's own identity.
        internal static string ToggleSignature(GameObject toggled, AvatarAnalysis analysis) => Signature(toggled, toggled.activeSelf, "m_IsActive", analysis);

        // Renderers with equal signatures are always on and off together.
        internal static string EnabledSignature(Renderer renderer, AvatarAnalysis analysis) => Signature(renderer, renderer.enabled, "m_Enabled", analysis);

        // For any animated on/off value: a GameObject's activation or a renderer's enabled flag.
        private static string Signature(Object toggled, bool start, string property, AvatarAnalysis analysis)
        {
            var bindings = analysis.BindingsOn(toggled, p => p == property).ToList();
            // A path that names two same-named siblings reaches only one of them in Unity: such objects keep their identity.
            if (bindings.Any(b => b.Legacy || b.FloatCurve == null || AvatarAnalysis.ResolveSingle(b.Owner, b.Curve.path) == null))
                return "object:" + toggled.GetInstanceID();
            string Curve(AnimationCurve c) => (int)c.preWrapMode + "/" + (int)c.postWrapMode + "/" + string.Join(",", c.keys.Select(k =>
                string.Join(" ", new[] { k.time, k.value, k.inTangent, k.outTangent, k.inWeight, k.outWeight }.Select(f => f.ToString("R"))) + " " + (int)k.weightedMode));
            return start + ":" + string.Join(";", bindings.Select(b => b.ClipKey + "=" + Curve(b.FloatCurve)).OrderBy(s => s, StringComparer.Ordinal));
        }

        // Animators between this renderer and the root that stop while none of their renderers is visible: one that loses its last renderer to a
        // merge would stop for good, and with it the bones it moves.
        internal static string CulledAnimators(Renderer r, Transform root)
        {
            var ids = new List<int>();
            for (var t = r.transform; t != root; t = t.parent)
            {
                if (t.TryGetComponent<Animator>(out var animator) && animator.runtimeAnimatorController && animator.cullingMode != AnimatorCullingMode.AlwaysAnimate) ids.Add(animator.GetInstanceID());
                if (t.TryGetComponent<Animation>(out var legacy) && legacy.cullingType != AnimationCullingType.AlwaysAnimate) ids.Add(legacy.GetInstanceID());
            }
            return string.Join(",", ids);
        }

        // The merge key's parts, named as in the report: toggles, material contacts and every renderer setting that changes how the merged mesh would
        // render. skin: whose skinned-only settings count, r itself unless it is a plain mesh.
        private static (string Name, string Value)[] KeyParts(Renderer r, SkinnedMeshRenderer skin, AvatarAnalysis analysis, MaterialContacts contacts, HashSet<Transform> leftAlone)
        {
            var toggles = new List<string>();
            for (var t = r.transform; t != analysis.Root.transform; t = t.parent)
                if (analysis.IsAnimated(t.gameObject, p => p == "m_IsActive")) toggles.Add(ToggleSignature(t.gameObject, analysis));
            if (analysis.IsAnimated(r, p => p == "m_Enabled")) toggles.Add("renderer " + Signature(r, r.enabled, "m_Enabled", analysis));
            toggles.Sort(StringComparer.Ordinal);
            return RendererSettings.Compared(r).Concat(new[]
            {
                ("toggle", string.Join("|", toggles)),
                ("motion vector setting", r.motionVectorGenerationMode + "/" + skin.skinnedMotionVectors), ("skin quality", skin.quality.ToString()),
                ("Update When Offscreen setting", skin.updateWhenOffscreen.ToString()),
                ("material contact", contacts.KeyFor(r)), ("Animator it is under", CulledAnimators(r, analysis.Root.transform)),
                ("Transforms To Ignore entry in VRC Impostor Settings", analysis.LeftOutOfImpostor(r.transform)),
                ("exclusion from the optimizer that runs later", leftAlone.Contains(r.transform).ToString()),
            }).ToArray();
        }

        // The transform whose frame a skinned renderer is drawn and culled in.
        private static Transform Frame(SkinnedMeshRenderer renderer) => renderer.rootBone ? renderer.rootBone : renderer.transform;

        private static int Depth(Transform transform) { int depth = 0; for (; transform; transform = transform.parent) depth++; return depth; }

        // Extents up to which VRChat ranks an avatar's box Excellent, Good, and Medium or Poor; the same on every platform.
        private static readonly Vector3[] RankLimits = { Vector3.one * 1.25f, Vector3.one * 2, new Vector3(2.5f, 3, 2.5f) };

        // Whether members[0] can draw b beside the members it already has. bounds: their culling box in the host's frame; whole: the avatar's box in
        // the world. Both grow when b joins, but the second not past a rank limit.
        private static bool Joins(List<SkinnedMeshRenderer> members, SkinnedMeshRenderer b, AvatarAnalysis analysis, Lazy<Func<Transform, Transform, float?>> distances,
            List<Vector3> limits, ref Bounds bounds, ref Bounds whole, out string why)
        {
            const string light = "without an Anchor Override it would be lit from another point";
            var a = members[0];
            var box = b.localBounds;
            bool loose = false; // Whether box holds for every pose, which is larger than b's own.
            // Unity plays a path on the first object of that name: b's curves cannot follow it to a host that shares its path.
            why = "one of the two is animated, and another object has the same name";
            if (analysis.BindingsOn(b, p => p != "m_Enabled").Any() && !UniquePath(a.transform, analysis.Root.transform)) return false;
            bool centreSampled = !a.probeAnchor && (RendererSettings.SamplesProbes(a));
            Transform from = Frame(b), to = Frame(a);
            if (from != to)
            {
                // The merged renderer draws b in another frame. Invisible only when no material reads object-space positions or axes and probe
                // lighting does not come from a bounds centre in that frame. The host's own frame stays.
                why = centreSampled ? light : "it hangs on another root bone, and changing that could be seen";
                if (centreSampled || !FrameSafe(b, analysis) || !BoundsUnifier.SameSide(from, to, analysis)) return false;
                if (!analysis.MovesRelative(from, to)) box = InFrame(b.localBounds, to.worldToLocalMatrix * from.localToWorldMatrix);
                else
                {
                    // In first person VRChat shrinks the wearer's head to nothing, and VRC Head Chop any bone it names, and with it the box that
                    // hangs on it. The box may shrink only together with all it holds.
                    var head = BoundsUnifier.Human(analysis.Root, HumanBodyBones.Head);
                    Transform Shrinks(Transform t) { while (t && t != head && !analysis.ScaleChanges(t)) t = t.parent; return t; }
                    var shrinks = Shrinks(to);
                    if (shrinks && shrinks != Shrinks(from)) return false;
                    // With Update When Offscreen Unity measures the vertices every frame and does not read the box.
                    if (a.updateWhenOffscreen) box = InFrame(b.localBounds, to.worldToLocalMatrix * from.localToWorldMatrix);
                    else
                    {
                        // Two boxes would do: one that holds b's own box in every pose, and one that holds all b draws. The smaller one.
                        float radius = float.PositiveInfinity;
                        if (distances.Value(from, to) is float distance)
                            radius = (distance + Enumerable.Range(0, 8).Max(i => Vector3.Distance(from.position, from.TransformPoint(Corner(b.localBounds, i)))) *
                                BoundsUnifier.Stretch(from)) * BoundsUnifier.Stretch(to.parent, from);
                        float reach = BoundsUnifier.Reach(b, to, analysis, distances.Value, out string unknown);
                        if (unknown == null) radius = Mathf.Min(radius, reach);
                        if (!(radius < float.PositiveInfinity)) return false; // Below a flat scale it can be NaN.
                        box = BoundsUnifier.Around(to, radius);
                        loose = true;
                    }
                }
            }
            // Without an anchor, probes are sampled at the bounds centre; the merged bounds must keep it. With Update When
            // Offscreen the centre is recomputed from the skinned vertices every frame, so no two renderers share it.
            else if (centreSampled && (a.updateWhenOffscreen || !a.localBounds.center.Equals(b.localBounds.center))) { why = light; return false; }
            box.Encapsulate(bounds);
            var grown = whole;
            grown.Encapsulate(InFrame(box, to.localToWorldMatrix));
            var before = whole.extents;
            why = "the merged mesh would need a larger bounding box, which would lower the performance rank";
            if (loose && limits.Any(limit => Vector3.Max(before, limit) == limit && Vector3.Max(grown.extents, limit) != limit)) return false;
            why = "the two meshes store different kinds of data (UVs, vertex colors, tangents)";
            if (!LayoutsJoin(members, b, analysis)) return false;
            why = "an animation that changes one mesh's material would also change the other";
            if (!PropertiesDisjoint(members, b, analysis)) return false;
            (bounds, whole) = (box, grown);
            return true;
        }

        // Whether drawing this renderer in another transform's frame is invisible: lilToon only with its audited object-space features off (including
        // any an animation can switch on), and Unity's built-ins, which read no object-space position or axis.
        private static bool FrameSafe(SkinnedMeshRenderer renderer, AvatarAnalysis analysis)
        {
            var animated = BoundsUnifier.AnimatedRange(analysis, renderer);
            return analysis.ShownMaterials(renderer).Where(m => m).All(m =>
            {
                if (!m.shader || Broken(m.shader)) return false;
                if (VertexStreamStripper.IsAuditedLilToonShader(m.shader, out _))
                    return RigidAccessoryConverter.ObjectSpaceSafe(m, animated);
                return m.shader.name == "Standard" || m.shader.name == "Unlit/Texture";
            });
        }

        private static Bounds InFrame(Bounds bounds, Matrix4x4 matrix)
        {
            var result = new Bounds(matrix.MultiplyPoint3x4(bounds.center), Vector3.zero);
            for (int i = 0; i < 8; i++) result.Encapsulate(matrix.MultiplyPoint3x4(Corner(bounds, i)));
            return result;
        }

        private static Vector3 Corner(Bounds b, int i) => new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);

        private static VertexAttributeDescriptor[] Attributes(IEnumerable<Mesh> meshes) =>
            meshes.SelectMany(m => m.GetVertexAttributes()).Where(d => d.attribute != VertexAttribute.BlendWeight && d.attribute != VertexAttribute.BlendIndices)
                .GroupBy(d => d.attribute).Select(g => g.First()).OrderBy(d => (int)d.attribute).ToArray();

        // Whether b's layout joins the members' (class comment): shared attributes match, and a channel only one side has is
        // read by no material that can render the other side.
        private static bool LayoutsJoin(List<SkinnedMeshRenderer> members, SkinnedMeshRenderer b, AvatarAnalysis analysis)
        {
            var union = Attributes(members.Select(m => m.sharedMesh)).ToDictionary(d => d.attribute);
            var own = Attributes(new[] { b.sharedMesh }).ToDictionary(d => d.attribute);
            bool Reads(SkinnedMeshRenderer r, VertexAttribute attribute)
            {
                var animated = new HashSet<string>(analysis.AnimatedMaterialProperties(r), StringComparer.Ordinal);
                return analysis.ShownMaterials(r).Any(m => VertexStreamStripper.Reads(m, attribute, animated.Contains));
            }
            // Skinning passes on tangents of 32-bit floats only: a shader gets zeros for any other, and for none at all it does not.
            bool Fillable(VertexAttributeDescriptor d) => d.attribute != VertexAttribute.Tangent || d.format == VertexAttributeFormat.Float32;
            foreach (var d in union.Values)
            {
                if (own.TryGetValue(d.attribute, out var o)) { if (o.format != d.format || o.dimension != d.dimension) return false; }
                else if (!Fillable(d) || Reads(b, d.attribute)) return false;
            }
            foreach (var o in own.Values.Where(o => !union.ContainsKey(o.attribute)))
                if (!Fillable(o) || members.Any(m => Reads(m, o.attribute))) return false;
            // Members that already lack a channel of the union were checked for reads of it when they joined.
            return true;
        }

        // What Unity hands a shader when the mesh has none (measured on Direct3D 11): normal (0,0,1,0), tangent (1,0,0,1), colour (1,1,1,1), first UV
        // (0,0,0,0), any other UV the first one. lilToon normalizes the tangent even when nothing needs it: a zero one gives NaN. Other UVs are
        // filled with (0,0,0,1) all the same: no material here reads them (LayoutsJoin), and zeros download smaller than a copy of the first UV.
        private static bool MissingIsOne(VertexAttribute attribute, int component) => attribute == VertexAttribute.Color ||
            component == (attribute == VertexAttribute.Normal ? 2 : 3) && attribute != VertexAttribute.TexCoord0 || attribute == VertexAttribute.Tangent && component == 0;

        private static byte[] One(VertexAttributeFormat format)
        {
            switch (format)
            {
                case VertexAttributeFormat.Float32: return BitConverter.GetBytes(1f);
                case VertexAttributeFormat.Float16: return new byte[] { 0x00, 0x3C };
                case VertexAttributeFormat.UNorm8: return new[] { byte.MaxValue };
                case VertexAttributeFormat.SNorm8: return new[] { (byte)sbyte.MaxValue };
                case VertexAttributeFormat.UNorm16: return BitConverter.GetBytes(ushort.MaxValue);
                case VertexAttributeFormat.SNorm16: return BitConverter.GetBytes(short.MaxValue);
                default: return BitConverter.GetBytes(1); // Integers of any size, low byte first.
            }
        }

        // Sets dst's layout to the union of the sources' non-skin attributes and fills it with every source's vertices in turn; a source without an
        // attribute gets the fill (MissingIsOne).
        private static void CopyVertexData(Mesh dst, List<Mesh> sources)
        {
            var attributes = Attributes(sources);
            int total = sources.Sum(s => s.vertexCount);
            dst.SetVertexBufferParams(total, attributes);
            var buffers = attributes.Select(d => d.stream).Distinct().ToDictionary(s => s, s => new byte[dst.GetVertexBufferStride(s) * total]);
            int first = 0;
            foreach (var source in sources)
            {
                using (var array = MeshUtility.AcquireReadOnlyMeshData(source))
                {
                    var data = array[0];
                    foreach (var d in attributes)
                    {
                        int component = d.format == VertexAttributeFormat.Float32 || d.format == VertexAttributeFormat.UInt32 || d.format == VertexAttributeFormat.SInt32 ? 4
                            : d.format == VertexAttributeFormat.UNorm8 || d.format == VertexAttributeFormat.SNorm8 || d.format == VertexAttributeFormat.UInt8 || d.format == VertexAttributeFormat.SInt8 ? 1 : 2;
                        int size = component * d.dimension;
                        if (!data.HasVertexAttribute(d.attribute))
                        {
                            var one = One(d.format);
                            int at = dst.GetVertexAttributeOffset(d.attribute), fillStride = dst.GetVertexBufferStride(d.stream);
                            for (int c = 0; c < d.dimension; c++)
                                if (MissingIsOne(d.attribute, c)) // The buffer starts zeroed.
                                    for (int v = 0; v < source.vertexCount; v++) Array.Copy(one, 0, buffers[d.stream], (first + v) * fillStride + at + c * component, component);
                            continue;
                        }
                        int stream = data.GetVertexAttributeStream(d.attribute), from = data.GetVertexAttributeOffset(d.attribute), stride = data.GetVertexBufferStride(stream);
                        var src = data.GetVertexData<byte>(stream);
                        int to = dst.GetVertexAttributeOffset(d.attribute), dstStride = dst.GetVertexBufferStride(d.stream);
                        var bytes = buffers[d.stream];
                        for (int v = 0; v < source.vertexCount; v++)
                            Unity.Collections.NativeArray<byte>.Copy(src, v * stride + from, bytes, (first + v) * dstStride + to, size);
                    }
                }
                first += source.vertexCount;
            }
            foreach (var pair in buffers)
                dst.SetVertexBufferData(pair.Value, 0, 0, pair.Value.Length, pair.Key, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
        }

        // Draw order between these materials cannot change the image: opaque queue, a shader an adapter recognizes, default opaque state in every
        // pass the material configures (depth write on, no blending, LEqual or Less depth test, no stencil). Merging renderers or submeshes changes
        // draw order.
        internal static bool OrderIndependent(Material material)
        {
            if (!material || material.renderQueue > 2500 || !ShaderAdapterRegistry.Recognizes(material)) return false;
            // Sunao's [Stencil Outline] entries hard-code a stencil write and test with no property to inspect.
            if (material.shader.name.IndexOf("Stencil", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            // lilToon declares the outline state on every entry; only entries with an outline pass draw with it. Other shaders may name their outline
            // pass differently: for them outline state always counts.
            bool outlinePass = material.shader.name.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) < 0 ||
                Enumerable.Range(0, material.passCount).Any(i => material.GetPassName(i).IndexOf("OUTLINE", StringComparison.OrdinalIgnoreCase) >= 0);
            foreach (string name in material.GetPropertyNames(MaterialPropertyType.Float))
            {
                if (!outlinePass && name.StartsWith("_Outline", StringComparison.Ordinal)) continue;
                // The ForwardAdd pass blends additively by design (lilToon and NonToon "...FA", Poiyomi "_Add...");
                // per-light additive passes commute, so they never decide order.
                if (name.StartsWith("_Add", StringComparison.Ordinal) || name.EndsWith("FA", StringComparison.Ordinal)) continue;
                bool Is(params string[] suffixes) => suffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal));
                float value = material.GetFloat(name);
                if (Is("ZWrite") && value != 1) return false;
                if (Is("SrcBlend") && value != 1) return false;
                if (Is("DstBlend") && value != 0) return false;
                if (Is("BlendOp") && value != 0) return false; // Add; Min/Max are order-dependent even with One/Zero.
                if (Is("ZTest") && value != 4 && value != 2) return false;
                // lilToon/NonToon name stencil state _Stencil{Comp,Pass,Fail,ZFail}, Poiyomi ..._{CompareFunction,PassOp,FailOp,ZFailOp}
                // (main, outline, front and back): Always (or off) and Keep everywhere.
                if (Is("StencilComp", "CompareFunction") && value != 8 && value != 0) return false;
                if (Is("StencilPass", "StencilFail", "StencilZFail", "PassOp", "FailOp") && value != 0) return false;
            }
            return true;
        }

        internal static readonly Dictionary<string, bool> VertexIdReaders = new Dictionary<string, bool>();
        private static readonly ShaderType[] VertexIdStages = { ShaderType.Vertex, ShaderType.Hull, ShaderType.Domain, ShaderType.Geometry };
        private static readonly VRChatMobileAdapter MobileShaders = new VRChatMobileAdapter();

        // Whether Unity could not read this shader's source. It then draws pink, or a blank pass in place of a surface shader, which compiles. An
        // error that names a variant does not count: it stays until the next import, also when no avatar draws that variant (baked light, another
        // platform, one a tool tried). A check that compiles the material's own variant sees that one fail; a failing lighting variant is skipped, as
        // it has nothing to draw.
        internal static bool Broken(Shader shader) => !shader.isSupported || shader.name == "Hidden/InternalErrorShader" || ShaderUtil.ShaderHasError(shader) &&
            ShaderUtil.GetShaderMessages(shader).Any(m => m.severity == ShaderCompilerMessageSeverity.Error && string.IsNullOrEmpty(m.messageDetails));

        // Whether any material this renderer draws or an animation swaps in can depend on vertex numbering, with the renderer's
        // animated material properties.
        internal static bool ReadsVertexId(Renderer renderer, AvatarAnalysis analysis)
        {
            // A property block can turn on what the material stores as off (lilToon's ID mask, for one).
            if (TextureUsageScanner.HasPropertyBlock(renderer)) return true;
            var animated = new HashSet<string>(analysis.AnimatedMaterialProperties(renderer), StringComparer.Ordinal);
            return analysis.ShownMaterials(renderer).Any(m => ReadsVertexId(m, animated.Contains));
        }

        // animated: material properties an animation can change; null when unknown (then a mask could be turned on later).
        internal static bool ReadsVertexId(Material material, Func<string, bool> animated = null)
        {
            if (!material || !material.shader) return false;
            if (Broken(material.shader)) return true; // Cannot be compiled to check; compiling only logs errors.
            if (VertexStreamStripper.IsAuditedLilToonShader(material.shader, out _))
            {
                // lil_common_vert.hlsl: the ID mask reads input.vertexID unless _IDMaskFrom picks UV0-UV7 (then the ID moves with its vertex).
                // It hides geometry only while a mask flag is on, so a flag an animation can turn on counts too.
                float from = material.HasProperty("_IDMaskFrom") ? material.GetFloat("_IDMaskFrom") : 8;
                bool fromVertexId = !(from >= 0 && from <= 7 && from == Mathf.Floor(from)) || animated == null || animated("_IDMaskFrom");
                return fromVertexId && Enumerable.Range(1, 8).Any(i => material.GetFloat("_IDMask" + i) != 0 || material.GetFloat("_IDMaskPrior" + i) != 0 ||
                    animated == null || animated("_IDMask" + i) || animated("_IDMaskPrior" + i));
            }
            // The check reads Direct3D byte code, which cannot answer for Android's graphics APIs; there only VRChat's pinned mobile
            // shaders (one source for every API, audited) are trusted to the Direct3D answer.
            if (VertexStreamStripper.Android && !MobileShaders.Matches(material)) return true;
            string key = VertexStreamStripper.CacheKey(material);
            if (VertexIdReaders.TryGetValue(key, out bool cached)) return cached;
            if (VertexStreamStripper.CutDown(material.shader) || VertexStreamStripper.BorrowsShadow(material.shader)) return VertexIdReaders[key] = true;
            string fact = ShaderFacts.Key(material, "d3d", string.Join(",", VertexIdStages) + "|SV_VertexID,SV_PrimitiveID|no-meta-never|" + VertexStreamStripper.CompileTables);
            if (ShaderFacts.TryGet("vertex-id", fact, out string known)) return VertexIdReaders[key] = known == "1";
            bool reads = CompiledShader.Reads(material, VertexIdStages, VertexStreamStripper.Drawn, pass => false, out bool clean, "SV_VertexID", "SV_PrimitiveID");
            if (clean) ShaderFacts.Put("vertex-id", fact, reads ? "1" : "0");
            return VertexIdReaders[key] = reads;
        }

        private static void Merge(List<SkinnedMeshRenderer> members, Bounds bounds, Action<Object, Object> register, GameObject root,
            Dictionary<GameObject, Move> moves, bool mmdBody, AvatarAnalysis analysis, MaterialContacts contacts, Result result, Action<Object, Object> save, Journal journal, List<Mesh> made)
        {
            // The host keeps its shape names; a later member's colliding name (or one MMD worlds drive on a root Body, or VRChat's face tracking on a
            // mesh it is set up for) gets the member's object name appended.
            // A removed shape can leave curves behind (the freezer drops shapes whose curves change nothing). Those names count as used, so no member
            // shape takes one the host's leftover curves drive; a member's leftover curves get a name no shape has, so they keep driving nothing.
            // Same for a viseme the mesh lacks.
            var used = new HashSet<string>(StringComparer.Ordinal);
            List<string> Leftover(SkinnedMeshRenderer r) => analysis.BindingsOn(r, p => p.StartsWith("blendShape.", StringComparison.Ordinal))
                .Select(b => b.Property.Substring("blendShape.".Length)).Concat(analysis.PlatformShapes(r)).Distinct().Where(n => r.sharedMesh.GetBlendShapeIndex(n) < 0).ToList();
            used.UnionWith(Leftover(members[0]));
            var names = new List<Dictionary<string, string>>();
            var shapeCounts = members.Select(m => m.sharedMesh.blendShapeCount).ToList();
            var materialCounts = members.Select(m => m.sharedMaterials.Length).ToList();
            foreach (var member in members)
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int s = 0; s < member.sharedMesh.blendShapeCount; s++)
                {
                    string name = member.sharedMesh.GetBlendShapeName(s), next = name;
                    bool hostShape = member == members[0];
                    for (int n = 1; !hostShape && (used.Contains(next) || mmdBody && BlendShapeFreezer.MmdShapes.Contains(next) || analysis.FaceTrackingDrives(members[0], next)); n++)
                        next = name + " (" + member.name + (n > 1 ? " " + n : "") + ")";
                    used.Add(next);
                    map[name] = next;
                }
                if (member != members[0])
                    foreach (var name in Leftover(member))
                    {
                        string next = name + " (removed from " + member.name + ")";
                        for (int n = 2; used.Contains(next); n++) next = name + " (removed from " + member.name + " " + n + ")";
                        used.Add(next);
                        map[name] = next;
                    }
                names.Add(map);
            }
            var host = members[0];
            var bones = new List<Transform>(); var bindposes = new List<Matrix4x4>();
            var boneSlot = new Dictionary<(Transform, Matrix4x4), int>();
            // Without Mesh Compression, whatever the members have: its steps grow with the mesh (MeshCopy.SameSteps), so it would round them more.
            var mesh = new Mesh { name = string.Join(" + ", members.Select(m => m.sharedMesh.name)) };
            made.Add(mesh);
            int total = members.Sum(m => m.sharedMesh.vertexCount);
            mesh.indexFormat = total > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;

            var positions = new List<Vector3>(); var normals = new List<Vector3>();
            var bonesPerVertex = new List<byte>(); var weights = new List<BoneWeight1>();
            var submeshes = new List<int[]>(); var materials = new List<Material>();
            bool hasNormals = members.Any(m => m.sharedMesh.HasVertexAttribute(VertexAttribute.Normal));
            var shapeSources = new List<(SkinnedMeshRenderer Renderer, int Offset)>();

            foreach (var renderer in members)
            {
                var source = renderer.sharedMesh;
                int offset = positions.Count;
                shapeSources.Add((renderer, offset));
                var sourceBones = renderer.bones;
                var remap = new int[sourceBones.Length];
                var sourceBindposes = source.bindposes;
                for (int b = 0; b < remap.Length; b++)
                {
                    if (!sourceBones[b]) continue; // No vertex follows it (WhyNot); weights of 0 that name it name the first bone instead.
                    var key = (sourceBones[b], sourceBindposes[b]);
                    if (!boneSlot.TryGetValue(key, out int slot)) { slot = bones.Count; boneSlot.Add(key, slot); bones.Add(key.Item1); bindposes.Add(key.Item2); }
                    remap[b] = slot;
                }
                positions.AddRange(source.vertices);
                if (hasNormals) normals.AddRange(source.HasVertexAttribute(VertexAttribute.Normal) ? source.normals : Enumerable.Repeat(Vector3.forward, source.vertexCount)); // As MissingIsOne.
                var perVertex = source.GetBonesPerVertex(); var sourceWeights = source.GetAllBoneWeights();
                bonesPerVertex.AddRange(perVertex);
                foreach (var w in sourceWeights) weights.Add(new BoneWeight1 { boneIndex = remap[w.boneIndex], weight = w.weight });
                for (int s = 0; s < renderer.sharedMaterials.Length; s++)
                {
                    submeshes.Add(source.GetIndices(s).Select(i => i + offset).ToArray());
                    materials.Add(renderer.sharedMaterials[s]);
                }
            }

            // Copied byte for byte in the members' own formats, so compressed channels such as half-precision UVs stay compressed; channels a member
            // lacks get the fill.
            CopyVertexData(mesh, members.Select(m => m.sharedMesh).ToList());
            if (!mesh.vertices.SequenceEqual(positions) || hasNormals && !mesh.normals.SequenceEqual(normals))
                throw new InvalidOperationException("Merged vertex data differs from its sources.");
            mesh.subMeshCount = submeshes.Count;
            for (int s = 0; s < submeshes.Count; s++) mesh.SetTriangles(submeshes[s], s, false);
            // Per-vertex counts as in the sources: Unity sizes the skin weight stream by the most influences any vertex has, so pieces with one or
            // two stay at 4 or 16 bytes per vertex, not the classic layout's 32. Same weights, identical skinning.
            using (var perVertexArray = new Unity.Collections.NativeArray<byte>(bonesPerVertex.ToArray(), Unity.Collections.Allocator.Temp))
            using (var weightArray = new Unity.Collections.NativeArray<BoneWeight1>(weights.ToArray(), Unity.Collections.Allocator.Temp))
                mesh.SetBoneWeights(perVertexArray, weightArray);
            mesh.bindposes = bindposes.ToArray();
            foreach (var (renderer, offset) in shapeSources)
            {
                var source = renderer.sharedMesh;
                foreach (var (shape, f, dv, dn, dt) in MeshCopy.Frames(source))
                {
                    var fv = new Vector3[total]; var fn = new Vector3[total]; var ft = new Vector3[total];
                    Array.Copy(dv, 0, fv, offset, dv.Length); Array.Copy(dn, 0, fn, offset, dn.Length); Array.Copy(dt, 0, ft, offset, dt.Length);
                    mesh.AddBlendShapeFrame(names[members.IndexOf(renderer)][source.GetBlendShapeName(shape)], source.GetBlendShapeFrameWeight(shape, f), fv, fn, ft);
                }
            }
            mesh.RecalculateBounds();
            MeshCopy.KeepUvDensity(mesh, members.Select(m => m.sharedMesh));
            save?.Invoke(members[0].sharedMesh, mesh);

            var look = new Edit.Look
            {
                Mesh = mesh, Bones = bones.ToArray(), Slots = materials.ToArray(), Bounds = bounds,
                Weights = members.SelectMany(r => Enumerable.Range(0, r.sharedMesh.blendShapeCount).Select(r.GetBlendShapeWeight)).ToArray(),
            };
            string hostPath = AnimationUtility.CalculateTransformPath(host.transform, root.transform);
            foreach (var source in members.Select(m => m.sharedMesh).Distinct()) register(source, mesh);
            foreach (var member in members.Skip(1)) register(member, host);
            look.On(host, journal);
            int slotOffset = 0, shapeOffset = 0;
            var descriptor = Descriptor.Of(root);
            journal.Do(() =>
            {
                for (int i = 0; i < members.Count; i++)
                {
                    if (i > 0) moves[members[i].gameObject] = new Move { HostPath = hostPath, Shapes = names[i], SlotOffset = slotOffset };
                    // The avatar descriptor names the lip sync and eyelid meshes and their shapes.
                    var renamed = names[i]; int offset = shapeOffset;
                    Descriptor.MoveVisemes(root, members[i], host, shape => renamed.TryGetValue(shape, out var next) ? next : shape);
                    Descriptor.MoveEyelids(root, members[i], host, n => n + offset);
                    slotOffset += materialCounts[i];
                    shapeOffset += shapeCounts[i];
                }
            }, descriptor ? Edit.AsNow(descriptor) : () => { });
            result.Contacts += contacts.Retarget(members, host, journal);
        }
    }
}
