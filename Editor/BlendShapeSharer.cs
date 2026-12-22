using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Stores blend shape deltas that repeat only once. A mesh keeps one list of deltas, and each blend shape frame names a range
    // of it, so frames may share a range:
    //  - a frame with exactly the deltas of another names the same range;
    //  - a frame whose deltas are all part of a larger one (a left-eye blink inside the two-eye blink) names a part of the larger
    //    one's range. Several such parts fit side by side, and a part can hold parts of its own.
    // Every frame still reads exactly its own deltas, compared bit for bit, and the finished copy is read back and compared.
    // Shape names, order, frames and weights stay. PC only: shared ranges were never run on a Quest device. Any later pass that
    // adds blend shape frames stores them apart again, so this runs last, after a later optimizer's merge (PostOptimizerMerge).
    internal static class BlendShapeSharer
    {
        internal sealed class Result { public int Meshes, Frames; public long Bytes; }

        private const int DeltaBytes = 40; // Position, normal and tangent deltas and the vertex index.
        private const long MinimumBytes = 64 * 1024; // Less is not worth another mesh copy.

        internal static Result Run(AvatarAnalysis analysis, Action<Object, Object> register, bool afterD4rk = false, Func<Mesh, bool> eligible = null)
        {
            var result = new Result();
            if (!GeneratedTargetValidator.IsStandalone || !analysis.Complete || !afterD4rk && RivalState.Of(analysis.Root).StructureChanges) return result;
            foreach (var group in MeshUsers.Rebuildable(analysis, eligible).Where(g => g.Key.blendShapeCount > 1).ToList())
            {
                var copy = Share(group.Key, out int frames, out long saved);
                if (!copy) continue;
                register(group.Key, copy);
                MeshUsers.Assign(group, copy);
                result.Meshes++;
                result.Frames += frames;
                result.Bytes += saved * DeltaBytes;
            }
            return result;
        }

        internal static string Summary(Result result) => result.Meshes == 0 ? "" :
            "Stored repeated blend shape data once on " + OptimizationLog.Plural(result.Meshes, "mesh", "meshes") + ": " + OptimizationLog.Plural(result.Frames, "shape shares", "shapes share") +
            " another's data (" + (result.Bytes / 1048576f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MiB less mesh memory).";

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

        // A copy of the mesh with shared ranges, or null when too little repeats or the copy did not come out the same.
        // sharing: frames that name another's data; saved: deltas no longer stored.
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

            // Each frame that is part of no other is one segment: its parts first, side by side, then the rest of its deltas.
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

            var copy = Object.Instantiate(mesh);
            copy.name = mesh.name;
            if (Write(mesh, copy, order, f => first[same[f]], frames) && Same(mesh, copy)) { copy.bounds = mesh.bounds; return copy; }
            Object.DestroyImmediate(copy);
            return null;
        }

        // Every frame's deltas that move, turn or bend something, by vertex.
        private static List<Delta[]> Read(Mesh mesh)
        {
            int count = mesh.vertexCount;
            Vector3[] dv = new Vector3[count], dn = new Vector3[count], dt = new Vector3[count];
            var frames = new List<Delta[]>();
            var deltas = new List<Delta>();
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
                for (int f = 0; f < mesh.GetBlendShapeFrameCount(shape); f++)
                {
                    mesh.GetBlendShapeFrameVertices(shape, f, dv, dn, dt);
                    deltas.Clear();
                    for (int v = 0; v < count; v++)
                        if (!Zero(dv[v]) || !Zero(dn[v]) || !Zero(dt[v])) deltas.Add(new Delta { Index = v, Position = dv[v], Normal = dn[v], Tangent = dt[v] });
                    frames.Add(deltas.ToArray());
                }
            return frames;
        }

        private static bool Zero(Vector3 v) => v.x == 0 && v.y == 0 && v.z == 0; // Exact: Unity's == allows a small error.

        // The first frame with exactly the same deltas, for each frame (itself when there is none).
        private static int[] Identical(List<Delta[]> frames)
        {
            var same = new int[frames.Count];
            var firsts = new Dictionary<ulong, List<int>>();
            for (int f = 0; f < frames.Count; f++)
            {
                ulong h = (ulong)frames[f].Length;
                foreach (var d in frames[f]) h = (h ^ d.Hash()) * 1099511628211;
                if (!firsts.TryGetValue(h, out var candidates)) firsts[h] = candidates = new List<int>();
                int match = candidates.FindIndex(c => frames[c].Length == frames[f].Length && Contains(frames[c], frames[f], null));
                same[f] = match >= 0 ? candidates[match] : f;
                if (match < 0) candidates.Add(f);
            }
            return same;
        }

        // For each distinct frame, the smallest larger frame that holds all its deltas and still has them free, or -1. Larger
        // frames choose first, since every frame placed inside another saves its own size.
        private static int[] Parents(List<Delta[]> frames, List<int> distinct)
        {
            var parent = Enumerable.Repeat(-1, frames.Count).ToArray();
            // Which frames hold a given delta: a frame can only be part of one that holds its first.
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

        // Whether every delta of part is in whole, on a vertex not in used.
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

        // Stores the deltas as temporary shapes (writing hundreds of thousands of them property by property takes minutes), then
        // puts the original shapes back with their new ranges. A stored range has no order of its own: a temporary shape holds
        // its vertices in ascending order, so it ends wherever the next delta's vertex is not a higher one.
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

        private static bool Same(Mesh a, Mesh b)
        {
            if (a.blendShapeCount != b.blendShapeCount || MeshAndAudioOptimizer.MeshShape(a) != MeshAndAudioOptimizer.MeshShape(b) ||
                !BlendShapeDeltaStripper.StoredDeltas(a).SequenceEqual(BlendShapeDeltaStripper.StoredDeltas(b))) return false;
            int count = a.vertexCount;
            Vector3[] av = new Vector3[count], an = new Vector3[count], at = new Vector3[count], bv = new Vector3[count], bn = new Vector3[count], bt = new Vector3[count];
            for (int s = 0; s < a.blendShapeCount; s++)
            {
                if (a.GetBlendShapeName(s) != b.GetBlendShapeName(s) || a.GetBlendShapeFrameCount(s) != b.GetBlendShapeFrameCount(s)) return false;
                for (int f = 0; f < a.GetBlendShapeFrameCount(s); f++)
                {
                    if (a.GetBlendShapeFrameWeight(s, f) != b.GetBlendShapeFrameWeight(s, f)) return false;
                    a.GetBlendShapeFrameVertices(s, f, av, an, at);
                    b.GetBlendShapeFrameVertices(s, f, bv, bn, bt);
                    for (int v = 0; v < count; v++) if (!av[v].Equals(bv[v]) || !an[v].Equals(bn[v]) || !at[v].Equals(bt[v])) return false;
                }
            }
            return true;
        }
    }
}
