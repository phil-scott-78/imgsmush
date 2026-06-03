// SPDX-License-Identifier: MIT
// Phase A structural gate for the WebP container: independently re-derive the RIFF
// layout and byte-assert the file size, chunk order, VP8X alpha flag/canvas dims,
// and even-byte padding (no decode oracle needed).

using System.Buffers.Binary;
using System.Text;
using ImgSmush.Internal.Webp;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class WebpContainerWriterTests
{
    private sealed record Chunk(string FourCc, byte[] Payload);

    private static (string Form, List<Chunk> Chunks) ParseRiff(byte[] file)
    {
        Assert.True(file.Length >= 12, "file shorter than RIFF header");
        Assert.Equal("RIFF", Encoding.ASCII.GetString(file, 0, 4));

        uint sizeField = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4, 4));
        // File Size field counts everything after it (i.e. total length - 8).
        Assert.Equal((uint)(file.Length - 8), sizeField);

        string form = Encoding.ASCII.GetString(file, 8, 4);
        var chunks = new List<Chunk>();
        int pos = 12;
        while (pos + 8 <= file.Length)
        {
            string fourCc = Encoding.ASCII.GetString(file, pos, 4);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pos + 4, 4));
            pos += 8;
            Assert.True(pos + size <= file.Length, "chunk payload overruns file");
            var payload = file.AsSpan(pos, size).ToArray();
            chunks.Add(new Chunk(fourCc, payload));
            pos += size;
            if ((size & 1) == 1)
            {
                Assert.True(pos < file.Length, "missing pad byte");
                Assert.Equal(0, file[pos]); // pad must be zero
                pos++;
            }
        }

        Assert.Equal(file.Length, pos); // no trailing garbage
        return (form, chunks);
    }

    [Fact]
    public void EncodeLossless_EmitsSingleVp8LChunk()
    {
        byte[] vp8l = { 0x2F, 0x11, 0x22, 0x33, 0x44 }; // 5 bytes (odd -> forces a pad)
        byte[] file = WebpContainerWriter.EncodeLossless(vp8l, 16, 9);

        var (form, chunks) = ParseRiff(file);
        Assert.Equal("WEBP", form);
        Assert.Single(chunks);
        Assert.Equal("VP8L", chunks[0].FourCc);
        Assert.Equal(vp8l, chunks[0].Payload);
        // Odd payload => total length is even (pad byte present).
        Assert.Equal(0, file.Length & 1);
    }

    [Fact]
    public void EncodeLossy_Opaque_EmitsSingleVp8Chunk_NoVp8X()
    {
        byte[] vp8 = { 1, 2, 3, 4, 5, 6 };
        byte[] file = WebpContainerWriter.EncodeLossy(vp8, ReadOnlySpan<byte>.Empty, 32, 24);

        var (form, chunks) = ParseRiff(file);
        Assert.Equal("WEBP", form);
        Assert.Single(chunks);
        Assert.Equal("VP8 ", chunks[0].FourCc);
        Assert.Equal(vp8, chunks[0].Payload);
    }

    [Fact]
    public void EncodeLossy_WithAlpha_EmitsVp8XThenAlphThenVp8_InOrder()
    {
        byte[] vp8 = { 9, 8, 7 };
        byte[] alph = { 0x01, 0xAA, 0xBB }; // method byte + alpha bitstream
        const int width = 200;
        const int height = 100;

        byte[] file = WebpContainerWriter.EncodeLossy(vp8, alph, width, height);
        var (form, chunks) = ParseRiff(file);

        Assert.Equal("WEBP", form);
        Assert.Equal(3, chunks.Count);
        Assert.Equal("VP8X", chunks[0].FourCc);
        Assert.Equal("ALPH", chunks[1].FourCc);
        Assert.Equal("VP8 ", chunks[2].FourCc);

        byte[] vp8x = chunks[0].Payload;
        Assert.Equal(10, vp8x.Length);
        Assert.Equal(0x10, vp8x[0]);        // only the Alpha (L) flag set
        Assert.Equal(0, vp8x[1]);           // reserved
        Assert.Equal(0, vp8x[2]);
        Assert.Equal(0, vp8x[3]);
        Assert.Equal((uint)(width - 1), ReadUInt24Le(vp8x, 4));
        Assert.Equal((uint)(height - 1), ReadUInt24Le(vp8x, 7));

        Assert.Equal(alph, chunks[1].Payload);
        Assert.Equal(vp8, chunks[2].Payload);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16385)]
    public void InvalidDimensions_Throw(int badDim)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WebpContainerWriter.EncodeLossless(new byte[] { 0x2F }, badDim, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => WebpContainerWriter.EncodeLossless(new byte[] { 0x2F }, 10, badDim));
    }

    [Fact]
    public void MaxDimensions_AreAccepted()
    {
        byte[] file = WebpContainerWriter.EncodeLossless(new byte[] { 0x2F }, 16384, 16384);
        var (_, chunks) = ParseRiff(file);
        Assert.Single(chunks);
    }

    private static uint ReadUInt24Le(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16));
}
