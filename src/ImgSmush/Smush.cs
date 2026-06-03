// SPDX-License-Identifier: MIT

using ImgSmush.Internal;
using ImgSmush.Internal.Webp;

namespace ImgSmush;

/// <summary>
/// Public entry point for the standalone, pure-C# ImgSmush color quantizer.
/// Converts 32-bit RGBA images into an 8-bit palette (indexed) representation.
/// </summary>
public static partial class Smush
{
    /// <summary>
    /// Quantizes a tightly-packed RGBA8 image into a palette plus per-pixel
    /// indices.
    /// </summary>
    /// <param name="rgba">
    /// Tightly-packed <c>R G B A</c> bytes, row-major, exactly
    /// <paramref name="width"/> * <paramref name="height"/> * 4 bytes.
    /// </param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="options">
    /// Quantization options; <see langword="null"/> uses defaults.
    /// </param>
    /// <returns>The quantization result (palette, indices, quality).</returns>
    public static SmushResult Quantize(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions? options = null)
    {
        // --- Input validation ---
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        var required = (long)width * height * 4;
        if (rgba.Length < required)
        {
            throw new ArgumentException(
                $"RGBA buffer is {rgba.Length} bytes but {required} are required for a {width}x{height} image.",
                nameof(rgba));
        }

        var opts = (options ?? new SmushOptions()).Validated();

        var gammaLut = GammaLut.Build(opts.Gamma);

        // --- Histogram. Weight == raw pixel counts. ---
        var histogram = Histogram.Build(rgba, width, height, opts, gammaLut);

        // Degenerate input (e.g. zero unique colors): emit a single black entry so
        // the result is always a valid 1-color indexed image.
        if (histogram.Length == 0)
        {
            byte[] fallbackPalette = [0, 0, 0, 0];
            var fallbackIndices = new byte[width * height];
            return new SmushResult(width, height, fallbackPalette, fallbackIndices, 100);
        }

        // --- Weight normalization ---
        // Histogram weights are raw pixel counts; KMeans/feedback assume weights
        // sum to 1 so that total weighted squared error lands in [0, 1]. Median-cut
        // is scale-invariant w.r.t. weight, so normalizing up front is safe for the
        // whole pipeline.
        double totalWeight = 0;
        for (var i = 0; i < histogram.Length; i++)
        {
            totalWeight += histogram[i].Weight;
        }

        if (totalWeight > 0)
        {
            var invTotal = (float)(1.0 / totalWeight);
            for (var i = 0; i < histogram.Length; i++)
            {
                histogram[i].Weight *= invTotal;
            }
        }

        // --- Median cut: initial palette ---
        var boxes = MedianCut.Cut(histogram, opts.MaxColors);

        var medianCutPalette = new FPixel[boxes.Count];
        for (var i = 0; i < boxes.Count; i++)
        {
            medianCutPalette[i] = boxes[i].Centroid;
        }

        // Measure the raw median-cut palette error against the histogram.
        var medianCutMap = new NearestMap(medianCutPalette);
        var medianCutError = KMeans.ComputeError(histogram, medianCutMap);

        // --- K-means refinement ---
        var kMeansPalette = new FPixel[medianCutPalette.Length];
        Array.Copy(medianCutPalette, kMeansPalette, medianCutPalette.Length);
        var iterations = KMeans.IterationsForSpeed(opts.Speed);
        var kMeansError = KMeans.Run(kMeansPalette, histogram, iterations);

        // --- Feedback: pick the better candidate, score quality, gate MinQuality ---
        (var bestPalette, var quality) = QuantizationFeedback.SelectBest(
            medianCutPalette,
            medianCutError,
            kMeansPalette,
            kMeansError,
            histogram,
            opts.MinQuality);

        // --- Palette emission (FPixel -> RGBA8) + remap ---
        // Shared with the fixed-palette path (PaletteRemap.RemapToPalette) so there
        // is one code path that, given a chosen palette, emits the palette bytes and
        // assigns per-pixel indices (plain nearest-color or Floyd-Steinberg).
        return PaletteRemap.BuildResult(
            bestPalette, quality, rgba, width, height, opts, gammaLut);
    }

    /// <summary>
    /// Quantizes a tightly-packed RGBA8 image and returns a standards-compliant
    /// 8-bit indexed PNG.
    /// </summary>
    /// <param name="rgba">
    /// Tightly-packed <c>R G B A</c> bytes, row-major, exactly
    /// <paramref name="width"/> * <paramref name="height"/> * 4 bytes.
    /// </param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="options">
    /// Quantization options; <see langword="null"/> uses defaults.
    /// </param>
    /// <returns>The encoded PNG file bytes.</returns>
    public static byte[] ToPng(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions? options = null)
    {
        var result = Quantize(rgba, width, height, options);
        return result.EncodePng();
    }

    /// <summary>
    /// Encodes a tightly-packed RGBA8 image as a WebP file. By default this is a
    /// <strong>lossy</strong> WebP (VP8) with a losslessly-compressed alpha channel
    /// when the image has transparency; set <see cref="WebpOptions.Lossless"/> for a
    /// fully lossless WebP (VP8L).
    /// </summary>
    /// <param name="rgba">
    /// Tightly-packed <c>R G B A</c> bytes, row-major, exactly
    /// <paramref name="width"/> * <paramref name="height"/> * 4 bytes.
    /// </param>
    /// <param name="width">Image width in pixels (1..16383 for lossy).</param>
    /// <param name="height">Image height in pixels (1..16383 for lossy).</param>
    /// <param name="options">WebP options; <see langword="null"/> uses lossy defaults.</param>
    /// <returns>The encoded WebP file bytes.</returns>
    public static byte[] ToWebp(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        WebpOptions? options = null)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        var required = (long)width * height * 4;
        if (rgba.Length < required)
        {
            throw new ArgumentException(
                $"RGBA buffer is {rgba.Length} bytes but {required} are required for a {width}x{height} image.",
                nameof(rgba));
        }

        var opts = (options ?? new WebpOptions()).Validated();

        if (opts.Lossless)
        {
            var vp8lStream = Vp8lEncoder.EncodeLiteral(rgba, width, height);
            return WebpContainerWriter.EncodeLossless(vp8lStream, width, height);
        }

        var vp8 = Vp8Encoder.Encode(rgba, width, height, opts.Quality);
        var alpha = AlphaEncoder.IsOpaque(rgba, width, height)
            ? Array.Empty<byte>()
            : AlphaEncoder.EncodeFromRgba(rgba, width, height);
        return WebpContainerWriter.EncodeLossy(vp8, alpha, width, height);
    }
}