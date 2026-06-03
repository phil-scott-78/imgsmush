// SPDX-License-Identifier: MIT

using System.Runtime.ExceptionServices;

using ImgSmush.Internal;
using ImgSmush.Internal.Resize;

namespace ImgSmush;

public static partial class Smush
{
    /// <summary>Lossy WebP (VP8) maximum dimension on either axis.</summary>
    private const int Vp8MaxDimension = 16383;

    /// <summary>
    /// Generates a series of downscaled, encoded variants of one source image (a
    /// responsive set: e.g. original / xl / lg / md / sm). The source is decoded to
    /// linear light ONCE and every target is resampled directly from it (never
    /// chained), so each size is quantized/encoded from full-precision pixels rather
    /// than from an already-quantized smaller image.
    /// </summary>
    /// <param name="rgba">
    /// Tightly-packed <c>R G B A</c> bytes, row-major, exactly
    /// <paramref name="width"/> * <paramref name="height"/> * 4 bytes.
    /// </param>
    /// <param name="width">Source width in pixels.</param>
    /// <param name="height">Source height in pixels.</param>
    /// <param name="options">The targets and per-set settings. Required.</param>
    /// <returns>The produced variants (in declared order) plus any skipped targets.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A source dimension is non-positive.</exception>
    /// <exception cref="ArgumentException">
    /// The buffer is too small; the target list is empty; target names are duplicated
    /// or empty; a target has invalid dimensions/density; a lossy-WebP variant would
    /// exceed 16383 px; or every target was skipped.
    /// </exception>
    /// <exception cref="SmushException">
    /// A palette-format variant cannot meet its <see cref="SmushOptions.MinQuality"/>.
    /// </exception>
    public static ResponsiveSet GenerateResponsiveSet(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        ResponsiveOptions options)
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

        ArgumentNullException.ThrowIfNull(options);

        var opts = options.Validated();
        if (opts.Targets.Count == 0)
        {
            throw new ArgumentException("At least one responsive target is required.", nameof(options));
        }

        // Snapshot the source onto the heap: the linear master decode reads it, and
        // native-size variants reuse it directly across (possibly parallel) workers.
        var source = rgba.Slice(0, (int)required).ToArray();

        // --- Plan every target (dimensions, no-upscale policy, effective options) ---
        var plans = new List<VariantPlan>(opts.Targets.Count);
        var skipped = new List<SkippedTarget>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var target in opts.Targets)
        {
            ValidateTarget(target, seenNames);

            (var outW, var outH, var clamped, var skip, var reason) =
                ResolveDimensions(target, width, height, opts.Upscale);
            if (skip)
            {
                skipped.Add(new SkippedTarget(target.Name, reason!));
                continue;
            }

            var format = target.FormatOverride ?? opts.Format;
            if (format == ResponsiveFormat.WebpLossy &&
                (outW > Vp8MaxDimension || outH > Vp8MaxDimension))
            {
                throw new ArgumentException(
                    $"Target '{target.Name}' resolves to {outW}x{outH}, but lossy WebP supports only " +
                    $"1..{Vp8MaxDimension} px per axis. Use WebpLossless/Png for this size, or request a smaller target.",
                    nameof(options));
            }

            plans.Add(new VariantPlan
            {
                Name = target.Name,
                OutW = outW,
                OutH = outH,
                Density = target.Density,
                IsClamped = clamped,
                Format = format,
                QuantizeOpts = EffectiveQuantizeOptions(target, opts, outW, outH),
                WebpOpts = EffectiveWebpOptions(target, opts, format),
            });
        }

        if (plans.Count == 0)
        {
            throw new ArgumentException(
                "All targets were skipped (every target exceeds the source and Upscale=Skip).",
                nameof(options));
        }

        // --- Phase A: produce each variant's RGBA (resample, or reuse source at native size) ---
        var needMaster = false;
        foreach (VariantPlan p in plans)
        {
            if (!(p.OutW == width && p.OutH == height))
            {
                needMaster = true;
                break;
            }
        }

        var master = needMaster
            ? Resampler.DecodeMaster(source, width, height)
            : default;

        var variantRgba = new byte[plans.Count][];
        RunPlans(plans.Count, opts.Parallel, i =>
        {
            VariantPlan p = plans[i];
            variantRgba[i] = (p.OutW == width && p.OutH == height)
                ? source
                : Resampler.ResampleFromMaster(master, p.OutW, p.OutH, opts.Filter);
        });

        // --- Phase B: build one shared master palette for palette-format variants ---
        FPixel[]? masterPalette = null;
        GammaLut sharedGamma = default;
        if (opts.SharedPalette)
        {
            masterPalette = BuildMasterPalette(plans, variantRgba, opts, out sharedGamma);
        }

        var useShared = masterPalette is not null;
        GammaLut sharedGammaLocal = sharedGamma;
        FPixel[]? sharedPaletteLocal = masterPalette;

        // --- Phase C: encode each variant ---
        var variants = new ResponsiveVariant[plans.Count];
        RunPlans(plans.Count, opts.Parallel, i =>
        {
            VariantPlan p = plans[i];
            var pixels = variantRgba[i];

            if (p.Format == ResponsiveFormat.WebpLossy)
            {
                var bytes = ToWebp(pixels, p.OutW, p.OutH, p.WebpOpts);
                variants[i] = new ResponsiveVariant(
                    p.Name, p.OutW, p.OutH, p.Density, p.Format, bytes, p.IsClamped, null, null);
                return;
            }

            // Palette formats: PNG or lossless WebP (via the palette VP8L path).
            var result = useShared
                ? PaletteRemap.RemapToPalette(
                    pixels, p.OutW, p.OutH, sharedPaletteLocal!, p.QuantizeOpts, sharedGammaLocal)
                : Quantize(pixels, p.OutW, p.OutH, p.QuantizeOpts);

            var encoded = p.Format == ResponsiveFormat.Png
                ? result.EncodePng()
                : result.EncodeWebpLossless();

            variants[i] = new ResponsiveVariant(
                p.Name, p.OutW, p.OutH, p.Density, p.Format, encoded, p.IsClamped,
                result.ColorCount, result.Quality);
        });

        return new ResponsiveSet(width, height, variants, skipped);
    }

    private static void ValidateTarget(ResponsiveTarget target, HashSet<string> seenNames)
    {
        if (string.IsNullOrEmpty(target.Name))
        {
            throw new ArgumentException("Every responsive target must have a non-empty name.", nameof(target));
        }

        if (!seenNames.Add(target.Name))
        {
            throw new ArgumentException($"Duplicate responsive target name '{target.Name}'.", nameof(target));
        }

        if (target.IsOriginal)
        {
            return;
        }

        if (target.Density < 1)
        {
            throw new ArgumentException($"Target '{target.Name}' has density {target.Density}; must be >= 1.", nameof(target));
        }

        var needsWidth = target.Fit is ResponsiveFit.Width or ResponsiveFit.Box;
        var needsHeight = target.Fit is ResponsiveFit.Height or ResponsiveFit.Box;
        if ((needsWidth && target.TargetWidth <= 0) || (needsHeight && target.TargetHeight <= 0))
        {
            throw new ArgumentException(
                $"Target '{target.Name}' ({target.Fit}) has a non-positive driving dimension.", nameof(target));
        }
    }

    private static (int OutW, int OutH, bool Clamped, bool Skip, string? Reason) ResolveDimensions(
        ResponsiveTarget target, int srcW, int srcH, UpscalePolicy policy)
    {
        if (target.IsOriginal)
        {
            return (srcW, srcH, false, false, null);
        }

        var density = target.Density;
        int outW;
        int outH;

        switch (target.Fit)
        {
            case ResponsiveFit.Width:
                {
                    var pw = (double)target.TargetWidth * density;
                    outW = (int)pw;
                    outH = (int)Math.Round(pw * srcH / srcW, MidpointRounding.AwayFromZero);
                    break;
                }

            case ResponsiveFit.Height:
                {
                    var ph = (double)target.TargetHeight * density;
                    outH = (int)ph;
                    outW = (int)Math.Round(ph * srcW / srcH, MidpointRounding.AwayFromZero);
                    break;
                }

            default: // Box
                {
                    var bw = (double)target.TargetWidth * density;
                    var bh = (double)target.TargetHeight * density;
                    var scale = Math.Min(bw / srcW, bh / srcH);
                    outW = (int)Math.Round(srcW * scale, MidpointRounding.AwayFromZero);
                    outH = (int)Math.Round(srcH * scale, MidpointRounding.AwayFromZero);
                    outW = Math.Min(outW, (int)Math.Floor(bw));
                    outH = Math.Min(outH, (int)Math.Floor(bh));
                    break;
                }
        }

        outW = Math.Max(1, outW);
        outH = Math.Max(1, outH);

        if (outW > srcW || outH > srcH)
        {
            if (policy == UpscalePolicy.Skip)
            {
                return (0, 0, false, true,
                    $"target '{target.Name}' resolves to {outW}x{outH} which exceeds source {srcW}x{srcH} and Upscale=Skip");
            }

            // ClampToSource: produce at the native size (aspect already preserved).
            return (srcW, srcH, true, false, null);
        }

        return (outW, outH, false, false, null);
    }

    private static SmushOptions EffectiveQuantizeOptions(
        ResponsiveTarget target, ResponsiveOptions opts, int outW, int outH)
    {
        if (target.QuantizeOverride is not null)
        {
            return target.QuantizeOverride.Validated();
        }

        var baseOpts = opts.Quantize ?? new SmushOptions();
        var tuned = opts.AutoTune ? ApplyAutoTune(baseOpts, outW, outH) : baseOpts;
        return tuned.Validated();
    }

    private static WebpOptions EffectiveWebpOptions(
        ResponsiveTarget target, ResponsiveOptions opts, ResponsiveFormat format)
    {
        if (format != ResponsiveFormat.WebpLossy)
        {
            // WebP options only matter for the lossy path; palette/lossless ignore them.
            return new WebpOptions().Validated();
        }

        var baseOpts = target.WebpOverride ?? opts.Webp ?? new WebpOptions();
        return new WebpOptions { Lossless = false, Quality = baseOpts.Quality }.Validated();
    }

    /// <summary>
    /// Size-aware quantization defaults: small outputs get fewer colours at the best
    /// (slowest) speed, which is nearly free at low resolution. The set-wide base
    /// acts as a ceiling on colours; speed is set by size.
    /// </summary>
    private static SmushOptions ApplyAutoTune(SmushOptions baseOpts, int outW, int outH)
    {
        var longEdge = Math.Max(outW, outH);
        (var colors, var speed) = longEdge switch
        {
            <= 256 => (64, 1),
            <= 640 => (128, 1),
            <= 1280 => (200, 2),
            <= 1920 => (256, 3),
            _ => (256, 4),
        };

        return new SmushOptions
        {
            MaxColors = Math.Min(baseOpts.MaxColors, colors),
            MinQuality = baseOpts.MinQuality,
            MaxQuality = baseOpts.MaxQuality,
            Speed = speed,
            DitheringLevel = baseOpts.DitheringLevel,
            Gamma = baseOpts.Gamma,
        };
    }

    /// <summary>
    /// Builds one palette shared by every palette-format variant, from the UNION of
    /// their histograms at a single fixed posterization (so the merged histogram uses
    /// one consistent quantization grid regardless of any per-variant auto-tuned
    /// speed). Returns null when there are no palette-format variants or no colours.
    /// </summary>
    private static FPixel[]? BuildMasterPalette(
        List<VariantPlan> plans, byte[][] variantRgba, ResponsiveOptions opts, out GammaLut sharedGamma)
    {
        var unionOpts = (opts.Quantize ?? new SmushOptions()).Validated();
        sharedGamma = GammaLut.Build(unionOpts.Gamma);

        var combined = new List<HistItem>();
        for (var i = 0; i < plans.Count; i++)
        {
            if (plans[i].Format == ResponsiveFormat.WebpLossy)
            {
                continue;
            }

            HistItem[] hist = Histogram.Build(
                variantRgba[i], plans[i].OutW, plans[i].OutH, unionOpts, sharedGamma);
            combined.AddRange(hist);
        }

        if (combined.Count == 0)
        {
            return null;
        }

        HistItem[] histogram = combined.ToArray();
        PaletteRemap.NormalizeWeights(histogram);

        List<ColorBox> boxes = MedianCut.Cut(histogram, unionOpts.MaxColors);
        if (boxes.Count == 0)
        {
            return null;
        }

        var medianCut = new FPixel[boxes.Count];
        for (var i = 0; i < boxes.Count; i++)
        {
            medianCut[i] = boxes[i].Centroid;
        }

        var medianCutMap = new NearestMap(medianCut);
        var medianCutError = KMeans.ComputeError(histogram, medianCutMap);

        var kMeans = (FPixel[])medianCut.Clone();
        var kMeansError = KMeans.Run(kMeans, histogram, KMeans.IterationsForSpeed(unionOpts.Speed));

        return medianCutError <= kMeansError ? medianCut : kMeans;
    }

    /// <summary>
    /// Runs <paramref name="body"/> over plan indices, in parallel when requested and
    /// worthwhile. Any <see cref="AggregateException"/> from the parallel path is
    /// unwrapped so callers see the original exception (e.g. <see cref="SmushException"/>).
    /// </summary>
    private static void RunPlans(int count, bool parallel, Action<int> body)
    {
        if (parallel && count > 1)
        {
            try
            {
                Parallel.For(0, count, body);
            }
            catch (AggregateException ae)
            {
                ExceptionDispatchInfo.Capture(ae.Flatten().InnerExceptions[0]).Throw();
            }
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                body(i);
            }
        }
    }

    private sealed class VariantPlan
    {
        public string Name = string.Empty;
        public int OutW;
        public int OutH;
        public int Density;
        public bool IsClamped;
        public ResponsiveFormat Format;
        public SmushOptions QuantizeOpts = new();
        public WebpOptions WebpOpts = new();
    }
}