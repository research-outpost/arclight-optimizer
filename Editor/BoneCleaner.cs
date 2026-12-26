using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Drops bones no vertex weights above zero (and their bind poses) and zero weight entries. Skinned renderers sharing a mesh take the same pruned
    // copy: used bones depend on the mesh alone, so each drops the same slots of its own list. Not when anything but skinned renderers refers to the
    // mesh, nor when its weights are not Plain (StoredWeights). Not before another optimizer's merge: a pruned bone list changes which bones it
    // merges and so its rounding (measured on an avatar: up to 102/255 on a few silhouette pixels), and it drops them itself.
    internal sealed class BoneCleaner : Pass
    {
        // Then what only these bones kept: PhysBones and constraints first, objects second. Told in one sentence.
        internal static IEnumerable<Pass> Steps()
        {
            int bones = 0, objects = 0;
            var unseen = new UnseenPhysBones.Result();
            yield return new BoneCleaner { Tell = (e, done) => e.Then(() => bones = done) };
            yield return new UnseenPhysBones { Tell = (e, done) => e.Then(() => unseen = done) };
            if (bones + unseen.PhysBones + unseen.Constraints == 0) yield break;
            yield return new UnusedObjectRemover { Tell = (e, done) => e.Then(() => objects = done.GameObjects) };
            yield return new Direct("Unused bones", e =>
            {
                e.Say("Removed " + OptimizationLog.Plural(bones, "unused bone list entry", "unused bone list entries") + " from skinned meshes and " + OptimizationLog.Plural(unseen.PhysBones, "PhysBone") +
                    (unseen.Constraints > 0 ? " and " + OptimizationLog.Plural(unseen.Constraints, "constraint") : "") + " that move nothing visible" + (objects > 0 ? ", then " + OptimizationLog.Plural(objects, "object") + " nothing used any more" : "") + ".");
                return false;
            });
        }

        internal Action<Edit, int> Tell = (edit, bones) => { };

        internal override Needs Needs => Needs.Animation | Needs.FinalMeshes;

        internal override void Run(Edit edit)
        {
            int removed = 0;
            foreach (var users in edit.Meshes(Tie.Particles | Tie.PropertyBlock).Where(u => u.All(r => r is SkinnedMeshRenderer)))
            {
                var mesh = users.Key;
                var renderers = users.Cast<SkinnedMeshRenderer>().ToList();
                int count = mesh.bindposes.Length;
                if (count == 0 || renderers.Any(r => r.bones.Length != count)) continue;
                var copy = Prune(mesh, out var used);
                // A missing bone still draws its vertices while another one in the list exists.
                if (!copy || renderers.Any(r => r.bones.Any(b => b) && !r.bones.Where((b, i) => used[i]).Any(b => b))) continue;
                foreach (var renderer in renderers) edit.Draw(renderer, copy, renderer.bones.Where((bone, i) => used[i]).ToArray());
                removed += used.Count(u => !u);
            }
            if (removed > 0) Tell(edit, removed);
        }

        // Null when every bone has a weight above zero. used: which bones stay.
        private static Mesh Prune(Mesh mesh, out bool[] used)
        {
            var bindposes = mesh.bindposes;
            var perVertex = mesh.GetBonesPerVertex().ToArray();
            var weights = mesh.GetAllBoneWeights().ToArray();
            used = new bool[bindposes.Length];
            foreach (var w in weights) if (w.weight > 0 && w.boneIndex < used.Length) used[w.boneIndex] = true;
            if (used.All(u => u) || !StoredWeights.Plain(mesh)) return null;
            // A vertex weighted to nothing keeps its entries: leave the mesh alone.
            for (int v = 0, w = 0; v < perVertex.Length; w += perVertex[v], v++)
                if (!Enumerable.Range(w, perVertex[v]).Any(i => weights[i].weight > 0)) return null;
            var remap = new int[bindposes.Length];
            int next = 0;
            for (int b = 0; b < bindposes.Length; b++) remap[b] = used[b] ? next++ : -1;

            var newPerVertex = new byte[perVertex.Length];
            var newWeights = new List<BoneWeight1>(weights.Length);
            for (int v = 0, w = 0; v < perVertex.Length; v++)
            {
                byte count = 0;
                for (int i = 0; i < perVertex[v]; i++, w++)
                    if (weights[w].weight > 0) { newWeights.Add(new BoneWeight1 { boneIndex = remap[weights[w].boneIndex], weight = weights[w].weight }); count++; }
                newPerVertex[v] = count;
            }
            var stay = used;
            return MeshCopy.Edited(mesh, edited =>
            {
                using (var a = new Unity.Collections.NativeArray<byte>(newPerVertex, Unity.Collections.Allocator.Temp))
                using (var b = new Unity.Collections.NativeArray<BoneWeight1>(newWeights.ToArray(), Unity.Collections.Allocator.Temp))
                    edited.SetBoneWeights(a, b);
                edited.bindposes = Enumerable.Range(0, bindposes.Length).Where(i => stay[i]).Select(i => bindposes[i]).ToArray();
            });
        }
    }
}
