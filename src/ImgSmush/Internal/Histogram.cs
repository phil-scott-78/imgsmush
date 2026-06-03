// SPDX-License-Identifier: MIT

using System.Runtime.InteropServices;

namespace ImgSmush.Internal;

/// <summary>
/// Builds a weighted color histogram from an RGBA8 image (packing, posterization
/// by speed, gamma expansion, premultiplication).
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
        var pixelCount = width * height;
        if (pixelCount <= 0 || rgba.Length < pixelCount * 4)
        {
            return [];
        }

        var bitsDropped = BitsDroppedForSpeed(opts.Speed);
        var channelMask = (byte)(0xFF << bitsDropped);

        // Cap the upfront capacity hint to avoid over-allocating for huge images.
        var capacity = Math.Min(pixelCount, 1 << 20);
        var counts = new Dictionary<uint, float>(capacity);

        var stride = width * 4;
        for (var row = 0; row < height; row++)
        {
            var rowSpan = rgba.Slice(row * stride, stride);
            for (var col = 0; col < width; col++)
            {
                var p = col * 4;

                // Posterize first, then pack into a platform-independent key with
                // R in the most-significant byte (explicit shifts, not a cast).
                var r = (byte)(rowSpan[p] & channelMask);
                var g = (byte)(rowSpan[p + 1] & channelMask);
                var b = (byte)(rowSpan[p + 2] & channelMask);
                var a = (byte)(rowSpan[p + 3] & channelMask);

                var key = ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;

                var importance = importanceMap?.GetWeight(row, col) ?? 1f;
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, key, out _);
                slot += importance;
            }
        }

        var histItems = new HistItem[counts.Count];
        var i = 0;
        foreach (var kvp in counts)
        {
            var key = kvp.Key;
            var weight = kvp.Value;

            var r = (byte)(key >> 24);
            var g = (byte)(key >> 16);
            var b = (byte)(key >> 8);
            var a = (byte)key;

            var color = FPixel.FromRgba8(r, g, b, a, gammaLut);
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
    /// (0..4). Tunable.
    /// </summary>
    /// <param name="speed">Speed setting, 1..10.</param>
    /// <returns>Bits dropped per channel, 0..4.</returns>
    public static int BitsDroppedForSpeed(int speed)
    {
        // Speed is clamped defensively so out-of-range callers still get a sane
        // bucket count.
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