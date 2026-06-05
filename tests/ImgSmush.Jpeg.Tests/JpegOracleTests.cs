// SPDX-License-Identifier: MIT
// Differential gate for Smush.DecodeJpeg: encode synthetic images with ImageSharp, decode
// the same bytes with both ImgSmush and ImageSharp v2 (the independent Apache-2.0 oracle),
// and require close agreement. JPEG's inverse DCT is only spec'd to an accuracy tolerance
// (T.83) and decoders pick their own chroma upsampler, so the gate is PSNR + mean/worst
// per-channel error rather than the bit-exact match the WebP suite can demand.

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Jpeg.Tests;

public sealed class JpegOracleTests
{
    public static IEnumerable<object[]> Cases()
    {
        (int W, int H)[] sizes = { (64, 64), (100, 100), (17, 13), (31, 47), (200, 120), (1, 1), (8, 8) };
        string[] patterns = { "gradient", "photo", "bars" };
        JpegColorType[] colors =
        {
            JpegColorType.YCbCrRatio444,
            JpegColorType.YCbCrRatio422,
            JpegColorType.YCbCrRatio420,
        };
        int[] qualities = { 90, 75 };

        foreach (var (w, h) in sizes)
        {
            foreach (var p in patterns)
            {
                foreach (var c in colors)
                {
                    foreach (var q in qualities)
                    {
                        yield return new object[] { p, w, h, c, q };
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void DecodedJpeg_MatchesImageSharpOracle(string pattern, int w, int h, JpegColorType color, int quality)
    {
        var source = pattern switch
        {
            "gradient" => JpegTestImages.Gradient(w, h),
            "photo" => JpegTestImages.Photo(w, h),
            "bars" => JpegTestImages.ColorBars(w, h),
            _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
        };

        var jpeg = JpegTestImages.Encode(source, w, h, color, quality);

        var ours = Smush.DecodeJpeg(jpeg, out var dw, out var dh);

        using var oracleImage = Image.Load<Rgba32>(jpeg);
        Assert.Equal(oracleImage.Width, dw);
        Assert.Equal(oracleImage.Height, dh);

        var oracle = new byte[dw * dh * 4];
        oracleImage.CopyPixelDataTo(oracle);

        var (psnr, meanAbs, maxAbs) = Compare(ours, oracle, dw, dh);

        // 4:4:4 has no chroma upsampling, so only IDCT/colour rounding separates the two
        // decoders; subsampled modes also differ by the upsampler choice. A correct decoder
        // sits far above these bars; a wrong coefficient/matrix collapses PSNR immediately.
        var floor = color == JpegColorType.YCbCrRatio444 ? 44.0 : 36.0;
        Assert.True(
            psnr >= floor,
            $"{pattern} {w}x{h} {color} q{quality}: PSNR {psnr:F2} dB < {floor} (meanAbs={meanAbs:F3}, maxAbs={maxAbs}).");
        Assert.True(meanAbs < 1.5, $"mean abs channel error {meanAbs:F3} too high.");
    }

    [Theory]
    [InlineData(64, 64, 90)]
    [InlineData(100, 100, 80)]
    [InlineData(17, 33, 92)]
    public void DecodedGrayscaleJpeg_MatchesOracle(int w, int h, int quality)
    {
        var source = JpegTestImages.Gray(w, h);
        var jpeg = JpegTestImages.Encode(source, w, h, JpegColorType.Luminance, quality);

        var ours = Smush.DecodeJpeg(jpeg, out var dw, out var dh);

        using var oracleImage = Image.Load<Rgba32>(jpeg);
        var oracle = new byte[dw * dh * 4];
        oracleImage.CopyPixelDataTo(oracle);

        var (psnr, meanAbs, _) = Compare(ours, oracle, dw, dh);
        Assert.True(psnr >= 44.0, $"grayscale {w}x{h} q{quality}: PSNR {psnr:F2} dB (meanAbs={meanAbs:F3}).");

        // Output must be a true gray (R==G==B) for every pixel.
        for (var i = 0; i < dw * dh; i++)
        {
            var o = i * 4;
            Assert.True(ours[o] == ours[o + 1] && ours[o + 1] == ours[o + 2], "grayscale output is not neutral.");
            Assert.Equal(255, ours[o + 3]);
        }
    }

    private static (double Psnr, double MeanAbs, int MaxAbs) Compare(byte[] a, byte[] b, int w, int h)
    {
        long sumSq = 0;
        long sumAbs = 0;
        var maxAbs = 0;
        var n = w * h;
        for (var i = 0; i < n; i++)
        {
            var o = i * 4;
            for (var c = 0; c < 3; c++) // RGB; alpha is always 255 here
            {
                var d = a[o + c] - b[o + c];
                var ad = Math.Abs(d);
                sumSq += (long)d * d;
                sumAbs += ad;
                if (ad > maxAbs)
                {
                    maxAbs = ad;
                }
            }
        }

        var mse = sumSq / (double)(n * 3);
        var psnr = mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
        return (psnr, sumAbs / (double)(n * 3), maxAbs);
    }
}
