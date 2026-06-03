// SPDX-License-Identifier: MIT
// Calibration guard for Vp8Encoder.QualityToQIndex. The expected values are the
// VP8 "Base Q" (y_ac_qi) that libwebp's cwebp writes for a single-segment encode
// (cwebp -q N -segments 1 -sns 0), read back with `webpinfo -bitstream_info`. The
// mapping is content-independent under those flags, so these pairs pin our quality
// scale to the reference oracle without needing cwebp on PATH at test time. A drift
// in the closed-form mapping (or its rounding) trips this immediately.

using ImgSmush.Internal.Webp;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8QualityCalibrationTests
{
    [Theory]
    [InlineData(0, 127)]
    [InlineData(5, 86)]
    [InlineData(10, 75)]
    [InlineData(15, 68)]
    [InlineData(20, 62)]
    [InlineData(25, 57)]
    [InlineData(30, 52)]
    [InlineData(35, 48)]
    [InlineData(40, 45)]
    [InlineData(45, 41)]
    [InlineData(50, 38)]
    [InlineData(55, 36)]
    [InlineData(60, 33)]
    [InlineData(65, 30)]
    [InlineData(70, 28)]
    [InlineData(75, 26)]
    [InlineData(80, 19)]
    [InlineData(85, 14)]
    [InlineData(90, 9)]
    [InlineData(95, 4)]
    [InlineData(100, 0)]
    public void QualityToQIndex_MatchesCwebpBaseQ(int quality, int expectedBaseQ)
    {
        Assert.Equal(expectedBaseQ, Vp8Encoder.QualityToQIndex(quality));
    }

    [Theory]
    [InlineData(-50, 127)] // below range clamps to the q=0 quantizer
    [InlineData(150, 0)]   // above range clamps to the q=100 quantizer
    public void QualityToQIndex_ClampsOutOfRange(int quality, int expected)
    {
        Assert.Equal(expected, Vp8Encoder.QualityToQIndex(quality));
    }

    [Fact]
    public void QualityToQIndex_IsMonotoneNonIncreasing()
    {
        int prev = int.MaxValue;
        for (int q = 0; q <= 100; q++)
        {
            int cur = Vp8Encoder.QualityToQIndex(q);
            Assert.True(cur <= prev, $"q={q}: {cur} > previous {prev}");
            Assert.InRange(cur, 0, 127);
            prev = cur;
        }
    }
}
