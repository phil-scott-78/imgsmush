// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;

namespace ImgSmush.Tests;

/// <summary>
/// Exercises <see cref="Smush.DecodePng"/> against PNGs whose every byte is built by
/// the in-test <see cref="MiniPng"/> writer, so each color type, bit depth, scanline
/// filter, and <c>tRNS</c> path can be asserted to decode to an exact RGBA8 buffer.
/// Pure-managed and oracle-free: runs on every OS.
/// </summary>
public class PngDecoderTests
{
    [Theory]
    [InlineData(0)] // None
    [InlineData(1)] // Sub
    [InlineData(2)] // Up
    [InlineData(3)] // Average
    [InlineData(4)] // Paeth
    public void Rgba8_AllFilters_RoundTripExactly(int filter)
    {
        const int w = 9;
        const int h = 7;
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                rgba[i + 0] = (byte)(x * 23 + y * 7);
                rgba[i + 1] = (byte)(x * 5 + y * 31);
                rgba[i + 2] = (byte)(x * 13 ^ y * 17);
                rgba[i + 3] = (byte)(200 - x * 11 + y * 3);
            }
        }

        var png = MiniPng.Build(w, h, colorType: 6, bitDepth: 8, rgba, filter);

        var decoded = Smush.DecodePng(png, out var dw, out var dh);

        Assert.Equal(w, dw);
        Assert.Equal(h, dh);
        Assert.Equal(rgba, decoded);
    }

    [Fact]
    public void Rgb8_FillsOpaqueAlpha()
    {
        const int w = 4;
        const int h = 3;
        var rgb = new byte[w * h * 3];
        for (var i = 0; i < rgb.Length; i++)
        {
            rgb[i] = (byte)(i * 9 + 1);
        }

        var png = MiniPng.Build(w, h, colorType: 2, bitDepth: 8, rgb, filter: 0);

        var decoded = Smush.DecodePng(png, out _, out _);

        for (var p = 0; p < w * h; p++)
        {
            Assert.Equal(rgb[p * 3 + 0], decoded[p * 4 + 0]);
            Assert.Equal(rgb[p * 3 + 1], decoded[p * 4 + 1]);
            Assert.Equal(rgb[p * 3 + 2], decoded[p * 4 + 2]);
            Assert.Equal(255, decoded[p * 4 + 3]);
        }
    }

    [Fact]
    public void Rgb8_ColorKeyTrns_MakesMatchingPixelsTransparent()
    {
        const int w = 3;
        const int h = 1;
        // Pixel 0 is the keyed color (10,20,30); the others are opaque.
        byte[] rgb = [10, 20, 30, 40, 50, 60, 10, 20, 30];
        byte[] trns = [0, 10, 0, 20, 0, 30]; // 16-bit R,G,B == (10,20,30)

        var png = MiniPng.Build(w, h, colorType: 2, bitDepth: 8, rgb, filter: 0, trns: trns);

        var decoded = Smush.DecodePng(png, out _, out _);

        Assert.Equal(0, decoded[0 * 4 + 3]);   // keyed -> transparent
        Assert.Equal(255, decoded[1 * 4 + 3]); // opaque
        Assert.Equal(0, decoded[2 * 4 + 3]);   // keyed -> transparent
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void Grayscale_AllBitDepths_ReplicateChannels(int bitDepth)
    {
        const int w = 8;
        const int h = 2;
        var max = (1 << Math.Min(bitDepth, 16)) - 1;

        // Build a horizontal ramp of gray samples 0..max across the row.
        var samples = new int[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                samples[y * w + x] = (int)((long)x * max / (w - 1));
            }
        }

        var scanlines = MiniPng.PackSamples(samples, w, h, bitDepth);
        var png = MiniPng.Build(w, h, colorType: 0, bitDepth, scanlines, filter: 0);

        var decoded = Smush.DecodePng(png, out _, out _);

        for (var p = 0; p < w * h; p++)
        {
            var expected = (byte)(bitDepth == 16 ? samples[p] >> 8 : samples[p] * 255 / max);
            Assert.Equal(expected, decoded[p * 4 + 0]);
            Assert.Equal(expected, decoded[p * 4 + 1]);
            Assert.Equal(expected, decoded[p * 4 + 2]);
            Assert.Equal(255, decoded[p * 4 + 3]);
        }
    }

    [Fact]
    public void Grayscale8_ColorKeyTrns_MakesMatchingPixelsTransparent()
    {
        const int w = 3;
        const int h = 1;
        byte[] gray = [42, 99, 42];
        byte[] trns = [0, 42]; // 16-bit gray sample == 42

        var png = MiniPng.Build(w, h, colorType: 0, bitDepth: 8, gray, filter: 0, trns: trns);

        var decoded = Smush.DecodePng(png, out _, out _);

        Assert.Equal(0, decoded[0 * 4 + 3]);
        Assert.Equal(255, decoded[1 * 4 + 3]);
        Assert.Equal(0, decoded[2 * 4 + 3]);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void GrayscaleAlpha_CarriesAlpha(int bitDepth)
    {
        const int w = 4;
        const int h = 1;
        // (gray, alpha) per pixel.
        (byte Gray, byte Alpha)[] pixels = [(0, 255), (80, 128), (160, 64), (240, 0)];

        byte[] scanlines;
        if (bitDepth == 8)
        {
            scanlines = new byte[w * 2];
            for (var x = 0; x < w; x++)
            {
                scanlines[x * 2 + 0] = pixels[x].Gray;
                scanlines[x * 2 + 1] = pixels[x].Alpha;
            }
        }
        else
        {
            scanlines = new byte[w * 4]; // two 16-bit samples per pixel
            for (var x = 0; x < w; x++)
            {
                scanlines[x * 4 + 0] = pixels[x].Gray;  // gray hi
                scanlines[x * 4 + 1] = pixels[x].Gray;  // gray lo
                scanlines[x * 4 + 2] = pixels[x].Alpha; // alpha hi
                scanlines[x * 4 + 3] = pixels[x].Alpha; // alpha lo
            }
        }

        var png = MiniPng.Build(w, h, colorType: 4, bitDepth, scanlines, filter: 0);

        var decoded = Smush.DecodePng(png, out _, out _);

        for (var x = 0; x < w; x++)
        {
            Assert.Equal(pixels[x].Gray, decoded[x * 4 + 0]);
            Assert.Equal(pixels[x].Gray, decoded[x * 4 + 1]);
            Assert.Equal(pixels[x].Gray, decoded[x * 4 + 2]);
            Assert.Equal(pixels[x].Alpha, decoded[x * 4 + 3]);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void Indexed_AllBitDepths_WithTrnsAlpha(int bitDepth)
    {
        const int w = 6;
        const int h = 2;
        var colors = Math.Min(1 << bitDepth, 4);

        // Palette: a few distinct RGB colors; entry 0 is partially transparent via tRNS.
        var plte = new byte[colors * 3];
        var trns = new byte[colors];
        for (var c = 0; c < colors; c++)
        {
            plte[c * 3 + 0] = (byte)(c * 60 + 5);
            plte[c * 3 + 1] = (byte)(c * 30 + 10);
            plte[c * 3 + 2] = (byte)(c * 15 + 20);
            trns[c] = (byte)(c == 0 ? 0 : 255);
        }

        var samples = new int[w * h];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = i % colors;
        }

        var scanlines = MiniPng.PackSamples(samples, w, h, bitDepth);
        var png = MiniPng.Build(w, h, colorType: 3, bitDepth, scanlines, filter: 0, plteRgb: plte, trns: trns);

        var decoded = Smush.DecodePng(png, out _, out _);

        for (var p = 0; p < w * h; p++)
        {
            var c = samples[p];
            Assert.Equal(plte[c * 3 + 0], decoded[p * 4 + 0]);
            Assert.Equal(plte[c * 3 + 1], decoded[p * 4 + 1]);
            Assert.Equal(plte[c * 3 + 2], decoded[p * 4 + 2]);
            Assert.Equal(trns[c], decoded[p * 4 + 3]);
        }
    }

    [Fact]
    public void Rgba16_TakesHighByteOfEachSample()
    {
        const int w = 2;
        const int h = 1;
        // Two pixels, each channel a 16-bit big-endian sample; decode keeps the hi byte.
        byte[] scanlines =
        [
            0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0, // px0 R,G,B,A (16-bit)
            0x00, 0xFF, 0x80, 0x01, 0x10, 0x20, 0xFF, 0x00, // px1
        ];

        var png = MiniPng.Build(w, h, colorType: 6, bitDepth: 16, scanlines, filter: 0);

        var decoded = Smush.DecodePng(png, out _, out _);

        Assert.Equal(new byte[] { 0x12, 0x56, 0x9A, 0xDE, 0x00, 0x80, 0x10, 0xFF }, decoded);
    }

    [Fact]
    public void MultipleIdatChunks_AreConcatenated()
    {
        const int w = 5;
        const int h = 5;
        var rgba = new byte[w * h * 4];
        for (var i = 0; i < rgba.Length; i++)
        {
            rgba[i] = (byte)(i * 7 + 3);
        }

        var png = MiniPng.Build(w, h, colorType: 6, bitDepth: 8, rgba, filter: 1, idatChunks: 3);

        var decoded = Smush.DecodePng(png, out _, out _);

        Assert.Equal(rgba, decoded);
    }

    [Fact]
    public void Interlaced_Adam7_Throws()
    {
        const int w = 4;
        const int h = 4;
        var rgba = new byte[w * h * 4];
        var png = MiniPng.Build(w, h, colorType: 6, bitDepth: 8, rgba, filter: 0, interlace: 1);

        Assert.Throws<NotSupportedException>(() => Smush.DecodePng(png, out _, out _));
    }

    [Fact]
    public void NotAPng_Throws()
    {
        byte[] notPng = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        Assert.Throws<ArgumentException>(() => Smush.DecodePng(notPng, out _, out _));
    }

    [Fact]
    public void CorruptCrc_Throws()
    {
        var rgba = new byte[2 * 2 * 4];
        var png = MiniPng.Build(2, 2, colorType: 6, bitDepth: 8, rgba, filter: 0);

        // Flip a byte inside the IHDR data (offset 8 sig + 8 len/type + 0) to break its CRC.
        png[20] ^= 0xFF;

        Assert.Throws<InvalidDataException>(() => Smush.DecodePng(png, out _, out _));
    }

    [Fact]
    public void Truncated_Throws()
    {
        var rgba = new byte[8 * 8 * 4];
        var png = MiniPng.Build(8, 8, colorType: 6, bitDepth: 8, rgba, filter: 0);

        var cut = png.AsSpan(0, png.Length - 30).ToArray();

        Assert.Throws<InvalidDataException>(() => Smush.DecodePng(cut, out _, out _));
    }

    [Fact]
    public void RoundTrip_ToPngThenDecode_FeedsBackIntoQuantize()
    {
        const int w = 64;
        const int h = 48;
        var original = TestImages.Gradient(w, h);

        // Encode with ImgSmush, then read it back with the new decoder.
        var png = Smush.ToPng(original, w, h, new SmushOptions { MaxColors = 64 });
        var decoded = Smush.DecodePng(png, out var dw, out var dh);

        Assert.Equal(w, dw);
        Assert.Equal(h, dh);
        Assert.Equal(w * h * 4, decoded.Length);

        // The decoded pixels are a valid RGBA image we can quantize again.
        var result = Smush.Quantize(decoded, dw, dh, new SmushOptions { MaxColors = 64 });
        Assert.Equal(w, result.Width);
        Assert.Equal(h, result.Height);
    }

    /// <summary>
    /// Minimal, self-contained PNG writer used only to feed the decoder under test.
    /// Writes signature + IHDR + optional PLTE/tRNS + IDAT(s) + IEND, applying one
    /// scanline filter uniformly and deflating via <see cref="ZLibStream"/>.
    /// </summary>
    private static class MiniPng
    {
        private static ReadOnlySpan<byte> Signature =>
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        public static byte[] Build(
            int width,
            int height,
            int colorType,
            int bitDepth,
            byte[] scanlines,
            int filter,
            byte[]? plteRgb = null,
            byte[]? trns = null,
            int interlace = 0,
            int idatChunks = 1)
        {
            var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 1 };
            var stride = (width * channels * bitDepth + 7) / 8;
            var bpp = Math.Max(1, channels * bitDepth / 8);

            // Prepend a filter-type byte to every row and apply the chosen filter forward.
            var filtered = new byte[height * (stride + 1)];
            for (var y = 0; y < height; y++)
            {
                var src = y * stride;
                var prev = (y - 1) * stride;
                var dst = y * (stride + 1);
                filtered[dst] = (byte)filter;
                for (var i = 0; i < stride; i++)
                {
                    int a = i >= bpp ? scanlines[src + i - bpp] : 0;
                    int b = y > 0 ? scanlines[prev + i] : 0;
                    int c = (y > 0 && i >= bpp) ? scanlines[prev + i - bpp] : 0;
                    int x = scanlines[src + i];
                    var f = filter switch
                    {
                        0 => x,
                        1 => x - a,
                        2 => x - b,
                        3 => x - ((a + b) >> 1),
                        4 => x - Paeth(a, b, c),
                        _ => x,
                    };
                    filtered[dst + 1 + i] = (byte)f;
                }
            }

            byte[] deflated;
            using (var ms = new MemoryStream())
            {
                using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    z.Write(filtered);
                }

                deflated = ms.ToArray();
            }

            using var output = new MemoryStream();
            output.Write(Signature);

            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
            ihdr[8] = (byte)bitDepth;
            ihdr[9] = (byte)colorType;
            ihdr[10] = 0;
            ihdr[11] = 0;
            ihdr[12] = (byte)interlace;
            WriteChunk(output, "IHDR"u8, ihdr);

            if (plteRgb is not null)
            {
                WriteChunk(output, "PLTE"u8, plteRgb);
            }

            if (trns is not null)
            {
                WriteChunk(output, "tRNS"u8, trns);
            }

            // Split the deflate stream across the requested number of IDAT chunks.
            var per = Math.Max(1, (deflated.Length + idatChunks - 1) / idatChunks);
            for (var off = 0; off < deflated.Length; off += per)
            {
                var run = Math.Min(per, deflated.Length - off);
                WriteChunk(output, "IDAT"u8, deflated.AsSpan(off, run));
            }

            WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
            return output.ToArray();
        }

        /// <summary>Packs single-channel samples (gray/indexed) into MSB-first scanline bytes.</summary>
        public static byte[] PackSamples(int[] samples, int width, int height, int bitDepth)
        {
            var stride = (width * bitDepth + 7) / 8;
            var data = new byte[stride * height];
            if (bitDepth == 8)
            {
                for (var i = 0; i < samples.Length; i++)
                {
                    data[i] = (byte)samples[i];
                }

                return data;
            }

            if (bitDepth == 16)
            {
                for (var i = 0; i < samples.Length; i++)
                {
                    data[i * 2 + 0] = (byte)(samples[i] >> 8);
                    data[i * 2 + 1] = (byte)samples[i];
                }

                return data;
            }

            var perByte = 8 / bitDepth;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var sample = samples[y * width + x] & ((1 << bitDepth) - 1);
                    var bytePos = y * stride + x / perByte;
                    var shift = (perByte - 1 - (x % perByte)) * bitDepth;
                    data[bytePos] |= (byte)(sample << shift);
                }
            }

            return data;
        }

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

        private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> be = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(be, (uint)data.Length);
            output.Write(be);
            output.Write(type);
            output.Write(data);

            var crc = Crc32(type, data);
            BinaryPrimitives.WriteUInt32BigEndian(be, crc);
            output.Write(be);
        }

        private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var bt in type)
            {
                crc = Step(crc, bt);
            }

            foreach (var bt in data)
            {
                crc = Step(crc, bt);
            }

            return ~crc;

            static uint Step(uint crc, byte b)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
                }

                return crc;
            }
        }
    }
}
