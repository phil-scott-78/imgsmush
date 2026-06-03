// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room WebP encoder written from the published specs
// (WebP Lossless Bitstream Specification §6.2, RFC 1951 §3.2.2 canonical codes).
// libwebp / dwebp / ImageSharp are black-box oracles only. See LICENSE.

using System.Diagnostics;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Builds length-limited canonical Huffman codes for VP8L. VP8L caps code lengths
/// at 15 bits (WebP Lossless Spec §6.2.1) and, because the stream is read
/// least-significant-bit first, the canonical (MSB-first) code of each symbol is
/// stored with its bits reversed so the writer can emit it via
/// <see cref="Vp8lBitWriter.PutBits"/>.
/// </summary>
/// <remarks>
/// Optimal length-limited code lengths are produced with the <em>package-merge</em>
/// algorithm (Larmore–Hirschberg), which guarantees every length is in
/// <c>[1, maxLength]</c> and that the set satisfies the Kraft equality (a complete
/// prefix code). Canonical code assignment then follows RFC 1951 §3.2.2: shorter
/// codes get smaller numeric values, and codes of equal length are assigned in
/// increasing symbol order.
/// </remarks>
internal static class CanonicalHuffman
{
    /// <summary>VP8L maximum Huffman code length in bits (WebP Lossless Spec §6.2.1).</summary>
    internal const int MaxCodeLength = 15;

    /// <summary>
    /// Computes length-limited code lengths for the given symbol histogram. Symbols
    /// with zero frequency get length 0 (unused). A single used symbol gets length 1.
    /// </summary>
    /// <param name="histogram">Per-symbol frequencies.</param>
    /// <param name="maxLength">Maximum code length, default <see cref="MaxCodeLength"/>.</param>
    /// <returns>Per-symbol code lengths (0 for unused symbols).</returns>
    internal static byte[] BuildCodeLengths(ReadOnlySpan<int> histogram, int maxLength = MaxCodeLength)
    {
        if (maxLength is < 1 or > 24)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "maxLength must be in [1, 24].");
        }

        int numSymbols = histogram.Length;
        var lengths = new byte[numSymbols];

        // Gather the used symbols and their weights.
        int n = 0;
        for (int i = 0; i < numSymbols; i++)
        {
            if (histogram[i] > 0)
            {
                n++;
            }
        }

        if (n == 0)
        {
            return lengths; // empty code
        }

        var symbolOf = new int[n];
        var weightOf = new long[n];
        int k = 0;
        for (int i = 0; i < numSymbols; i++)
        {
            if (histogram[i] > 0)
            {
                symbolOf[k] = i;
                weightOf[k] = histogram[i];
                k++;
            }
        }

        if (n == 1)
        {
            lengths[symbolOf[0]] = 1; // single-symbol code (caller may emit a VP8L "simple code")
            return lengths;
        }

        // Sort local indices by ascending weight (stable on tie by local index).
        var order = new int[n];
        for (int i = 0; i < n; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) => weightOf[a] != weightOf[b] ? weightOf[a].CompareTo(weightOf[b]) : a.CompareTo(b));

        int[] localLengths = PackageMerge(order, weightOf, n, maxLength);
        for (int li = 0; li < n; li++)
        {
            lengths[symbolOf[li]] = (byte)localLengths[li];
        }

        return lengths;
    }

    /// <summary>
    /// Assigns canonical (MSB-first) codes for the given code lengths, per RFC 1951
    /// §3.2.2. Unused symbols (length 0) get code 0.
    /// </summary>
    /// <param name="codeLengths">Per-symbol code lengths.</param>
    /// <returns>Per-symbol canonical codes.</returns>
    internal static ushort[] BuildCanonicalCodes(ReadOnlySpan<byte> codeLengths)
    {
        int maxLen = 0;
        for (int i = 0; i < codeLengths.Length; i++)
        {
            if (codeLengths[i] > maxLen)
            {
                maxLen = codeLengths[i];
            }
        }

        var codes = new ushort[codeLengths.Length];
        if (maxLen == 0)
        {
            return codes;
        }

        Span<int> blCount = stackalloc int[maxLen + 1];
        for (int i = 0; i < codeLengths.Length; i++)
        {
            blCount[codeLengths[i]]++;
        }

        blCount[0] = 0;
        Span<int> nextCode = stackalloc int[maxLen + 1];
        int code = 0;
        for (int bits = 1; bits <= maxLen; bits++)
        {
            code = (code + blCount[bits - 1]) << 1;
            nextCode[bits] = code;
        }

        for (int sym = 0; sym < codeLengths.Length; sym++)
        {
            int len = codeLengths[sym];
            if (len != 0)
            {
                codes[sym] = (ushort)nextCode[len]++;
            }
        }

        return codes;
    }

    /// <summary>
    /// Produces the bit-reversed codes for writing into the LSB-first VP8L stream:
    /// each symbol's canonical code has its <c>length</c> bits reversed so that
    /// emitting it with <see cref="Vp8lBitWriter.PutBits"/> reproduces the canonical
    /// (MSB-first) code in reading order.
    /// </summary>
    /// <param name="codeLengths">Per-symbol code lengths.</param>
    /// <returns>Per-symbol LSB-first (bit-reversed) codes.</returns>
    internal static ushort[] BuildReversedCodes(ReadOnlySpan<byte> codeLengths)
    {
        ushort[] canonical = BuildCanonicalCodes(codeLengths);
        var reversed = new ushort[codeLengths.Length];
        for (int sym = 0; sym < codeLengths.Length; sym++)
        {
            int len = codeLengths[sym];
            if (len != 0)
            {
                reversed[sym] = (ushort)ReverseBits(canonical[sym], len);
            }
        }

        return reversed;
    }

    /// <summary>Reverses the low <paramref name="numBits"/> bits of <paramref name="value"/>.</summary>
    /// <param name="value">The value to reverse.</param>
    /// <param name="numBits">Number of low bits to reverse.</param>
    /// <returns>The bit-reversed value.</returns>
    internal static int ReverseBits(int value, int numBits)
    {
        int result = 0;
        for (int i = 0; i < numBits; i++)
        {
            result = (result << 1) | ((value >> i) & 1);
        }

        return result;
    }

    /// <summary>
    /// Boundary package-merge: returns optimal code lengths in <c>[1, maxLength]</c>
    /// (indexed by local index 0..n-1) for <paramref name="n"/> symbols whose
    /// ascending-weight order is <paramref name="order"/>.
    /// </summary>
    private static int[] PackageMerge(int[] order, long[] weightOf, int n, int maxLength)
    {
        // A "coin" is a weight plus the multiset of local symbol indices it covers.
        // Base coins: one per symbol, in ascending weight order.
        var baseCoins = new Coin[n];
        for (int i = 0; i < n; i++)
        {
            int li = order[i];
            baseCoins[i] = new Coin(weightOf[li], new[] { li });
        }

        Coin[] current = baseCoins;
        for (int level = 1; level < maxLength; level++)
        {
            // Package: combine adjacent pairs of the previous (ascending) list.
            int pairCount = current.Length / 2;
            var packaged = new Coin[pairCount];
            for (int i = 0; i < pairCount; i++)
            {
                Coin a = current[2 * i];
                Coin b = current[(2 * i) + 1];
                var syms = new int[a.Symbols.Length + b.Symbols.Length];
                Array.Copy(a.Symbols, 0, syms, 0, a.Symbols.Length);
                Array.Copy(b.Symbols, 0, syms, a.Symbols.Length, b.Symbols.Length);
                packaged[i] = new Coin(a.Weight + b.Weight, syms);
            }

            // Merge the base coins with the packages, keeping ascending weight order.
            current = MergeAscending(baseCoins, packaged);
        }

        // The smallest 2n-2 coins determine the lengths: a symbol's code length is
        // the number of selected coins that cover it.
        int take = (2 * n) - 2;
        var lengths = new int[n];
        for (int i = 0; i < take && i < current.Length; i++)
        {
            foreach (int s in current[i].Symbols)
            {
                lengths[s]++;
            }
        }

        return lengths;
    }

    private static Coin[] MergeAscending(Coin[] a, Coin[] b)
    {
        var merged = new Coin[a.Length + b.Length];
        int i = 0, j = 0, m = 0;
        while (i < a.Length && j < b.Length)
        {
            merged[m++] = a[i].Weight <= b[j].Weight ? a[i++] : b[j++];
        }

        while (i < a.Length)
        {
            merged[m++] = a[i++];
        }

        while (j < b.Length)
        {
            merged[m++] = b[j++];
        }

        return merged;
    }

    private readonly struct Coin
    {
        internal Coin(long weight, int[] symbols)
        {
            Weight = weight;
            Symbols = symbols;
        }

        internal long Weight { get; }

        internal int[] Symbols { get; }
    }
}
