// SPDX-License-Identifier: MIT
// Phase B unit gate for the VP8 transforms and quantizer. The inverse transforms are
// the decoder-exact RFC 6386 §14.3 maps; here we verify forward/inverse round-trip
// fidelity, DC behavior, and the quant table/round-trip. End-to-end decoder agreement
// is checked later via ImageSharp on a full frame.

using ImgSmush.Internal.Webp;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8TransformTests
{
    private static int MaxAbsDiff(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
    {
        int max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            max = Math.Max(max, Math.Abs(a[i] - b[i]));
        }

        return max;
    }

    [Fact]
    public void InverseDct_OfDcOnly_IsFlat()
    {
        Span<int> coeffs = stackalloc int[16];
        coeffs[0] = 80;
        Span<int> outp = stackalloc int[16];
        Vp8Transform.InverseDct(coeffs, outp);

        int v = outp[0];
        for (int i = 1; i < 16; i++)
        {
            Assert.Equal(v, outp[i]);
        }

        Assert.Equal((80 + 4) >> 3, v);
    }

    [Fact]
    public void ForwardDct_OfFlatBlock_IsDcDominated()
    {
        Span<int> input = stackalloc int[16];
        for (int i = 0; i < 16; i++)
        {
            input[i] = 47;
        }

        Span<int> coeffs = stackalloc int[16];
        Vp8Transform.ForwardDct(input, coeffs);

        // The fixed-point forward DCT leaves only tiny rounding residue on the AC
        // terms of a flat block; DC carries essentially all the energy.
        for (int i = 1; i < 16; i++)
        {
            Assert.True(Math.Abs(coeffs[i]) <= 3, $"AC coeff {i} = {coeffs[i]} too large for a flat block");
        }

        Assert.True(Math.Abs(coeffs[0]) > 100);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(0xDC7)]
    public void Dct_ForwardThenInverse_RoundTripsWithinTwo(int seed)
    {
        var rng = new Random(seed);
        Span<int> input = stackalloc int[16];
        Span<int> coeffs = stackalloc int[16];
        Span<int> output = stackalloc int[16];

        for (int trial = 0; trial < 2000; trial++)
        {
            for (int i = 0; i < 16; i++)
            {
                input[i] = rng.Next(-255, 256); // residual range
            }

            Vp8Transform.ForwardDct(input, coeffs);
            Vp8Transform.InverseDct(coeffs, output);
            Assert.True(MaxAbsDiff(input, output) <= 2, "DCT round-trip exceeded 2");
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(99)]
    public void Wht_ForwardThenInverse_RoundTripsWithinTwo(int seed)
    {
        var rng = new Random(seed);
        Span<int> input = stackalloc int[16];
        Span<int> coeffs = stackalloc int[16];
        Span<int> output = stackalloc int[16];

        for (int trial = 0; trial < 2000; trial++)
        {
            for (int i = 0; i < 16; i++)
            {
                input[i] = rng.Next(-2048, 2048); // DC coefficient range
            }

            Vp8Transform.ForwardWht(input, coeffs);
            Vp8Transform.InverseWht(coeffs, output);
            Assert.True(MaxAbsDiff(input, output) <= 2, "WHT round-trip exceeded 2");
        }
    }

    [Fact]
    public void Quant_ForBaseIndex_MatchesSpecAtBoundaries()
    {
        Vp8Quant q0 = Vp8Quant.ForBaseIndex(0);
        Assert.Equal(4, q0.Y1Dc);
        Assert.Equal(4, q0.Y1Ac);
        Assert.Equal(8, q0.Y2Dc);
        Assert.Equal(8, q0.Y2Ac);  // 4*155/100 = 6 -> clamped up to 8
        Assert.Equal(4, q0.UvDc);
        Assert.Equal(4, q0.UvAc);

        Vp8Quant q127 = Vp8Quant.ForBaseIndex(127);
        Assert.Equal(157, q127.Y1Dc);
        Assert.Equal(284, q127.Y1Ac);
        Assert.Equal(314, q127.Y2Dc);
        Assert.Equal(284 * 155 / 100, q127.Y2Ac);
        Assert.Equal(132, q127.UvDc); // 157 capped at 132
        Assert.Equal(284, q127.UvAc);
    }

    [Fact]
    public void Quant_ForBaseIndex_ClampsOutOfRange()
    {
        Assert.Equal(Vp8Quant.ForBaseIndex(0).Y1Dc, Vp8Quant.ForBaseIndex(-5).Y1Dc);
        Assert.Equal(Vp8Quant.ForBaseIndex(127).Y1Dc, Vp8Quant.ForBaseIndex(200).Y1Dc);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(23)]
    [InlineData(157)]
    [InlineData(284)]
    public void Quantize_Dequantize_RoundTripsWithinStep(int step)
    {
        var rng = new Random(step);
        for (int t = 0; t < 5000; t++)
        {
            int c = rng.Next(-4000, 4001);
            int level = Vp8Quant.Quantize(c, step);
            int dq = Vp8Quant.Dequantize(level, step);
            Assert.True(Math.Abs(c - dq) <= step, $"|{c} - {dq}| > {step}");
            // Sign preserved (or zero).
            if (level != 0)
            {
                Assert.Equal(Math.Sign(c), Math.Sign(level));
            }
        }
    }
}
