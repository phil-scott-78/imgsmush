// SPDX-License-Identifier: MIT
// Focused unit tests for the EXIF orientation path (parse + transform), which the
// ImageSharp-generated differential can't exercise on its own.

using ImgSmush.Internal.Jpeg;
using Xunit;

namespace ImgSmush.Jpeg.Tests;

public sealed class JpegOrientationTests
{
    [Fact]
    public void Apply_Orientation1_IsIdentity()
    {
        var (rgba, w, h) = Ramp(4, 3);
        var outW = w;
        var outH = h;
        var result = JpegOrientation.Apply(rgba, ref outW, ref outH, 1);
        Assert.Equal(w, outW);
        Assert.Equal(h, outH);
        Assert.Equal(rgba, result);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Apply_TransposingOrientations_SwapDimensions(int orientation)
    {
        var (rgba, w, h) = Ramp(4, 3);
        var outW = w;
        var outH = h;
        JpegOrientation.Apply(rgba, ref outW, ref outH, orientation);
        Assert.Equal(h, outW);
        Assert.Equal(w, outH);
    }

    [Fact]
    public void Apply_HorizontalMirror_ReversesColumns()
    {
        var (rgba, w, h) = Ramp(3, 2);
        var outW = w;
        var outH = h;
        var result = JpegOrientation.Apply(rgba, ref outW, ref outH, 2);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                AssertPixelEqual(result, outW, x, y, rgba, w, w - 1 - x, y);
            }
        }
    }

    [Fact]
    public void Apply_MirrorTwice_RoundTrips()
    {
        var (rgba, w, h) = Ramp(5, 4);
        var w1 = w;
        var h1 = h;
        var once = JpegOrientation.Apply(rgba, ref w1, ref h1, 2);
        var w2 = w1;
        var h2 = h1;
        var twice = JpegOrientation.Apply(once, ref w2, ref h2, 2);
        Assert.Equal(rgba, twice);
        Assert.Equal(w, w2);
        Assert.Equal(h, h2);
    }

    [Fact]
    public void Apply_Rotate90_FourTimes_RoundTrips()
    {
        var (rgba, w, h) = Ramp(5, 3);
        var buf = rgba;
        var cw = w;
        var ch = h;
        for (var i = 0; i < 4; i++)
        {
            buf = JpegOrientation.Apply(buf, ref cw, ref ch, 6); // rotate 90° CW
        }

        Assert.Equal(w, cw);
        Assert.Equal(h, ch);
        Assert.Equal(rgba, buf);
    }

    [Fact]
    public void Apply_Rotate90Cw_MapsTopLeftToTopRight()
    {
        var (rgba, w, h) = Ramp(4, 3);
        var outW = w;
        var outH = h;
        var result = JpegOrientation.Apply(rgba, ref outW, ref outH, 6);
        // Source top-left (0,0) lands at the output's top-right corner.
        AssertPixelEqual(result, outW, outW - 1, 0, rgba, w, 0, 0);
    }

    [Fact]
    public void TryReadExifOrientation_LittleEndian_ReadsTag()
    {
        var app1 = BuildExif(little: true, orientation: 6);
        Assert.True(JpegOrientation.TryReadExifOrientation(app1, out var o));
        Assert.Equal(6, o);
    }

    [Fact]
    public void TryReadExifOrientation_BigEndian_ReadsTag()
    {
        var app1 = BuildExif(little: false, orientation: 8);
        Assert.True(JpegOrientation.TryReadExifOrientation(app1, out var o));
        Assert.Equal(8, o);
    }

    [Fact]
    public void TryReadExifOrientation_NotExif_ReturnsFalse()
    {
        Assert.False(JpegOrientation.TryReadExifOrientation("JFIF\0not exif"u8, out var o));
        Assert.Equal(1, o);
    }

    // A unique colour per pixel so transforms are unambiguous: R encodes x, G encodes y.
    private static (byte[] Rgba, int W, int H) Ramp(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = ((y * w) + x) * 4;
                rgba[o] = (byte)(x * 10);
                rgba[o + 1] = (byte)(y * 10);
                rgba[o + 2] = (byte)((x * 10) + (y * 10));
                rgba[o + 3] = 255;
            }
        }

        return (rgba, w, h);
    }

    private static void AssertPixelEqual(byte[] a, int aw, int ax, int ay, byte[] b, int bw, int bx, int by)
    {
        var oa = ((ay * aw) + ax) * 4;
        var ob = ((by * bw) + bx) * 4;
        for (var c = 0; c < 4; c++)
        {
            Assert.Equal(b[ob + c], a[oa + c]);
        }
    }

    private static byte[] BuildExif(bool little, int orientation)
    {
        var tiff = new byte[26];
        if (little)
        {
            tiff[0] = 0x49;
            tiff[1] = 0x49;
            tiff[2] = 0x2A;
            tiff[3] = 0x00;
            tiff[4] = 0x08; // IFD0 offset = 8
            // count = 1
            tiff[8] = 0x01;
            // entry @10: tag 0x0112, type 3, count 1, value = orientation
            tiff[10] = 0x12;
            tiff[11] = 0x01;
            tiff[12] = 0x03;
            tiff[14] = 0x01;
            tiff[18] = (byte)orientation;
        }
        else
        {
            tiff[0] = 0x4D;
            tiff[1] = 0x4D;
            tiff[3] = 0x2A;
            tiff[7] = 0x08; // IFD0 offset = 8 (big-endian)
            tiff[9] = 0x01; // count = 1
            tiff[10] = 0x01;
            tiff[11] = 0x12; // tag 0x0112
            tiff[13] = 0x03; // type 3
            tiff[17] = 0x01; // count 1
            tiff[19] = (byte)orientation; // value (SHORT) high byte at 18, low at 19
        }

        var app1 = new byte[6 + tiff.Length];
        "Exif\0\0"u8.CopyTo(app1);
        tiff.CopyTo(app1, 6);
        return app1;
    }
}
