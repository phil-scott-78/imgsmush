// SPDX-License-Identifier: MIT
// Deterministic synthetic source images + an ImageSharp JPEG encoder wrapper. Lets the
// suite generate its own corpus at test time (no committed binaries, runs on every OS).

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace ImgSmush.Jpeg.Tests;

internal static class JpegTestImages
{
    /// <summary>A smooth two-axis colour gradient (kind to chroma subsampling).</summary>
    internal static byte[] Gradient(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = ((y * width) + x) * 4;
                rgba[o] = (byte)(x * 255 / Math.Max(1, width - 1));
                rgba[o + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                rgba[o + 2] = (byte)((x + y) * 255 / Math.Max(1, width + height - 2));
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    /// <summary>Saturated vertical colour bars — sharp chroma edges that stress upsampling.</summary>
    internal static byte[] ColorBars(int width, int height)
    {
        (byte R, byte G, byte B)[] bars =
        {
            (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 0),
            (255, 0, 255), (0, 255, 255), (255, 255, 255), (0, 0, 0),
        };

        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var bar = bars[(x / 8) % bars.Length];
                var o = ((y * width) + x) * 4;
                rgba[o] = bar.R;
                rgba[o + 1] = bar.G;
                rgba[o + 2] = bar.B;
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    /// <summary>A smooth base with deterministic high-frequency detail — photo-like AC energy.</summary>
    internal static byte[] Photo(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Sin(x * 0.10) * 60 + 128;
                var sy = Math.Sin(y * 0.07) * 50 + 120;
                var detail = ((x * 73) ^ (y * 19)) & 31; // structured, low-amplitude "texture"
                var o = ((y * width) + x) * 4;
                rgba[o] = Clamp(sx + detail);
                rgba[o + 1] = Clamp(sy + detail);
                rgba[o + 2] = Clamp((sx + sy) / 2 - detail);
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    /// <summary>A grayscale ramp + rings (for luminance-only JPEGs).</summary>
    internal static byte[] Gray(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        var cx = width / 2.0;
        var cy = height / 2.0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var d = Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                var g = Clamp((Math.Sin(d * 0.3) * 80) + 128);
                var o = ((y * width) + x) * 4;
                rgba[o] = g;
                rgba[o + 1] = g;
                rgba[o + 2] = g;
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    /// <summary>Encodes raw RGBA to a JPEG via ImageSharp at the given colour mode and quality.</summary>
    internal static byte[] Encode(byte[] rgba, int width, int height, JpegColorType color, int quality)
    {
        using var image = Image.LoadPixelData<Rgba32>(rgba, width, height);
        var encoder = new JpegEncoder { Quality = quality, ColorType = color };
        using var ms = new MemoryStream();
        image.Save(ms, encoder);
        return ms.ToArray();
    }

    private static byte Clamp(double v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : (int)Math.Round(v));
}
