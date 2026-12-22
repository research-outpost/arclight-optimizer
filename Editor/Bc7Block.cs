using Unity.Mathematics;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Decodes one BC7 block to 16 RGBA texels, as the format's specification (and so every GPU) does.
    internal static unsafe class Bc7Block
    {
        // Which end colours each texel uses: one bit per texel with two pairs, two bits with three.
        private static readonly ushort[] Two =
        {
            0xcccc, 0x8888, 0xeeee, 0xecc8, 0xc880, 0xfeec, 0xfec8, 0xec80, 0xc800, 0xffec, 0xfe80, 0xe800, 0xffe8, 0xff00,
            0xfff0, 0xf000, 0xf710, 0x008e, 0x7100, 0x08ce, 0x008c, 0x7310, 0x3100, 0x8cce, 0x088c, 0x3110, 0x6666, 0x366c,
            0x17e8, 0x0ff0, 0x718e, 0x399c, 0xaaaa, 0xf0f0, 0x5a5a, 0x33cc, 0x3c3c, 0x55aa, 0x9696, 0xa55a, 0x73ce, 0x13c8,
            0x324c, 0x3bdc, 0x6996, 0xc33c, 0x9966, 0x0660, 0x0272, 0x04e4, 0x4e40, 0x2720, 0xc936, 0x936c, 0x39c6, 0x639c,
            0x9336, 0x9cc6, 0x817e, 0xe718, 0xccf0, 0x0fcc, 0x7744, 0xee22
        };
        private static readonly uint[] Three =
        {
            0xaa685050, 0x6a5a5040, 0x5a5a4200, 0x5450a0a8, 0xa5a50000, 0xa0a05050, 0x5555a0a0, 0x5a5a5050, 0xaa550000,
            0xaa555500, 0xaaaa5500, 0x90909090, 0x94949494, 0xa4a4a4a4, 0xa9a59450, 0x2a0a4250, 0xa5945040, 0x0a425054,
            0xa5a5a500, 0x55a0a0a0, 0xa8a85454, 0x6a6a4040, 0xa4a45000, 0x1a1a0500, 0x0050a4a4, 0xaaa59090, 0x14696914,
            0x69691400, 0xa08585a0, 0xaa821414, 0x50a4a450, 0x6a5a0200, 0xa9a58000, 0x5090a0a8, 0xa8a09050, 0x24242424,
            0x00aa5500, 0x24924924, 0x24499224, 0x50a50a50, 0x500aa550, 0xaaaa4444, 0x66660000, 0xa5a0a5a0, 0x50a050a0,
            0x69286928, 0x44aaaa44, 0x66666600, 0xaa444444, 0x54a854a8, 0x95809580, 0x96969600, 0xa85454a8, 0x80959580,
            0xaa141414, 0x96960000, 0xaaaa1414, 0xa05050a0, 0xa0a5a5a0, 0x96000000, 0x40804080, 0xa9a8a9a8, 0xaaaaaa44,
            0x2a4a5254
        };
        // The texel of the second (and third) pair whose index is a bit shorter.
        private static readonly byte[] TwoAnchor =
        {
            15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2, 15,
            15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15
        };
        private static readonly byte[] ThreeAnchor =
        {
            3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15, 8, 15, 3, 5,
            6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15, 3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3
        };
        private static readonly byte[] ThreeAnchorLast =
        {
            15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8, 15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
            15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8, 15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8
        };
        private static readonly byte[] Weights = { 0, 21, 43, 64, 0, 9, 18, 27, 37, 46, 55, 64, 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 }; // Of 2, 3 and 4 bits.
        // By mode: pairs, partition bits, rotation bits, index swap bits, colour bits, alpha bits, a low bit per colour, a low bit per pair, index bits, second index bits.
        private static readonly byte[] Modes =
        {
            3, 4, 0, 0, 4, 0, 1, 0, 3, 0,  2, 6, 0, 0, 6, 0, 0, 1, 3, 0,  3, 6, 0, 0, 5, 0, 0, 0, 2, 0,  2, 6, 0, 0, 7, 0, 1, 0, 2, 0,
            1, 0, 2, 1, 5, 6, 0, 0, 2, 3,  1, 0, 2, 0, 7, 8, 0, 0, 2, 2,  1, 0, 0, 0, 7, 7, 1, 0, 4, 0,  2, 6, 0, 0, 5, 5, 1, 0, 2, 0
        };

        private static int Take(ulong low, ulong high, ref int at, int bits)
        {
            if (bits == 0) return 0;
            ulong value = at >= 64 ? high >> at - 64 : at == 0 ? low : low >> at | high << 64 - at;
            at += bits;
            return (int)(value & (1UL << bits) - 1);
        }

        internal static void Decode(ulong low, ulong high, byte* texels)
        {
            int mode = math.tzcnt(low);
            if (mode > 7) { for (int i = 0; i < 64; i++) texels[i] = 0; return; }
            int at = mode + 1, m = mode * 10, pairs = Modes[m], colourBits = Modes[m + 4], alphaBits = Modes[m + 5], indexBits = Modes[m + 8], secondBits = Modes[m + 9];
            int partition = Take(low, high, ref at, Modes[m + 1]), rotation = Take(low, high, ref at, Modes[m + 2]), swap = Take(low, high, ref at, Modes[m + 3]);
            var ends = stackalloc int[24];
            for (int c = 0; c < 3; c++) for (int i = 0; i < pairs * 2; i++) ends[i * 4 + c] = Take(low, high, ref at, colourBits);
            for (int i = 0; i < pairs * 2; i++) ends[i * 4 + 3] = alphaBits > 0 ? Take(low, high, ref at, alphaBits) : 255;
            int shared = Modes[m + 7], lowBits = Modes[m + 6] + shared, bit = 0;
            if (lowBits > 0)
                for (int i = 0; i < pairs * 2; i++)
                {
                    if (shared == 0 || i % 2 == 0) bit = Take(low, high, ref at, 1);
                    for (int c = 0; c < (alphaBits > 0 ? 4 : 3); c++) ends[i * 4 + c] = ends[i * 4 + c] << 1 | bit;
                }
            for (int i = 0; i < pairs * 8; i++)
            {
                int bits = (i % 4 < 3 ? colourBits : alphaBits) + lowBits;
                if (i % 4 == 3 && alphaBits == 0) continue;
                int value = ends[i] << 8 - bits;
                ends[i] = value | value >> bits;
            }
            int second = pairs == 2 ? TwoAnchor[partition] : pairs == 3 ? ThreeAnchor[partition] : -1, third = pairs == 3 ? ThreeAnchorLast[partition] : -1;
            var index = stackalloc int[16];
            for (int i = 0; i < 16; i++) index[i] = Take(low, high, ref at, i == 0 || i == second || i == third ? indexBits - 1 : indexBits);
            for (int i = 0; i < 16; i++)
            {
                int first = Weights[(1 << indexBits) - 4 + index[i]], other = secondBits == 0 ? first : Weights[(1 << secondBits) - 4 + Take(low, high, ref at, i == 0 ? secondBits - 1 : secondBits)];
                int colour = swap == 0 ? first : other, alpha = swap == 0 ? other : first;
                int pair = pairs == 1 ? 0 : pairs == 2 ? Two[partition] >> i & 1 : (int)(Three[partition] >> i * 2 & 3);
                for (int c = 0; c < 4; c++)
                {
                    int weight = c < 3 ? colour : alpha;
                    texels[i * 4 + c] = (byte)((64 - weight) * ends[pair * 8 + c] + weight * ends[pair * 8 + 4 + c] + 32 >> 6);
                }
                if (rotation == 0) continue;
                byte moved = texels[i * 4 + 3];
                texels[i * 4 + 3] = texels[i * 4 + rotation - 1];
                texels[i * 4 + rotation - 1] = moved;
            }
        }
    }
}
