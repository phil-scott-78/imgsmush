// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal;

/// <summary>
/// Shared "given a palette, emit it and remap the pixels" path. Extracted from
/// <see cref="Smush.Quantize"/> so the normal quantizer and the fixed-palette path
/// (used by responsive sets that share one master palette across breakpoints) build
/// their <see cref="SmushResult"/> through exactly the same code.
/// </summary>
internal static class PaletteRemap
{
    /// <summary>
    /// Emits <paramref name="palette"/> as RGBA8 bytes and remaps every pixel of
    /// <paramref name="rgba"/> to it (plain nearest-color when
    /// <see cref="SmushOptions.DitheringLevel"/> is 0, otherwise edge-modulated
    /// serpentine Floyd-Steinberg), wrapping the result with the supplied
    /// <paramref name="quality"/>.
    /// </summary>
    public static SmushResult BuildResult(
        FPixel[] palette,
        int quality,
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions opts,
        in GammaLut gammaLut)
    {
        // Palette emission: FPixel -> RGBA8 (the inverse gamma path keeps palette
        // colours consistent with the histogram forward curve).
        var paletteBytes = new byte[palette.Length * 4];
        for (var i = 0; i < palette.Length; i++)
        {
            var c = palette[i].ToRgba8(gammaLut);
            var o = i * 4;
            paletteBytes[o + 0] = c.R;
            paletteBytes[o + 1] = c.G;
            paletteBytes[o + 2] = c.B;
            paletteBytes[o + 3] = c.A;
        }

        // Remap. DitheringLevel == 0 -> plain nearest-color.
        // DitheringLevel > 0 -> serpentine Floyd-Steinberg, per-pixel dither strength
        // modulated by an edge/contrast map so flat regions stay clean.
        var remapMap = new NearestMap(palette);
        byte[] indices;
        if (opts.DitheringLevel > 0f)
        {
            var contrast = new ContrastMap(rgba, width, height, gammaLut);
            indices = RemapDither.Remap(
                rgba, width, height, remapMap, palette, contrast, opts.DitheringLevel, gammaLut);
        }
        else
        {
            indices = Remap.RemapNoDither(rgba, width, height, remapMap, gammaLut);
        }

        return new SmushResult(width, height, paletteBytes, indices, quality);
    }

    /// <summary>
    /// Quantizes <paramref name="rgba"/> against a FIXED palette: scores quality by
    /// remapping error against <paramref name="palette"/> (alpha-weighted, like the
    /// normal quantizer), applies the <see cref="SmushOptions.MinQuality"/> gate,
    /// then emits the indexed result via <see cref="BuildResult"/>.
    /// </summary>
    /// <param name="rgba">Tightly-packed RGBA8 pixels, row-major.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="palette">The fixed palette to remap to.</param>
    /// <param name="opts">Quantization options (dithering, MinQuality).</param>
    /// <param name="gammaLut">Gamma tables for pixel conversion.</param>
    /// <param name="normalizedHistogram">
    /// Optional pre-built, weight-normalized histogram of <paramref name="rgba"/> for
    /// the quality score; <see langword="null"/> builds one.
    /// </param>
    public static SmushResult RemapToPalette(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        FPixel[] palette,
        SmushOptions opts,
        in GammaLut gammaLut,
        HistItem[]? normalizedHistogram = null)
    {
        var histogram = normalizedHistogram
                        ?? BuildNormalizedHistogram(rgba, width, height, opts, gammaLut);

        var qualityMap = new NearestMap(palette);
        var qualityError = KMeans.ComputeAlphaWeightedError(histogram, qualityMap);
        var quality = QuantizationFeedback.ErrorToQuality(qualityError);

        if (quality < opts.MinQuality)
        {
            throw new SmushException(
                $"Quality {quality} is below MinQuality {opts.MinQuality}.",
                QuantizationFailureReason.QualityBelowMinimum);
        }

        return BuildResult(palette, quality, rgba, width, height, opts, gammaLut);
    }

    /// <summary>
    /// Builds a histogram of <paramref name="rgba"/> and normalizes its weights to
    /// sum to 1 (the convention the quality curve and palette-finders expect).
    /// </summary>
    public static HistItem[] BuildNormalizedHistogram(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions opts,
        in GammaLut gammaLut)
    {
        var histogram = Histogram.Build(rgba, width, height, opts, gammaLut);
        NormalizeWeights(histogram);
        return histogram;
    }

    /// <summary>Scales every histogram weight so they sum to 1 (no-op if total is 0).</summary>
    public static void NormalizeWeights(HistItem[] histogram)
    {
        double total = 0;
        for (var i = 0; i < histogram.Length; i++)
        {
            total += histogram[i].Weight;
        }

        if (total > 0)
        {
            var inv = (float)(1.0 / total);
            for (var i = 0; i < histogram.Length; i++)
            {
                histogram[i].Weight *= inv;
            }
        }
    }
}