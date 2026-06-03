// SPDX-License-Identifier: MIT
// Phase A: the VP8L color-indexing transform (palette reuse). Verified by both the
// independent test decoder and the ImageSharp ground-truth oracle, plus the
// end-to-end Smush.Quantize -> EncodeWebpLossless path.

using ImgSmush;
using ImgSmush.Internal.Webp;
using ImgSmush.Webp.Tests.Webp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8lColorIndexedTests
{
    private static byte[] ExpandPalette(byte[] palette, byte[] indices, int width, int height)
    {
        var expected = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int idx = indices[i] * 4;
            int o = i * 4;
            expected[o] = palette[idx];
            expected[o + 1] = palette[idx + 1];
            expected[o + 2] = palette[idx + 2];
            expected[o + 3] = palette[idx + 3];
        }

        return expected;
    }

    private static void AssertColorIndexedRoundTrips(byte[] palette, byte[] indices, int width, int height)
    {
        byte[] expected = ExpandPalette(palette, indices, width, height);

        // 1. Independent test decoder.
        byte[] vp8l = Vp8lEncoder.EncodeColorIndexed(palette, indices, width, height);
        byte[] selfDecoded = new Vp8lDecoder().Decode(vp8l);
        Assert.True(expected.AsSpan().SequenceEqual(selfDecoded), "self-decoded pixels differ");

        // 2. ImageSharp ground-truth oracle.
        byte[] webp = WebpContainerWriter.EncodeLossless(vp8l, width, height);
        using Image<Rgba32> image = Image.Load<Rgba32>(webp);
        Assert.Equal(width, image.Width);
        Assert.Equal(height, image.Height);
        var decoded = new Rgba32[width * height];
        image.CopyPixelDataTo(decoded);
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            Assert.Equal(expected[o], decoded[i].R);
            Assert.Equal(expected[o + 1], decoded[i].G);
            Assert.Equal(expected[o + 2], decoded[i].B);
            Assert.Equal(expected[o + 3], decoded[i].A);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(73)]
    [InlineData(256)]
    public void SyntheticPalette_RoundTrips(int colorCount)
    {
        var rng = new Random(colorCount * 17);
        var palette = new byte[colorCount * 4];
        rng.NextBytes(palette);

        const int width = 37;
        const int height = 29;
        var indices = new byte[width * height];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = (byte)rng.Next(colorCount);
        }

        AssertColorIndexedRoundTrips(palette, indices, width, height);
    }

    [Fact]
    public void PaletteWithAlpha_RoundTrips()
    {
        const int colorCount = 32;
        var rng = new Random(909);
        var palette = new byte[colorCount * 4];
        for (int i = 0; i < colorCount; i++)
        {
            int o = i * 4;
            palette[o] = (byte)rng.Next(256);
            palette[o + 1] = (byte)rng.Next(256);
            palette[o + 2] = (byte)rng.Next(256);
            palette[o + 3] = (byte)(i * 255 / (colorCount - 1)); // alpha ramp incl. 0
        }

        const int width = 24;
        const int height = 24;
        var indices = new byte[width * height];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = (byte)rng.Next(colorCount);
        }

        AssertColorIndexedRoundTrips(palette, indices, width, height);
    }

    [Fact]
    public void SingleColorPalette_RoundTrips()
    {
        var palette = new byte[] { 12, 34, 56, 255 };
        var indices = new byte[20 * 20]; // all zero
        AssertColorIndexedRoundTrips(palette, indices, 20, 20);
    }

    [Fact]
    public void EndToEnd_QuantizeThenEncodeWebpLossless_DecodesToQuantizedImage()
    {
        // A smooth gradient quantized to a palette, then stored as lossless WebP.
        const int width = 96;
        const int height = 64;
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)(x * 255 / (width - 1));
                rgba[o + 1] = (byte)(y * 255 / (height - 1));
                rgba[o + 2] = (byte)(128);
                rgba[o + 3] = 255;
            }
        }

        SmushResult result = Smush.Quantize(rgba, width, height, new SmushOptions { MaxColors = 64, DitheringLevel = 0f });
        byte[] webp = result.EncodeWebpLossless();

        // The lossless WebP must decode to exactly the quantized image (palette[indices]).
        byte[] expected = ExpandPalette(result.Palette, result.IndexedPixels, width, height);
        using Image<Rgba32> image = Image.Load<Rgba32>(webp);
        var decoded = new Rgba32[width * height];
        image.CopyPixelDataTo(decoded);
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            Assert.Equal(expected[o], decoded[i].R);
            Assert.Equal(expected[o + 1], decoded[i].G);
            Assert.Equal(expected[o + 2], decoded[i].B);
            Assert.Equal(expected[o + 3], decoded[i].A);
        }

        // Size: with LZ77 the palettized lossless WebP should be competitive with the
        // indexed PNG (typically smaller). Correctness above is the real gate.
        byte[] png = result.EncodePng();
        Assert.True(webp.Length <= png.Length, $"webp {webp.Length} vs png {png.Length}");
    }
}
