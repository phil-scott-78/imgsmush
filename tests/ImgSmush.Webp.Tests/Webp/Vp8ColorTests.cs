// SPDX-License-Identifier: MIT
// Phase B unit gate for RGB<->YCbCr 4:2:0 conversion + macroblock padding.

using ImgSmush.Internal.Webp;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8ColorTests
{
    [Theory]
    [InlineData(0, 0, 0, 16)]        // black -> Y 16 (limited range)
    [InlineData(255, 255, 255, 235)] // white -> Y 235
    [InlineData(128, 128, 128, 126)] // mid grey
    public void RgbToY_MatchesBt601LimitedRange(int r, int g, int b, int expectedY)
    {
        Assert.Equal(expectedY, Vp8Color.RgbToY(r, g, b));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(64, 64, 64)]
    [InlineData(200, 200, 200)]
    [InlineData(255, 255, 255)]
    public void Grayscale_HasNeutralChroma(int r, int g, int b)
    {
        Assert.Equal(128, Vp8Color.RgbSumToU(4 * r, 4 * g, 4 * b));
        Assert.Equal(128, Vp8Color.RgbSumToV(4 * r, 4 * g, 4 * b));
    }

    [Fact]
    public void Padding_RoundsUpToMacroblocks()
    {
        var image = Vp8Color.FromRgba(new byte[17 * 13 * 4], 17, 13);
        Assert.Equal(2, image.MbWidth);
        Assert.Equal(1, image.MbHeight);
        Assert.Equal(32, image.PaddedWidth);
        Assert.Equal(16, image.PaddedHeight);
        Assert.Equal(16, image.ChromaWidth);
        Assert.Equal(8, image.ChromaHeight);
        Assert.Equal(32 * 16, image.Y.Length);
        Assert.Equal(16 * 8, image.U.Length);
    }

    [Fact]
    public void EdgeReplication_FillsPaddedLumaFromLastColumn()
    {
        // A 3x1 image: distinct columns; the padded luma row should replicate the
        // last column out to the macroblock boundary.
        const int w = 3;
        const int h = 1;
        var rgba = new byte[w * h * 4];
        for (int x = 0; x < w; x++)
        {
            int o = x * 4;
            byte v = (byte)(40 + (x * 80));
            rgba[o] = v;
            rgba[o + 1] = v;
            rgba[o + 2] = v;
            rgba[o + 3] = 255;
        }

        Vp8YuvImage image = Vp8Color.FromRgba(rgba, w, h);
        int last = image.Y[2];
        for (int x = 3; x < image.PaddedWidth; x++)
        {
            Assert.Equal(last, image.Y[x]); // replicated last column
        }
    }

    private static void AssertRoundTrip(byte[] rgba, int w, int h, int tolerance)
    {
        Vp8YuvImage image = Vp8Color.FromRgba(rgba, w, h);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int yv = image.Y[(y * image.PaddedWidth) + x];
                int ci = ((y / 2) * image.ChromaWidth) + (x / 2);
                (byte r, byte g, byte b) = Vp8Color.YuvToRgb(yv, image.U[ci], image.V[ci]);
                int o = ((y * w) + x) * 4;
                Assert.True(Math.Abs(r - rgba[o]) <= tolerance, $"R {r} vs {rgba[o]}");
                Assert.True(Math.Abs(g - rgba[o + 1]) <= tolerance, $"G {g} vs {rgba[o + 1]}");
                Assert.True(Math.Abs(b - rgba[o + 2]) <= tolerance, $"B {b} vs {rgba[o + 2]}");
            }
        }
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(128, 128, 128)]
    [InlineData(255, 255, 255)]
    public void FlatColor_RoundTripsAlmostExactly(int r, int g, int b)
    {
        const int w = 18;
        const int h = 18;
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            rgba[o] = (byte)r;
            rgba[o + 1] = (byte)g;
            rgba[o + 2] = (byte)b;
            rgba[o + 3] = 255;
        }

        AssertRoundTrip(rgba, w, h, tolerance: 2);
    }

    [Fact]
    public void GrayscaleGradient_RoundTripsWithinSmallTolerance()
    {
        // No chroma content, so only luma rounding contributes.
        const int w = 64;
        const int h = 32;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                byte v = (byte)(x * 255 / (w - 1));
                rgba[o] = v;
                rgba[o + 1] = v;
                rgba[o + 2] = v;
                rgba[o + 3] = 255;
            }
        }

        AssertRoundTrip(rgba, w, h, tolerance: 3);
    }
}
