// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using ImgSmush;
using Xunit;

namespace ImgSmush.Tests;

/// <summary>
/// Pure-managed tests for the engine's public contract: input validation, the
/// MinQuality failure gate, and per-pixel index bounds. These call only
/// <see cref="Smush"/> (no native oracle), so they run on every OS and catch a
/// regression in the managed entry point directly.
/// </summary>
public class ManagedEngineTests
{
    private const int Size = 128;

    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 0)]
    [InlineData(-1, 10)]
    public void Quantize_InvalidDimensions_Throws(int width, int height)
    {
        var rgba = new byte[16];
        Assert.Throws<ArgumentOutOfRangeException>(
            () => Smush.Quantize(rgba, width, height));
    }

    [Fact]
    public void Quantize_BufferTooSmall_Throws()
    {
        var rgba = new byte[4]; // far too small for 128x128
        Assert.Throws<ArgumentException>(
            () => Smush.Quantize(rgba, Size, Size));
    }

    [Fact]
    public void Quantize_UnreachableMinQuality_ThrowsWithReason()
    {
        // A smooth gradient has thousands of colors; forcing it into 2 colors
        // cannot reach quality 100, so the MinQuality gate must fire.
        byte[] image = TestImages.Gradient(Size, Size);

        var ex = Assert.Throws<SmushException>(() =>
            Smush.Quantize(
                image, Size, Size,
                new SmushOptions { MaxColors = 2, MinQuality = 100 }));

        Assert.Equal(QuantizationFailureReason.QualityBelowMinimum, ex.Reason);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(256)]
    public void Quantize_AllIndicesWithinPalette(int maxColors)
    {
        byte[] image = TestImages.GradientWithAlpha(Size, Size);

        SmushResult result = Smush.Quantize(
            image, Size, Size, new SmushOptions { MaxColors = maxColors });

        foreach (byte index in result.IndexedPixels)
        {
            Assert.True(
                index < result.ColorCount,
                $"index {index} >= palette size {result.ColorCount}");
        }
    }
}
