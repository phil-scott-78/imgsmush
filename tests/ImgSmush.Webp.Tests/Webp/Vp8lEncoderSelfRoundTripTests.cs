// SPDX-License-Identifier: MIT
// Phase A self-round-trip gate for the VP8L literal encoder: encode -> decode with
// the independent test-only Vp8lDecoder -> assert pixel-exact. (ImageSharp/dwebp
// provide the separate ground-truth check in Vp8lOracleRoundTripTests.)

using ImgSmush.Internal.Webp;
using ImgSmush.Webp.Tests.Webp;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8lEncoderSelfRoundTripTests
{
    private static void AssertExactRoundTrip(byte[] rgba, int width, int height)
    {
        byte[] stream = Vp8lEncoder.EncodeLiteral(rgba, width, height);
        var decoder = new Vp8lDecoder();
        byte[] decoded = decoder.Decode(stream);

        Assert.Equal(width, decoder.Width);
        Assert.Equal(height, decoder.Height);
        Assert.Equal(rgba.Length, decoded.Length);
        Assert.True(rgba.AsSpan().SequenceEqual(decoded), "decoded pixels differ from the original");

        bool anyAlpha = false;
        for (int i = 3; i < rgba.Length; i += 4)
        {
            if (rgba[i] != 255)
            {
                anyAlpha = true;
                break;
            }
        }

        Assert.Equal(anyAlpha, decoder.AlphaIsUsed);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 7)]
    [InlineData(7, 1)]
    [InlineData(2, 2)]
    [InlineData(17, 13)]
    [InlineData(64, 64)]
    public void FlatColor_RoundTrips(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            rgba[o] = 200;
            rgba[o + 1] = 100;
            rgba[o + 2] = 50;
            rgba[o + 3] = 255;
        }

        AssertExactRoundTrip(rgba, width, height);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(99)]
    [InlineData(0xABCDE)]
    public void RandomColors_RoundTrip(int seed)
    {
        var rng = new Random(seed);
        int width = rng.Next(1, 80);
        int height = rng.Next(1, 80);
        var rgba = new byte[width * height * 4];
        rng.NextBytes(rgba);
        AssertExactRoundTrip(rgba, width, height);
    }

    [Theory]
    [InlineData(33)]
    [InlineData(7777)]
    public void GradientWithAlpha_RoundTrips(int seed)
    {
        var rng = new Random(seed);
        int width = 40 + rng.Next(0, 40);
        int height = 30 + rng.Next(0, 40);
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = ((y * width) + x) * 4;
                rgba[o] = (byte)(x * 255 / Math.Max(1, width - 1));
                rgba[o + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                rgba[o + 2] = (byte)((x + y) & 0xFF);
                rgba[o + 3] = (byte)(255 - (x * 200 / Math.Max(1, width - 1)));
            }
        }

        AssertExactRoundTrip(rgba, width, height);
    }

    [Fact]
    public void TwoColors_RoundTrips()
    {
        // Exercises the two-symbol "simple code" path on every channel.
        const int width = 32;
        const int height = 32;
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            bool on = (i & 1) == 0;
            rgba[o] = (byte)(on ? 10 : 240);
            rgba[o + 1] = (byte)(on ? 20 : 230);
            rgba[o + 2] = (byte)(on ? 30 : 220);
            rgba[o + 3] = 255;
        }

        AssertExactRoundTrip(rgba, width, height);
    }

    [Fact]
    public void FullyTransparent_PreservesHiddenColor()
    {
        const int width = 16;
        const int height = 16;
        var rng = new Random(5);
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            rgba[o] = (byte)rng.Next(256);
            rgba[o + 1] = (byte)rng.Next(256);
            rgba[o + 2] = (byte)rng.Next(256);
            rgba[o + 3] = 0; // fully transparent, but RGB must survive losslessly
        }

        AssertExactRoundTrip(rgba, width, height);
    }
}
