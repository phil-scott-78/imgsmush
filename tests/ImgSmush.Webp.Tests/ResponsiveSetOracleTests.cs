// SPDX-License-Identifier: MIT
// Integration gate for Smush.GenerateResponsiveSet: produce a responsive set, decode
// each encoded variant with ImageSharp (independent ground truth), and check it is a
// valid image of the variant's reported size that faithfully matches the linear-light
// resample it was built from.

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class ResponsiveSetOracleTests
{
    private static byte[] Gradient(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 255 / Math.Max(1, w - 1));
                rgba[o + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
                rgba[o + 2] = (byte)(128 + ((x - y) % 64));
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] DecodeRgba(byte[] encoded, out int width, out int height)
    {
        using var image = Image.Load<Rgba32>(encoded);
        width = image.Width;
        height = image.Height;
        var decoded = new byte[width * height * 4];
        image.CopyPixelDataTo(decoded);
        return decoded;
    }

    [Fact]
    public void LossySet_EachVariantDecodesToReportedSizeAndMatchesResample()
    {
        const int w = 240;
        const int h = 160;
        var source = Gradient(w, h);

        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.WebpLossy,
            Webp = new WebpOptions { Quality = 80 },
            Filter = ResampleFilter.Mitchell,
            Targets =
            {
                ResponsiveTarget.Original("original"),
                ResponsiveTarget.Width("lg", 160),
                ResponsiveTarget.Width("md", 80),
            },
        };

        var set = Smush.GenerateResponsiveSet(source, w, h, options);

        foreach (var v in set.Variants)
        {
            var decoded = DecodeRgba(v.Bytes, out var dw, out var dh);
            Assert.Equal(v.Width, dw);
            Assert.Equal(v.Height, dh);

            // Reference = the same linear-light resample the set fed to the encoder.
            var reference = (v.Width == w && v.Height == h)
                ? source
                : Smush.Resize(source, w, h, v.Width, v.Height, ResampleFilter.Mitchell);

            var psnr = ImageMetrics.PsnrRgb(reference, decoded, dw, dh);
            Assert.True(psnr > 28.0, $"variant {v.Name} {dw}x{dh}: PSNR {psnr:0.0} dB vs its resample");
        }
    }

    [Fact]
    public void PngSet_EachVariantDecodesToReportedSize()
    {
        const int w = 200;
        const int h = 200;
        var source = Gradient(w, h);

        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.Png,
            SharedPalette = true,
            Targets =
            {
                ResponsiveTarget.Width("lg", 150),
                ResponsiveTarget.Width("md", 100),
                ResponsiveTarget.Width("sm", 50),
            },
        };

        var set = Smush.GenerateResponsiveSet(source, w, h, options);

        foreach (var v in set.Variants)
        {
            _ = DecodeRgba(v.Bytes, out var dw, out var dh);
            Assert.Equal(v.Width, dw);
            Assert.Equal(v.Height, dh);
        }
    }
}