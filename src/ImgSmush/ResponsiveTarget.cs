// SPDX-License-Identifier: MIT

namespace ImgSmush;

/// <summary>How a responsive target's pixel dimensions are derived from the source.</summary>
public enum ResponsiveFit
{
    /// <summary>Target by width; height follows the source aspect ratio.</summary>
    Width,

    /// <summary>Target by height; width follows the source aspect ratio.</summary>
    Height,

    /// <summary>
    /// Fit entirely inside a <c>maxWidth</c> x <c>maxHeight</c> box, preserving
    /// aspect ratio (scales by the smaller of the two ratios so neither dimension
    /// exceeds the box).
    /// </summary>
    Box,
}

/// <summary>
/// One requested size in a responsive set. Created via the static factories
/// (<see cref="Width"/>, <see cref="Height"/>, <see cref="Box"/>,
/// <see cref="Original"/>), which express the intent (target dimension + optional
/// device-pixel-ratio density and per-variant overrides) without the caller having
/// to compute pixel sizes.
/// </summary>
public readonly struct ResponsiveTarget
{
    private ResponsiveTarget(
        string name,
        ResponsiveFit fit,
        int targetWidth,
        int targetHeight,
        int density,
        bool isOriginal,
        SmushOptions? quantize,
        WebpOptions? webp,
        ResponsiveFormat? format)
    {
        Name = name;
        Fit = fit;
        TargetWidth = targetWidth;
        TargetHeight = targetHeight;
        Density = density;
        IsOriginal = isOriginal;
        QuantizeOverride = quantize;
        WebpOverride = webp;
        FormatOverride = format;
    }

    /// <summary>Caller-facing identity used for lookup and file naming (e.g. "sm", "xl").</summary>
    public string Name { get; }

    /// <summary>How the target dimensions are derived.</summary>
    public ResponsiveFit Fit { get; }

    /// <summary>The CSS/box width driving the size, in pixels (0 when unused).</summary>
    public int TargetWidth { get; }

    /// <summary>The CSS/box height driving the size, in pixels (0 when unused).</summary>
    public int TargetHeight { get; }

    /// <summary>
    /// Device-pixel-ratio multiplier: the physical pixel dimension is the CSS
    /// dimension times this. 1 = 1x, 2 = retina, etc.
    /// </summary>
    public int Density { get; }

    /// <summary>Per-variant quantization options; <see langword="null"/> inherits the set defaults.</summary>
    public SmushOptions? QuantizeOverride { get; }

    /// <summary>Per-variant WebP options; <see langword="null"/> inherits the set defaults.</summary>
    public WebpOptions? WebpOverride { get; }

    /// <summary>Per-variant output format; <see langword="null"/> inherits the set format.</summary>
    public ResponsiveFormat? FormatOverride { get; }

    /// <summary>True when this is the source at native resolution (never resized or upscaled).</summary>
    internal bool IsOriginal { get; }

    /// <summary>A target whose width is <paramref name="cssWidth"/> * <paramref name="density"/>; height follows aspect ratio.</summary>
    public static ResponsiveTarget Width(
        string name,
        int cssWidth,
        int density = 1,
        SmushOptions? quantize = null,
        WebpOptions? webp = null,
        ResponsiveFormat? format = null)
        => new(name, ResponsiveFit.Width, cssWidth, 0, density, false, quantize, webp, format);

    /// <summary>A target whose height is <paramref name="cssHeight"/> * <paramref name="density"/>; width follows aspect ratio.</summary>
    public static ResponsiveTarget Height(
        string name,
        int cssHeight,
        int density = 1,
        SmushOptions? quantize = null,
        WebpOptions? webp = null,
        ResponsiveFormat? format = null)
        => new(name, ResponsiveFit.Height, 0, cssHeight, density, false, quantize, webp, format);

    /// <summary>A target fitted inside (<paramref name="maxWidth"/> x <paramref name="maxHeight"/>) * <paramref name="density"/>, preserving aspect ratio.</summary>
    public static ResponsiveTarget Box(
        string name,
        int maxWidth,
        int maxHeight,
        int density = 1,
        SmushOptions? quantize = null,
        WebpOptions? webp = null,
        ResponsiveFormat? format = null)
        => new(name, ResponsiveFit.Box, maxWidth, maxHeight, density, false, quantize, webp, format);

    /// <summary>The source at its native size (no resampling). Never upscaled or clamped.</summary>
    public static ResponsiveTarget Original(
        string name = "original",
        SmushOptions? quantize = null,
        WebpOptions? webp = null,
        ResponsiveFormat? format = null)
        => new(name, ResponsiveFit.Box, 0, 0, 1, true, quantize, webp, format);
}