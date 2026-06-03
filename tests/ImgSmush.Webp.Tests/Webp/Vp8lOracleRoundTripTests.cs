// SPDX-License-Identifier: MIT
// Phase A ground-truth gate: encode a full .webp (container + VP8L) and decode it
// with ImageSharp v2 (the independent Apache-2.0 oracle). Because VP8L is lossless,
// the decoded pixels must match the originals EXACTLY - including RGB hidden under
// fully transparent pixels.

using ImgSmush.Internal.Webp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8lOracleRoundTripTests
{
    private static void AssertOracleExactRoundTrip(byte[] rgba, int width, int height)
    {
        byte[] vp8l = Vp8lEncoder.EncodeLiteral(rgba, width, height);
        byte[] webp = WebpContainerWriter.EncodeLossless(vp8l, width, height);

        using Image<Rgba32> image = Image.Load<Rgba32>(webp);
        Assert.Equal(width, image.Width);
        Assert.Equal(height, image.Height);

        var decoded = new Rgba32[width * height];
        image.CopyPixelDataTo(decoded);

        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            Rgba32 p = decoded[i];
            Assert.Equal(rgba[o], p.R);
            Assert.Equal(rgba[o + 1], p.G);
            Assert.Equal(rgba[o + 2], p.B);
            Assert.Equal(rgba[o + 3], p.A);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 9)]
    [InlineData(9, 1)]
    [InlineData(16, 16)]
    [InlineData(17, 13)]
    public void FlatColor_DecodesExactlyInImageSharp(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            rgba[o] = 123;
            rgba[o + 1] = 45;
            rgba[o + 2] = 67;
            rgba[o + 3] = 255;
        }

        AssertOracleExactRoundTrip(rgba, width, height);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(2024)]
    [InlineData(0xC0FFEE)]
    public void RandomColors_DecodeExactlyInImageSharp(int seed)
    {
        var rng = new Random(seed);
        int width = rng.Next(1, 70);
        int height = rng.Next(1, 70);
        var rgba = new byte[width * height * 4];
        rng.NextBytes(rgba);
        AssertOracleExactRoundTrip(rgba, width, height);
    }

    [Fact]
    public void GradientWithAlpha_DecodesExactlyInImageSharp()
    {
        const int width = 50;
        const int height = 40;
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)(x * 255 / (width - 1));
                rgba[o + 1] = (byte)(y * 255 / (height - 1));
                rgba[o + 2] = (byte)((x * y) & 0xFF);
                rgba[o + 3] = (byte)(40 + (x * 200 / (width - 1)));
            }
        }

        AssertOracleExactRoundTrip(rgba, width, height);
    }

    [Fact]
    public void FullyTransparent_HiddenColorSurvivesOracleDecode()
    {
        const int width = 20;
        const int height = 20;
        var rng = new Random(11);
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            rgba[o] = (byte)rng.Next(256);
            rgba[o + 1] = (byte)rng.Next(256);
            rgba[o + 2] = (byte)rng.Next(256);
            rgba[o + 3] = 0;
        }

        AssertOracleExactRoundTrip(rgba, width, height);
    }
}
