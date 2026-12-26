using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Every pass in the order it runs, with the reason for its place; when it stands down is in the pass (On, Needs). To try another order, move a
    // line. A pass listed again runs only when something changed since it last ran.
    internal static class Order
    {
        // Among NDMF's passes, before the textures are made: what goes or merges here is never scanned, generated, measured or uploaded.
        internal static IEnumerable<Pass> BeforeTextures(BuildContext ctx, MeshAndAudioOptimizer.Result totals)
        {
            yield return new ProbeAnchorUnifier();          // First: anchors it frees can go, and meshes that differ only by anchor can merge.
            yield return ConstraintConverter.Step();
            yield return new UnusedObjectRemover("that can never be seen, heard or used"); // Early: less to read and fewer references to respect for everything after it.
            yield return WriteDefaultsEvener.Step(ctx);      // After Modular Avatar merged its animators and the sweep left less to give back; before everything that reads how states write.
            yield return AnimatorCleanup.Step(ctx);          // After the sweep: a layer animating only what is gone can go.
            yield return new UnusedObjectRemover("nothing used once the animator and physics cleanup ran"); // Again, for what the layers, receivers and colliders held.
            yield return new CookieMerger();                // Anywhere here: only lights name cookies.
            yield return new StaleTextureCleaner();      // After the layers, whose clips say what can switch on; before the merges: leftovers make equal materials differ.
            yield return new BlendShapeFreezer { Tell = (e, done) => e.Then(() => totals.Add(done)) };     // Before the merge: a merged mesh carries every shape of its members.
            yield return new BoundsUnifier();               // After the passes that remove hidden meshes and bake shapes, which need no room in the box; before the merge, which needs equal bounds.
            yield return SkinnedMeshMerger.Step(ctx, totals); // Before everything below, which then works on one mesh instead of many.
            yield return MaterialHints.Step();               // Before the textures are replaced: it names the source files.
            yield return new BlendShapeMerger();         // After the merge: shapes of different meshes now share one.
            foreach (var pass in BoneCleaner.Steps()) yield return pass;
            yield return new BoneMerger();                  // After it: it takes only bones without children.
            yield return new EndBoneReplacer();             // After it: it leaves chain ends that no mesh is skinned to.
            yield return new ContainerFlattener();
            yield return new RigidAccessoryConverter();     // After the bones: what is left on a single one needs no skinning.
            yield return new StaticMeshMerger();            // After it: it makes plain meshes.
            yield return new HiddenPhysBones();          // After everything that changes which renderer draws which bone.
            yield return new DegenerateTriangleRemover();   // First on the final meshes: less left for all of the next.
            yield return new TransparentTriangleRemover();  // Reads the source textures.
            yield return new SubmeshCleaner();           // After both: they can empty a submesh.
            yield return new UnusedVertexRemover();         // After all three: they leave vertices nothing uses.
            yield return MeshAndAudioOptimizer.Step(totals); // Before the streams: which a mesh needs depends on all its materials, so equal meshes could end up different.
            yield return new VertexStreamStripper { Tell = (e, done) => e.Then(() => totals.Add(done)) }; // Told with the other mesh savings.
            yield return new BlendShapeDeltaStripper(); // After it: the deltas of a stream that is gone move nothing.
            yield return new UnusedVertexRemover { Tell = UnusedVertexRemover.TellAgain }; // Only a stream or a delta may have told two vertices apart.
            yield return new ParticleUpperBound();
            yield return new UnusedObjectRemover("nothing used once the meshes and particles were done"); // Last, for what all of these held.
        }

        // On the textures that ship.
        internal static IEnumerable<Pass> AfterTextures(BuildContext ctx, SubstitutionState state)
        {
            yield return TextureCropper.Step(ctx, state);
            yield return MenuIconMerger.Step();              // After the crop: an icon can share a texture that ships.
            yield return TextureSizeCapPass.Step(state.Replaced); // After the crop: it cuts full-size pixels, and can bring a texture under the cap by itself.
            yield return TextureShrinker.Step(ctx, state.Replaced);
            yield return TextureRepacker.Step(ctx, state.Replaced); // After the shrinker: moving the parts changes which texels it compares.
            yield return TextureCompactor.Step(ctx, state.Replaced); // Last: it rewrites the blocks that ship.
            yield return TextureCompactor.Clearing(ctx, state.Replaced); // Instead of it when that is off.
            yield return new MeshPrecisionTrimmer(); // After everything that compares UVs, vertices or weights exactly.
            yield return new BlendShapeSharer(); // Last to write blend shapes: writing one stores it apart again.
        }

        // After every other optimizer, on what it left repeated or unused. meshes: another one merged meshes, and the user excluded nothing.
        internal static IEnumerable<Pass> Late(SavedControllers saved, Action<Object, Object> save, bool meshes)
        {
            yield return AfterOthers.Duplicates(saved);
            yield return AfterOthers.Clips(saved);
            if (!meshes) yield break;
            yield return AfterOthers.Merge(saved, save);       // The other tool can leave meshes together that only now match.
            foreach (var pass in AfterOthers.Meshes()) yield return pass;
            yield return AfterOthers.Streams();
            yield return AfterOthers.Deltas();             // After it: the deltas of a stream that is gone move nothing.
            yield return new MeshPrecisionTrimmer();
            yield return new BlendShapeSharer();              // After every pass that writes blend shapes: writing one stores it apart again.
            yield return AfterOthers.Unreadable(saved.Root);   // Last: nothing reads the meshes any more.
        }

        // Once nothing reads the meshes any more.
        internal static IEnumerable<Pass> Last(GameObject root, ICollection<Mesh> sourceMeshes) { yield return MeshReadWrite.Step(root, sourceMeshes); }
    }
}
