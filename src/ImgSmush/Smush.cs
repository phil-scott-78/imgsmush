// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

// -----------------------------------------------------------------------------
// Clean-room pure-C# reimplementation of the well-known quantization techniques
// (median cut, k-means / Voronoi iteration, vantage-point nearest-color search,
// and standards-compliant indexed-PNG encoding). This code contains NO code
// derived from the GPL libimagequant / imagequant sources; it was written solely
// from the design specs in docs/port-spec and general public descriptions of
// these algorithms. Intended for permissive licensing.
// -----------------------------------------------------------------------------

using ImgSmush.Internal;
using ImgSmush.Internal.Webp;

namespace ImgSmush;

/// <summary>
/// Public entry point for the standalone, pure-C# ImgSmush color quantizer.
/// Converts 32-bit RGBA images into an 8-bit palette (indexed) representation.
/// </summary>
public static class Smush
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

        long required = (long)width * height * 4;
        if (rgba.Length < required)
        {
            throw new ArgumentException(
                $"RGBA buffer is {rgba.Length} bytes but {required} are required for a {width}x{height} image.",
                nameof(rgba));
        }

        SmushOptions opts = (options ?? new SmushOptions()).Validated();

        GammaLut gammaLut = GammaLut.Build(opts.Gamma);

        // --- Histogram (Spec 02). Weight == raw pixel counts. ---
        HistItem[] histogram = Histogram.Build(rgba, width, height, opts, gammaLut);

        // Degenerate input (e.g. zero unique colors): emit a single black entry so
        // the result is always a valid 1-color indexed image.
        if (histogram.Length == 0)
        {
            byte[] fallbackPalette = [0, 0, 0, 0];
            byte[] fallbackIndices = new byte[width * height];
            return new SmushResult(width, height, fallbackPalette, fallbackIndices, 100);
        }

        // --- Weight normalization (Group C note 1) ---
        // Histogram weights are raw pixel counts; KMeans/feedback assume weights
        // sum to 1 so that total weighted squared error lands in [0, 1]. Median-cut
        // is scale-invariant w.r.t. weight, so normalizing up front is safe for the
        // whole pipeline.
        double totalWeight = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            totalWeight += histogram[i].Weight;
        }

        if (totalWeight > 0)
        {
            float invTotal = (float)(1.0 / totalWeight);
            for (int i = 0; i < histogram.Length; i++)
            {
                histogram[i].Weight *= invTotal;
            }
        }

        // --- Median cut (Spec 03): initial palette ---
        List<ColorBox> boxes = MedianCut.Cut(histogram, opts.MaxColors);

        var medianCutPalette = new FPixel[boxes.Count];
        for (int i = 0; i < boxes.Count; i++)
        {
            medianCutPalette[i] = boxes[i].Centroid;
        }

        // Measure the raw median-cut palette error against the histogram.
        var medianCutMap = new NearestMap(medianCutPalette);
        float medianCutError = KMeans.ComputeError(histogram, medianCutMap);

        // --- K-means refinement (Spec 04) ---
        var kMeansPalette = new FPixel[medianCutPalette.Length];
        Array.Copy(medianCutPalette, kMeansPalette, medianCutPalette.Length);
        int iterations = KMeans.IterationsForSpeed(opts.Speed);
        float kMeansError = KMeans.Run(kMeansPalette, histogram, iterations);

        // --- Feedback: pick the better candidate, score quality, gate MinQuality ---
        (FPixel[] bestPalette, int quality) = QuantizationFeedback.SelectBest(
            medianCutPalette,
            medianCutError,
            kMeansPalette,
            kMeansError,
            histogram,
            opts.MinQuality);

        // --- Palette emission: FPixel -> RGBA8 (Group C note 3 keeps the
        // power-law inverse consistent with the histogram forward curve). ---
        var paletteBytes = new byte[bestPalette.Length * 4];
        for (int i = 0; i < bestPalette.Length; i++)
        {
            Rgba8 c = bestPalette[i].ToRgba8(gammaLut);
            int o = i * 4;
            paletteBytes[o + 0] = c.R;
            paletteBytes[o + 1] = c.G;
            paletteBytes[o + 2] = c.B;
            paletteBytes[o + 3] = c.A;
        }

        // --- Remap (Spec 05 §3): per-pixel palette assignment ---
        // DitheringLevel == 0 -> plain nearest-color. DitheringLevel > 0 ->
        // serpentine Floyd-Steinberg error diffusion, with per-pixel dither
        // strength modulated by an edge/contrast map so flat regions stay clean.
        var remapMap = new NearestMap(bestPalette);
        byte[] indices;
        if (opts.DitheringLevel > 0f)
        {
            var contrast = new ContrastMap(rgba, width, height, gammaLut);
            indices = RemapDither.Remap(
                rgba, width, height, remapMap, bestPalette, contrast, opts.DitheringLevel, gammaLut);
        }
        else
        {
            indices = Remap.RemapNoDither(rgba, width, height, remapMap, gammaLut);
        }

        return new SmushResult(width, height, paletteBytes, indices, quality);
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
        SmushResult result = Quantize(rgba, width, height, options);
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

        long required = (long)width * height * 4;
        if (rgba.Length < required)
        {
            throw new ArgumentException(
                $"RGBA buffer is {rgba.Length} bytes but {required} are required for a {width}x{height} image.",
                nameof(rgba));
        }

        WebpOptions opts = (options ?? new WebpOptions()).Validated();

        if (opts.Lossless)
        {
            byte[] vp8lStream = Vp8lEncoder.EncodeLiteral(rgba, width, height);
            return WebpContainerWriter.EncodeLossless(vp8lStream, width, height);
        }

        byte[] vp8 = Vp8Encoder.Encode(rgba, width, height, opts.Quality);
        byte[] alpha = AlphaEncoder.IsOpaque(rgba, width, height)
            ? Array.Empty<byte>()
            : AlphaEncoder.EncodeFromRgba(rgba, width, height);
        return WebpContainerWriter.EncodeLossy(vp8, alpha, width, height);
    }
}
