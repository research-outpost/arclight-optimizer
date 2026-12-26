using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // d4rkAvatarOptimizer rewrites materials and clips, which can make different ones identical, and joins the meshes it merges without welding or
    // dropping anything: what already ran in the NDMF build finds more to do on its result.
    internal static class AfterOthers
    {
        internal const string MeshesKept = "Vertex streams and meshes were left as they are after d4rk's merge: the avatar has excluded objects, which d4rk's merge can hide.";

        internal static Pass Duplicates(SavedControllers saved) => new Direct("Duplicate materials and clips", e =>
        {
            // Materials first: clips that swap between identical materials then become identical themselves.
            int materials = DuplicateMaterialMerger.Merge(saved.Root, saved.All, saved.IsPlatformMotion, BuildOwnership.IsBuildOwned);
            // d4rk's merged-toggle layer joins a lower Direct-tree layer when that is exact (see D4rkLayerFold).
            foreach (var controller in saved.Owned)
                if (D4rkLayerFold.Run(controller, saved.All, BuildOwnership.IsBuildOwned, e.Settings.KeepMmdShapes ? AnimatorLayerMerger.MmdLayers : 1) is string into)
                    e.Say($"Moved d4rk's merged layer into the \"{into}\" blend tree in {controller.name} (one animator layer fewer).");
            int clips = AnimationClipDeduplicator.MergeCommitted(saved.Owned, saved.IsPlatformMotion, BuildOwnership.IsBuildOwned), foreign = saved.All.Length - saved.Owned.Length;
            if (materials + clips + foreign > 0)
                e.Say($"Merged {OptimizationLog.Plural(materials, "duplicate material")} and {OptimizationLog.Plural(clips, "duplicate animation clip")}" +
                    (foreign > 0 ? $"; {OptimizationLog.Plural(foreign, "controller")} skipped as source assets." : "."));
            return true;
        }, Needs.Nothing, s => s.MergeDuplicates);

        internal static Pass Clips(SavedControllers saved) => new Direct("Clip cleanup", e =>
        {
            // VRCFury that has not built yet can still add objects, readers and clips: no proof from the animation is sound. Built, it has finished;
            // not building this run, the authored animation is final: safe to clean either way.
            if (RivalState.Of(saved.Root).AnimationIncomplete)
            {
                e.Say(ReportStops.Prefix + "Clip cleanup skipped: VRCFury had not built this avatar when the late stage ran.");
                return false;
            }
            // After merging, so each kept clip is reduced once.
            var clips = saved.Owned.SelectMany(AnimationClipDeduplicator.AllClips).Where(clip => clip && !saved.IsPlatformMotion(clip) && BuildOwnership.IsBuildOwned(clip)).ToList();
            // Clips another Animator on the avatar also plays read their paths from that Animator's object.
            var animators = saved.Root.GetComponentsInChildren<Animator>(true).Where(a => a && a.runtimeAnimatorController).ToList();
            var elsewhere = new HashSet<AnimationClip>(animators.Where(a => a.gameObject != saved.Root).SelectMany(a => a.runtimeAnimatorController.animationClips));
            // Every renderer any animation swaps a mesh onto, from any controller, Animator or legacy clip.
            var meshSwapped = new HashSet<Transform>();
            var paths = new PathCache(); // Walks the same path under the same owner once.
            void Swaps(Transform owner, IEnumerable<AnimationClip> source)
            {
                foreach (var clip in source.Where(c => c))
                    foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName == "m_Mesh"))
                        meshSwapped.UnionWith(paths.Resolve(owner, binding.path));
            }
            Swaps(saved.Root.transform, saved.All.SelectMany(c => c.animationClips));
            Swaps(saved.Root.transform, OtherControllers.Of(saved.Root).SelectMany(c => c.animationClips));
            foreach (var animator in animators) Swaps(animator.transform, animator.runtimeAnimatorController.animationClips);
            foreach (var animation in saved.Root.GetComponentsInChildren<Animation>(true)) Swaps(animation.transform, AnimationUtility.GetAnimationClips(animation.gameObject));
            int goals = UnreadGoalRemover.Remove(clips, saved.Root, saved.All, elsewhere);
            if (goals > 0) e.Say($"Removed {OptimizationLog.Plural(goals, "hand and foot IK curve")} no animator on the avatar uses.");
            int curves = AnimationKeyReducer.RemoveDead(clips, saved.Root.transform, elsewhere, meshSwapped);
            int keys = AnimationKeyReducer.Reduce(clips);
            int events = AnimationKeyReducer.RemoveEvents(clips, saved.Root);
            if (keys + curves + events > 0)
            {
                e.Say($"Removed {OptimizationLog.Plural(curves, "animation curve that drives", "animation curves that drive")} nothing, {OptimizationLog.Plural(keys, "redundant animation key")} and {OptimizationLog.Plural(events, "animation event")} no component can receive.");
                // Clips that differed only in those keys, curves or events are identical now.
                int same = e.Settings.MergeDuplicates ? AnimationClipDeduplicator.MergeCommitted(saved.Owned, saved.IsPlatformMotion, BuildOwnership.IsBuildOwned) : 0;
                if (same > 0) e.Say($"Merged {OptimizationLog.Plural(same, "animation clip")} that became identical once redundant keys, curves or events were removed.");
            }
            if (e.Settings.ThinDances)
            {
                // Clips another Animator plays move a rig with joints of its own.
                int thinned = saved.Root.TryGetComponent(out Animator own) ? DanceThinner.Thin(clips.Where(clip => !elsewhere.Contains(clip)), own.avatar) : 0;
                if (thinned > 0) e.Say($"Thin Dances: removed {OptimizationLog.Plural(thinned, "animation key")} the movement passes through anyway.");
                else e.Nothing("Thin Dances");
            }
            // A controller a clip swaps in can hold a Layer Control nobody has seen.
            int layers = saved.All.SelectMany(c => c.animationClips).Where(c => c).Distinct().Any(OtherControllers.Swaps) ? 0 : AnimatorLayerMerger.RemoveInertWeightZeroCommitted(saved.Owned, saved.All.OfType<AnimatorController>().Concat(OtherControllers.Of(saved.Root).Select(OtherControllers.Base)), e.Settings.KeepMmdShapes ? saved.Fx : null);
            if (layers > 0) e.Say($"Removed {OptimizationLog.Plural(layers, "never-raised weight-0 animator layer")} left after the build's optimizers.");
            return true;
        }, Needs.Nothing, s => s.Animations);

        // d4rk's merge leaves groups Arclight could not see before: the skinned merger runs again, only where the host mesh lives in a build-owned
        // asset (the merged mesh is saved beside it).
        internal static Pass Merge(SavedControllers saved, Action<Object, Object> save) => new Direct(nameof(SkinnedMeshMerger), e =>
        {
            if (saved.PlayedTwice(typeof(SkinnedMeshRenderer))) return false;
            var done = SkinnedMeshMerger.Run(e.Avatar, (a, b) => { }, saved.Curves(), save, SavedControllers.BuildAsset);
            AnalyzerBuildNotes.SkinnedWhyNot = done.WhyNot; // Judged on what the other optimizer left: that is what ships.
            if (done.Merged > 0) e.Say($"Merged {OptimizationLog.Plural(done.Merged, "skinned mesh", "skinned meshes")} that survived the build's optimizers.");
            return done.Changed;
        });

        // Slots, then triangles (can leave vertices unused), then vertices, told in one sentence. Slots an animation swaps are not renumbered here:
        // those renderers keep theirs.
        internal static IEnumerable<Pass> Meshes()
        {
            var slots = new SubmeshCleaner.Result();
            var flat = new DegenerateTriangleRemover.Result();
            var vertices = new UnusedVertexRemover.Result();
            yield return new SubmeshCleaner { KeepAnimatedSlots = true, Tell = (e, done) => e.Then(() => slots = done) };
            yield return new DegenerateTriangleRemover { Tell = (e, done) => e.Then(() => flat = done) };
            yield return new UnusedVertexRemover { Tell = (e, done) => e.Then(() => vertices = done) };
            yield return new Direct("Mesh cleanup", e =>
            {
                if (slots.Removed + slots.Merged + flat.Triangles + vertices.Vertices > 0)
                    e.Say($"After d4rk's merge: removed {OptimizationLog.Plural(slots.Removed, "empty or undrawn submesh", "empty or undrawn submeshes")}, merged {OptimizationLog.Plural(slots.Merged, "submesh", "submeshes")} with an identical material, " +
                        $"removed {OptimizationLog.Plural(flat.Triangles, "triangle")} that can never cover a pixel and {OptimizationLog.Plural(vertices.Vertices, "unused or duplicate vertex", "unused or duplicate vertices")}.");
                return false;
            });
        }

        internal static Pass Streams() => new VertexStreamStripper
        {
            Tell = (e, done) => e.Say($"Removed vertex streams no material reads from {OptimizationLog.Plural(done.Meshes, "mesh", "meshes")} after d4rk's merge ({done.Bytes / 1024:N0} KiB)."),
        };

        internal static Pass Deltas() => new BlendShapeDeltaStripper
        {
            Tell = (e, done) =>
            {
                if (done.Frames > 0) e.Say($"Removed normal and tangent deltas the mesh has no channel for from {OptimizationLog.Plural(done.Frames, "blend shape frame")} after d4rk's merge.");
                if (done.DroppedFrames > 0) e.Say($"Removed {OptimizationLog.Plural(done.DroppedFrames, "blend shape frame")} that only repeated their neighbours' interpolation, after d4rk's merge.");
            },
        };

        // d4rk has finished reading and writing meshes: its final meshes and NDMF's can drop their CPU copy.
        internal static Pass Unreadable(GameObject root) => new Direct(nameof(MeshReadWrite), e =>
        {
            int unreadable = MeshReadWrite.Run(root, afterD4rk: true, eligible: SavedControllers.BuildAsset);
            if (unreadable > 0) e.Say("Turned off Read/Write on " + OptimizationLog.Plural(unreadable, "mesh", "meshes") + " after d4rk's merge, so the avatar does not keep a second copy of " + (unreadable == 1 ? "it" : "them") + " in memory.");
            return false;
        }, Needs.Nothing);
    }
}
