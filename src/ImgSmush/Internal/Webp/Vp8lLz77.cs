// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room WebP encoder written from the published specs
// (WebP Lossless Bitstream Specification §5.2). The prefix-code formulas and the
// 120-entry distance map come straight from the spec text; the hash-chain match
// finder is a standard LZ technique. libwebp / dwebp / ImageSharp are black-box
// oracles only. See LICENSE.

using System.Collections.Generic;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8L LZ77 backward references: the match finder plus the shared length/distance
/// prefix-code and 2D distance-map helpers (Spec §5.2.2). The prefix and distance
/// helpers are used by both the encoder and the test decoder so the two stay
/// consistent by construction; ImageSharp/dwebp validate against the real spec.
/// </summary>
internal static class Vp8lLz77
{
    /// <summary>Maximum backward-reference length in pixels (Spec §5.2.2).</summary>
    internal const int MaxCopyLength = 4096;

    /// <summary>Shortest match worth emitting instead of literals.</summary>
    internal const int MinMatch = 3;

    // The transmitted distance value uses 40 prefix codes -> values up to 2^20.
    private const int MaxDistanceValue = 1 << 20;

    private const int HashBits = 14;

    /// <summary>
    /// The 120-entry 2D distance map (Spec §5.2.2): distance code <c>c</c> (1..120)
    /// reconstructs to pixel distance <c>x + y*width</c> (clamped to &gt;= 1).
    /// </summary>
    private static readonly (sbyte X, sbyte Y)[] DistanceMap =
    {
        (0, 1), (1, 0), (1, 1), (-1, 1), (0, 2), (2, 0), (1, 2), (-1, 2), (2, 1), (-2, 1), (2, 2), (-2, 2),
        (0, 3), (3, 0), (1, 3), (-1, 3), (3, 1), (-3, 1), (2, 3), (-2, 3), (3, 2), (-3, 2), (0, 4), (4, 0),
        (1, 4), (-1, 4), (4, 1), (-4, 1), (3, 3), (-3, 3), (2, 4), (-2, 4), (4, 2), (-4, 2), (0, 5), (3, 4),
        (-3, 4), (4, 3), (-4, 3), (5, 0), (1, 5), (-1, 5), (5, 1), (-5, 1), (2, 5), (-2, 5), (5, 2), (-5, 2),
        (4, 4), (-4, 4), (3, 5), (-3, 5), (5, 3), (-5, 3), (0, 6), (6, 0), (1, 6), (-1, 6), (6, 1), (-6, 1),
        (2, 6), (-2, 6), (6, 2), (-6, 2), (4, 5), (-4, 5), (5, 4), (-5, 4), (3, 6), (-3, 6), (6, 3), (-6, 3),
        (0, 7), (7, 0), (1, 7), (-1, 7), (5, 5), (-5, 5), (7, 1), (-7, 1), (4, 6), (-4, 6), (6, 4), (-6, 4),
        (2, 7), (-2, 7), (7, 2), (-7, 2), (3, 7), (-3, 7), (7, 3), (-7, 3), (5, 6), (-5, 6), (6, 5), (-6, 5),
        (8, 0), (4, 7), (-4, 7), (7, 4), (-7, 4), (8, 1), (8, 2), (6, 6), (-6, 6), (8, 3), (5, 7), (-5, 7),
        (7, 5), (-7, 5), (8, 4), (6, 7), (-6, 7), (7, 6), (-7, 6), (8, 5), (7, 7), (-7, 7), (8, 6), (8, 7),
    };

    /// <summary>A literal pixel (<see cref="Length"/> 0) or a copy (length, distance value).</summary>
    internal readonly struct Token
    {
        internal Token(int length, uint data)
        {
            Length = length;
            Data = data;
        }

        /// <summary>Copy length, or 0 for a literal.</summary>
        internal int Length { get; }

        /// <summary>Literal ARGB when <see cref="Length"/> is 0, otherwise the transmitted distance value.</summary>
        internal uint Data { get; }
    }

    /// <summary>
    /// Greedy hash-chain LZ77 parse of <paramref name="argb"/>. <paramref name="xsize"/>
    /// is the entropy image width used for distance mapping; <paramref name="maxChain"/>
    /// caps the match search effort.
    /// </summary>
    internal static List<Token> Parse(ReadOnlySpan<uint> argb, int xsize, int maxChain)
    {
        int n = argb.Length;
        var tokens = new List<Token>();
        if (n == 0)
        {
            return tokens;
        }

        Dictionary<int, int> distanceToCode = BuildDistanceToCode(xsize);

        int hashSize = 1 << HashBits;
        var head = new int[hashSize];
        for (int i = 0; i < hashSize; i++)
        {
            head[i] = -1;
        }

        var prev = new int[n];
        int maxRawDistance = MaxDistanceValue - 121; // so distance value (D + 120) stays <= 2^20

        int pos = 0;
        while (pos < n)
        {
            int bestLen = 0;
            int bestDist = 0;
            if (pos + 3 < n)
            {
                int h = Hash(argb, pos);
                int candidate = head[h];
                int chain = 0;
                int maxLen = Math.Min(MaxCopyLength, n - pos);
                while (candidate >= 0 && chain < maxChain)
                {
                    int dist = pos - candidate;
                    if (dist > maxRawDistance)
                    {
                        break; // chain runs to ever-earlier positions => only larger distances follow
                    }

                    int len = MatchLength(argb, pos, candidate, maxLen);
                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestDist = dist;
                        if (len >= maxLen)
                        {
                            break;
                        }
                    }

                    candidate = prev[candidate];
                    chain++;
                }
            }

            if (bestLen >= MinMatch)
            {
                int distanceValue = DistanceToValue(distanceToCode, bestDist);
                tokens.Add(new Token(bestLen, (uint)distanceValue));
                int end = pos + bestLen;
                while (pos < end)
                {
                    Insert(argb, head, prev, pos, n);
                    pos++;
                }
            }
            else
            {
                Insert(argb, head, prev, pos, n);
                tokens.Add(new Token(0, argb[pos]));
                pos++;
            }
        }

        return tokens;
    }

    /// <summary>Splits a value (&gt;= 1) into a prefix code, extra-bit count, and extra-bit value (Spec §5.2.2).</summary>
    internal static (int Code, int ExtraBits, int ExtraValue) PrefixEncode(int value)
    {
        if (value <= 4)
        {
            return (value - 1, 0, 0);
        }

        int v = value - 1;
        int highestBit = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)v);
        int secondHighest = (v >> (highestBit - 1)) & 1;
        int extraBits = highestBit - 1;
        int code = (2 * highestBit) + secondHighest;
        int extraValue = v & ((1 << extraBits) - 1);
        return (code, extraBits, extraValue);
    }

    /// <summary>Number of extra bits carried by a length/distance prefix code.</summary>
    internal static int PrefixExtraBits(int code) => code < 4 ? 0 : (code - 2) >> 1;

    /// <summary>Reconstructs the value from a prefix code and its extra-bit value (Spec §5.2.2).</summary>
    internal static int PrefixValue(int code, int extraValue)
    {
        if (code < 4)
        {
            return code + 1;
        }

        int extraBits = (code - 2) >> 1;
        int offset = (2 + (code & 1)) << extraBits;
        return offset + extraValue + 1;
    }

    /// <summary>Maps a transmitted distance value back to a pixel distance (Spec §5.2.2).</summary>
    internal static int PlaneValueToDistance(int distanceValue, int xsize)
    {
        if (distanceValue > 120)
        {
            return distanceValue - 120;
        }

        (sbyte x, sbyte y) = DistanceMap[distanceValue - 1];
        int dist = x + (y * xsize);
        return dist < 1 ? 1 : dist;
    }

    private static int DistanceToValue(Dictionary<int, int> distanceToCode, int dist) =>
        distanceToCode.TryGetValue(dist, out int code) ? code : dist + 120;

    private static Dictionary<int, int> BuildDistanceToCode(int xsize)
    {
        var map = new Dictionary<int, int>();
        for (int code = 1; code <= 120; code++)
        {
            (sbyte x, sbyte y) = DistanceMap[code - 1];
            int dist = x + (y * xsize);
            if (dist >= 1 && (!map.TryGetValue(dist, out int existing) || code < existing))
            {
                map[dist] = code;
            }
        }

        return map;
    }

    private static void Insert(ReadOnlySpan<uint> argb, int[] head, int[] prev, int pos, int n)
    {
        if (pos + 3 < n)
        {
            int h = Hash(argb, pos);
            prev[pos] = head[h];
            head[h] = pos;
        }
    }

    private static int Hash(ReadOnlySpan<uint> argb, int pos)
    {
        const uint mul = 2654435761u;
        uint h = argb[pos] * mul;
        h = (h ^ argb[pos + 1]) * mul;
        h = (h ^ argb[pos + 2]) * mul;
        h = (h ^ argb[pos + 3]) * mul;
        return (int)(h >> (32 - HashBits));
    }

    private static int MatchLength(ReadOnlySpan<uint> argb, int pos, int candidate, int maxLen)
    {
        int len = 0;
        while (len < maxLen && argb[pos + len] == argb[candidate + len])
        {
            len++;
        }

        return len;
    }
}
