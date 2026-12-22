using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // d4rkAvatarOptimizer is a VRChat SDK preprocess hook, not an NDMF plugin: it runs after NDMF finishes and
    // rewrites materials and clips, which can make previously different ones identical. So duplicates are merged
    // here, after it. The component is already gone by then (NDMF removes it), so the NDMF pass records a request.
    // d4rk concatenates the parts it merges into one new mesh and never welds or drops triangles, so the pixel-preserving mesh
    // passes (submesh slots, degenerate triangles, unused and duplicate vertices, vertex streams, unread blend shape deltas) run
    // again here on its final meshes, only on meshes in this build's own containers.
    internal sealed class PostOptimizerMerge : IVRCSDKPreprocessAvatarCallback
    {
        // After d4rk (-15 with Modular Avatar, -1025 without) and NDMF's Optimizing hook.
        public int callbackOrder => -10;

        public bool OnPreprocessAvatar(GameObject avatarGameObject)
        {
            bool merge = MergeRequests.Take(avatarGameObject), reduce = KeyReductionRequests.Take(avatarGameObject), streams = StreamRequests.Take(avatarGameObject);
            bool keepMmdLayers = MmdLayerRequests.Take(avatarGameObject), trim = MeshPrecisionRequests.Take(avatarGameObject);
            if (!merge && !reduce && !streams) return true;
            var late = new System.Collections.Generic.List<string>();
            void Note(string line) { Debug.Log("Arclight Optimizer: " + line + " (" + avatarGameObject.name + ")"); late.Add(line); }
            try
            {
                var bindings = VRChatPlatformAnimatorBindings.Instance;
                var innate = bindings.GetInnateControllers(avatarGameObject).Where(entry => entry.Item2).ToList();
                var controllers = innate.Select(entry => entry.Item2).ToArray();
                var mmdController = keepMmdLayers ? innate.Where(entry => entry.Item1.ToString() == "FX").Select(entry => entry.Item2).OfType<AnimatorController>().FirstOrDefault() : null;
                System.Func<Motion, bool> special = motion => bindings.IsSpecialMotion(motion);
                var owned = controllers.OfType<AnimatorController>().Where(BuildOwnership.IsBuildOwned).ToArray();
                if (merge)
                {
                    // Materials first: clips that swap between identical materials then become identical themselves.
                    int materials = DuplicateMaterialMerger.Merge(avatarGameObject, controllers, special, BuildOwnership.IsBuildOwned);
                    // d4rk's merged-toggle layer joins a lower Direct-tree layer when that is exact (see D4rkLayerFold).
                    foreach (var controller in owned)
                        if (D4rkLayerFold.Run(controller, controllers, BuildOwnership.IsBuildOwned, keepMmdLayers ? AnimatorLayerMerger.MmdLayers : 1) is string into)
                            Note($"Moved d4rk's merged layer into the \"{into}\" blend tree in {controller.name} (one animator layer fewer).");
                    int clips = AnimationClipDeduplicator.MergeCommitted(owned, special, BuildOwnership.IsBuildOwned);
                    if (materials + clips > 0 || owned.Length < controllers.Length)
                        Note($"Merged {OptimizationLog.Plural(materials, "duplicate material")} and {OptimizationLog.Plural(clips, "duplicate animation clip")} d4rk left" +
                            (owned.Length < controllers.Length ? $"; {OptimizationLog.Plural(controllers.Length - owned.Length, "controller")} skipped as source assets." : "."));
                }
                // VRCFury that has not built yet can still add objects, readers and clips: nothing that proves from
                // the animation is sound then. A built one has finished, and one that will not build this run leaves
                // the authored animation final, so the avatar is safe to clean either way.
                bool animationFinal = !RivalState.Of(avatarGameObject).AnimationIncomplete;
                if (reduce && !animationFinal)
                    Note("Clip cleanup skipped: VRCFury had not built this avatar when the late stage ran.");
                else if (reduce)
                {
                    // After merging, so each kept clip is reduced once.
                    var clips = owned.SelectMany(AnimationClipDeduplicator.AllClips).Where(clip => clip && !special(clip) && BuildOwnership.IsBuildOwned(clip)).ToList();
                    // Clips another Animator on the avatar also plays read their paths from that Animator's object.
                    var elsewhere = new System.Collections.Generic.HashSet<AnimationClip>(avatarGameObject.GetComponentsInChildren<Animator>(true)
                        .Where(a => a && a.gameObject != avatarGameObject && a.runtimeAnimatorController)
                        .SelectMany(a => a.runtimeAnimatorController.animationClips));
                    // Every renderer any animation on the avatar swaps a mesh onto, from any controller, Animator or legacy clip.
                    var meshSwapped = new System.Collections.Generic.HashSet<Transform>();
                    // Same path under the same owner is walked once; Swaps runs over every clip binding on the avatar.
                    var paths = new PathCache();
                    void Swaps(Transform owner, System.Collections.Generic.IEnumerable<AnimationClip> source)
                    {
                        foreach (var clip in source.Where(c => c))
                            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName == "m_Mesh"))
                            {
                                meshSwapped.UnionWith(paths.Resolve(owner, binding.path));
                            }
                    }
                    Swaps(avatarGameObject.transform, controllers.SelectMany(c => c.animationClips));
                    foreach (var animator in avatarGameObject.GetComponentsInChildren<Animator>(true).Where(a => a && a.runtimeAnimatorController))
                        Swaps(animator.transform, animator.runtimeAnimatorController.animationClips);
                    foreach (var animation in avatarGameObject.GetComponentsInChildren<Animation>(true))
                        Swaps(animation.transform, AnimationUtility.GetAnimationClips(animation.gameObject));
                    int curves = AnimationKeyReducer.RemoveDead(clips, avatarGameObject.transform, elsewhere, meshSwapped);
                    int keys = AnimationKeyReducer.Reduce(clips);
                    int events = AnimationKeyReducer.RemoveEvents(clips, avatarGameObject);
                    if (keys > 0 || curves > 0 || events > 0)
                        Note($"Removed {OptimizationLog.Plural(curves, "animation curve that drives", "animation curves that drive")} nothing, {OptimizationLog.Plural(keys, "redundant animation key")} and {OptimizationLog.Plural(events, "animation event")} no component can receive.");
                    // Clips that differed only in those keys, curves or events are identical now.
                    if (merge && (keys > 0 || curves > 0 || events > 0) && AnimationClipDeduplicator.MergeCommitted(owned, special, BuildOwnership.IsBuildOwned) is int same && same > 0)
                        Note($"Merged {OptimizationLog.Plural(same, "animation clip")} that became identical once redundant keys, curves or events were removed.");
                    int lateLayers = AnimatorLayerMerger.RemoveInertWeightZeroCommitted(owned, controllers.OfType<AnimatorController>(), mmdController);
                    if (lateLayers > 0)
                        Note($"Removed {OptimizationLog.Plural(lateLayers, "never-raised weight-0 animator layer")} left after the build's optimizers.");
                }
                if (streams) foreach (string cleaned in CleanAfterD4rk(avatarGameObject, bindings, trim)) Note(cleaned);
                // d4rk has finished reading and writing meshes: its final meshes and NDMF's can drop their CPU copy now. Only meshes in
                // this build's own asset containers (never a scene-stored or source mesh), and none an excluded object could hold.
                if (streams && !Exclusions.Any(avatarGameObject))
                {
                    int unreadable = MeshReadWrite.Run(avatarGameObject, afterD4rk: true, eligible: mesh => AssetDatabase.Contains(mesh) && BuildOwnership.IsBuildOwned(mesh));
                    if (unreadable > 0) Note("Turned off Read/Write on " + OptimizationLog.Plural(unreadable, "mesh", "meshes") + " after d4rk's merge, so the avatar does not keep a second copy of them in memory.");
                }
            }
            catch (System.Exception e)
            {
                // Optimization only: never fail the upload.
                Debug.LogWarning("Arclight Optimizer: post-d4rk optimization stopped: " + e.Message);
                late.Add("Stopped: " + e.Message + " Changes made before it stay; the upload continues.");
            }
            OptimizationLog.AppendLate(avatarGameObject, late);
            return true;
        }

        // The mesh passes on d4rk's final meshes, with an analysis of the final controllers (d4rk rewrites clips and materials).
        // Objects d4rk merged lose their identity, so an avatar with excluded objects keeps its meshes as d4rk left them.
        // Material slots an animation swaps are not renumbered here (no rewriter for the committed clips), so those renderers keep
        // their slots.
        private static System.Collections.Generic.List<string> CleanAfterD4rk(GameObject avatar, VRChatPlatformAnimatorBindings bindings, bool trim)
        {
            var notes = new System.Collections.Generic.List<string>();
            if (Exclusions.Any(avatar)) { notes.Add("Vertex streams and meshes were left as they are after d4rk's merge: the avatar has excluded objects, which d4rk's merge can hide."); return notes; }
            var clones = new CloneContext(bindings);
            // The avatar's playable layers and the controllers of its other Animators, read once for the analysis and the late merge.
            var innate = bindings.GetInnateControllers(avatar).ToList();
            var animators = avatar.GetComponentsInChildren<Animator>(true).Where(a => a && a.gameObject != avatar && a.runtimeAnimatorController).ToList();
            var entries = innate.Where(e => e.Item2)
                .Select(e => new System.Collections.Generic.KeyValuePair<object, VirtualAnimatorController>(e.Item1, clones.Clone(e.Item2)))
                .Concat(animators.Select(a => new System.Collections.Generic.KeyValuePair<object, VirtualAnimatorController>(a, clones.Clone(a.runtimeAnimatorController))))
                .ToList();
            var analysis = AvatarAnalysis.Build(avatar, entries);
            // N5 late: d4rk's merge leaves groups Arclight could not see before it ran. Run the skinned merger again
            // with no animation rewriter for renderers it refuses, and only where the host mesh lives in a build-owned
            // asset (the merged mesh is saved beside it). Animated renderers keep their existing handling.
            var realControllers = innate.Select(e => e.Item2).OfType<AnimatorController>()
                .Concat(animators.Select(a => a.runtimeAnimatorController).OfType<AnimatorController>())
                .Where(c => c && AssetDatabase.Contains(c) && BuildOwnership.IsBuildOwned(c)).Distinct().ToArray();
            var lateClips = realControllers.SelectMany(AnimationClipDeduplicator.AllClips)
                .Where(c => c && AssetDatabase.Contains(c) && BuildOwnership.IsBuildOwned(c))
                .Select(c => (avatar.transform, c)).ToList();
            var lateMasks = realControllers.SelectMany(c => c.layers).Select(l => l.avatarMask)
                .Where(m => m && AssetDatabase.Contains(m) && BuildOwnership.IsBuildOwned(m))
                .Distinct().Select(m => (avatar.transform, m)).ToList();
            var lateRewriter = AnimationRewriter.For(lateClips, lateMasks);
            var lateMerge = SkinnedMeshMerger.Run(analysis, (a, b) => { }, lateRewriter,
                (source, added) => AssetDatabase.AddObjectToAsset(added, AssetDatabase.GetAssetPath(source)),
                mesh => mesh && AssetDatabase.Contains(mesh) && BuildOwnership.IsBuildOwned(mesh));
            if (lateMerge.Merged > 0)
            {
                analysis.RescanReferences();
                notes.Add($"Merged {OptimizationLog.Plural(lateMerge.Merged, "skinned mesh", "skinned meshes")} that survived the build's optimizers.");
            }
            // NDMF has already saved the build's assets, and the SDK saves the avatar as a prefab for upload, so a mesh made here
            // must be saved too or the upload loses it: each copy goes into its source mesh's asset. Only meshes in this build's own
            // containers (NDMF's generated assets, d4rk's TrashBin) qualify, so no source asset (a .asset or an imported model) is
            // ever written to; any other mesh is left alone.
            System.Action<Object, Object> save = (a, b) => AssetDatabase.AddObjectToAsset(b, AssetDatabase.GetAssetPath(a));
            System.Func<Mesh, bool> owned = mesh => AssetDatabase.Contains(mesh) && BuildOwnership.IsBuildOwned(mesh);
            // Slots first, then triangles (which can leave vertices unused), then vertices, streams, and the deltas of removed streams.
            var slots = SubmeshCleaner.Run(analysis, save, null, owned);
            var flat = DegenerateTriangleRemover.Run(analysis, save, owned);
            var vertices = UnusedVertexRemover.Run(analysis, save, owned);
            if (slots.Removed + slots.Merged + flat.Triangles + vertices.Vertices > 0)
                notes.Add($"After d4rk's merge: removed {OptimizationLog.Plural(slots.Removed, "empty or undrawn submesh", "empty or undrawn submeshes")}, merged {OptimizationLog.Plural(slots.Merged, "submesh", "submeshes")} with an identical material, " +
                    $"removed {OptimizationLog.Plural(flat.Triangles, "triangle")} that can never cover a pixel and {OptimizationLog.Plural(vertices.Vertices, "unused or duplicate vertex", "unused or duplicate vertices")}.");
            var result = VertexStreamStripper.Run(analysis, save, afterD4rk: true, eligible: owned);
            if (result.Meshes > 0) notes.Add($"Removed vertex streams no material reads from {OptimizationLog.Plural(result.Meshes, "mesh", "meshes")} after d4rk's merge ({result.Bytes / 1024:N0} KiB).");
            var deltas = BlendShapeDeltaStripper.Run(analysis, save, afterD4rk: true, eligible: owned);
            if (deltas.Frames > 0) notes.Add($"Removed normal and tangent deltas the mesh has no channel for from {OptimizationLog.Plural(deltas.Frames, "blend shape frame")} after d4rk's merge.");
            if (deltas.DroppedFrames > 0) notes.Add($"Removed {OptimizationLog.Plural(deltas.DroppedFrames, "blend shape frame")} that only repeated their neighbours' interpolation, after d4rk's merge.");
            if (trim && MeshPrecisionTrimmer.Summary(MeshPrecisionTrimmer.Run(analysis, save, afterD4rk: true, eligible: owned)) is string trimmed && trimmed.Length > 0) notes.Add(trimmed);
            // Last: every pass above that writes blend shapes stores them apart again.
            if (BlendShapeSharer.Summary(BlendShapeSharer.Run(analysis, save, afterD4rk: true, eligible: owned)) is string shared && shared.Length > 0) notes.Add(shared);
            return notes;
        }
    }
}
