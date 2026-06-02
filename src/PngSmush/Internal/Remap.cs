// SPDX-License-Identifier: MIT
// Part of PngSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace PngSmush.Internal;

/// <summary>
/// Non-dithered pixel-to-palette-index remapping (the <c>DitheringLevel == 0</c>
/// path). Each input pixel is converted to an <see cref="FPixel"/> and assigned
/// the index of its nearest palette entry via <see cref="NearestMap"/>. When
/// <c>DitheringLevel &gt; 0</c> the quantizer uses <see cref="RemapDither"/>
/// (serpentine Floyd-Steinberg) instead. Named <c>Remap</c> per the project
/// contract; corresponds to the spec's <c>Remapper</c>. See Spec 05 §3.
/// </summary>
internal static class Remap
{
    /// <summary>
    /// Pixel count at or below which the non-dithered remap runs sequentially
    /// (avoids thread-pool / partitioning overhead on tiny images). Above this,
    /// rows are processed in parallel. Tunable; does not affect output since rows
    /// are independent. Roughly a 64x64 image.
    /// </summary>
    public const int ParallelPixelThreshold = 4096;

    /// <summary>
    /// Assigns each RGBA8 pixel the index of its nearest palette entry.
    /// </summary>
    /// <param name="rgba">Tightly-packed RGBA8 pixels, row-major.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="nearestMap">Nearest-color index over the fixed palette.</param>
    /// <param name="gammaLut">Gamma tables for input pixel conversion.</param>
    /// <returns>
    /// A <c>byte[]</c> of length <c>width * height</c>; each byte is a palette
    /// index in <c>[0, ColorCount)</c>.
    /// </returns>
    public static byte[] RemapNoDither(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        NearestMap nearestMap,
        in GammaLut gammaLut)
    {
        int pixelCount = width * height;
        var indices = new byte[pixelCount];
        if (pixelCount == 0)
        {
            return indices;
        }

        // Non-dithered path: per-pixel nearest-color assignment with no error
        // diffusion. Selected only when DitheringLevel == 0; the dithered path
        // lives in RemapDither.
        //
        // Each output row depends only on its own input row (no error diffusion),
        // so rows are fully independent and the result is byte-identical whether
        // computed sequentially or in parallel. NearestMap.Search is read-only and
        // thread-safe (it only reads the immutable palette / VP-tree), so several
        // rows can be remapped concurrently. Tiny images stay sequential to avoid
        // thread-pool overhead.
        if (pixelCount < ParallelPixelThreshold)
        {
            for (int row = 0; row < height; row++)
            {
                RemapRow(rgba, width, row, nearestMap, gammaLut, indices);
            }
        }
        else
        {
            // The parallel body needs a heap-backed snapshot of the input because a
            // ReadOnlySpan cannot cross the lambda/closure boundary. Rent that
            // snapshot from the shared ArrayPool instead of allocating a fresh copy
            // every call: after warmup the rent is satisfied from the pool, so the
            // per-call ~width*height*4 copy no longer shows up as GC allocation.
            // The gammaLut is copied by value into the closure; both it and the
            // NearestMap are only read, so no synchronization is required.
            int rgbaLength = pixelCount * 4;
            byte[] pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(rgbaLength);
            try
            {
                rgba.Slice(0, rgbaLength).CopyTo(pixels);
                GammaLut lut = gammaLut;
                System.Threading.Tasks.Parallel.For(0, height, row =>
                {
                    RemapRow(pixels, width, row, nearestMap, lut, indices);
                });
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
            }
        }

        return indices;
    }

    /// <summary>
    /// Remaps a single row of <paramref name="rgba"/> into
    /// <paramref name="indices"/>. Reads only row <paramref name="row"/> of the
    /// input and writes only that row of the output, so concurrent calls on
    /// distinct rows never overlap.
    /// </summary>
    private static void RemapRow(
        ReadOnlySpan<byte> rgba,
        int width,
        int row,
        NearestMap nearestMap,
        in GammaLut gammaLut,
        byte[] indices)
    {
        int stride = width * 4;
        ReadOnlySpan<byte> rowSpan = rgba.Slice(row * stride, stride);
        int destBase = row * width;
        for (int col = 0; col < width; col++)
        {
            int p = col * 4;
            FPixel fp = FPixel.FromRgba8(
                rowSpan[p], rowSpan[p + 1], rowSpan[p + 2], rowSpan[p + 3], gammaLut);

            (int idx, _) = nearestMap.Search(fp);
            indices[destBase + col] = (byte)idx;
        }
    }
}
