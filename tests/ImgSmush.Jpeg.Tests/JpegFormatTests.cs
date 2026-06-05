// SPDX-License-Identifier: MIT
// Format gating: the decoder must clearly reject the JPEG flavours it does not implement
// and surface malformed input as InvalidDataException rather than crashing.

using SixLabors.ImageSharp.Formats.Jpeg;
using Xunit;

namespace ImgSmush.Jpeg.Tests;

public sealed class JpegFormatTests
{
    [Fact]
    public void MissingQuantTable_ThrowsInvalidData()
    {
        // A valid colour JPEG defines quant tables 0 (luma) and 1 (chroma). Repoint the first
        // SOF component at quant table 3, which no DQT provides: dequant must fault cleanly as
        // InvalidDataException, never a NullReferenceException.
        var jpeg = JpegTestImages.Encode(JpegTestImages.Gradient(16, 16), 16, 16, JpegColorType.YCbCrRatio420, 90);

        var sof = FindMarker(jpeg, 0xC0);
        Assert.True(sof >= 0, "expected an SOF0 marker");
        // SOF body: prec(1) h(2) w(2) nf(1) then comp0 = id(1) HV(1) Tq(1); Tq is body offset 8.
        jpeg[sof + 2 + 2 + 8] = 0x03; // segEnd marker(2) + length(2) -> body starts at sof+4

        Assert.Throws<InvalidDataException>(() => Smush.DecodeJpeg(jpeg, out _, out _));
    }

    private static int FindMarker(byte[] data, byte marker)
    {
        for (var i = 2; i + 1 < data.Length; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == marker)
            {
                return i;
            }
        }

        return -1;
    }

    [Fact]
    public void NonJpeg_ThrowsArgumentException()
    {
        byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Assert.Throws<ArgumentException>(() => Smush.DecodeJpeg(png, out _, out _));
    }

    [Fact]
    public void Progressive_ThrowsNotSupported()
    {
        // SOI, then SOF2 (progressive) with a well-formed length so the marker is reached.
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xC2, 0x00, 0x0B, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        Assert.Throws<NotSupportedException>(() => Smush.DecodeJpeg(jpeg, out _, out _));
    }

    [Fact]
    public void ArithmeticCoded_ThrowsNotSupported()
    {
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xC9, 0x00, 0x0B, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        Assert.Throws<NotSupportedException>(() => Smush.DecodeJpeg(jpeg, out _, out _));
    }

    [Fact]
    public void Lossless_ThrowsNotSupported()
    {
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xC3, 0x00, 0x0B, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        Assert.Throws<NotSupportedException>(() => Smush.DecodeJpeg(jpeg, out _, out _));
    }

    [Fact]
    public void CmykFourComponent_ThrowsNotSupported()
    {
        // SOF0 with component count 4 (CMYK/YCCK).
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x08, 0x08, 0x00, 0x10, 0x00, 0x10, 0x04 };
        Assert.Throws<NotSupportedException>(() => Smush.DecodeJpeg(jpeg, out _, out _));
    }

    [Fact]
    public void NoFrameHeader_ThrowsInvalidData()
    {
        byte[] jpeg = { 0xFF, 0xD8 }; // SOI then nothing
        Assert.Throws<InvalidDataException>(() => Smush.DecodeJpeg(jpeg, out _, out _));
    }

    [Fact]
    public void TruncatedSegment_ThrowsInvalidData()
    {
        // SOF0 claims a 0x40-byte segment, but the file ends immediately.
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x40 };
        Assert.Throws<InvalidDataException>(() => Smush.DecodeJpeg(jpeg, out _, out _));
    }
}
