// SPDX-License-Identifier: MIT
// Measures palettized lossless WebP vs the indexed PNG across content types, to
// confirm the LZ77 path closed the size gap. Writes a CSV summary for inspection.

using ImgSmush;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class LosslessSizeComparisonTests
{
    private static byte[] Gradient(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 255 / (w - 1));
                rgba[o + 1] = (byte)(y * 255 / (h - 1));
                rgba[o + 2] = 128;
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
                int baseR = (x * 200 / (w - 1)) + 30;
                int baseG = (y * 200 / (h - 1)) + 30;
                rgba[o] = (byte)Math.Clamp(baseR + rng.Next(-24, 25), 0, 255);
                rgba[o + 1] = (byte)Math.Clamp(baseG + rng.Next(-24, 25), 0, 255);
                rgba[o + 2] = (byte)Math.Clamp(128 + rng.Next(-24, 25), 0, 255);
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] Checkerboard(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                bool on = ((x / 8) + (y / 8)) % 2 == 0;
                byte v = (byte)(on ? 20 : 235);
                rgba[o] = v;
                rgba[o + 1] = v;
                rgba[o + 2] = v;
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    [Fact]
    public void LosslessWebp_IsCompetitiveWithIndexedPng()
    {
        const int w = 128;
        const int h = 96;
        (string Name, byte[] Rgba, int Colors)[] images =
        {
            ("gradient", Gradient(w, h), 64),
            ("photo-like", PhotoLike(w, h, 7), 256),
            ("checkerboard", Checkerboard(w, h), 2),
        };

        var lines = new List<string> { "name,colors,webp,png,ratio" };
        foreach (var (name, rgba, colors) in images)
        {
            SmushResult result = Smush.Quantize(rgba, w, h, new SmushOptions { MaxColors = colors, DitheringLevel = 0f });
            byte[] webp = result.EncodeWebpLossless();
            byte[] png = result.EncodePng();
            double ratio = (double)webp.Length / png.Length;
            lines.Add($"{name},{result.ColorCount},{webp.Length},{png.Length},{ratio:0.000}");

            // The palettized lossless WebP is a clear win on structured content and a
            // near-tie on incompressible noise (both sit at the entropy floor there).
            // Allow a 2% margin so the noisy case is robust to the quantizer picking a
            // slightly different palette across runtimes.
            Assert.True(webp.Length <= png.Length * 1.02, $"{name}: webp {webp.Length} vs png {png.Length}");
        }

        string csv = Path.Combine(Path.GetTempPath(), "imgsmush_lossless_sizes.csv");
        File.WriteAllLines(csv, lines);
    }
}
