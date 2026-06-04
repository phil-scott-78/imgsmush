// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.IO.Compression;

namespace ImgSmush.Internal;

/// <summary>
/// Pure-managed PNG decoder built only on <c>System.IO.Compression.ZLibStream</c>
/// and <c>System.Buffers.Binary.BinaryPrimitives</c>. Decodes a non-interlaced PNG
/// into tightly-packed RGBA8 (the format <see cref="Smush"/> consumes).
/// </summary>
/// <remarks>
/// Supported: all five color types (grayscale, truecolor, indexed, grayscale+alpha,
/// truecolor+alpha), every legal bit depth for each (1/2/4/8/16), all five scanline
/// filters (None/Sub/Up/Average/Paeth), and <c>tRNS</c> transparency (palette alpha
/// and grayscale/truecolor color-keying). Adam7 interlacing is rejected. This is the
/// inverse of <see cref="PngEncoder"/> and reads anything it writes.
/// </remarks>
internal static class PngDecoder
{
    /// <summary>Fixed 8-byte PNG signature.</summary>
    private static ReadOnlySpan<byte> Signature =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Decodes a non-interlaced PNG into tightly-packed RGBA8 bytes.
    /// </summary>
    /// <param name="png">The PNG file bytes.</param>
    /// <param name="width">Receives the decoded image width in pixels.</param>
    /// <param name="height">Receives the decoded image height in pixels.</param>
    /// <returns>
    /// Tightly-packed <c>R G B A</c> bytes, row-major, length
    /// <paramref name="width"/> * <paramref name="height"/> * 4.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="png"/> is too short to be a PNG.</exception>
    /// <exception cref="NotSupportedException">The PNG uses Adam7 interlacing.</exception>
    /// <exception cref="InvalidDataException">The PNG is malformed, corrupt, or truncated.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> png, out int width, out int height)
    {
        if (png.Length < Signature.Length || !png[..Signature.Length].SequenceEqual(Signature))
        {
            throw new ArgumentException("Not a PNG file (bad signature).", nameof(png));
        }

        // --- Chunk walk: collect header, palette, transparency, and IDAT bytes. ---
        var ihdrSeen = false;
        var w = 0;
        var h = 0;
        var bitDepth = 0;
        var colorType = 0;

        // PLTE expanded to RGBA (alpha 255 until overwritten by tRNS); indexed only.
        byte[]? palette = null;
        var paletteCount = 0;

        // tRNS for grayscale (single sample) / truecolor (R,G,B sample triplet), at
        // full image-sample precision. -1 means "no color key".
        var trnsGray = -1;
        var trnsR = -1;
        var trnsG = -1;
        var trnsB = -1;

        // Concatenated zlib stream from one or more IDAT chunks.
        using var idat = new MemoryStream();
        var sawIdat = false;
        var sawIend = false;

        var pos = Signature.Length;
        while (pos + 8 <= png.Length)
        {
            var len = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(pos, 4));
            if (len > int.MaxValue)
            {
                throw new InvalidDataException("PNG chunk length exceeds Int32.MaxValue.");
            }

            var dataLen = (int)len;
            var typeStart = pos + 4;
            var dataStart = pos + 8;
            if ((long)dataStart + dataLen + 4 > png.Length)
            {
                throw new InvalidDataException("Truncated PNG: chunk extends past end of file.");
            }

            var type = png.Slice(typeStart, 4);
            var data = png.Slice(dataStart, dataLen);

            // CRC covers the (contiguous) chunk type + data.
            var storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(dataStart + dataLen, 4));
            if (PngEncoder.Crc32(png.Slice(typeStart, 4 + dataLen)) != storedCrc)
            {
                throw new InvalidDataException("PNG chunk CRC mismatch (corrupt data).");
            }

            if (type.SequenceEqual("IHDR"u8))
            {
                if (dataLen != 13)
                {
                    throw new InvalidDataException("PNG IHDR chunk must be 13 bytes.");
                }

                w = (int)BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
                h = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
                bitDepth = data[8];
                colorType = data[9];
                var compression = data[10];
                var filterMethod = data[11];
                var interlace = data[12];

                if (w <= 0 || h <= 0)
                {
                    throw new InvalidDataException("PNG has non-positive dimensions.");
                }

                if (compression != 0)
                {
                    throw new InvalidDataException($"Unsupported PNG compression method {compression}.");
                }

                if (filterMethod != 0)
                {
                    throw new InvalidDataException($"Unsupported PNG filter method {filterMethod}.");
                }

                if (interlace == 1)
                {
                    throw new NotSupportedException("Adam7 interlaced PNGs are not supported.");
                }

                if (interlace != 0)
                {
                    throw new InvalidDataException($"Unsupported PNG interlace method {interlace}.");
                }

                ValidateBitDepth(colorType, bitDepth);
                ihdrSeen = true;
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (dataLen == 0 || dataLen % 3 != 0)
                {
                    throw new InvalidDataException("PNG PLTE length must be a positive multiple of 3.");
                }

                paletteCount = dataLen / 3;
                if (paletteCount > 256)
                {
                    throw new InvalidDataException("PNG PLTE has more than 256 entries.");
                }

                palette = new byte[paletteCount * 4];
                for (var i = 0; i < paletteCount; i++)
                {
                    palette[(i * 4) + 0] = data[(i * 3) + 0];
                    palette[(i * 4) + 1] = data[(i * 3) + 1];
                    palette[(i * 4) + 2] = data[(i * 3) + 2];
                    palette[(i * 4) + 3] = 255;
                }
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                switch (colorType)
                {
                    case 3: // indexed: one alpha byte per palette entry, rest stay opaque.
                        if (palette is null)
                        {
                            throw new InvalidDataException("PNG tRNS appears before PLTE.");
                        }

                        for (var i = 0; i < dataLen && i < paletteCount; i++)
                        {
                            palette[(i * 4) + 3] = data[i];
                        }

                        break;

                    case 0: // grayscale: a single 16-bit sample that is fully transparent.
                        if (dataLen < 2)
                        {
                            throw new InvalidDataException("PNG grayscale tRNS must be 2 bytes.");
                        }

                        trnsGray = (data[0] << 8) | data[1];
                        break;

                    case 2: // truecolor: an (R,G,B) 16-bit sample triplet that is transparent.
                        if (dataLen < 6)
                        {
                            throw new InvalidDataException("PNG truecolor tRNS must be 6 bytes.");
                        }

                        trnsR = (data[0] << 8) | data[1];
                        trnsG = (data[2] << 8) | data[3];
                        trnsB = (data[4] << 8) | data[5];
                        break;

                    // tRNS is meaningless for color types 4 and 6 (already have alpha); ignore.
                }
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(data);
                sawIdat = true;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawIend = true;
            }

            // Other chunks (gAMA, pHYs, text, ...) are ancillary metadata we don't need.

            pos = dataStart + dataLen + 4;
            if (sawIend)
            {
                break;
            }
        }

        if (!ihdrSeen)
        {
            throw new InvalidDataException("PNG is missing its IHDR chunk.");
        }

        if (colorType == 3 && palette is null)
        {
            throw new InvalidDataException("Indexed PNG is missing its PLTE chunk.");
        }

        if (!sawIdat)
        {
            throw new InvalidDataException("PNG has no IDAT image data.");
        }

        width = w;
        height = h;
        return Reconstruct(idat, w, h, bitDepth, colorType, palette, paletteCount, trnsGray, trnsR, trnsG, trnsB);
    }

    /// <summary>Inflates the IDAT stream, unfilters every scanline, and expands to RGBA8.</summary>
    private static byte[] Reconstruct(
        MemoryStream idat,
        int width,
        int height,
        int bitDepth,
        int colorType,
        byte[]? palette,
        int paletteCount,
        int trnsGray,
        int trnsR,
        int trnsG,
        int trnsB)
    {
        var channels = ChannelCount(colorType);
        var bitsPerPixel = channels * bitDepth;

        // Bytes per scanline (sub-byte samples are packed, rounded up to a whole byte).
        var stride = (int)(((long)width * bitsPerPixel + 7) / 8);

        // Bytes per complete pixel for filtering, rounded up to one (PNG spec "bpp").
        var bpp = Math.Max(1, bitsPerPixel / 8);

        var rawLen = ((long)stride + 1) * height; // +1 filter-type byte per row
        if (rawLen > int.MaxValue)
        {
            throw new InvalidDataException("PNG image data exceeds the maximum decodable size.");
        }

        var pixelBytes = (long)width * height * 4;
        if (pixelBytes > int.MaxValue)
        {
            throw new InvalidDataException("PNG image is too large to decode into a single RGBA buffer.");
        }

        var raw = new byte[rawLen];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
        {
            try
            {
                zlib.ReadExactly(raw, 0, raw.Length);
            }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException("Truncated PNG: inflated image data is shorter than expected.", ex);
            }
        }

        Unfilter(raw, height, stride, bpp);

        var rgba = new byte[(int)pixelBytes];
        for (var y = 0; y < height; y++)
        {
            var rowStart = (y * (stride + 1)) + 1; // skip the filter-type byte
            ExpandRow(
                raw.AsSpan(rowStart, stride),
                rgba.AsSpan(y * width * 4, width * 4),
                width, bitDepth, colorType, channels,
                palette, paletteCount, trnsGray, trnsR, trnsG, trnsB);
        }

        return rgba;
    }

    /// <summary>Reconstructs every scanline in place by reversing its PNG filter.</summary>
    private static void Unfilter(byte[] raw, int height, int stride, int bpp)
    {
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (stride + 1);
            var filter = raw[rowStart];
            var cur = rowStart + 1;
            var prev = cur - (stride + 1);

            switch (filter)
            {
                case 0: // None
                    break;

                case 1: // Sub: + Recon(a)
                    for (var i = bpp; i < stride; i++)
                    {
                        raw[cur + i] = (byte)(raw[cur + i] + raw[cur + i - bpp]);
                    }

                    break;

                case 2: // Up: + Recon(b)
                    if (y > 0)
                    {
                        for (var i = 0; i < stride; i++)
                        {
                            raw[cur + i] = (byte)(raw[cur + i] + raw[prev + i]);
                        }
                    }

                    break;

                case 3: // Average: + floor((Recon(a) + Recon(b)) / 2)
                    for (var i = 0; i < stride; i++)
                    {
                        var a = i >= bpp ? raw[cur + i - bpp] : 0;
                        var b = y > 0 ? raw[prev + i] : 0;
                        raw[cur + i] = (byte)(raw[cur + i] + ((a + b) >> 1));
                    }

                    break;

                case 4: // Paeth
                    for (var i = 0; i < stride; i++)
                    {
                        var a = i >= bpp ? raw[cur + i - bpp] : 0;
                        var b = y > 0 ? raw[prev + i] : 0;
                        var c = (y > 0 && i >= bpp) ? raw[prev + i - bpp] : 0;
                        raw[cur + i] = (byte)(raw[cur + i] + Paeth(a, b, c));
                    }

                    break;

                default:
                    throw new InvalidDataException($"Unknown PNG scanline filter {filter}.");
            }
        }
    }

    /// <summary>Expands one unfiltered scanline into <paramref name="dst"/> as RGBA8.</summary>
    private static void ExpandRow(
        ReadOnlySpan<byte> row,
        Span<byte> dst,
        int width,
        int bitDepth,
        int colorType,
        int channels,
        byte[]? palette,
        int paletteCount,
        int trnsGray,
        int trnsR,
        int trnsG,
        int trnsB)
    {
        switch (colorType)
        {
            case 0: // Grayscale
            {
                var max = (1 << bitDepth) - 1;
                for (var x = 0; x < width; x++)
                {
                    int sample = ReadSample(row, x, bitDepth);
                    var gray = (byte)(bitDepth == 16 ? sample >> 8 : sample * 255 / max);
                    var o = x * 4;
                    dst[o] = gray;
                    dst[o + 1] = gray;
                    dst[o + 2] = gray;
                    dst[o + 3] = (byte)(sample == trnsGray ? 0 : 255);
                }

                break;
            }

            case 2: // Truecolor (RGB)
            {
                for (var x = 0; x < width; x++)
                {
                    int r, g, b, rk, gk, bk;
                    if (bitDepth == 16)
                    {
                        var s = x * 6;
                        rk = (row[s] << 8) | row[s + 1];
                        gk = (row[s + 2] << 8) | row[s + 3];
                        bk = (row[s + 4] << 8) | row[s + 5];
                        r = row[s];
                        g = row[s + 2];
                        b = row[s + 4];
                    }
                    else
                    {
                        var s = x * 3;
                        r = rk = row[s];
                        g = gk = row[s + 1];
                        b = bk = row[s + 2];
                    }

                    var o = x * 4;
                    dst[o] = (byte)r;
                    dst[o + 1] = (byte)g;
                    dst[o + 2] = (byte)b;
                    dst[o + 3] = (byte)(rk == trnsR && gk == trnsG && bk == trnsB ? 0 : 255);
                }

                break;
            }

            case 3: // Indexed
            {
                for (var x = 0; x < width; x++)
                {
                    var idx = ReadSample(row, x, bitDepth);
                    if (idx >= paletteCount)
                    {
                        throw new InvalidDataException("PNG palette index is out of range.");
                    }

                    var o = x * 4;
                    var p = idx * 4;
                    dst[o] = palette![p];
                    dst[o + 1] = palette[p + 1];
                    dst[o + 2] = palette[p + 2];
                    dst[o + 3] = palette[p + 3];
                }

                break;
            }

            case 4: // Grayscale + alpha
            {
                for (var x = 0; x < width; x++)
                {
                    byte gray, alpha;
                    if (bitDepth == 16)
                    {
                        var s = x * 4;
                        gray = row[s];
                        alpha = row[s + 2];
                    }
                    else
                    {
                        var s = x * 2;
                        gray = row[s];
                        alpha = row[s + 1];
                    }

                    var o = x * 4;
                    dst[o] = gray;
                    dst[o + 1] = gray;
                    dst[o + 2] = gray;
                    dst[o + 3] = alpha;
                }

                break;
            }

            case 6: // Truecolor + alpha (RGBA)
            {
                if (bitDepth == 16)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var s = x * 8;
                        var o = x * 4;
                        dst[o] = row[s];
                        dst[o + 1] = row[s + 2];
                        dst[o + 2] = row[s + 4];
                        dst[o + 3] = row[s + 6];
                    }
                }
                else
                {
                    row[..(width * 4)].CopyTo(dst);
                }

                break;
            }

            default:
                throw new InvalidDataException($"Unsupported PNG color type {colorType}.");
        }
    }

    /// <summary>
    /// Reads the single-channel sample for pixel <paramref name="x"/> at depth 1/2/4/8/16.
    /// Sub-byte samples are packed MSB-first; 16-bit samples are big-endian.
    /// </summary>
    private static int ReadSample(ReadOnlySpan<byte> row, int x, int bitDepth)
    {
        switch (bitDepth)
        {
            case 8:
                return row[x];
            case 16:
                return (row[x * 2] << 8) | row[(x * 2) + 1];
            default:
            {
                var perByte = 8 / bitDepth;
                var b = row[x / perByte];
                var shift = (perByte - 1 - (x % perByte)) * bitDepth;
                return (b >> shift) & ((1 << bitDepth) - 1);
            }
        }
    }

    /// <summary>The PNG Paeth predictor over the left/above/upper-left reconstructed bytes.</summary>
    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc)
        {
            return a;
        }

        return pb <= pc ? b : c;
    }

    private static int ChannelCount(int colorType) => colorType switch
    {
        0 => 1, // grayscale
        2 => 3, // truecolor
        3 => 1, // indexed
        4 => 2, // grayscale + alpha
        6 => 4, // truecolor + alpha
        _ => throw new InvalidDataException($"Unsupported PNG color type {colorType}."),
    };

    /// <summary>Rejects (color type, bit depth) pairs the PNG spec disallows.</summary>
    private static void ValidateBitDepth(int colorType, int bitDepth)
    {
        var ok = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16, // grayscale
            2 => bitDepth is 8 or 16,                // truecolor
            3 => bitDepth is 1 or 2 or 4 or 8,       // indexed
            4 => bitDepth is 8 or 16,                // grayscale + alpha
            6 => bitDepth is 8 or 16,                // truecolor + alpha
            _ => false,
        };

        if (!ok)
        {
            throw new InvalidDataException(
                $"Invalid PNG color type {colorType} / bit depth {bitDepth} combination.");
        }
    }
}
