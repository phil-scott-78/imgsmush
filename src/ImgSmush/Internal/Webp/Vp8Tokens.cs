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

    private static readonly (byte Node, byte Bit)[][] CoeffPaths = BuildPaths(CoeffTree, NumTokens);
    private static readonly (byte Node, byte Bit)[][] YModePaths = BuildPaths(KfYModeTree, 5);
    private static readonly (byte Node, byte Bit)[][] UvModePaths = BuildPaths(KfUvModeTree, 4);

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

    /// <summary>Writes the keyframe luma intra mode.</summary>
    internal static void WriteYMode(Vp8BoolEncoder bc, int mode) => WritePath(bc, YModePaths[mode], KfYModeProb);

    /// <summary>Writes the keyframe chroma intra mode.</summary>
    internal static void WriteUvMode(Vp8BoolEncoder bc, int mode) => WritePath(bc, UvModePaths[mode], KfUvModeProb);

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
