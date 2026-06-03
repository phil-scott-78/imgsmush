// SPDX-License-Identifier: MIT
// Gate for the public Smush.ToWebp surface: lossy+alpha (alpha lossless/exact, RGB
// lossy) and fully lossless, both verified by decoding with ImageSharp.

using ImgSmush;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class WebpPublicApiTests
{
    private static byte[] ImageWithAlpha(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 255 / Math.Max(1, w - 1));
                rgba[o + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
                rgba[o + 2] = 96;
                // Alpha pattern with fully opaque, fully transparent and mid values.
                rgba[o + 3] = (byte)((x + y) % 256);
            }
        }

        return rgba;
    }

    private static Rgba32[] Decode(byte[] webp, int w, int h)
    {
        using Image<Rgba32> image = Image.Load<Rgba32>(webp);
        Assert.Equal(w, image.Width);
        Assert.Equal(h, image.Height);
        var px = new Rgba32[w * h];
        image.CopyPixelDataTo(px);
        return px;
    }

    [Fact]
    public void Lossy_WithAlpha_KeepsAlphaExact_AndRgbClose()
    {
        const int w = 80;
        const int h = 64;
        byte[] rgba = ImageWithAlpha(w, h);

        byte[] webp = Smush.ToWebp(rgba, w, h); // lossy default
        Rgba32[] decoded = Decode(webp, w, h);

        // Alpha is losslessly compressed -> exact.
        for (int i = 0; i < w * h; i++)
        {
            Assert.Equal(rgba[(i * 4) + 3], decoded[i].A);
        }

        // RGB is lossy; measure PSNR only where the pixel is at least partly visible.
        long sumSq = 0;
        long count = 0;
        for (int i = 0; i < w * h; i++)
        {
            if (rgba[(i * 4) + 3] == 0)
            {
                continue; // hidden RGB under fully-transparent pixels
            }

            int dr = rgba[i * 4] - decoded[i].R;
            int dg = rgba[(i * 4) + 1] - decoded[i].G;
            int db = rgba[(i * 4) + 2] - decoded[i].B;
            sumSq += (long)(dr * dr) + (dg * dg) + (db * db);
            count += 3;
        }

        double mse = sumSq / (double)count;
        double psnr = 10.0 * Math.Log10(255.0 * 255.0 / mse);
        Assert.True(psnr > 28.0, $"visible RGB psnr {psnr:0.0}");
    }

    [Fact]
    public void Lossy_OpaqueImage_OmitsAlphaButStillDecodes()
    {
        const int w = 48;
        const int h = 32;
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            rgba[o] = (byte)(i % 200);
            rgba[o + 1] = (byte)((i * 3) % 200);
            rgba[o + 2] = (byte)((i * 7) % 200);
            rgba[o + 3] = 255;
        }

        byte[] webp = Smush.ToWebp(rgba, w, h);
        Rgba32[] decoded = Decode(webp, w, h);
        Assert.All(decoded, p => Assert.Equal(255, p.A));
    }

    [Fact]
    public void Lossless_RoundTripsExactly_IncludingAlpha()
    {
        const int w = 40;
        const int h = 40;
        byte[] rgba = ImageWithAlpha(w, h);

        byte[] webp = Smush.ToWebp(rgba, w, h, new WebpOptions { Lossless = true });
        Rgba32[] decoded = Decode(webp, w, h);

        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            Assert.Equal(rgba[o], decoded[i].R);
            Assert.Equal(rgba[o + 1], decoded[i].G);
            Assert.Equal(rgba[o + 2], decoded[i].B);
            Assert.Equal(rgba[o + 3], decoded[i].A);
        }
    }

    [Fact]
    public void ToWebp_RejectsBadInput()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Smush.ToWebp(new byte[16], 0, 2));
        Assert.Throws<ArgumentException>(() => Smush.ToWebp(new byte[4], 10, 10));
    }
}
