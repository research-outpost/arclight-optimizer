using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Rewrites one mip level's compressed blocks to repeat earlier ones, which the bundle's LZMA stores as a few bits. Each block takes the cheapest
    // by estimated LZMA cost:
    // - an earlier block, whole: nearly free at the last match's distance, so runs of blocks come out as one;
    // - its own first part (end colours) with an earlier block's last part (which texel takes which colour), or the reverse. Behind earlier end
    //   colours the texels are assigned again.
    // Closeness is measured against the source image: the importer's block is itself some way off, and one as near to the source is as good. Allowed
    // error: the importer's block's plus a tenth, and a mean squared error of 0.5 per channel; the average colour may move by about one level (less
    // for BC7, which holds the smooth textures), so no block edge shows. A block opaque or clear throughout stays exactly that.
    // With a bound the block itself is the measure: no channel of any texel moves further from what the importer made, and fully opaque or clear
    // texels stay so. Filtering and smaller mips mix texels, so they keep the bound too.
    // Whole numbers only: every computer makes the same texture.
    internal static unsafe class BlockReuse
    {
        private const int Strip = 64, Window = 4096, Parts = 256, PartsBc7 = 128; // Strip: rows of blocks worked on (and repeating) on their own.
        private const int Literal = 120, SameMatch = 5; // Costs in sixteenths of a bit; Literal: per byte.
        private const int Untrusted = 32; // Mean squared error past which the source is no measure (invisible colour behind clear alpha).

        private enum Kind { Colour, OpaqueColour, Single, Bc7 } // DXT1; DXT5's colour half; DXT5's alpha half and BC4; BC7.

        private struct Code { public ulong Low, High; }

        // Distances, in blocks, LZMA repeats cheaply. Open: of a match that ends right here.
        private struct Matches
        {
            public int Open, A, B, C, D;

            public int Cost(int distance, int bytes)
            {
                if (distance == 0) return bytes * Literal;
                if (distance == Open) return SameMatch;
                if (distance == A) return 96;
                if (distance == B) return 112;
                if (distance == C || distance == D) return 128;
                int log = 31 - math.lzcnt(distance);
                return 160 + log * 16 + ((distance << 4 >> log) & 15);
            }

            public void Use(int distance)
            {
                Open = distance;
                if (distance == 0 || distance == A) return;
                if (distance != B)
                {
                    if (distance != C) D = C;
                    C = B;
                }
                B = A;
                A = distance;
            }
        }

        // blocks: the level's compressed data, rewritten in place. source: its texels as RGBA32; null measures against the blocks. keep: blocks a
        // lookup can reach; null for all. bound: how far a channel may move, in levels of 255; 0 measures against the source.
        internal static void Run(NativeArray<byte> blocks, TextureFormat format, int across, int down, byte[] source, bool[] keep, int bound = 0)
        {
            if (bound > 0) source = null;
            using (var original = new NativeArray<byte>(blocks, Allocator.TempJob))
            using (var texels = new NativeArray<byte>(source ?? Array.Empty<byte>(), Allocator.TempJob))
            using (var reached = new NativeArray<bool>(keep ?? Array.Empty<bool>(), Allocator.TempJob))
                new Job { Original = original, Blocks = blocks, Source = texels, Keep = reached, Format = format, Across = across, Down = down, Bound = bound }
                    .Schedule((down + Strip - 1) / Strip, 1).Complete();
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct Job : IJobParallelFor
        {
            [ReadOnly] public NativeArray<byte> Original, Source;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Blocks;
            [ReadOnly] public NativeArray<bool> Keep;
            public TextureFormat Format;
            public int Across, Down, Bound;

            public void Execute(int strip)
            {
                int first = strip * Strip * Across, last = math.min(first + Strip * Across, Across * Down);
                var matches = new Matches();
                var part = new Part((byte*)Original.GetUnsafeReadOnlyPtr(), (byte*)Blocks.GetUnsafePtr(), Source.Length > 0 ? (byte*)Source.GetUnsafeReadOnlyPtr() : null, Across, first, last - first, Bound);
                var second = part;
                switch (Format)
                {
                    case TextureFormat.DXT1: part.Set(Kind.Colour, 8, 0, 0); break;
                    case TextureFormat.BC4: part.Set(Kind.Single, 8, 0, 0); break;
                    case TextureFormat.BC7: part.Set(Kind.Bc7, 16, 0, 0); break;
                    default: part.Set(Kind.Single, 16, 0, 3); second.Set(Kind.OpaqueColour, 16, 8, 0); break;
                }
                for (int b = first; b < last; b++)
                {
                    if (Keep.Length > 0 && !Keep[b]) { matches.Open = 0; continue; }
                    part.Rewrite(b, ref matches);
                    if (Format == TextureFormat.DXT5) second.Rewrite(b, ref matches);
                }
            }
        }

        // One independently decoded part of every block (DXT5 has two).
        private struct Part
        {
            private readonly byte* original, blocks, source;
            private readonly int across, first, count, bound;
            private NativeArray<int> distinct, heads, tails; // Blocks that repeat no other: whole, in their first part, in their last.
            private NativeArray<byte> decoded; // Texels of each distinct block.
            private int distincts, headCount, tailCount, size, offset, channel;
            private Kind kind;

            // The block at work.
            private fixed byte own[64], target[64], trial[64];
            private fixed int sum[4], slack[4];
            private int ownError, limit, split, flat, bestCost, bestHead, bestTail;
            private Code code, best;
            private Matches before;

            public Part(byte* original, byte* blocks, byte* source, int across, int first, int count, int bound) : this()
            {
                this.original = original; this.blocks = blocks; this.source = source; this.across = across; this.first = first; this.count = count; this.bound = bound;
            }

            // size: bytes between blocks; offset: of this part in the block; channel: where the source keeps a single channel. Lists are made here,
            // not in the constructor: a copied Part would share them, and DXT5's two parts need their own.
            public void Set(Kind kind, int size, int offset, int channel)
            {
                this.kind = kind; this.size = size; this.offset = offset; this.channel = channel;
                distinct = new NativeArray<int>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                heads = new NativeArray<int>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                tails = new NativeArray<int>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                decoded = new NativeArray<byte>(count * 64, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            }

            private Code Read(byte* from, int block)
            {
                byte* at = from + (long)block * size + offset;
                return new Code { Low = *(ulong*)at, High = kind == Kind.Bc7 ? *(ulong*)(at + 8) : 0 };
            }

            public void Rewrite(int block, ref Matches matches)
            {
                fixed (byte* ownTexels = own, goal = target, work = trial)
                {
                    code = Read(original, block);
                    Decode(kind, code, ownTexels);
                    int weight = bound > 0 ? 1 : kind == Kind.Bc7 || kind == Kind.Single ? 10 : 3, channels = kind == Kind.Bc7 ? 4 : kind == Kind.Single ? 1 : 3; // weight: cost of one squared level.
                    Goal(block, goal, ownTexels);
                    ownError = Error(ownTexels, goal);
                    if (ownError > Untrusted * 16 * channels) { UnsafeUtility.MemCpy(goal, ownTexels, 64); ownError = 0; }
                    limit = bound > 0 ? bound * bound * 16 * channels : ownError * 11 / 10 + 8 * channels;
                    Average(goal, ownTexels);
                    flat = End(kind, code, ownTexels);
                    split = Split(kind, code);
                    int bytes = kind == Kind.Bc7 ? 16 : 8;
                    before = matches;
                    best = code;
                    bestHead = bestTail = 0;
                    bestCost = bytes * Literal;

                    byte* known = (byte*)decoded.GetUnsafeReadOnlyPtr();
                    var near = stackalloc int[] { matches.Open, matches.A, matches.B, matches.C, matches.D };
                    for (int i = 0; i < 5; i++)
                    {
                        int from = block - near[i];
                        if (near[i] == 0 || from < first) continue;
                        var earlier = Read(blocks, from);
                        Decode(kind, earlier, work);
                        Try(earlier, work, goal, near[i], near[i], bytes, weight);
                        Halves(earlier, work, goal, near[i], bytes, weight, true, true);
                    }
                    for (int i = distincts - 1, end = math.max(0, distincts - Window); i >= end; i--)
                    {
                        int error = Error(known + i * 64, goal);
                        if (error <= limit) Try(Read(blocks, distinct[i]), known + i * 64, goal, block - distinct[i], block - distinct[i], bytes, weight);
                    }
                    if (bestHead == 0 || bestHead != bestTail)
                    {
                        int parts = kind == Kind.Bc7 ? PartsBc7 : Parts;
                        for (int i = tailCount - 1, tried = 0; i >= 0 && tried < parts; i--) if (Halves(Read(blocks, tails[i]), work, goal, block - tails[i], bytes, weight, false, true)) tried++;
                        for (int i = headCount - 1, tried = 0; i >= 0 && tried < parts; i--) if (Halves(Read(blocks, heads[i]), work, goal, block - heads[i], bytes, weight, true, false)) tried++;
                    }

                    byte* to = blocks + (long)block * size + offset;
                    *(ulong*)to = best.Low;
                    if (kind == Kind.Bc7) *(ulong*)(to + 8) = best.High;
                    matches.Use(bestHead);
                    matches.Use(bestTail);
                    if (bestHead == 0) heads[headCount++] = block;
                    if (bestTail == 0) tails[tailCount++] = block;
                    if (bestHead != 0 && bestHead == bestTail) return;
                    Decode(kind, best, (byte*)decoded.GetUnsafePtr() + distincts * 64);
                    distinct[distincts++] = block;
                }
            }

            // Source texels in Decode's layout; what the format does not store comes from the block.
            private void Goal(int block, byte* goal, byte* ownTexels)
            {
                UnsafeUtility.MemCpy(goal, ownTexels, 64);
                if (source == null) return;
                int column = block % across * 4, row = block / across * 4;
                for (int i = 0; i < 16; i++)
                {
                    byte* texel = source + ((long)(row + i / 4) * across * 4 + column + i % 4) * 4;
                    if (kind == Kind.Single) { goal[i * 4] = texel[channel]; continue; }
                    for (int c = 0; c < (kind == Kind.Bc7 ? 4 : 3); c++) goal[i * 4 + c] = texel[c];
                }
            }

            // Each channel's sum over the block, and how far a replacement's may be from it.
            private void Average(byte* goal, byte* ownTexels)
            {
                for (int c = 0; c < 4; c++)
                {
                    int s = 0, of = 0, squares = 0;
                    for (int i = c; i < 64; i += 4) { s += goal[i]; of += ownTexels[i]; squares += goal[i] * goal[i]; }
                    int spread = (int)math.sqrt((float)(squares * 16 - s * s)); // 16 times the standard deviation.
                    sum[c] = s;
                    slack[c] = math.max(math.min(math.abs(of - s), 64), (kind == Kind.Bc7 ? 12 : 16) + spread / 10);
                }
            }

            private void Try(Code candidate, byte* texels, byte* goal, int head, int tail, int bytes, int weight)
            {
                int error = Error(texels, goal);
                if (error > limit) return;
                var after = before;
                int cost = (error - ownError) * weight + after.Cost(head, split);
                after.Use(head);
                cost += after.Cost(tail, bytes - split);
                if (cost >= bestCost || kind == Kind.OpaqueColour && !ReadAlike(candidate)) return;
                if (bound > 0 && !Within(candidate, texels, goal)) return;
                for (int c = 0; c < 4; c++)
                {
                    int s = 0;
                    for (int i = c; i < 64; i += 4) s += texels[i];
                    if (math.abs(s - sum[c]) > slack[c]) return;
                }
                if (flat >= 0 && End(kind, candidate, texels) != flat) return;
                bestCost = cost;
                best = candidate;
                bestHead = head;
                bestTail = tail;
            }

            // Black and white stay exact, and nothing turns fully clear: next to those a single level can show, as a haze or a hole.
            private bool Within(Code candidate, byte* texels, byte* goal)
            {
                int alpha = kind == Kind.Bc7 ? 3 : kind == Kind.Single && channel == 3 ? 0 : -1; // Where in a texel it is.
                for (int i = 0; i < 64; i++) if (!Kept(goal[i], texels[i], 1, i % 4 == alpha)) return false;
                if (kind == Kind.Bc7) return true; // Every decoder makes the same whole numbers of it.
                // The other formats mix end values to fractions, which decoders round differently. Fractions within the bound stay within it under
                // each of them.
                int* a = stackalloc int[64], b = stackalloc int[64];
                int scale = Exact(kind, code, a);
                Exact(kind, candidate, b);
                for (int i = 0; i < 64; i++) if (!Kept(a[i], b[i], scale, i % 4 == alpha)) return false;
                if (kind == Kind.Single) return true;
                Nvidia(kind, code, a);
                Nvidia(kind, candidate, b);
                for (int i = 0; i < 64; i++) if (!Kept(a[i], b[i], 1, false)) return false;
                return true;
            }

            // was and now in parts of a level: scale parts make one level.
            private bool Kept(int was, int now, int scale, bool alpha) =>
                was == now || math.abs(was - now) <= bound * scale && was != 0 && was != 255 * scale && !(alpha && now == 0);

            // One part from an earlier block, the other from this. False: they do not fit together.
            private bool Halves(Code earlier, byte* work, byte* goal, int distance, int bytes, int weight, bool head, bool tail)
            {
                if (kind == Kind.Bc7 && math.tzcnt(earlier.Low) != math.tzcnt(code.Low)) return false; // Another mode.
                if (tail)
                {
                    var joined = Join(code, earlier);
                    Decode(kind, joined, work);
                    Try(joined, work, goal, 0, distance, bytes, weight);
                }
                if (head)
                {
                    var joined = kind == Kind.Colour || kind == Kind.OpaqueColour ? Assign(earlier, goal) : Join(earlier, code);
                    Decode(kind, joined, work);
                    Try(joined, work, goal, distance, 0, bytes, weight);
                }
                return true;
            }

            private Code Join(Code head, Code tail)
            {
                if (split >= 8)
                {
                    ulong mask = split == 8 ? 0 : (1UL << (split - 8) * 8) - 1;
                    return new Code { Low = head.Low, High = head.High & mask | tail.High & ~mask };
                }
                ulong low = (1UL << split * 8) - 1;
                return new Code { Low = head.Low & low | tail.Low & ~low };
            }

            // The end colours of a block, every texel on the one nearest the goal.
            private Code Assign(Code from, byte* goal)
            {
                var colours = stackalloc int4[4];
                Palette((uint)from.Low, kind == Kind.OpaqueColour, colours);
                uint picks = 0;
                for (int i = 0; i < 16; i++)
                {
                    var texel = new int4(goal[i * 4], goal[i * 4 + 1], goal[i * 4 + 2], goal[i * 4 + 3]);
                    var off = new int4();
                    for (int c = 0; c < 4; c++) { var d = colours[c] - texel; off[c] = math.dot(d, d); }
                    int least = math.cmin(off);
                    picks |= (uint)math.tzcnt(math.bitmask(off == least)) << i * 2;
                }
                return new Code { Low = (uint)from.Low | (ulong)picks << 32 };
            }
        }

        // DXT5 colour always has four colours on a GPU, but Unity's decoder reads it like DXT1, where the fourth of a flat block is black: only make
        // blocks both read the same.
        private static bool ReadAlike(Code code) => (code.Low & 0xffff) > (code.Low >> 16 & 0xffff) || (code.Low >> 32 & code.Low >> 33 & 0x55555555) == 0;

        private static int Error(byte* a, byte* b)
        {
            int sum = 0;
            for (int i = 0; i < 64; i++) { int d = a[i] - b[i]; sum += d * d; }
            return sum;
        }

        // Bytes that say which colours a block has; the rest says where they go. BC7: the first byte with nothing else.
        private static int Split(Kind kind, Code code)
        {
            if (kind == Kind.Single) return 2;
            if (kind != Kind.Bc7) return 4;
            switch (math.tzcnt(code.Low)) { case 0: case 1: return 11; case 2: case 3: case 7: return 12; default: return 8; }
        }

        // 0 or 255 when every texel's alpha (BC4: its one channel) is that, else -1. Before rounding: a card draws a fifth of a level too, and a
        // cutoff of 0.001 lets it through.
        private static int End(Kind kind, Code code, byte* texels)
        {
            if (kind != Kind.Bc7 && kind != Kind.Single) return -1;
            int* values = stackalloc int[64];
            int scale = 1, channel = 3;
            if (kind == Kind.Single) { scale = Exact(kind, code, values); channel = 0; }
            else for (int i = 0; i < 64; i++) values[i] = texels[i];
            int first = values[channel];
            if (first != 0 && first != 255 * scale) return -1;
            for (int i = channel; i < 64; i += 4) if (values[i] != first) return -1;
            return first / scale;
        }

        private static void Palette(uint ends, bool four, int4* colours)
        {
            int a = (int)(ends & 0xffff), b = (int)(ends >> 16);
            var p = new int4(a >> 11 << 3 | a >> 13, a >> 5 << 2 & 255 | a >> 9 & 3, a << 3 & 255 | a >> 2 & 7, four ? 0 : 255);
            var q = new int4(b >> 11 << 3 | b >> 13, b >> 5 << 2 & 255 | b >> 9 & 3, b << 3 & 255 | b >> 2 & 7, four ? 0 : 255);
            colours[0] = p;
            colours[1] = q;
            if (four || a > b) { colours[2] = (2 * p + q + 1) / 3; colours[3] = (p + 2 * q + 1) / 3; }
            else { colours[2] = (p + q) / 2; colours[3] = 0; }
        }

        // Before rounding, times the returned number.
        private static int Exact(Kind kind, Code code, int* texels)
        {
            if (kind == Kind.Single)
            {
                int a = (int)(code.Low & 255), b = (int)(code.Low >> 8 & 255);
                UnsafeUtility.MemClear(texels, 64 * sizeof(int));
                for (int i = 0; i < 16; i++)
                {
                    int pick = (int)(code.Low >> 16 + i * 3 & 7);
                    texels[i * 4] = pick == 0 ? 35 * a : pick == 1 ? 35 * b : a > b ? 5 * ((8 - pick) * a + (pick - 1) * b) :
                        pick == 6 ? 0 : pick == 7 ? 35 * 255 : 7 * ((6 - pick) * a + (pick - 1) * b);
                }
                return 35;
            }
            var colours = stackalloc int4[4];
            Palette((uint)code.Low, kind == Kind.OpaqueColour, colours);
            int4 p = colours[0], q = colours[1];
            if (kind == Kind.OpaqueColour || (code.Low & 0xffff) > (code.Low >> 16 & 0xffff)) { colours[2] = 4 * p + 2 * q; colours[3] = 2 * p + 4 * q; }
            else { colours[2] = 3 * (p + q); colours[3] = 0; }
            colours[0] = 6 * p;
            colours[1] = 6 * q;
            for (int i = 0; i < 16; i++) for (int c = 0; c < 4; c++) texels[i * 4 + c] = colours[(int)(code.Low >> 32 + i * 2 & 3)][c];
            return 6;
        }

        // DXT1/DXT5 colours as NVIDIA cards mix them: from the 5-bit end values with their own weights, up to three levels off the format's
        // definition. Blocks alike by the definition can be further apart there.
        private static void Nvidia(Kind kind, Code code, int* texels)
        {
            int a = (int)(code.Low & 0xffff), b = (int)(code.Low >> 16 & 0xffff);
            bool four = kind == Kind.OpaqueColour || a > b;
            var colours = stackalloc int4[4];
            Palette((uint)code.Low, four, colours);
            int3 p = new int3(a >> 11, colours[0].y, a & 31), q = new int3(b >> 11, colours[1].y, b & 31);
            int Green(int from, int to, int part) => 256 * from + (to - from) / 4 + 128 + (to - from) * part >> 8;
            if (four)
            {
                colours[2] = new int4((2 * p.x + q.x) * 22 / 8, Green(p.y, q.y, 80), (2 * p.z + q.z) * 22 / 8, 0);
                colours[3] = new int4((2 * q.x + p.x) * 22 / 8, Green(q.y, p.y, 80), (2 * q.z + p.z) * 22 / 8, 0);
            }
            else colours[2] = new int4((p.x + q.x) * 33 / 8, Green(p.y, q.y, 128), (p.z + q.z) * 33 / 8, 0);
            for (int i = 0; i < 16; i++) for (int c = 0; c < 4; c++) texels[i * 4 + c] = c == 3 ? 0 : colours[(int)(code.Low >> 32 + i * 2 & 3)][c];
        }

        private static void Decode(Kind kind, Code code, byte* texels)
        {
            if (kind == Kind.Bc7) { Bc7Block.Decode(code.Low, code.High, texels); return; }
            if (kind == Kind.Single)
            {
                var values = stackalloc int[8];
                int a = (int)(code.Low & 255), b = (int)(code.Low >> 8 & 255);
                values[0] = a;
                values[1] = b;
                if (a > b) for (int i = 1; i < 7; i++) values[i + 1] = ((7 - i) * a + i * b + 3) / 7;
                else
                {
                    for (int i = 1; i < 5; i++) values[i + 1] = ((5 - i) * a + i * b + 2) / 5;
                    values[6] = 0;
                    values[7] = 255;
                }
                UnsafeUtility.MemClear(texels, 64);
                for (int i = 0; i < 16; i++) texels[i * 4] = (byte)values[(int)(code.Low >> 16 + i * 3 & 7)];
                return;
            }
            var colours = stackalloc int4[4];
            Palette((uint)code.Low, kind == Kind.OpaqueColour, colours);
            for (int i = 0; i < 16; i++)
            {
                var colour = colours[(int)(code.Low >> 32 + i * 2 & 3)];
                for (int c = 0; c < 4; c++) texels[i * 4 + c] = (byte)colour[c];
            }
        }
    }
}
