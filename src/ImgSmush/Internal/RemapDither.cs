// SPDX-License-Identifier: MIT

using System.Numerics;

namespace ImgSmush.Internal;

/// <summary>
/// Serpentine (boustrophedon) Floyd-Steinberg error-diffusion remap. For
/// <c>DitheringLevel &gt; 0</c> each input pixel is converted to its internal
/// <see cref="FPixel"/> representation, accumulated error is added, the nearest
/// palette entry is chosen, and the resulting quantization error is diffused to
/// not-yet-visited neighbours using the classic FS kernel.
/// </summary>
/// <remarks>
/// <para>
/// Key properties:
/// </para>
/// <list type="bullet">
/// <item>
/// <b>Working space.</b> Error is carried in <see cref="FPixel"/> /
/// <see cref="Vector4"/> space (premultiplied, gamma-corrected RGB + linear
/// alpha) - the same space the nearest-color search uses - so diffusion is
/// consistent with palette selection.
/// </item>
/// <item>
/// <b>Serpentine order.</b> Even rows scan left-to-right, odd rows
/// right-to-left. On right-to-left rows the kernel is mirrored horizontally so
/// error always flows toward not-yet-processed pixels, which avoids the
/// directional "worm" artefacts of a fixed-direction scan.
/// </item>
/// <item>
/// <b>Classic FS kernel</b> (denominator 16): <c>7</c> to the next pixel in
/// the scan direction, and <c>3 / 5 / 1</c> to the three pixels on the next
/// row (diagonal-back, straight-down, diagonal-forward).
/// </item>
/// <item>
/// <b>Strength modulation.</b> The error pushed from each pixel is scaled by
/// <c>DitheringLevel * edgeWeight</c> where <c>edgeWeight</c> comes from
/// <see cref="ContrastMap"/>, so flat areas receive little dither and edges
/// receive the full amount.
/// </item>
/// <item>
/// <b>Clamping.</b> Accumulated per-channel error is clamped to
/// <see cref="ErrorClamp"/> before use to prevent runaway diffusion / halos.
/// </item>
/// </list>
/// </remarks>
internal static class RemapDither
{
    /// <summary>
    /// Maximum absolute accumulated error per channel (in the gamma-corrected
    /// [0,1] working space) carried into any single pixel. Bounds runaway
    /// diffusion and halo artefacts around saturated edges. Tunable.
    /// </summary>
    private const float ErrorClamp = 1.0f;

    /// <summary>
    /// Floyd-Steinberg error-diffusion remap in serpentine scan order.
    /// </summary>
    /// <param name="rgba">Tightly-packed RGBA8 pixels, row-major.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="nearestMap">Nearest-color index over the fixed palette.</param>
    /// <param name="palette">
    /// Palette in <see cref="FPixel"/> space, index-aligned with
    /// <paramref name="nearestMap"/>; used to compute the quantization error.
    /// </param>
    /// <param name="ditheringLevel">User dithering level in <c>(0, 1]</c>.</param>
    /// <param name="gammaLut">Gamma tables for input pixel conversion.</param>
    /// <returns>
    /// A <c>byte[]</c> of length <c>width * height</c>; each byte is a palette
    /// index in <c>[0, ColorCount)</c>.
    /// </returns>
    public static byte[] Remap(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        NearestMap nearestMap,
        ReadOnlySpan<FPixel> palette,
        float ditheringLevel,
        in GammaLut gammaLut)
    {
        var pixelCount = width * height;
        var indices = new byte[pixelCount];
        if (pixelCount == 0)
        {
            return indices;
        }

        // Index the palette span directly in the hot loop. The whole method is
        // synchronous with no closures, so the span never has to cross an async
        // or lambda boundary; copying it into a temporary array first would only
        // add an allocation for no benefit.

        // Error buffers. We only ever need the current row's residual error and
        // the next row's accumulating error; ping-pong them per row so memory is
        // O(width) rather than O(width*height).
        var curError = new Vector4[width];
        var nextError = new Vector4[width];

        // The dither-strength edge weights come from a luminance gradient that reaches one
        // row down, so we slide a current/next luminance row pair (and compute each edge
        // weight inline below) rather than materializing a full width*height contrast map.
        var lumCur = new float[width];
        var lumNext = new float[width];
        ContrastMap.ComputeRowLuma(rgba, gammaLut, 0, width, lumCur);

        var stride = width * 4;
        var clampMin = new Vector4(-ErrorClamp);
        var clampMax = new Vector4(ErrorClamp);

        for (var row = 0; row < height; row++)
        {
            var leftToRight = (row & 1) == 0;
            var rowSpan = rgba.Slice(row * stride, stride);
            var destBase = row * width;

            var hasNextRow = row + 1 < height;
            if (hasNextRow)
            {
                ContrastMap.ComputeRowLuma(rgba, gammaLut, row + 1, width, lumNext);
            }

            // Clear the next-row accumulator before we start diffusing into it.
            Array.Clear(nextError);

            var startCol = leftToRight ? 0 : width - 1;
            var endCol = leftToRight ? width : -1;
            var step = leftToRight ? 1 : -1;

            for (var col = startCol; col != endCol; col += step)
            {
                var p = col * 4;
                var src = FPixel.FromRgba8(
                    rowSpan[p], rowSpan[p + 1], rowSpan[p + 2], rowSpan[p + 3], gammaLut);

                // Clamp the accumulated error at READ TIME (when it is consumed
                // for this pixel) rather than when it is written by neighbours.
                // The buffers therefore hold the true unbounded diffused sums; the
                // [-ErrorClamp, +ErrorClamp] bound is applied only to the value
                // actually fed into the search, so it caps the visible halo/runaway
                // without distorting how error is split across the FS kernel.
                var accum = Vector4.Clamp(curError[col], clampMin, clampMax);
                FPixel target = new(src.Value + accum);

                (var idx, _) = nearestMap.Search(target);
                indices[destBase + col] = (byte)idx;

                // Quantization error = what we wanted minus what we picked. This is
                // a full Vector4 in (premultiplied RGB + linear alpha) space, so
                // the ALPHA channel is diffused alongside RGB: error from picking a
                // palette entry whose opacity differs is spread to neighbours just
                // like color error, which keeps soft/antialiased alpha edges smooth.
                var quantError = target.Value - palette[idx].Value;

                // Modulate the pushed error by dither level and the edge weight so
                // flat areas diffuse little and edges diffuse the full amount. The edge
                // weight is derived inline from the sliding luminance window (right and
                // down neighbours), so no full-image contrast map is needed.
                var here = lumCur[col];
                var right = lumCur[col + 1 < width ? col + 1 : col];
                var down = hasNextRow ? lumNext[col] : here;
                var strength = ditheringLevel * ContrastMap.EdgeWeight(here, right, down);
                var push = quantError * strength;

                // Distribute with the FS kernel (denominator 16). On right-to-left
                // rows the horizontal direction is mirrored so error always flows
                // toward not-yet-processed pixels.
                var fwdCol = col + step; // next pixel in scan direction
                var backCol = col - step; // previous pixel (already processed)

                // 7/16 -> next pixel in scan direction (same row).
                if ((uint)fwdCol < (uint)width)
                {
                    curError[fwdCol] += push * (7f / 16f);
                }

                if (row + 1 < height)
                {
                    // 3/16 -> diagonal-back on next row (opposite scan direction).
                    if ((uint)backCol < (uint)width)
                    {
                        nextError[backCol] += push * (3f / 16f);
                    }

                    // 5/16 -> straight down on next row.
                    nextError[col] += push * (5f / 16f);

                    // 1/16 -> diagonal-forward on next row (scan direction).
                    if ((uint)fwdCol < (uint)width)
                    {
                        nextError[fwdCol] += push * (1f / 16f);
                    }
                }
            }

            // Promote next-row error to the current-row buffer for the next pass, and
            // advance the luminance window (this row's "next" becomes the next row's "cur").
            (curError, nextError) = (nextError, curError);
            if (hasNextRow)
            {
                (lumCur, lumNext) = (lumNext, lumCur);
            }
        }

        return indices;
    }
}