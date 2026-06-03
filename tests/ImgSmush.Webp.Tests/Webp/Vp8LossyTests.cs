// SPDX-License-Identifier: MIT
// Phase B integration gate for the VP8 lossy encoder: encode a frame, wrap it in a
// WebP container, decode it with ImageSharp (independent ground truth), and check the
// result is a valid image of the right size with PSNR vs the original above a floor.
// A broken bitstream (carry/token/context/header/padding bug) produces garbage or a
// throw. Covers multiple content types, qualities, and non-16-multiple dimensions.

using ImgSmush.Internal.Webp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8LossyTests
{
    private static byte[] Gradient(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 255 / Math.Max(1, w - 1));
                rgba[o + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
                rgba[o + 2] = (byte)(128 + ((x - y) % 64));
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] PhotoLike(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                int baseR = (x * 180 / Math.Max(1, w - 1)) + 40;
                int baseG = (y * 180 / Math.Max(1, h - 1)) + 40;
                rgba[o] = (byte)Math.Clamp(baseR + rng.Next(-18, 19), 0, 255);
                rgba[o + 1] = (byte)Math.Clamp(baseG + rng.Next(-18, 19), 0, 255);
                rgba[o + 2] = (byte)Math.Clamp(120 + rng.Next(-18, 19), 0, 255);
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    private static double Psnr(byte[] a, Rgba32[] b, int w, int h)
    {
        long sumSq = 0;
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            int dr = a[o] - b[i].R;
            int dg = a[o + 1] - b[i].G;
            int db = a[o + 2] - b[i].B;
            sumSq += (long)(dr * dr) + (dg * dg) + (db * db);
        }

        double mse = sumSq / (double)(w * h * 3);
        return mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static double EncodeDecodePsnr(byte[] rgba, int w, int h, int quality)
    {
        byte[] vp8 = Vp8Encoder.Encode(rgba, w, h, quality);
        byte[] webp = WebpContainerWriter.EncodeLossy(vp8, ReadOnlySpan<byte>.Empty, w, h);

        using Image<Rgba32> image = Image.Load<Rgba32>(webp);
        Assert.Equal(w, image.Width);
        Assert.Equal(h, image.Height);
        var decoded = new Rgba32[w * h];
        image.CopyPixelDataTo(decoded);
        return Psnr(rgba, decoded, w, h);
    }

    [Theory]
    // Floors lock in the in-loop deblocking-filter gains (the VP8 path is integer-only
    // and deterministic, so PSNR is identical across runtimes).
    [InlineData(95, 41.0)]
    [InlineData(75, 35.0)]
    [InlineData(50, 33.0)]
    public void Gradient_DecodesWithExpectedPsnr(int quality, double floor)
    {
        double psnr = EncodeDecodePsnr(Gradient(96, 64), 96, 64, quality);
        Assert.True(psnr > floor, $"gradient q{quality}: psnr {psnr:0.0} <= {floor}");
    }

    [Theory]
    // Synthetic per-pixel chroma noise is capped by 4:2:0 subsampling regardless of
    // quantizer, so these floors are about "decodes faithfully", not peak fidelity.
    [InlineData(95, 27.0)]
    [InlineData(75, 25.0)]
    [InlineData(50, 22.0)]
    public void PhotoLike_DecodesWithExpectedPsnr(int quality, double floor)
    {
        double psnr = EncodeDecodePsnr(PhotoLike(128, 96, 7), 128, 96, quality);
        Assert.True(psnr > floor, $"photo q{quality}: psnr {psnr:0.0} <= {floor}");
    }

    [Theory]
    [InlineData(97, 63)]   // non-16-multiple both dims (padding + crop)
    [InlineData(16, 16)]   // exactly one macroblock
    [InlineData(17, 13)]   // partial macroblock
    [InlineData(1, 1)]     // minimal
    [InlineData(3, 1)]     // 1-row
    [InlineData(1, 5)]     // 1-column
    public void OddDimensions_DecodeToCorrectSizeAndContent(int w, int h)
    {
        double psnr = EncodeDecodePsnr(Gradient(w, h), w, h, 80);
        // Tiny images are dominated by edge effects; require only that the decode is
        // valid and broadly faithful (a padding/crop bug shows as a gross mismatch).
        Assert.True(psnr > 19.0, $"{w}x{h}: psnr {psnr:0.0}");
    }
}
