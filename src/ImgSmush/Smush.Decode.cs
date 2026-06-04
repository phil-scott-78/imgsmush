// SPDX-License-Identifier: MIT

using ImgSmush.Internal;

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
}
