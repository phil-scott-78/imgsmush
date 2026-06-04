// SPDX-License-Identifier: MIT
// Phase 0 gate for the VP8L path: the LSB-first bit writer round-trips.

using ImgSmush.Internal.Webp;
using ImgSmush.Webp.Tests.Webp;
using Xunit;

// Disambiguate from the production ImgSmush.Internal.Webp.Vp8lBitReader: this round-trip
// gate exercises the test-only reader.
using Vp8lBitReader = ImgSmush.Webp.Tests.Webp.Vp8lBitReader;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8lBitWriterTests
{
    [Fact]
    public void PutBits_IsLeastSignificantBitFirst_KnownAnswer()
    {
        // Write 0b101 (3 bits) then 0b11 (2 bits). LSB-first packing:
        // bits 0..2 = 1,0,1 ; bits 3..4 = 1,1 -> byte = 0b00011101 = 0x1D.
        var w = new Vp8lBitWriter();
        w.PutBits(0b101, 3);
        w.PutBits(0b11, 2);
        w.AlignByte();

        Assert.Equal(new byte[] { 0x1D }, w.ToArray());
    }

    [Fact]
    public void PutBits_SpanningByteBoundary_KnownAnswer()
    {
        // 12 ones then 4 zeros -> low 12 bits set across two bytes: 0xFF, 0x0F.
        var w = new Vp8lBitWriter();
        w.PutBits(0xFFF, 12);
        w.PutBits(0, 4);
        w.AlignByte();

        Assert.Equal(new byte[] { 0xFF, 0x0F }, w.ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(0xBADF00D)]
    public void RoundTrip_RandomWidths(int seed)
    {
        var rng = new Random(seed);
        const int n = 20_000;
        var values = new uint[n];
        var widths = new int[n];

        var w = new Vp8lBitWriter();
        for (var i = 0; i < n; i++)
        {
            var bits = rng.Next(0, 33);
            var mask = bits == 0 ? 0u : (bits == 32 ? uint.MaxValue : (1u << bits) - 1u);
            var v = (uint)rng.NextInt64() & mask;
            values[i] = v;
            widths[i] = bits;
            w.PutBits(v, bits);
        }

        w.AlignByte();

        var r = new Vp8lBitReader(w.WrittenBytes);
        for (var i = 0; i < n; i++)
        {
            Assert.Equal(values[i], r.ReadBits(widths[i]));
        }
    }

    [Fact]
    public void BitPosition_TracksTotalBits()
    {
        var w = new Vp8lBitWriter();
        w.PutBits(0, 3);
        w.PutBits(0, 10);
        Assert.Equal(13, w.BitPosition);
    }
}