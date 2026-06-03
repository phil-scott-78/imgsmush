// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush.Tests;

/// <summary>
/// Procedurally generates deterministic RGBA byte buffers for the pure-managed
/// ImgSmush tests. No external image files and no non-deterministic randomness,
/// so results are reproducible across runs and platforms. (This is a small,
/// self-contained copy of the generators the managed-only tests need; the
/// oracle-comparison suite keeps its own richer copy.)
/// </summary>
public static class TestImages
{
    /// <summary>
    /// A smooth opaque RGB gradient: R varies along X, G varies along Y, B is a
    /// blend of both.
    /// </summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>Tightly-packed RGBA bytes, length <c>width*height*4</c>.</returns>
    public static byte[] Gradient(int width, int height)
    {
        var data = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                byte r = (byte)(width <= 1 ? 0 : x * 255 / (width - 1));
                byte g = (byte)(height <= 1 ? 0 : y * 255 / (height - 1));
                data[i + 0] = r;
                data[i + 1] = g;
                data[i + 2] = (byte)((r + g) / 2);
                data[i + 3] = 255;
            }
        }

        return data;
    }

    /// <summary>
    /// A gradient with a varying alpha channel: RGB gradient as in
    /// <see cref="Gradient(int, int)"/> with alpha ramping from 0 to 255 along X.
    /// </summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>Tightly-packed RGBA bytes, length <c>width*height*4</c>.</returns>
    public static byte[] GradientWithAlpha(int width, int height)
    {
        var data = Gradient(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                data[i + 3] = (byte)(width <= 1 ? 255 : x * 255 / (width - 1));
            }
        }

        return data;
    }
}
