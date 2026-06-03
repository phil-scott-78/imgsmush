// SPDX-License-Identifier: MIT

namespace ImgSmush;

/// <summary>Output format applied to a responsive variant.</summary>
public enum ResponsiveFormat
{
    /// <summary>8-bit indexed PNG (quantized).</summary>
    Png,

    /// <summary>Lossy WebP (VP8) with losslessly-compressed alpha when present.</summary>
    WebpLossy,

    /// <summary>
    /// Lossless WebP. When quantizing for a shared palette this uses the VP8L
    /// color-indexing transform (typically smaller than indexed PNG).
    /// </summary>
    WebpLossless,
}

/// <summary>How a target larger than the source is handled (upscaling is never performed).</summary>
public enum UpscalePolicy
{
    /// <summary>
    /// Default. A target larger than the source is produced at the source's native
    /// size instead; the resulting variant's <see cref="ResponsiveVariant.IsClamped"/>
    /// is set so the caller can emit the actual width.
    /// </summary>
    ClampToSource,

    /// <summary>
    /// A target larger than the source is omitted; it appears in
    /// <see cref="ResponsiveSet.SkippedTargets"/> with a reason.
    /// </summary>
    Skip,
}

/// <summary>
/// Options for <see cref="Smush.GenerateResponsiveSet"/>. A base format and codec
/// tuning apply to the whole set; individual <see cref="ResponsiveTarget"/>s may
/// override them. Clampable ranges are normalized by <see cref="Validated"/>.
/// </summary>
public sealed class ResponsiveOptions
{
    /// <summary>The requested sizes. Must be non-empty.</summary>
    public List<ResponsiveTarget> Targets { get; set; } = new();

    /// <summary>Format applied to every variant unless a target overrides it. Default <see cref="ResponsiveFormat.WebpLossy"/>.</summary>
    public ResponsiveFormat Format { get; set; } = ResponsiveFormat.WebpLossy;

    /// <summary>Base quantization options for palette formats (PNG / lossless). <see langword="null"/> uses defaults.</summary>
    public SmushOptions? Quantize { get; set; }

    /// <summary>Base WebP options for WebP formats. <see langword="null"/> uses defaults.</summary>
    public WebpOptions? Webp { get; set; }

    /// <summary>How targets larger than the source are handled. Default <see cref="UpscalePolicy.ClampToSource"/>.</summary>
    public UpscalePolicy Upscale { get; set; } = UpscalePolicy.ClampToSource;

    /// <summary>Resampling filter for downscaling. Default <see cref="ResampleFilter.Mitchell"/>.</summary>
    public ResampleFilter Filter { get; set; } = ResampleFilter.Mitchell;

    /// <summary>
    /// When true (default), palette-format variants (PNG / lossless WebP) share one
    /// master palette so colours stay stable when a browser swaps breakpoints. Has
    /// no effect on <see cref="ResponsiveFormat.WebpLossy"/> (which has no palette).
    /// </summary>
    public bool SharedPalette { get; set; } = true;

    /// <summary>
    /// When true (default), <see cref="SmushOptions.MaxColors"/> and
    /// <see cref="SmushOptions.Speed"/> are auto-scaled by output size for variants
    /// that do not carry an explicit <see cref="ResponsiveTarget.QuantizeOverride"/>
    /// (small thumbnails get fewer colours at best quality, which is nearly free).
    /// </summary>
    public bool AutoTune { get; set; } = true;

    /// <summary>When true (default), variants are produced in parallel.</summary>
    public bool Parallel { get; set; } = true;

    /// <summary>
    /// Returns a copy with nested options validated/clamped and the target list
    /// copied. Structural problems (empty/duplicate targets, bad dimensions) are not
    /// handled here; they are validated by <see cref="Smush.GenerateResponsiveSet"/>.
    /// </summary>
    public ResponsiveOptions Validated()
    {
        return new ResponsiveOptions
        {
            Targets = Targets is null
                ? new List<ResponsiveTarget>()
                : new List<ResponsiveTarget>(Targets),
            Format = Format,
            Quantize = Quantize?.Validated(),
            Webp = Webp?.Validated(),
            Upscale = Upscale,
            Filter = Filter,
            SharedPalette = SharedPalette,
            AutoTune = AutoTune,
            Parallel = Parallel,
        };
    }
}