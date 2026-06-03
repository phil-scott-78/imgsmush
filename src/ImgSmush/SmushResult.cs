// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using ImgSmush.Internal;
using ImgSmush.Internal.Webp;

namespace ImgSmush;

/// <summary>
/// Result of quantization: a palette plus a per-pixel index map, with helpers to
/// encode an indexed PNG.
/// </summary>
public sealed class SmushResult
{
    /// <summary>
    /// Creates a result carrier. Instances are produced by
    /// <see cref="Smush"/>; the constructor is not part of the public
    /// surface.
    /// </summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="palette">Packed RGBA palette, 4 bytes per color.</param>
    /// <param name="indexedPixels">One palette index per pixel, row-major.</param>
    /// <param name="quality">Achieved quality, 0..100.</param>
    internal SmushResult(
        int width,
        int height,
        byte[] palette,
        byte[] indexedPixels,
        int quality)
    {
        Width = width;
        Height = height;
        Palette = palette;
        IndexedPixels = indexedPixels;
        Quality = quality;
    }

    /// <summary>Image width in pixels.</summary>
    public int Width { get; }

    /// <summary>Image height in pixels.</summary>
    public int Height { get; }

    /// <summary>
    /// Palette as packed RGBA bytes, 4 per color. Length is
    /// <see cref="ColorCount"/> * 4.
    /// </summary>
    public byte[] Palette { get; }

    /// <summary>
    /// One palette index per pixel, row-major. Length is
    /// <see cref="Width"/> * <see cref="Height"/>.
    /// </summary>
    public byte[] IndexedPixels { get; }

    /// <summary>Number of colors in <see cref="Palette"/> (1..256).</summary>
    public int ColorCount => Palette.Length / 4;

    /// <summary>The achieved quality (0..100).</summary>
    public int Quality { get; }

    /// <summary>
    /// Encodes this result as an indexed (palette) PNG and returns the file
    /// bytes.
    /// </summary>
    /// <returns>The encoded PNG file bytes.</returns>
    public byte[] EncodePng()
    {
        return PngEncoder.Encode(Palette, ColorCount, IndexedPixels, Width, Height);
    }

    /// <summary>
    /// Encodes this result as an indexed PNG and writes it to
    /// <paramref name="path"/>.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    public void SavePng(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        File.WriteAllBytes(path, EncodePng());
    }

    /// <summary>
    /// Encodes this result as a <strong>lossless</strong> WebP using the VP8L
    /// color-indexing transform, and returns the file bytes. The quantizer's
    /// <see cref="Palette"/> and <see cref="IndexedPixels"/> are reused directly, so
    /// a decoder reconstructs exactly <c>Palette[IndexedPixels[i]]</c> for every
    /// pixel - typically smaller than the equivalent indexed PNG.
    /// </summary>
    /// <returns>The encoded lossless WebP file bytes.</returns>
    public byte[] EncodeWebpLossless()
    {
        byte[] vp8l = Vp8lEncoder.EncodeColorIndexed(Palette, IndexedPixels, Width, Height);
        return WebpContainerWriter.EncodeLossless(vp8l, Width, Height);
    }

    /// <summary>
    /// Encodes this result as a lossless WebP and writes it to
    /// <paramref name="path"/>.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    public void SaveWebpLossless(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        File.WriteAllBytes(path, EncodeWebpLossless());
    }
}
