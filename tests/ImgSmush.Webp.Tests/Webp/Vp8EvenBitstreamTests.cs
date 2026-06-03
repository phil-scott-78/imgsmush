// SPDX-License-Identifier: MIT
// Guards two coupled invariants discovered while calibrating the encoder:
//   1. Vp8Encoder.Encode emits an even-length VP8 bitstream, matching libwebp (cwebp
//      produces an even-sized VP8 frame for every input, opaque or alpha).
//   2. Lossy+alpha files therefore carry an even-sized VP8 RIFF chunk, so decoders that
//      do not skip the chunk's RIFF pad byte in the extended (VP8X + ALPH) layout — e.g.
//      ImageSharp 2.1.x — still parse them. Before the even-length fix, ~half of all
//      qualities produced an odd VP8 chunk that ImageSharp rejected with "Invalid Webp
//      data." (the bare bitstream stayed spec-valid; dwebp always accepted it).

using ImgSmush;
using ImgSmush.Internal.Webp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8EvenBitstreamTests
{
    private static byte[] Photo(int w, int h, byte alpha)
    {
        var rng = new System.Random(11);
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = (byte)System.Math.Clamp((x * 180 / System.Math.Max(1, w - 1)) + 40 + rng.Next(-15, 16), 0, 255);
                rgba[o + 1] = (byte)System.Math.Clamp((y * 180 / System.Math.Max(1, h - 1)) + 40 + rng.Next(-15, 16), 0, 255);
                rgba[o + 2] = (byte)System.Math.Clamp(110 + rng.Next(-15, 16), 0, 255);
                rgba[o + 3] = alpha == 0 ? (byte)((x + y) % 256) : alpha;
            }
        }

        return rgba;
    }

    [Theory]
    [InlineData(80, 64)]
    [InlineData(81, 63)]  // partial macroblocks
    [InlineData(33, 17)]
    public void Encode_ProducesEvenLengthBitstream_AcrossQualities(int w, int h)
    {
        byte[] rgba = Photo(w, h, alpha: 255);
        for (int q = 0; q <= 100; q++)
        {
            byte[] vp8 = Vp8Encoder.Encode(rgba, w, h, q);
            Assert.True((vp8.Length & 1) == 0, $"{w}x{h} q{q}: VP8 bitstream length {vp8.Length} is odd");
        }
    }

    [Theory]
    // Qualities that produced an ODD VP8 chunk (ImageSharp-unparseable) before the fix.
    [InlineData(61)]
    [InlineData(72)]
    [InlineData(74)]
    [InlineData(79)]
    [InlineData(83)]
    [InlineData(90)]
    public void LossyAlpha_DecodesInImageSharp_AtPreviouslyOddQualities(int quality)
    {
        const int w = 80;
        const int h = 64;
        byte[] rgba = Photo(w, h, alpha: 0); // varied alpha -> VP8X + ALPH + VP8

        byte[] webp = Smush.ToWebp(rgba, w, h, new WebpOptions { Quality = quality });

        using Image<Rgba32> image = Image.Load<Rgba32>(webp); // threw "Invalid Webp data." before the fix
        Assert.Equal(w, image.Width);
        Assert.Equal(h, image.Height);

        var decoded = new Rgba32[w * h];
        image.CopyPixelDataTo(decoded);
        for (int i = 0; i < w * h; i++)
        {
            Assert.Equal(rgba[(i * 4) + 3], decoded[i].A); // alpha is lossless -> exact
        }
    }
}
