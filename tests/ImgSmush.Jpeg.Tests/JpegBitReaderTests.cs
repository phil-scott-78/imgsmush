// SPDX-License-Identifier: MIT
// Mechanical unit tests for the entropy bit reader: MSB order, EXTEND sign extension,
// 0xFF00 byte-stuffing, and restart-marker resynchronisation.

using ImgSmush.Internal.Jpeg;
using Xunit;

namespace ImgSmush.Jpeg.Tests;

public sealed class JpegBitReaderTests
{
    [Fact]
    public void ReadBit_IsMsbFirst()
    {
        ReadOnlySpan<byte> data = new byte[] { 0b1011_0010 };
        var reader = new JpegBitReader(data, 0);
        int[] expected = { 1, 0, 1, 1, 0, 0, 1, 0 };
        foreach (var bit in expected)
        {
            Assert.Equal(bit, reader.ReadBit());
        }
    }

    [Fact]
    public void Receive_AssemblesBigEndianValue()
    {
        ReadOnlySpan<byte> data = new byte[] { 0b1010_0000 };
        var reader = new JpegBitReader(data, 0);
        Assert.Equal(0b1010, reader.Receive(4));
    }

    [Theory]
    [InlineData(0b101, 3, 5)]    // leading 1 -> positive, value as-is
    [InlineData(0b001, 3, -6)]   // leading 0 -> negative: 1 - 2^3 + 1
    [InlineData(0b0, 1, -1)]     // EXTEND(0,1) = -1
    [InlineData(0b1, 1, 1)]
    public void ReceiveExtend_SignExtends(int bitsValue, int count, int expected)
    {
        var packed = (byte)(bitsValue << (8 - count));
        ReadOnlySpan<byte> data = new[] { packed };
        var reader = new JpegBitReader(data, 0);
        Assert.Equal(expected, reader.ReceiveExtend(count));
    }

    [Fact]
    public void ReadBit_UnstuffsFF00()
    {
        // A literal 0xFF in the entropy stream is stuffed as 0xFF 0x00.
        ReadOnlySpan<byte> data = new byte[] { 0xFF, 0x00, 0x01 };
        var reader = new JpegBitReader(data, 0);
        Assert.Equal(0xFF, reader.Receive(8)); // the stuffed 0xFF
        Assert.Equal(0x01, reader.Receive(8)); // continues past the stuffing
    }

    [Fact]
    public void HitMarker_StopsAtNonRestartMarker()
    {
        ReadOnlySpan<byte> data = new byte[] { 0xAB, 0xFF, 0xD9 }; // data byte then EOI
        var reader = new JpegBitReader(data, 0);
        Assert.Equal(0xAB, reader.Receive(8));
        // The next fetch bumps into the EOI marker; further reads are zero-filled.
        Assert.Equal(0, reader.Receive(8));
        Assert.True(reader.HitMarker);
    }

    [Fact]
    public void RestartSync_ResumesAfterRestartMarker()
    {
        ReadOnlySpan<byte> data = new byte[] { 0xAB, 0xFF, 0xD0, 0xCD };
        var reader = new JpegBitReader(data, 0);
        Assert.Equal(0xAB, reader.Receive(8));

        reader.RestartSync(); // consume 0xFF 0xD0, align to the next interval

        Assert.Equal(0xCD, reader.Receive(8));
    }
}
