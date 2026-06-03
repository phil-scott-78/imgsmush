// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room WebP encoder written from the published specs
// (WebP Container Specification / RFC 9649, WebP Lossless Spec, RFC 6386). libwebp /
// dwebp / ImageSharp are black-box oracles only. See LICENSE.

using System.Buffers.Binary;
using System.IO;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Assembles a final <c>.webp</c> file from already-encoded payloads. This is the
/// WebP analogue of <see cref="PngEncoder"/>'s chunk writer, but the RIFF container
/// is <em>little-endian</em> (contrast PNG's big-endian), carries <em>no</em>
/// per-chunk checksum, and pads odd-length chunks with a single zero byte
/// (WebP Container Spec §2). Three shapes are emitted:
/// <list type="bullet">
///   <item><description>Simple lossless: <c>RIFF/WEBP</c> + a single <c>VP8L</c> chunk
///     (VP8L carries its own dimensions and alpha flag, so no <c>VP8X</c> is needed).</description></item>
///   <item><description>Simple lossy, opaque: <c>RIFF/WEBP</c> + a single <c>VP8 </c> chunk.</description></item>
///   <item><description>Extended lossy with alpha: <c>RIFF/WEBP</c> + <c>VP8X</c> +
///     <c>ALPH</c> + <c>VP8 </c> (the <c>VP8X</c> Alpha flag is mandatory when alpha is present).</description></item>
/// </list>
/// </summary>
internal static class WebpContainerWriter
{
    /// <summary>Maximum image dimension WebP can encode (14-bit field, value+1).</summary>
    internal const int MaxDimension = 16384;

    private static ReadOnlySpan<byte> Riff => "RIFF"u8;
    private static ReadOnlySpan<byte> WebpFourCc => "WEBP"u8;
    private static ReadOnlySpan<byte> Vp8FourCc => "VP8 "u8;
    private static ReadOnlySpan<byte> Vp8LFourCc => "VP8L"u8;
    private static ReadOnlySpan<byte> Vp8XFourCc => "VP8X"u8;
    private static ReadOnlySpan<byte> AlphFourCc => "ALPH"u8;

    /// <summary>
    /// Wraps a VP8L lossless bitstream in a simple (single-chunk) WebP file.
    /// </summary>
    /// <param name="vp8l">The bare VP8L bitstream (starting with signature <c>0x2F</c>).</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The complete <c>.webp</c> file bytes.</returns>
    internal static byte[] EncodeLossless(ReadOnlySpan<byte> vp8l, int width, int height)
    {
        ValidateDimensions(width, height);
        using var body = new MemoryStream();
        WriteChunk(body, Vp8LFourCc, vp8l);
        return AssembleRiff(body);
    }

    /// <summary>
    /// Wraps a VP8 lossy bitstream in a WebP file. When <paramref name="alphaChunkPayload"/>
    /// is non-empty the extended format is emitted (<c>VP8X</c> + <c>ALPH</c> + <c>VP8 </c>);
    /// otherwise the simple opaque format (<c>VP8 </c> only) is used.
    /// </summary>
    /// <param name="vp8">The bare VP8 lossy bitstream.</param>
    /// <param name="alphaChunkPayload">
    /// The full <c>ALPH</c> chunk payload (method byte + alpha bitstream), or empty for an opaque image.
    /// </param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The complete <c>.webp</c> file bytes.</returns>
    internal static byte[] EncodeLossy(ReadOnlySpan<byte> vp8, ReadOnlySpan<byte> alphaChunkPayload, int width, int height)
    {
        ValidateDimensions(width, height);
        using var body = new MemoryStream();

        bool hasAlpha = alphaChunkPayload.Length > 0;
        if (hasAlpha)
        {
            WriteVp8X(body, hasAlpha: true, width, height);
            WriteChunk(body, AlphFourCc, alphaChunkPayload);
        }

        WriteChunk(body, Vp8FourCc, vp8);
        return AssembleRiff(body);
    }

    private static byte[] AssembleRiff(MemoryStream body)
    {
        byte[] bodyBytes = body.ToArray();
        using var ms = new MemoryStream(bodyBytes.Length + 12);
        ms.Write(Riff);

        // File Size field = bytes following it = "WEBP" (4) + body length (WebP Container Spec §2.4).
        Span<byte> sizeField = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sizeField, (uint)(4 + bodyBytes.Length));
        ms.Write(sizeField);

        ms.Write(WebpFourCc);
        ms.Write(bodyBytes);
        return ms.ToArray();
    }

    private static void WriteVp8X(Stream output, bool hasAlpha, int width, int height)
    {
        // VP8X payload is exactly 10 bytes (WebP Container Spec §2.7).
        Span<byte> payload = stackalloc byte[10];
        payload.Clear();

        // Flags byte, MSB-0 numbering: bit 3 (L) = alpha. Only the alpha bit is set.
        payload[0] = (byte)(hasAlpha ? 0x10 : 0x00);
        // payload[1..3] reserved, must be 0 (already cleared).

        WriteUInt24LittleEndian(payload.Slice(4, 3), (uint)(width - 1));
        WriteUInt24LittleEndian(payload.Slice(7, 3), (uint)(height - 1));

        WriteChunk(output, Vp8XFourCc, payload);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> fourCc, ReadOnlySpan<byte> payload)
    {
        output.Write(fourCc); // FourCC first (unlike PNG, which writes length first)

        Span<byte> sizeField = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sizeField, (uint)payload.Length);
        output.Write(sizeField);

        output.Write(payload);

        // Pad to an even size with a single zero byte; the pad is excluded from the
        // chunk size but included in the RIFF file size (WebP Container Spec §2.3).
        if ((payload.Length & 1) == 1)
        {
            output.WriteByte(0);
        }
    }

    private static void WriteUInt24LittleEndian(Span<byte> destination, uint value)
    {
        destination[0] = (byte)value;
        destination[1] = (byte)(value >> 8);
        destination[2] = (byte)(value >> 16);
    }

    private static void ValidateDimensions(int width, int height)
    {
        if (width is < 1 or > MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, $"width must be in [1, {MaxDimension}].");
        }

        if (height is < 1 or > MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, $"height must be in [1, {MaxDimension}].");
        }
    }
}
