using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Stores repeated blend shape deltas once. A mesh keeps one list of deltas and each frame names a range of it, so frames may share:
    // - a frame with exactly another's deltas names the same range;
    // - a frame whose deltas are all part of a larger one (a left-eye blink in the two-eye blink) names a part of that range. Several fit side by
    //   side, and a part can hold parts.
    // Each frame's deltas stay bit for bit; the finished copy is read back and compared. Shape names, order, frames and weights stay. PC only: shared
    // ranges were never run on a Quest device. A later pass that adds blend shape frames stores them apart again: runs last, after a later
    // optimizer's merge (PostOptimizerMerge).
    internal sealed class BlendShapeSharer : Pass
    {
        private const int DeltaBytes = 40; // Position, normal and tangent deltas and the vertex index.
        private const long MinimumBytes = 64 * 1024; // Less is not worth another mesh copy.

        internal override Needs Needs => Needs.Animation | Needs.FinalMeshes;
        internal override bool On(Settings settings) => base.On(settings) && GeneratedTargetValidator.IsStandalone;

        internal override void Run(Edit edit)
        {
            int meshes = 0, frames = 0;
            long bytes = 0;
            foreach (var users in edit.Meshes(Tie.MeshSwap | Tie.PropertyBlock).Where(u => u.Key.blendShapeCount > 1))
            {
                var copy = Share(users.Key, out int sharing, out long saved);
                if (!copy) continue;
                edit.Draw(users, copy);
                meshes++;
                frames += sharing;
                bytes += saved * DeltaBytes;
            }
            if (meshes == 0) return;
            edit.Saved("Meshes", bytes, OptimizationLog.Plural(frames, "repeated blend shape") + " stored once");
            edit.Say("Stored repeated blend shape data once on " + OptimizationLog.Plural(meshes, "mesh", "meshes") + ": " + OptimizationLog.Plural(frames, "shape shares", "shapes share") +
                " another's data (" + (bytes / 1048576f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MiB less mesh memory).");
        }

        private struct Delta
        {
            public int Index;
            public Vector3 Position, Normal, Tangent;
            internal bool Same(in Delta other) => Index == other.Index && Position.Equals(other.Position) && Normal.Equals(other.Normal) && Tangent.Equals(other.Tangent);

            internal ulong Hash()
            {
                ulong h = 14695981039346656037 ^ (uint)Index;
                void Add(Vector3 v) { for (int i = 0; i < 3; i++) h = (h ^ (uint)BitConverter.SingleToInt32Bits(v[i] + 0f)) * 1099511628211; } // + 0f: -0 equals 0.
                Add(Position); Add(Normal); Add(Tangent);
                return h;
            }
        }

        // Null: too little repeats, or the copy came out different. sharing: frames that name another's data; saved: number of deltas no longer
        // stored.
        internal static Mesh Share(Mesh mesh, out int sharing, out long saved)
        {
            sharing = 0;
            saved = 0;
            var frames = Read(mesh);
            var same = Identical(frames);
            var distinct = Enumerable.Range(0, frames.Count).Where(f => same[f] == f && frames[f].Length > 0).ToList();
            var parent = Parents(frames, distinct);
            for (int f = 0; f < frames.Count; f++)
                if (frames[f].Length > 0 && (same[f] != f || parent[f] >= 0)) { sharing++; saved += frames[f].Length; }
            if (saved * DeltaBytes < MinimumBytes) return null;

            // A frame that is part of no other is one segment: its parts first, side by side, then the rest.
            var children = distinct.Where(f => parent[f] >= 0).ToLookup(f => parent[f]);
            var first = new int[frames.Count];
            var order = new List<Delta>();
            void Place(int f)
            {
                first[f] = order.Count;
                var placed = new HashSet<int>();
                foreach (int child in children[f]) { Place(child); foreach (var d in frames[child]) placed.Add(d.Index); }
                foreach (var d in frames[f]) if (!placed.Contains(d.Index)) order.Add(d);
            }
            foreach (int f in distinct) if (parent[f] < 0) Place(f);

            bool written = false;
            var copy = MeshCopy.Edited(mesh, c => written = Write(mesh, c, order, f => first[same[f]], frames));
            if (written && MeshCopy.Shape(mesh) == MeshCopy.Shape(copy) && MeshCopy.StoredDeltas(mesh).SequenceEqual(MeshCopy.StoredDeltas(copy)) && MeshCopy.SameShapes(mesh, copy)) return copy;
            Object.DestroyImmediate(copy);
            return null;
        }

        // Per frame, deltas that move, turn or bend something, by vertex.
        private static List<Delta[]> Read(Mesh mesh)
        {
            var frames = new List<Delta[]>();
            var deltas = new List<Delta>();
            foreach (var (_, _, dv, dn, dt) in MeshCopy.Frames(mesh))
            {
                deltas.Clear();
                for (int v = 0; v < dv.Length; v++)
                    if (!Zero(dv[v]) || !Zero(dn[v]) || !Zero(dt[v])) deltas.Add(new Delta { Index = v, Position = dv[v], Normal = dn[v], Tangent = dt[v] });
                frames.Add(deltas.ToArray());
            }
            return frames;
        }

        private static bool Zero(Vector3 v) => v.x == 0 && v.y == 0 && v.z == 0; // Exact: Unity's == allows a small error.

        // First frame with exactly the same deltas, per frame (itself when none).
        private static int[] Identical(List<Delta[]> frames)
        {
            var same = new int[frames.Count];
            var firsts = new Dictionary<ulong, List<int>>();
            for (int f = 0; f < frames.Count; f++)
            {
                ulong h = (ulong)frames[f].Length;
                foreach (var d in frames[f]) h = (h ^ d.Hash()) * 1099511628211;
                var candidates = firsts.At(h);
                int match = candidates.FindIndex(c => frames[c].Length == frames[f].Length && Contains(frames[c], frames[f], null));
                same[f] = match >= 0 ? candidates[match] : f;
                if (match < 0) candidates.Add(f);
            }
            return same;
        }

        // Per distinct frame: the smallest larger frame that holds all its deltas, still free, or -1. Larger frames choose first: each frame placed
        // inside another saves its own size.
        private static int[] Parents(List<Delta[]> frames, List<int> distinct)
        {
            var parent = Enumerable.Repeat(-1, frames.Count).ToArray();
            // Holders of a given delta: a frame can only be part of one that holds its first.
            var keys = new ulong[distinct.Sum(f => frames[f].Length)];
            var holders = new int[keys.Length];
            int at = 0;
            foreach (int f in distinct) foreach (var d in frames[f]) { keys[at] = d.Hash(); holders[at++] = f; }
            Array.Sort(keys, holders);
            var taken = new Dictionary<int, HashSet<int>>();
            foreach (int f in distinct.OrderByDescending(f => frames[f].Length))
            {
                ulong key = frames[f][0].Hash();
                int low = 0, high = keys.Length;
                while (low < high) { int middle = (low + high) >> 1; if (keys[middle] < key) low = middle + 1; else high = middle; }
                var candidates = new List<int>();
                for (; low < keys.Length && keys[low] == key; low++) if (frames[holders[low]].Length > frames[f].Length) candidates.Add(holders[low]);
                foreach (int c in candidates.Distinct().OrderBy(c => frames[c].Length))
                {
                    taken.TryGetValue(c, out var used);
                    if (!Contains(frames[c], frames[f], used)) continue;
                    parent[f] = c;
                    if (used == null) taken[c] = used = new HashSet<int>();
                    foreach (var d in frames[f]) used.Add(d.Index);
                    break;
                }
            }
            return parent;
        }

        // Every delta of part is in whole, on a vertex not in used.
        private static bool Contains(Delta[] whole, Delta[] part, HashSet<int> used)
        {
            int w = 0;
            foreach (var d in part)
            {
                while (w < whole.Length && whole[w].Index < d.Index) w++;
                if (w == whole.Length || !whole[w].Same(d) || used != null && used.Contains(d.Index)) return false;
            }
            return true;
        }

        // Stores the deltas as temporary shapes (property by property, hundreds of thousands take minutes), then puts the original shapes back with
        // new ranges. A temporary shape holds its vertices in ascending order, so it ends wherever the next delta's vertex is not higher; a stored
        // range has no order of its own.
        private static bool Write(Mesh mesh, Mesh copy, List<Delta> order, Func<int, int> first, List<Delta[]> frames)
        {
            int count = mesh.vertexCount, runs = 0;
            copy.ClearBlendShapes();
            Vector3[] dv = new Vector3[count], dn = new Vector3[count], dt = new Vector3[count];
            for (int start = 0; start < order.Count;)
            {
                int end = start;
                do { var d = order[end]; dv[d.Index] = d.Position; dn[d.Index] = d.Normal; dt[d.Index] = d.Tangent; end++; }
                while (end < order.Count && order[end].Index > order[end - 1].Index);
                copy.AddBlendShapeFrame("run" + runs++, 100, dv, dn, dt);
                for (; start < end; start++) dv[order[start].Index] = dn[order[start].Index] = dt[order[start].Index] = Vector3.zero;
            }
            using (var from = new SerializedObject(mesh))
            using (var to = new SerializedObject(copy))
            {
                var stored = to.FindProperty("m_Shapes.vertices");
                if (stored == null || stored.arraySize != order.Count) return false; // Unity left a delta out as too small.
                foreach (string part in new[] { "m_Shapes.shapes", "m_Shapes.channels", "m_Shapes.fullWeights" })
                {
                    if (!(from.FindProperty(part) is SerializedProperty value)) return false;
                    to.CopyFromSerializedProperty(value);
                }
                var shapes = to.FindProperty("m_Shapes.shapes");
                if (shapes.arraySize != frames.Count) return false;
                for (int f = 0; f < frames.Count; f++)
                {
                    var shape = shapes.GetArrayElementAtIndex(f);
                    shape.FindPropertyRelative("firstVertex").longValue = frames[f].Length == 0 ? 0 : first(f);
                    shape.FindPropertyRelative("vertexCount").longValue = frames[f].Length;
                }
                to.ApplyModifiedPropertiesWithoutUndo();
            }
            return true;
        }
    }
}
