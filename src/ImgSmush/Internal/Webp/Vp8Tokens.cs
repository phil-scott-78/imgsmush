// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room VP8 lossy encoder written from RFC 6386 §13. All
// tables (coeff tree, bands, zig-zag, category bases/probs, keyframe mode trees and
// probs) are transcribed from RFC 6386. libwebp / dwebp / ImageSharp are black-box
// oracles only. See LICENSE.

using System.Collections.Generic;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8 DCT-coefficient token model and the keyframe mode trees (RFC 6386 §11, §13).
/// Provides the static tables plus a small tree coder that writes a token through a
/// <see cref="Vp8BoolEncoder"/> using precomputed root-to-leaf bit paths.
/// </summary>
internal static class Vp8Tokens
{
    internal const int Dct0 = 0;
    internal const int DctCat1 = 5;
    internal const int DctCat6 = 10;
    internal const int DctEob = 11;
    internal const int NumTokens = 12;

    /// <summary>The DCT coefficient token tree (RFC 6386 §13.2). Leaves are <c>-token</c>.</summary>
    internal static ReadOnlySpan<sbyte> CoeffTree =>
    [
        -DctEob, 2, -Dct0, 4, -1, 6, 8, 12, -2, 10, -3, -4, 14, 16, -DctCat1, -6, 18, 20, -7, -8, -9, -DctCat6,
    ];

    /// <summary>Coefficient band for each zig-zag position (RFC 6386 §13.3).</summary>
    internal static ReadOnlySpan<byte> CoeffBands => [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];

    /// <summary>Zig-zag scan order (RFC 6386 §13).</summary>
    internal static ReadOnlySpan<byte> ZigZag => [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];

    /// <summary>Base coefficient magnitude for the six "category" tokens (cat1..cat6).</summary>
    internal static ReadOnlySpan<int> CategoryBase => [5, 7, 11, 19, 35, 67];

    /// <summary>Number of extra magnitude bits for each category token.</summary>
    internal static ReadOnlySpan<byte> CategoryExtraBits => [1, 2, 3, 4, 5, 11];

    /// <summary>Per-bit probabilities for each category token's extra bits (RFC 6386 §13.2).</summary>
    internal static readonly byte[][] CategoryProbs =
    {
        new byte[] { 159 },
        new byte[] { 165, 145 },
        new byte[] { 173, 148, 140 },
        new byte[] { 176, 155, 140, 135 },
        new byte[] { 180, 157, 141, 134, 130 },
        new byte[] { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129 },
    };

    /// <summary>Keyframe luma mode tree (RFC 6386 §11.2). Modes: DC/V/H/TM/B_PRED.</summary>
    internal static ReadOnlySpan<sbyte> KfYModeTree => [-4, 2, 4, 6, 0, -1, -2, -3];

    /// <summary>Keyframe luma mode probabilities (RFC 6386 §11.2).</summary>
    internal static ReadOnlySpan<byte> KfYModeProb => [145, 156, 163, 128];

    /// <summary>Keyframe chroma mode tree (RFC 6386 §16.1).</summary>
    internal static ReadOnlySpan<sbyte> KfUvModeTree => [0, 2, -1, 4, -2, -3];

    /// <summary>Keyframe chroma mode probabilities (RFC 6386 §16.1).</summary>
    internal static ReadOnlySpan<byte> KfUvModeProb => [142, 114, 183];

    /// <summary>Number of 4x4 B_PRED sub-block intra modes.</summary>
    internal const int NumBModes = 10;

    /// <summary>Macroblock segment tree (RFC 6386 §10): 4 segments via a 2-level tree, 3 probabilities.</summary>
    internal static ReadOnlySpan<sbyte> MbSegmentTree => [2, 4, 0, -1, -2, -3];

    /// <summary>The B_PRED sub-block mode tree (RFC 6386 §11.2). Leaves are <c>-mode</c> (B_DC_PRED = 0).</summary>
    internal static ReadOnlySpan<sbyte> BModeTree =>
        [0, 2, -1, 4, -2, 6, 8, 12, -3, 10, -5, -6, -4, 14, -7, 16, -8, -9];

    private static readonly (byte Node, byte Bit)[][] CoeffPaths = BuildPaths(CoeffTree, NumTokens);
    private static readonly (byte Node, byte Bit)[][] YModePaths = BuildPaths(KfYModeTree, 5);
    private static readonly (byte Node, byte Bit)[][] UvModePaths = BuildPaths(KfUvModeTree, 4);
    private static readonly (byte Node, byte Bit)[][] BModePaths = BuildPaths(BModeTree, NumBModes);
    private static readonly (byte Node, byte Bit)[][] SegmentPaths = BuildPaths(MbSegmentTree, 4);

    // Entropy cost (in bits) of coding a 0 at each probability p in [1, 256], where p is
    // P(bit == 0) out of 256: Cost0[p] = -log2(p / 256). Coding a 1 at prob p costs the
    // same as coding a 0 at prob (256 - p). Used only by the encoder's rate-distortion
    // estimates; never affects the produced bitstream.
    private static readonly double[] Cost0 = BuildCost0();

    private static double[] BuildCost0()
    {
        var t = new double[257];
        for (int p = 1; p <= 256; p++)
        {
            t[p] = -Math.Log2(p / 256.0);
        }

        return t;
    }

    /// <summary>Estimated cost in bits of coding <paramref name="bit"/> at probability
    /// <paramref name="prob"/> (P(bit==0) out of 256). Rate-distortion estimate only.</summary>
    internal static double BoolCost(int prob, int bit) => bit == 0 ? Cost0[prob] : Cost0[256 - prob];

    /// <summary>Classifies a non-negative coefficient magnitude into a DCT token.</summary>
    /// <param name="magnitude">The absolute coefficient value.</param>
    /// <returns>The token (0..10).</returns>
    internal static int ClassifyToken(int magnitude) => magnitude switch
    {
        0 => 0,
        1 => 1,
        2 => 2,
        3 => 3,
        4 => 4,
        <= 6 => 5,
        <= 10 => 6,
        <= 18 => 7,
        <= 34 => 8,
        <= 66 => 9,
        _ => 10,
    };

    /// <summary>Writes a coefficient token through the coeff tree, optionally skipping the EOB branch.</summary>
    /// <param name="bc">The boolean encoder.</param>
    /// <param name="probs">The 11-entry probability context for this (plane, band, ctx).</param>
    /// <param name="token">The token to write (0..11).</param>
    /// <param name="skipEob">True if the previous token was a zero (start at node 2, no EOB branch).</param>
    internal static void WriteCoeffToken(Vp8BoolEncoder bc, ReadOnlySpan<byte> probs, int token, bool skipEob)
    {
        (byte Node, byte Bit)[] path = CoeffPaths[token];
        int start = skipEob ? 1 : 0; // node 2 is always the second node on every non-EOB path
        for (int k = start; k < path.Length; k++)
        {
            bc.WriteBool(probs[path[k].Node >> 1], path[k].Bit);
        }
    }

    /// <summary>
    /// Estimated cost in bits of coding a coefficient token through the coeff tree,
    /// mirroring <see cref="WriteCoeffToken"/>. Rate-distortion estimate only — keep in
    /// sync with the writer.
    /// </summary>
    internal static double CoeffTokenCost(ReadOnlySpan<byte> probs, int token, bool skipEob)
    {
        (byte Node, byte Bit)[] path = CoeffPaths[token];
        int start = skipEob ? 1 : 0;
        double cost = 0;
        for (int k = start; k < path.Length; k++)
        {
            cost += BoolCost(probs[path[k].Node >> 1], path[k].Bit);
        }

        return cost;
    }

    /// <summary>Estimated cost in bits of signalling the keyframe luma mode (RD estimate only).</summary>
    internal static double YModeCost(int mode) => PathCost(YModePaths[mode], KfYModeProb);

    /// <summary>Estimated cost in bits of signalling the keyframe chroma mode (RD estimate only).</summary>
    internal static double UvModeCost(int mode) => PathCost(UvModePaths[mode], KfUvModeProb);

    private static double PathCost((byte Node, byte Bit)[] path, ReadOnlySpan<byte> probs)
    {
        double cost = 0;
        foreach ((byte node, byte bit) in path)
        {
            cost += BoolCost(probs[node >> 1], bit);
        }

        return cost;
    }

    /// <summary>Writes the keyframe luma intra mode.</summary>
    internal static void WriteYMode(Vp8BoolEncoder bc, int mode) => WritePath(bc, YModePaths[mode], KfYModeProb);

    /// <summary>Writes the keyframe chroma intra mode.</summary>
    internal static void WriteUvMode(Vp8BoolEncoder bc, int mode) => WritePath(bc, UvModePaths[mode], KfUvModeProb);

    /// <summary>
    /// Writes a keyframe 4x4 sub-block mode (RFC 6386 §11.3). The probability array is
    /// selected by the already-coded sub-block modes <paramref name="aboveMode"/> and
    /// <paramref name="leftMode"/> (B_DC_PRED = 0 where a neighbour is absent).
    /// </summary>
    internal static void WriteBMode(Vp8BoolEncoder bc, int aboveMode, int leftMode, int mode)
        => WritePath(bc, BModePaths[mode], BModeProbSlice(aboveMode, leftMode));

    /// <summary>Estimated cost in bits of signalling a sub-block mode under the given context (RD estimate only).</summary>
    internal static double BModeCost(int aboveMode, int leftMode, int mode)
        => PathCost(BModePaths[mode], BModeProbSlice(aboveMode, leftMode));

    /// <summary>Writes a macroblock's segment id (0..3) via the segment tree with the given 3 probabilities.</summary>
    internal static void WriteSegmentId(Vp8BoolEncoder bc, int segmentId, ReadOnlySpan<byte> probs)
        => WritePath(bc, SegmentPaths[segmentId], probs);

    private static ReadOnlySpan<byte> BModeProbSlice(int aboveMode, int leftMode)
        => KfBModeProb.Slice(((aboveMode * NumBModes) + leftMode) * (NumBModes - 1), NumBModes - 1);

    /// <summary>
    /// Keyframe sub-block mode probabilities (RFC 6386 §11.4), the [10 above][10 left][9 node]
    /// array flattened row-major as <c>(above*10 + left)*9 + node</c>. Sum = 77557 (transcription guard).
    /// </summary>
    internal static ReadOnlySpan<byte> KfBModeProb =>
    [
        // above = B_DC_PRED
        231, 120,  48,  89, 115, 113, 120, 152, 112,
        152, 179,  64, 126, 170, 118,  46,  70,  95,
        175,  69, 143,  80,  85,  82,  72, 155, 103,
         56,  58,  10, 171, 218, 189,  17,  13, 152,
        144,  71,  10,  38, 171, 213, 144,  34,  26,
        114,  26,  17, 163,  44, 195,  21,  10, 173,
        121,  24,  80, 195,  26,  62,  44,  64,  85,
        170,  46,  55,  19, 136, 160,  33, 206,  71,
         63,  20,   8, 114, 114, 208,  12,   9, 226,
         81,  40,  11,  96, 182,  84,  29,  16,  36,
        // above = B_TM_PRED
        134, 183,  89, 137,  98, 101, 106, 165, 148,
         72, 187, 100, 130, 157, 111,  32,  75,  80,
         66, 102, 167,  99,  74,  62,  40, 234, 128,
         41,  53,   9, 178, 241, 141,  26,   8, 107,
        104,  79,  12,  27, 217, 255,  87,  17,   7,
         74,  43,  26, 146,  73, 166,  49,  23, 157,
         65,  38, 105, 160,  51,  52,  31, 115, 128,
         87,  68,  71,  44, 114,  51,  15, 186,  23,
         47,  41,  14, 110, 182, 183,  21,  17, 194,
         66,  45,  25, 102, 197, 189,  23,  18,  22,
        // above = B_VE_PRED
         88,  88, 147, 150,  42,  46,  45, 196, 205,
         43,  97, 183, 117,  85,  38,  35, 179,  61,
         39,  53, 200,  87,  26,  21,  43, 232, 171,
         56,  34,  51, 104, 114, 102,  29,  93,  77,
        107,  54,  32,  26,  51,   1,  81,  43,  31,
         39,  28,  85, 171,  58, 165,  90,  98,  64,
         34,  22, 116, 206,  23,  34,  43, 166,  73,
         68,  25, 106,  22,  64, 171,  36, 225, 114,
         34,  19,  21, 102, 132, 188,  16,  76, 124,
         62,  18,  78,  95,  85,  57,  50,  48,  51,
        // above = B_HE_PRED
        193, 101,  35, 159, 215, 111,  89,  46, 111,
         60, 148,  31, 172, 219, 228,  21,  18, 111,
        112, 113,  77,  85, 179, 255,  38, 120, 114,
         40,  42,   1, 196, 245, 209,  10,  25, 109,
        100,  80,   8,  43, 154,   1,  51,  26,  71,
         88,  43,  29, 140, 166, 213,  37,  43, 154,
         61,  63,  30, 155,  67,  45,  68,   1, 209,
        142,  78,  78,  16, 255, 128,  34, 197, 171,
         41,  40,   5, 102, 211, 183,   4,   1, 221,
         51,  50,  17, 168, 209, 192,  23,  25,  82,
        // above = B_LD_PRED
        125,  98,  42,  88, 104,  85, 117, 175,  82,
         95,  84,  53,  89, 128, 100, 113, 101,  45,
         75,  79, 123,  47,  51, 128,  81, 171,   1,
         57,  17,   5,  71, 102,  57,  53,  41,  49,
        115,  21,   2,  10, 102, 255, 166,  23,   6,
         38,  33,  13, 121,  57,  73,  26,   1,  85,
         41,  10,  67, 138,  77, 110,  90,  47, 114,
        101,  29,  16,  10,  85, 128, 101, 196,  26,
         57,  18,  10, 102, 102, 213,  34,  20,  43,
        117,  20,  15,  36, 163, 128,  68,   1,  26,
        // above = B_RD_PRED
        138,  31,  36, 171,  27, 166,  38,  44, 229,
         67,  87,  58, 169,  82, 115,  26,  59, 179,
         63,  59,  90, 180,  59, 166,  93,  73, 154,
         40,  40,  21, 116, 143, 209,  34,  39, 175,
         57,  46,  22,  24, 128,   1,  54,  17,  37,
         47,  15,  16, 183,  34, 223,  49,  45, 183,
         46,  17,  33, 183,   6,  98,  15,  32, 183,
         65,  32,  73, 115,  28, 128,  23, 128, 205,
         40,   3,   9, 115,  51, 192,  18,   6, 223,
         87,  37,   9, 115,  59,  77,  64,  21,  47,
        // above = B_VR_PRED
        104,  55,  44, 218,   9,  54,  53, 130, 226,
         64,  90,  70, 205,  40,  41,  23,  26,  57,
         54,  57, 112, 184,   5,  41,  38, 166, 213,
         30,  34,  26, 133, 152, 116,  10,  32, 134,
         75,  32,  12,  51, 192, 255, 160,  43,  51,
         39,  19,  53, 221,  26, 114,  32,  73, 255,
         31,   9,  65, 234,   2,  15,   1, 118,  73,
         88,  31,  35,  67, 102,  85,  55, 186,  85,
         56,  21,  23, 111,  59, 205,  45,  37, 192,
         55,  38,  70, 124,  73, 102,   1,  34,  98,
        // above = B_VL_PRED
        102,  61,  71,  37,  34,  53,  31, 243, 192,
         69,  60,  71,  38,  73, 119,  28, 222,  37,
         68,  45, 128,  34,   1,  47,  11, 245, 171,
         62,  17,  19,  70, 146,  85,  55,  62,  70,
         75,  15,   9,   9,  64, 255, 184, 119,  16,
         37,  43,  37, 154, 100, 163,  85, 160,   1,
         63,   9,  92, 136,  28,  64,  32, 201,  85,
         86,   6,  28,   5,  64, 255,  25, 248,   1,
         56,   8,  17, 132, 137, 255,  55, 116, 128,
         58,  15,  20,  82, 135,  57,  26, 121,  40,
        // above = B_HD_PRED
        164,  50,  31, 137, 154, 133,  25,  35, 218,
         51, 103,  44, 131, 131, 123,  31,   6, 158,
         86,  40,  64, 135, 148, 224,  45, 183, 128,
         22,  26,  17, 131, 240, 154,  14,   1, 209,
         83,  12,  13,  54, 192, 255,  68,  47,  28,
         45,  16,  21,  91,  64, 222,   7,   1, 197,
         56,  21,  39, 155,  60, 138,  23, 102, 213,
         85,  26,  85,  85, 128, 128,  32, 146, 171,
         18,  11,   7,  63, 144, 171,   4,   4, 246,
         35,  27,  10, 146, 174, 171,  12,  26, 128,
        // above = B_HU_PRED
        190,  80,  35,  99, 180,  80, 126,  54,  45,
         85, 126,  47,  87, 176,  51,  41,  20,  32,
        101,  75, 128, 139, 118, 146, 116, 128,  85,
         56,  41,  15, 176, 236,  85,  37,   9,  62,
        146,  36,  19,  30, 171, 255,  97,  27,  20,
         71,  30,  17, 119, 118, 255,  17,  18, 138,
        101,  38,  60, 138,  55,  70,  43,  26, 142,
        138,  45,  61,  62, 219,   1,  81, 188,  64,
         32,  41,  20, 117, 151, 142,  20,  21, 163,
        112,  19,  12,  61, 195, 128,  48,   4,  24,
    ];

    private static void WritePath(Vp8BoolEncoder bc, (byte Node, byte Bit)[] path, ReadOnlySpan<byte> probs)
    {
        foreach ((byte node, byte bit) in path)
        {
            bc.WriteBool(probs[node >> 1], bit);
        }
    }

    private static (byte Node, byte Bit)[][] BuildPaths(ReadOnlySpan<sbyte> tree, int tokenCount)
    {
        var paths = new (byte Node, byte Bit)[tokenCount][];
        var current = new List<(byte, byte)>();
        Walk(tree, 0, current, paths);
        return paths;
    }

    private static void Walk(ReadOnlySpan<sbyte> tree, int node, List<(byte, byte)> current, (byte Node, byte Bit)[][] paths)
    {
        for (int bit = 0; bit < 2; bit++)
        {
            sbyte branch = tree[node + bit];
            current.Add(((byte)node, (byte)bit));
            if (branch <= 0)
            {
                paths[-branch] = current.ToArray();
            }
            else
            {
                Walk(tree, branch, current, paths);
            }

            current.RemoveAt(current.Count - 1);
        }
    }
}
