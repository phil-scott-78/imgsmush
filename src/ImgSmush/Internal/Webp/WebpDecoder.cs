// SPDX-License-Identifier: MIT

using System.Buffers.Binary;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Reads a <c>.webp</c> file: walks the little-endian RIFF container (the inverse of
/// <see cref="WebpContainerWriter"/>), dispatches on the image chunk's FourCC, and decodes
/// lossless (<c>VP8L</c>) payloads via <see cref="Vp8lReader"/> and lossy (<c>VP8 </c>,
/// optionally with an <c>ALPH</c> alpha chunk) via <see cref="Vp8Decoder"/>. Animated images
/// are rejected with <see cref="NotSupportedException"/>.
/// </summary>
internal static class WebpDecoder
{
    /// <summary>The VP8X "has animation" flag in the first flags byte (Container Spec §2.5.3).</summary>
    private const byte AnimationFlag = 0x02;

    /// <summary>
    /// Decodes a WebP file into tightly-packed RGBA8 bytes.
    /// </summary>
    /// <exception cref="ArgumentException">Not a WebP file (bad RIFF/WEBP signature).</exception>
    /// <exception cref="NotSupportedException">Animated WebP.</exception>
    /// <exception cref="InvalidDataException">The file is malformed, corrupt, or truncated.</exception>
    internal static byte[] Decode(ReadOnlySpan<byte> webp, out int width, out int height)
    {
        if (webp.Length < 12 ||
            !webp[..4].SequenceEqual("RIFF"u8) ||
            !webp.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            throw new ArgumentException("Not a WebP file (bad RIFF/WEBP signature).", nameof(webp));
        }

        var vp8lStart = -1;
        var vp8lLength = 0;
        var vp8Start = -1;
        var vp8Length = 0;
        var alphStart = -1;
        var alphLength = 0;
        var sawAnimation = false;

        // Walk the chunk list: each chunk is FourCC (4) + little-endian size (4) + payload,
        // padded to an even length with a single byte (the pad is outside the size).
        var pos = 12;
        while (pos + 8 <= webp.Length)
        {
            var fourCc = webp.Slice(pos, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(webp.Slice(pos + 4, 4));
            if (size > int.MaxValue)
            {
                throw new InvalidDataException("WebP chunk size exceeds Int32.MaxValue.");
            }

            var dataStart = pos + 8;
            var dataLen = (int)size;
            if ((long)dataStart + dataLen > webp.Length)
            {
                throw new InvalidDataException("Truncated WebP: chunk extends past end of file.");
            }

            if (fourCc.SequenceEqual("VP8L"u8))
            {
                if (vp8lStart < 0)
                {
                    vp8lStart = dataStart;
                    vp8lLength = dataLen;
                }
            }
            else if (fourCc.SequenceEqual("VP8 "u8))
            {
                if (vp8Start < 0)
                {
                    vp8Start = dataStart;
                    vp8Length = dataLen;
                }
            }
            else if (fourCc.SequenceEqual("ALPH"u8))
            {
                if (alphStart < 0)
                {
                    alphStart = dataStart;
                    alphLength = dataLen;
                }
            }
            else if (fourCc.SequenceEqual("VP8X"u8))
            {
                if (dataLen >= 1 && (webp[dataStart] & AnimationFlag) != 0)
                {
                    sawAnimation = true;
                }
            }
            else if (fourCc.SequenceEqual("ANIM"u8) || fourCc.SequenceEqual("ANMF"u8))
            {
                sawAnimation = true;
            }

            // Advance past the payload and its even-padding byte. Tolerate a missing final
            // pad byte at end-of-file (some muxers omit it).
            var next = (long)dataStart + dataLen + (dataLen & 1);
            pos = next > webp.Length ? webp.Length : (int)next;
        }

        if (sawAnimation)
        {
            throw new NotSupportedException("Animated WebP is not supported.");
        }

        if (vp8lStart >= 0)
        {
            var payload = webp.Slice(vp8lStart, vp8lLength).ToArray();
            return Vp8lReader.Decode(payload, 0, payload.Length, out width, out height);
        }

        if (vp8Start >= 0)
        {
            var alph = alphStart >= 0 ? webp.Slice(alphStart, alphLength) : default;
            return Vp8Decoder.Decode(webp.Slice(vp8Start, vp8Length), alph, out width, out height);
        }

        throw new InvalidDataException("WebP contains no VP8L or VP8 image chunk.");
    }
}
