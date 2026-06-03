// SPDX-License-Identifier: MIT

using Xunit;

namespace ImgSmush.Tests;

/// <summary>
/// Pure-managed tests for the linear-light downscaler (<see cref="Smush.Resize"/>):
/// dimensions, validation, gamma-correct averaging, premultiplied-alpha (no colour
/// bleed), ringing-filter safety, and determinism.
/// </summary>
public class ResizeTests
{
    private static byte[] Solid(int w, int h, byte r, byte g, byte b, byte a)
    {
        var rgba = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var o = i * 4;
            rgba[o] = r;
            rgba[o + 1] = g;
            rgba[o + 2] = b;
            rgba[o + 3] = a;
        }

        return rgba;
    }

    [Theory]
    [InlineData(100, 80, 50, 40)]
    [InlineData(64, 64, 1, 1)]
    [InlineData(200, 100, 200, 1)]
    public void Resize_ProducesExactTargetDimensions(int w, int h, int tw, int th)
    {
        var result = Smush.Resize(TestImages.Gradient(w, h), w, h, tw, th);
        Assert.Equal(tw * th * 4, result.Length);
    }

    [Fact]
    public void Resize_SameSize_ReturnsCopyOfInput()
    {
        var src = TestImages.Gradient(32, 24);
        var result = Smush.Resize(src, 32, 24, 32, 24);
        Assert.Equal(src, result);
    }

    [Theory]
    [InlineData(101, 50)]   // wider than source
    [InlineData(50, 101)]   // taller than source
    public void Resize_Upscale_Throws(int tw, int th)
    {
        var src = TestImages.Gradient(100, 100);
        Assert.Throws<ArgumentOutOfRangeException>(() => Smush.Resize(src, 100, 100, tw, th));
    }

    [Fact]
    public void Resize_SolidColor_IsPreserved()
    {
        // Downscaling a flat colour must reproduce that colour exactly (energy
        // conservation: per-window weights sum to 1, edges clamp, no DC drift).
        var src = Solid(50, 40, 17, 200, 123, 255);
        var result = Smush.Resize(src, 50, 40, 13, 9, ResampleFilter.Mitchell);

        for (var i = 0; i < 13 * 9; i++)
        {
            var o = i * 4;
            Assert.True(Math.Abs(result[o] - 17) <= 1, $"R {result[o]}");
            Assert.True(Math.Abs(result[o + 1] - 200) <= 1, $"G {result[o + 1]}");
            Assert.True(Math.Abs(result[o + 2] - 123) <= 1, $"B {result[o + 2]}");
            Assert.Equal(255, result[o + 3]);
        }
    }

    [Fact]
    public void Resize_AveragesInLinearLight_NotSrgbSpace()
    {
        // A balanced black/white checker downscaled to a single pixel must read the
        // sRGB encoding of linear 0.5 (~188), NOT the sRGB-space byte average (~128).
        // The latter is the classic "downscaling done in gamma space looks too dark"
        // bug; this test fails loudly if the resampler ever stops working in linear.
        const int n = 64;
        var rgba = new byte[n * n * 4];
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                var v = ((x + y) & 1) == 0 ? (byte)0 : (byte)255;
                var o = ((y * n) + x) * 4;
                rgba[o] = v;
                rgba[o + 1] = v;
                rgba[o + 2] = v;
                rgba[o + 3] = 255;
            }
        }

        var one = Smush.Resize(rgba, n, n, 1, 1, ResampleFilter.Box);

        Assert.InRange(one[0], 184, 192);   // sRGB(0.5) ~= 188
        Assert.True(one[0] > 160, $"linear-light average expected ~188, got {one[0]} (sRGB-space bug gives ~128)");
        Assert.Equal(255, one[3]);
    }

    [Fact]
    public void Resize_TransparentPixels_DoNotBleedColor()
    {
        // Left half opaque blue, right half FULLY TRANSPARENT but carrying red RGB.
        // With premultiplied-alpha resampling the red (premultiplied by alpha 0)
        // contributes nothing, so a mixed output pixel stays blue. Straight-RGB
        // resampling would average the red in and produce purple.
        const int n = 16;
        var rgba = new byte[n * n * 4];
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                var o = ((y * n) + x) * 4;
                if (x < n / 2)
                {
                    rgba[o] = 0; rgba[o + 1] = 0; rgba[o + 2] = 255; rgba[o + 3] = 255;
                }
                else
                {
                    rgba[o] = 255; rgba[o + 1] = 0; rgba[o + 2] = 0; rgba[o + 3] = 0;
                }
            }
        }

        // 3 wide: the centre column straddles the opaque/transparent boundary.
        var result = Smush.Resize(rgba, n, n, 3, 3, ResampleFilter.Box);

        var c = ((1 * 3) + 1) * 4; // centre pixel
        Assert.True(result[c] < 20, $"red bled into the mixed pixel: R={result[c]}");
        Assert.True(result[c + 2] > 200, $"blue lost in the mixed pixel: B={result[c + 2]}");
    }

    [Fact]
    public void Resize_RingingFilter_StaysValidOnHardEdge()
    {
        // A hard black/white edge maximises cubic/Lanczos overshoot. The encode path
        // must clamp before un-premultiply so no NaN/garbage escapes; the edge should
        // still be preserved (both near-black and near-white survive).
        const int w = 128;
        const int h = 16;
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var v = x < w / 2 ? (byte)0 : (byte)255;
                var o = ((y * w) + x) * 4;
                rgba[o] = v;
                rgba[o + 1] = v;
                rgba[o + 2] = v;
                rgba[o + 3] = 255;
            }
        }

        var result = Smush.Resize(rgba, w, h, 40, 8, ResampleFilter.Lanczos3);

        byte min = 255;
        byte max = 0;
        for (var i = 0; i < 40 * 8; i++)
        {
            var g = result[(i * 4) + 1];
            if (g < min)
            {
                min = g;
            }

            if (g > max)
            {
                max = g;
            }
        }

        Assert.True(min <= 10, $"dark side lost (min luma {min})");
        Assert.True(max >= 245, $"light side lost (max luma {max})");
    }

    [Fact]
    public void Resize_IsDeterministic()
    {
        // Large enough to take the parallel path; each output pixel is computed by a
        // single worker from fixed weights, so repeated runs must be byte-identical.
        var src = TestImages.GradientWithAlpha(220, 180);
        var a = Smush.Resize(src, 220, 180, 90, 73, ResampleFilter.Lanczos3);
        var b = Smush.Resize(src, 220, 180, 90, 73, ResampleFilter.Lanczos3);
        Assert.Equal(a, b);
    }
}