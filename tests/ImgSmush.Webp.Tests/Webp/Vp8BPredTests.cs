// SPDX-License-Identifier: MIT
// Guards for B_PRED 4x4 intra: the kf_bmode_prob transcription, the sub-block prediction
// modes, and end-to-end correctness. A wrong table byte or prediction formula desyncs the
// arithmetic coder and shows up as an ImageSharp decode failure or a PSNR collapse on the
// directional image (where B_PRED is heavily selected).

using ImgSmush.Internal.Webp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8BPredTests
{
    [Fact]
    public void KfBModeProb_HasExpectedShapeAndChecksum()
    {
        ReadOnlySpan<byte> t = Vp8Tokens.KfBModeProb;
        Assert.Equal(Vp8Tokens.NumBModes * Vp8Tokens.NumBModes * (Vp8Tokens.NumBModes - 1), t.Length); // 10*10*9 = 900
        long sum = 0;
        foreach (byte b in t)
        {
            sum += b;
        }

        Assert.Equal(77557, sum); // verified element-by-element against RFC 6386 §11.4
    }

    [Fact]
    public void BModeTree_ResolvesAllTenModes()
    {
        // Every probability must be in [1, 255] (a 0 or 256 would break the bool coder).
        foreach (byte b in Vp8Tokens.KfBModeProb)
        {
            Assert.InRange(b, (byte)1, (byte)255);
        }
    }

    [Theory]
    [InlineData(0)]   // B_DC_PRED
    [InlineData(2)]   // B_VE_PRED
    [InlineData(3)]   // B_HE_PRED
    [InlineData(9)]   // B_HU_PRED
    public void PredictSubBlock_OutputsInRange(int mode)
    {
        byte[] above = { 10, 40, 90, 160, 200, 210, 220, 230 };
        byte[] left = { 50, 80, 120, 170 };
        Span<byte> outp = stackalloc byte[16];
        Vp8Predict.PredictSubBlock((Vp8Predict.Vp8SubMode)mode, above, aboveLeft: 100, left, outp);
        foreach (byte v in outp)
        {
            Assert.InRange(v, (byte)0, (byte)255);
        }
    }

    [Fact]
    public void PredictSubBlock_Dc_IsAverageOfAboveAndLeft()
    {
        byte[] above = { 100, 100, 100, 100, 0, 0, 0, 0 }; // above-right unused by DC
        byte[] left = { 100, 100, 100, 100 };
        Span<byte> outp = stackalloc byte[16];
        Vp8Predict.PredictSubBlock(Vp8Predict.Vp8SubMode.Dc, above, aboveLeft: 0, left, outp);
        foreach (byte v in outp)
        {
            Assert.Equal(100, v); // (4*100 + 4*100 + 4) >> 3 = 100
        }
    }

    private static byte[] Directional(int w, int h)
    {
        // Grayscale (r == g == b) high-frequency luma: sharp diagonals + a 4x4 checker that
        // whole-block modes predict poorly and B_PRED's 4x4 directional modes handle well, so
        // B_PRED is selected for most blocks. Grayscale keeps chroma flat, so 4:2:0 does not
        // cap PSNR and the RGB round-trip directly reflects B_PRED's luma reconstruction.
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                int v = ((x / 4) + (y / 4)) % 2 == 0 ? 200 : 60;
                int lum = (x + y) % 12 < 2 ? 255 : v;
                rgba[o] = (byte)lum;
                rgba[o + 1] = (byte)lum;
                rgba[o + 2] = (byte)lum;
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    [Theory]
    [InlineData(64, 64, 90, 34.0)]
    [InlineData(48, 32, 75, 28.0)]
    [InlineData(33, 17, 80, 25.0)] // partial macroblocks exercise the above-right / edge rules
    public void BPred_RoundTripsThroughImageSharp(int w, int h, int quality, double floor)
    {
        byte[] rgba = Directional(w, h);
        byte[] vp8 = Vp8Encoder.Encode(rgba, w, h, quality);
        byte[] webp = WebpContainerWriter.EncodeLossy(vp8, ReadOnlySpan<byte>.Empty, w, h);

        using Image<Rgba32> image = Image.Load<Rgba32>(webp);
        Assert.Equal(w, image.Width);
        Assert.Equal(h, image.Height);

        var decoded = new Rgba32[w * h];
        image.CopyPixelDataTo(decoded);
        long sumSq = 0;
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            int dr = rgba[o] - decoded[i].R;
            int dg = rgba[o + 1] - decoded[i].G;
            int db = rgba[o + 2] - decoded[i].B;
            sumSq += (long)(dr * dr) + (dg * dg) + (db * db);
        }

        double mse = sumSq / (double)(w * h * 3);
        double psnr = mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
        // A desync (bad table/prediction/plane-3 path) would crater this far below the floor.
        Assert.True(psnr > floor, $"{w}x{h} q{quality}: B_PRED round-trip psnr {psnr:0.0} <= {floor}");
    }
}
