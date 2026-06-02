// SPDX-License-Identifier: MIT
// Part of PngSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace PngSmush.Internal;

/// <summary>
/// Pure-managed indexed-PNG encoder (color type 3, bit depth 8) built only on
/// <c>System.IO.Compression.ZLibStream</c> and
/// <c>System.Buffers.Binary.BinaryPrimitives</c>. See Spec 05 §4.
/// </summary>
internal static class PngEncoder
{
    /// <summary>Fixed 8-byte PNG signature (Spec 05 §4.2).</summary>
    private static ReadOnlySpan<byte> Signature =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// 256-entry CRC-32 lookup table (reflected polynomial 0xEDB88320). Built
    /// once on first use and immutable thereafter, so concurrent reads are safe.
    /// </summary>
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>
    /// Encodes a palette + indices tuple as an 8-bit indexed PNG.
    /// </summary>
    /// <param name="palette">Palette as RGBA bytes, 4 per color.</param>
    /// <param name="colorCount">Number of palette entries, 1..256.</param>
    /// <param name="indices">One palette index per pixel, row-major.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The encoded PNG file bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="colorCount"/>, <paramref name="width"/>, or
    /// <paramref name="height"/> is out of range.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="palette"/> or <paramref name="indices"/> is too short.
    /// </exception>
    public static byte[] Encode(
        ReadOnlySpan<byte> palette,
        int colorCount,
        ReadOnlySpan<byte> indices,
        int width,
        int height)
    {
        // Spec 05 §5 error contracts.
        if (colorCount < 1 || colorCount > 256)
        {
            throw new ArgumentOutOfRangeException(
                nameof(colorCount), colorCount, "colorCount must be in [1, 256].");
        }

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "height must be positive.");
        }

        if (palette.Length < colorCount * 4)
        {
            throw new ArgumentException(
                $"palette has {palette.Length} bytes but {colorCount * 4} are required.",
                nameof(palette));
        }

        long pixelCount = (long)width * height;
        if (indices.Length < pixelCount)
        {
            throw new ArgumentException(
                $"indices has {indices.Length} entries but {pixelCount} are required.",
                nameof(indices));
        }

        // Capacity hint per Spec 05 §7.1: raw pixels + filter bytes + PLTE + overhead.
        int capacity = (int)Math.Min(int.MaxValue, pixelCount + height + (colorCount * 3) + 256);
        using var ms = new MemoryStream(capacity);

        ms.Write(Signature);

        WriteIhdr(ms, width, height);
        WritePlte(ms, palette, colorCount);
        WriteTrnsIfNeeded(ms, palette, colorCount);
        WriteIdat(ms, indices, width, height);
        WriteIend(ms);

        return ms.ToArray();
    }

    /// <summary>
    /// Computes the Adler-32 checksum (modulus 65521, 5552-byte batching) of the
    /// given data. See Spec 05 §4.6.2.
    /// </summary>
    /// <param name="data">The uncompressed data.</param>
    /// <returns>The Adler-32 checksum.</returns>
    public static uint Adler32(ReadOnlySpan<byte> data)
    {
        const uint Mod = 65521;   // largest prime <= 65536
        const int Batch = 5552;   // max iterations before a/b can overflow uint32

        uint a = 1;
        uint b = 0;

        int offset = 0;
        int remaining = data.Length;
        while (remaining > 0)
        {
            int run = Math.Min(remaining, Batch);
            for (int i = 0; i < run; i++)
            {
                a += data[offset + i];
                b += a;
            }

            a %= Mod;
            b %= Mod;
            offset += run;
            remaining -= run;
        }

        return (b << 16) | a;
    }

    /// <summary>
    /// Computes the PNG CRC-32 (reflected polynomial <c>0xEDB88320</c>) over the
    /// given data. See Spec 05 §4.8.
    /// </summary>
    /// <param name="data">The bytes to checksum (chunk type + data).</param>
    /// <returns>The CRC-32 value.</returns>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu; // initial XOR (~0)
        uint[] table = CrcTable;
        foreach (byte b in data)
        {
            crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc; // final XOR
    }

    private static void WriteIhdr(Stream output, int width, int height)
    {
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 3;  // color type: indexed-color
        ihdr[10] = 0; // compression: deflate
        ihdr[11] = 0; // filter method: adaptive
        ihdr[12] = 0; // interlace: none

        WriteChunk(output, "IHDR"u8, ihdr);
    }

    private static void WritePlte(Stream output, ReadOnlySpan<byte> palette, int colorCount)
    {
        Span<byte> plte = colorCount <= 256
            ? stackalloc byte[colorCount * 3]
            : new byte[colorCount * 3];

        for (int i = 0; i < colorCount; i++)
        {
            plte[(i * 3) + 0] = palette[(i * 4) + 0]; // R
            plte[(i * 3) + 1] = palette[(i * 4) + 1]; // G
            plte[(i * 3) + 2] = palette[(i * 4) + 2]; // B
            // Alpha is NOT written into PLTE (Spec 05 §4.4).
        }

        WriteChunk(output, "PLTE"u8, plte);
    }

    private static void WriteTrnsIfNeeded(Stream output, ReadOnlySpan<byte> palette, int colorCount)
    {
        // Emit tRNS only when at least one palette entry is non-opaque (Spec 05 §4.5).
        bool needsTrns = false;
        for (int i = 0; i < colorCount; i++)
        {
            if (palette[(i * 4) + 3] < 255)
            {
                needsTrns = true;
                break;
            }
        }

        if (!needsTrns)
        {
            return;
        }

        // No-trim variant: one alpha byte per entry (Spec 05 §4.5).
        Span<byte> trns = colorCount <= 256 ? stackalloc byte[colorCount] : new byte[colorCount];
        for (int i = 0; i < colorCount; i++)
        {
            trns[i] = palette[(i * 4) + 3];
        }

        WriteChunk(output, "tRNS"u8, trns);
    }

    private static void WriteIdat(Stream output, ReadOnlySpan<byte> indices, int width, int height)
    {
        // Build the filtered scanline buffer: filter byte 0 (None) per row, then
        // the row's palette indices (Spec 05 §4.6.1).
        int rowStride = 1 + width;
        var filtered = new byte[height * rowStride];
        for (int row = 0; row < height; row++)
        {
            int destBase = row * rowStride;
            filtered[destBase] = 0; // filter type: None
            indices.Slice(row * width, width).CopyTo(filtered.AsSpan(destBase + 1, width));
        }

        // ZLibStream emits a full zlib stream (header + DEFLATE + Adler-32), so we
        // do NOT add the envelope manually (Spec 05 §7.2).
        byte[] idatData;
        using (var zms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(filtered, 0, filtered.Length);
            }

            idatData = zms.ToArray();
        }

        WriteChunk(output, "IDAT"u8, idatData);
    }

    private static void WriteIend(Stream output)
    {
        // IEND carries no data; CRC of just "IEND" is the constant 0xAE426082.
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// Writes one PNG chunk: length (BE) + type (4 ASCII) + data + CRC-32 (BE)
    /// over type+data. See Spec 05 §4.9.
    /// </summary>
    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> be = stackalloc byte[4];

        BinaryPrimitives.WriteUInt32BigEndian(be, (uint)data.Length);
        output.Write(be);
        output.Write(type);
        output.Write(data);

        // CRC covers type + data. Compute over a contiguous scratch buffer.
        uint crc = ComputeChunkCrc(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(be, crc);
        output.Write(be);
    }

    private static uint ComputeChunkCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        uint[] table = CrcTable;

        foreach (byte b in type)
        {
            crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        foreach (byte b in data)
        {
            crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
