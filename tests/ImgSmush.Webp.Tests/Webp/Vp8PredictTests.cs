// SPDX-License-Identifier: MIT
// Phase B unit gate for VP8 whole-block intra prediction (RFC 6386 §12.2).

using ImgSmush.Internal.Webp;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8PredictTests
{
    private static (byte[] above, byte[] left) Ramps(int size)
    {
        var above = new byte[size];
        var left = new byte[size];
        for (int i = 0; i < size; i++)
        {
            above[i] = (byte)(10 + (i * 3));
            left[i] = (byte)(200 - (i * 4));
        }

        return (above, left);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Vertical_CopiesAboveRow(int size)
    {
        (byte[] above, byte[] left) = Ramps(size);
        var output = new byte[size * size];
        Vp8Predict.Predict(Vp8IntraMode.Vertical, size, above, left, 0, true, true, output);

        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                Assert.Equal(above[c], output[(r * size) + c]);
            }
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Horizontal_CopiesLeftColumn(int size)
    {
        (byte[] above, byte[] left) = Ramps(size);
        var output = new byte[size * size];
        Vp8Predict.Predict(Vp8IntraMode.Horizontal, size, above, left, 0, true, true, output);

        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                Assert.Equal(left[r], output[(r * size) + c]);
            }
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void TrueMotion_IsLeftPlusAboveMinusCorner_Clamped(int size)
    {
        (byte[] above, byte[] left) = Ramps(size);
        const int corner = 100;
        var output = new byte[size * size];
        Vp8Predict.Predict(Vp8IntraMode.TrueMotion, size, above, left, corner, true, true, output);

        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                int expected = Math.Clamp(left[r] + above[c] - corner, 0, 255);
                Assert.Equal(expected, output[(r * size) + c]);
            }
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Dc_BothNeighbours_IsAverage(int size)
    {
        var above = new byte[size];
        var left = new byte[size];
        Array.Fill(above, (byte)100);
        Array.Fill(left, (byte)140);
        var output = new byte[size * size];
        Vp8Predict.Predict(Vp8IntraMode.Dc, size, above, left, 0, true, true, output);

        // (100*size + 140*size + size) >> (log2 size + 1) == round average of 120.
        Assert.Equal(120, output[0]);
        for (int i = 1; i < output.Length; i++)
        {
            Assert.Equal(output[0], output[i]);
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Dc_NoNeighbours_Is128(int size)
    {
        var above = new byte[size];
        var left = new byte[size];
        var output = new byte[size * size];
        Vp8Predict.Predict(Vp8IntraMode.Dc, size, above, left, 0, false, false, output);
        Assert.All(output, v => Assert.Equal(128, v));
    }

    [Fact]
    public void Dc_AboveOnly_AveragesAbove()
    {
        const int size = 16;
        var above = new byte[size];
        var left = new byte[size];
        Array.Fill(above, (byte)64);
        Array.Fill(left, (byte)200); // ignored when hasLeft is false
        var output = new byte[size * size];
        Vp8Predict.Predict(Vp8IntraMode.Dc, size, above, left, 0, true, false, output);
        Assert.Equal(64, output[0]); // (64*16 + 8) >> 4 == 64
    }
}
