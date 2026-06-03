// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using System.Runtime.InteropServices;
using ImgSmush;

namespace ImgSmush.Internal;

/// <summary>
/// Builds a weighted color histogram from an RGBA8 image (packing, posterization
/// by speed, gamma expansion, premultiplication). Named <c>Histogram</c> per the
/// project contract; corresponds to the spec's <c>HistogramBuilder</c>.
/// See Spec 02.
/// </summary>
internal static class Histogram
{
    /// <summary>
    /// Builds a histogram from an RGBA8 image.
    /// </summary>
    /// <param name="rgba">Tightly-packed RGBA8 pixels, row-major.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="opts">Quantization options (Speed, Gamma used here).</param>
    /// <param name="gammaLut">Pre-built gamma expansion tables.</param>
    /// <param name="importanceMap">
    /// Optional per-pixel weight map; <see langword="null"/> = uniform weights.
    /// </param>
    /// <returns>
    /// Flat array of unique color entries, ready for median-cut / k-means.
    /// </returns>
    public static HistItem[] Build(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions opts,
        in GammaLut gammaLut,
        IImportanceMap? importanceMap = null)
    {
        int pixelCount = width * height;
        if (pixelCount <= 0 || rgba.Length < pixelCount * 4)
        {
            return [];
        }

        int bitsDropped = BitsDroppedForSpeed(opts.Speed);
        byte channelMask = (byte)(0xFF << bitsDropped);

        // Cap the upfront capacity hint to avoid over-allocating for huge images.
        int capacity = Math.Min(pixelCount, 1 << 20);
        var counts = new Dictionary<uint, float>(capacity);

        int stride = width * 4;
        for (int row = 0; row < height; row++)
        {
            ReadOnlySpan<byte> rowSpan = rgba.Slice(row * stride, stride);
            for (int col = 0; col < width; col++)
            {
                int p = col * 4;

                // Posterize first, then pack into a platform-independent key with
                // R in the most-significant byte (explicit shifts, not a cast).
                byte r = (byte)(rowSpan[p] & channelMask);
                byte g = (byte)(rowSpan[p + 1] & channelMask);
                byte b = (byte)(rowSpan[p + 2] & channelMask);
                byte a = (byte)(rowSpan[p + 3] & channelMask);

                uint key = ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;

                float importance = importanceMap?.GetWeight(row, col) ?? 1f;
                ref float slot = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, key, out _);
                slot += importance;
            }
        }

        var histItems = new HistItem[counts.Count];
        int i = 0;
        foreach (KeyValuePair<uint, float> kvp in counts)
        {
            uint key = kvp.Key;
            float weight = kvp.Value;

            byte r = (byte)(key >> 24);
            byte g = (byte)(key >> 16);
            byte b = (byte)(key >> 8);
            byte a = (byte)key;

            FPixel color = FPixel.FromRgba8(r, g, b, a, gammaLut);
            histItems[i++] = new HistItem
            {
                Color = color,
                Weight = weight,
            };
        }

        return histItems;
    }

    /// <summary>
    /// Number of low-order bits dropped per channel for the given speed
    /// (0..4). See Spec 02 §3.1. Tunable against the oracle.
    /// </summary>
    /// <param name="speed">Speed setting, 1..10.</param>
    /// <returns>Bits dropped per channel, 0..4.</returns>
    public static int BitsDroppedForSpeed(int speed)
    {
        // Spec 02 §3.1 mapping. Speed is clamped defensively so out-of-range
        // callers still get a sane bucket count.
        return speed switch
        {
            <= 3 => 0,
            4 or 5 => 1,
            6 or 7 => 2,
            8 or 9 => 3,
            _ => 4,
        };
    }
}
