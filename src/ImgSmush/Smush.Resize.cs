// SPDX-License-Identifier: MIT

using ImgSmush.Internal.Resize;

namespace ImgSmush;

public static partial class Smush
{
    /// <summary>
    /// Downscales a tightly-packed RGBA8 image to
    /// <paramref name="targetWidth"/> x <paramref name="targetHeight"/> and returns
    /// a new tightly-packed RGBA8 buffer. Resampling is performed in linear light
    /// with premultiplied alpha (so transparency does not bleed colour and
    /// downscaled images keep correct brightness), using the chosen
    /// <paramref name="filter"/> with downscale-aware support widening.
    /// </summary>
    /// <param name="rgba">
    /// Tightly-packed <c>R G B A</c> bytes, row-major, exactly
    /// <paramref name="width"/> * <paramref name="height"/> * 4 bytes.
    /// </param>
    /// <param name="width">Source width in pixels.</param>
    /// <param name="height">Source height in pixels.</param>
    /// <param name="targetWidth">Target width, <c>1..width</c> (downscale-only).</param>
    /// <param name="targetHeight">Target height, <c>1..height</c> (downscale-only).</param>
    /// <param name="filter">Resampling filter; defaults to <see cref="ResampleFilter.Mitchell"/>.</param>
    /// <returns>
    /// The resized image as tightly-packed RGBA8, length
    /// <paramref name="targetWidth"/> * <paramref name="targetHeight"/> * 4. When the
    /// target equals the source size a copy of the input is returned.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A dimension is non-positive, or a target dimension exceeds the source
    /// (upscaling is not supported).
    /// </exception>
    /// <exception cref="ArgumentException">The buffer is too small.</exception>
    public static byte[] Resize(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int targetWidth,
        int targetHeight,
        ResampleFilter filter = ResampleFilter.Mitchell)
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

        if (targetWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetWidth), targetWidth, "Target width must be positive.");
        }

        if (targetHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetHeight), targetHeight, "Target height must be positive.");
        }

        if (targetWidth > width || targetHeight > height)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetWidth),
                $"Resize is downscale-only: target {targetWidth}x{targetHeight} exceeds source {width}x{height}.");
        }

        if (targetWidth == width && targetHeight == height)
        {
            return rgba.Slice(0, (int)required).ToArray();
        }

        var master = Resampler.DecodeMaster(rgba, width, height);
        return Resampler.ResampleFromMaster(master, targetWidth, targetHeight, filter);
    }
}