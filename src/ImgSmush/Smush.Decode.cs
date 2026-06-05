// SPDX-License-Identifier: MIT

using ImgSmush.Internal;
using ImgSmush.Internal.Jpeg;
using ImgSmush.Internal.Webp;

namespace ImgSmush;

public static partial class Smush
{
    /// <summary>
    /// Decodes a PNG file into tightly-packed RGBA8 pixels, ready to hand straight to
    /// <see cref="Quantize"/>, <see cref="ToPng"/>, <see cref="ToWebp"/>, or
    /// <see cref="GenerateResponsiveSet"/>.
    /// </summary>
    /// <remarks>
    /// A small, dependency-free reader for non-interlaced PNGs. It handles every color
    /// type (grayscale, truecolor, indexed, grayscale+alpha, truecolor+alpha) at every
    /// legal bit depth (1/2/4/8/16), all scanline filters, and <c>tRNS</c> transparency;
    /// 16-bit samples are reduced to 8 bits. Adam7 interlaced PNGs are rejected. It is
    /// the inverse of <see cref="ToPng"/> and reads anything ImgSmush writes.
    /// </remarks>
    /// <param name="png">The PNG file bytes.</param>
    /// <param name="width">Receives the decoded image width in pixels.</param>
    /// <param name="height">Receives the decoded image height in pixels.</param>
    /// <returns>
    /// Tightly-packed <c>R G B A</c> bytes, row-major, length
    /// <paramref name="width"/> * <paramref name="height"/> * 4.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="png"/> is not a PNG file.</exception>
    /// <exception cref="NotSupportedException">The PNG uses Adam7 interlacing.</exception>
    /// <exception cref="InvalidDataException">The PNG is malformed, corrupt, or truncated.</exception>
    public static byte[] DecodePng(ReadOnlySpan<byte> png, out int width, out int height)
    {
        return PngDecoder.Decode(png, out width, out height);
    }

    /// <summary>
    /// Decodes a WebP file into tightly-packed RGBA8 pixels, ready to hand straight to
    /// <see cref="Quantize"/>, <see cref="ToPng"/>, <see cref="ToWebp"/>, or
    /// <see cref="GenerateResponsiveSet"/>.
    /// </summary>
    /// <remarks>
    /// A small, dependency-free reader for still WebP — both lossless and lossy. The lossless
    /// (VP8L) path handles every feature: all four transforms (predictor, cross-color,
    /// subtract-green, color-indexing), the color cache, and meta-Huffman group images. The
    /// lossy (VP8) path decodes a keyframe — intra prediction, DCT/WHT reconstruction, the
    /// in-loop deblocking filter and 4:2:0 chroma upsampling — plus a lossless (<c>ALPH</c>)
    /// alpha channel. Both the simple and extended (<c>VP8X</c>) container forms are read.
    /// Animated WebP is rejected. It is the inverse of <see cref="ToWebp"/> and reads any
    /// file ImgSmush writes.
    /// </remarks>
    /// <param name="webp">The WebP file bytes.</param>
    /// <param name="width">Receives the decoded image width in pixels.</param>
    /// <param name="height">Receives the decoded image height in pixels.</param>
    /// <returns>
    /// Tightly-packed <c>R G B A</c> bytes, row-major, length
    /// <paramref name="width"/> * <paramref name="height"/> * 4.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="webp"/> is not a WebP file.</exception>
    /// <exception cref="NotSupportedException">The WebP is animated.</exception>
    /// <exception cref="InvalidDataException">The WebP is malformed, corrupt, or truncated.</exception>
    public static byte[] DecodeWebp(ReadOnlySpan<byte> webp, out int width, out int height)
    {
        return WebpDecoder.Decode(webp, out width, out height);
    }

    /// <summary>
    /// Decodes a baseline JPEG into tightly-packed RGBA8 pixels, ready to hand straight to
    /// <see cref="Quantize"/>, <see cref="ToPng"/>, <see cref="ToWebp"/>, or
    /// <see cref="GenerateResponsiveSet"/>.
    /// </summary>
    /// <remarks>
    /// A small, dependency-free reader for baseline (and extended-sequential) Huffman JPEGs:
    /// grayscale or YCbCr (and Adobe-untransformed RGB), any chroma subsampling
    /// (4:4:4 / 4:2:2 / 4:2:0 / …), restart intervals, and EXIF orientation — the sideways
    /// sensor image phones store is rotated upright automatically. Progressive, lossless,
    /// arithmetic-coded, 12-bit, and CMYK/YCCK JPEGs are rejected. This is the most common
    /// photo-input format, feeding the quantize / resize / WebP pipeline from existing JPEGs.
    /// </remarks>
    /// <param name="jpeg">The JPEG file bytes.</param>
    /// <param name="width">Receives the decoded image width in pixels (after EXIF orientation).</param>
    /// <param name="height">Receives the decoded image height in pixels (after EXIF orientation).</param>
    /// <returns>
    /// Tightly-packed <c>R G B A</c> bytes, row-major, length
    /// <paramref name="width"/> * <paramref name="height"/> * 4 (alpha is always 255).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="jpeg"/> is not a JPEG file.</exception>
    /// <exception cref="NotSupportedException">
    /// The JPEG is progressive, lossless, arithmetic-coded, 12-bit, or CMYK/YCCK.
    /// </exception>
    /// <exception cref="InvalidDataException">The JPEG is malformed, corrupt, or truncated.</exception>
    public static byte[] DecodeJpeg(ReadOnlySpan<byte> jpeg, out int width, out int height)
    {
        return JpegDecoder.Decode(jpeg, out width, out height);
    }
}
