using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Frames keep normal and tangent deltas even when the mesh has no such channel (typically tangents, after the vertex stream stripper). They
    // change nothing; without them blend shapes take less memory, and vertices with no other delta drop out of Unity's sparse data. Unity already
    // drops all-zero deltas when a frame is added. With d4rk Avatar Optimizer, whose merge fills missing tangents with zeros: only after its merge
    // (afterD4rk, on its final meshes; PostOptimizerMerge).
    internal sealed class BlendShapeDeltaStripper : Pass
    {
        internal sealed class Result { public int Meshes, Frames, DroppedFrames; }

        internal Action<Edit, Result> Tell = (edit, done) =>
        {
            var parts = new List<string>();
            if (done.Frames > 0) parts.Add("removed normal or tangent deltas that move nothing from " + OptimizationLog.Plural(done.Frames, "frame"));
            if (done.DroppedFrames > 0) parts.Add("removed " + OptimizationLog.Plural(done.DroppedFrames, "frame") + " that only repeated their neighbours' interpolation");
            edit.Say("Blend shapes on " + OptimizationLog.Plural(done.Meshes, "mesh", "meshes") + ": " + string.Join("; ", parts) + ".");
        };

        internal override Needs Needs => Needs.Animation | Needs.FinalMeshes;

        internal override void Run(Edit edit)
        {
            var done = new Result();
            // A plain renderer ignores shapes, but one sharing the mesh takes the copy too, so only one ships.
            foreach (var users in edit.Meshes(~Tie.ReadWriteOff).Where(u => u.Key.blendShapeCount > 0 && u.Any(r => r is SkinnedMeshRenderer)))
            {
                var copy = Strip(users.Key, out int frames, out int dropped);
                if (!copy) continue;
                edit.Draw(users, copy);
                done.Meshes++;
                done.Frames += frames;
                done.DroppedFrames += dropped;
            }
            if (done.Meshes > 0) Tell(edit, done);
        }

        // Drops normal and tangent deltas the mesh has no channel for. Null when none change.
        internal static Mesh Strip(Mesh mesh, out int changedFrames, out int droppedFrames)
        {
            changedFrames = 0;
            droppedFrames = 0;
            var stored = MeshCopy.StoredDeltas(mesh);
            if (stored == null) return null;
            bool normals = mesh.HasVertexAttribute(VertexAttribute.Normal), tangents = mesh.HasVertexAttribute(VertexAttribute.Tangent);
            var plan = new List<(string Name, float Weight, Vector3[] Dv, Vector3[] Dn, Vector3[] Dt)>();
            int frame = 0;
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                var frames = new List<(string Name, float Weight, Vector3[] Dv, Vector3[] Dn, Vector3[] Dt)>();
                foreach (var (_, f, dv, dn, dt) in MeshCopy.Frames(mesh, s => s == shape))
                {
                    bool keepNormals = stored[frame].Normals && normals, keepTangents = stored[frame].Tangents && tangents;
                    if (keepNormals != stored[frame].Normals || keepTangents != stored[frame].Tangents) changedFrames++;
                    frame++;
                    frames.Add((mesh.GetBlendShapeName(shape), mesh.GetBlendShapeFrameWeight(shape, f), (Vector3[])dv.Clone(), keepNormals ? (Vector3[])dn.Clone() : null, keepTangents ? (Vector3[])dt.Clone() : null));
                }
                droppedFrames += DropRedundant(frames);
                plan.AddRange(frames);
            }
            if (changedFrames + droppedFrames == 0) return null;
            return MeshCopy.Edited(mesh, copy =>
            {
                copy.ClearBlendShapes();
                foreach (var p in plan) copy.AddBlendShapeFrame(p.Name, p.Weight, p.Dv, p.Dn, p.Dt);
            });
        }

        // Drops interior frames that exactly equal their neighbours' linear interpolation at their weight: Unity interpolates piecewise-linearly in
        // weight, so nothing changes. Exact float equality (the lerp Unity performs); one float step off stays. Returns the number dropped.
        private static int DropRedundant(List<(string Name, float Weight, Vector3[] Dv, Vector3[] Dn, Vector3[] Dt)> frames)
        {
            int dropped = 0;
            for (int i = frames.Count - 2; i >= 1; i--)
            {
                if (!Redundant(frames[i - 1], frames[i], frames[i + 1])) continue;
                frames.RemoveAt(i);
                dropped++;
            }
            return dropped;
        }

        private static bool Redundant((string Name, float Weight, Vector3[] Dv, Vector3[] Dn, Vector3[] Dt) a,
            (string Name, float Weight, Vector3[] Dv, Vector3[] Dn, Vector3[] Dt) mid,
            (string Name, float Weight, Vector3[] Dv, Vector3[] Dn, Vector3[] Dt) b)
        {
            // A repeated or descending weight has no interpolated point.
            if (!(b.Weight > a.Weight) || !(mid.Weight > a.Weight) || !(mid.Weight < b.Weight)) return false;
            float t = (mid.Weight - a.Weight) / (b.Weight - a.Weight);
            return Interpolates(a.Dv, b.Dv, mid.Dv, t) && Interpolates(a.Dn, b.Dn, mid.Dn, t) && Interpolates(a.Dt, b.Dt, mid.Dt, t);
        }

        // Same float arithmetic as Unity: a + (b - a) * t.
        private static bool Interpolates(Vector3[] a, Vector3[] b, Vector3[] mid, float t)
        {
            // A frame without deltas is redundant only when its neighbours have none either: else the surface would deform at its weight.
            if (mid == null) return a == null && b == null;
            if (a == null || b == null) return false;
            for (int i = 0; i < mid.Length; i++)
            {
                if (a[i].x + (b[i].x - a[i].x) * t != mid[i].x || a[i].y + (b[i].y - a[i].y) * t != mid[i].y ||
                    a[i].z + (b[i].z - a[i].z) * t != mid[i].z) return false;
            }
            return true;
        }
    }
}
