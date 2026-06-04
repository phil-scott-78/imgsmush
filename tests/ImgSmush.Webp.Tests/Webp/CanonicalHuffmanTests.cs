// SPDX-License-Identifier: MIT
// Phase 0 gate for the VP8L path: length-limited canonical Huffman. Verifies the
// 15-bit limit, the Kraft completeness equality, prefix-freedom, and a full
// encode -> decode round-trip including adversarial frequencies that would blow
// past 15 bits without the package-merge length limiting.

using ImgSmush.Internal.Webp;
using ImgSmush.Webp.Tests.Webp;
using Xunit;

// The library now ships a production Vp8lBitReader; in this file (which imports both
// namespaces) refer unambiguously to the test-only reader with its DecodeSymbol helper.
using Vp8lBitReader = ImgSmush.Webp.Tests.Webp.Vp8lBitReader;

namespace ImgSmush.Webp.Tests;

public sealed class CanonicalHuffmanTests
{
    private static void AssertValidPrefixCode(byte[] lengths, int maxLength = CanonicalHuffman.MaxCodeLength)
    {
        var used = 0;
        double kraft = 0;
        foreach (var len in lengths)
        {
            if (len == 0)
            {
                continue;
            }

            used++;
            Assert.InRange(len, 1, maxLength);
            kraft += Math.Pow(2, -len);
        }

        if (used >= 2)
        {
            // Package-merge yields a complete code: Kraft equality holds exactly.
            Assert.Equal(1.0, kraft, 12);
        }

        // Prefix-free: no canonical code is a prefix of another.
        var codes = CanonicalHuffman.BuildCanonicalCodes(lengths);
        var entries = new List<(int len, int code)>();
        for (var s = 0; s < lengths.Length; s++)
        {
            if (lengths[s] != 0)
            {
                entries.Add((lengths[s], codes[s]));
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            for (var j = 0; j < entries.Count; j++)
            {
                if (i == j)
                {
                    continue;
                }

                var (li, ci) = entries[i];
                var (lj, cj) = entries[j];
                if (li <= lj)
                {
                    var prefixOfJ = cj >> (lj - li);
                    Assert.False(prefixOfJ == ci, $"code {i} is a prefix of code {j}");
                }
            }
        }
    }

    private static void AssertSymbolStreamRoundTrips(byte[] lengths, int[] symbolStream)
    {
        var reversed = CanonicalHuffman.BuildReversedCodes(lengths);
        var canonical = CanonicalHuffman.BuildCanonicalCodes(lengths);

        var writer = new Vp8lBitWriter();
        foreach (var sym in symbolStream)
        {
            writer.PutBits(reversed[sym], lengths[sym]);
        }

        writer.AlignByte();

        var table = Vp8lBitReader.BuildDecodeTable(lengths, canonical);
        var reader = new Vp8lBitReader(writer.WrittenBytes);
        foreach (var expected in symbolStream)
        {
            Assert.Equal(expected, reader.DecodeSymbol(table, lengths, canonical));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(31337)]
    public void RandomHistogram_BuildsValidCode_AndRoundTrips(int seed)
    {
        var rng = new Random(seed);
        var numSymbols = rng.Next(2, 280);
        var hist = new int[numSymbols];
        var nonZero = 0;
        for (var i = 0; i < numSymbols; i++)
        {
            // Mix of zeros and a wide range of frequencies.
            hist[i] = rng.Next(0, 4) == 0 ? 0 : rng.Next(1, 100_000);
            if (hist[i] > 0)
            {
                nonZero++;
            }
        }

        if (nonZero < 2)
        {
            hist[0] = 5;
            hist[1] = 9;
        }

        var lengths = CanonicalHuffman.BuildCodeLengths(hist);
        AssertValidPrefixCode(lengths);

        // Build a symbol stream weighted by the histogram and round-trip it.
        var stream = new int[3000];
        for (var i = 0; i < stream.Length; i++)
        {
            int s;
            do
            {
                s = rng.Next(numSymbols);
            }
            while (lengths[s] == 0);
            stream[i] = s;
        }

        AssertSymbolStreamRoundTrips(lengths, stream);
    }

    [Fact]
    public void FibonacciFrequencies_AreLengthLimitedTo15_AndRoundTrip()
    {
        // Fibonacci frequencies are the classic worst case: an unconstrained Huffman
        // tree would assign code lengths up to ~(n-1), far past 15. Package-merge must
        // cap every length at 15 while staying a complete prefix code.
        const int n = 40;
        var hist = new int[n];
        long a = 1, b = 1;
        for (var i = 0; i < n; i++)
        {
            hist[i] = (int)Math.Min(a, int.MaxValue / 2);
            var next = a + b;
            a = b;
            b = next;
        }

        var lengths = CanonicalHuffman.BuildCodeLengths(hist);

        var maxLen = 0;
        foreach (var len in lengths)
        {
            maxLen = Math.Max(maxLen, len);
        }

        Assert.True(maxLen <= CanonicalHuffman.MaxCodeLength, $"max length {maxLen} exceeded 15");
        AssertValidPrefixCode(lengths);

        var stream = new int[2000];
        var rng = new Random(12345);
        for (var i = 0; i < stream.Length; i++)
        {
            stream[i] = rng.Next(n);
        }

        AssertSymbolStreamRoundTrips(lengths, stream);
    }

    [Fact]
    public void SingleSymbol_GetsLengthOne_AndRoundTrips()
    {
        var hist = new int[10];
        hist[4] = 42;
        var lengths = CanonicalHuffman.BuildCodeLengths(hist);

        Assert.Equal(1, lengths[4]);
        for (var i = 0; i < lengths.Length; i++)
        {
            if (i != 4)
            {
                Assert.Equal(0, lengths[i]);
            }
        }

        AssertSymbolStreamRoundTrips(lengths, new[] { 4, 4, 4, 4 });
    }

    [Fact]
    public void TwoSymbols_EachGetOneBit()
    {
        var hist = new int[5];
        hist[1] = 3;
        hist[3] = 7;
        var lengths = CanonicalHuffman.BuildCodeLengths(hist);

        Assert.Equal(1, lengths[1]);
        Assert.Equal(1, lengths[3]);
        AssertValidPrefixCode(lengths);
        AssertSymbolStreamRoundTrips(lengths, new[] { 1, 3, 3, 1, 3 });
    }

    [Fact]
    public void ReverseBits_IsItsOwnInverse()
    {
        for (var len = 1; len <= 15; len++)
        {
            for (var v = 0; v < (1 << len); v++)
            {
                var r = CanonicalHuffman.ReverseBits(v, len);
                Assert.Equal(v, CanonicalHuffman.ReverseBits(r, len));
            }
        }
    }
}