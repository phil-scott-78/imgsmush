// SPDX-License-Identifier: MIT
// Pure-managed image-quality metrics for the WebP test suite (PSNR + a windowed
// luma SSIM). Test-only; the core library ships none of this.

namespace ImgSmush.Webp.Tests;

internal static class ImageMetrics
{
    /// <summary>Peak signal-to-noise ratio over RGB (alpha ignored), in decibels.</summary>
    internal static double PsnrRgb(byte[] a, byte[] b, int width, int height)
    {
        long sumSq = 0;
        var n = width * height;
        for (var i = 0; i < n; i++)
        {
            var o = i * 4;
            var dr = a[o] - b[o];
            var dg = a[o + 1] - b[o + 1];
            var db = a[o + 2] - b[o + 2];
            sumSq += (long)(dr * dr) + (dg * dg) + (db * db);
        }

        var mse = sumSq / (double)(n * 3);
        return mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
    }

    /// <summary>
    /// Mean structural similarity over the luma channel using non-overlapping 8x8
    /// windows. Returns a value in roughly [0, 1] (1 = identical).
    /// </summary>
    internal static double SsimLuma(byte[] a, byte[] b, int width, int height)
    {
        var la = Luma(a, width, height);
        var lb = Luma(b, width, height);

        const double c1 = 6.5025;    // (0.01 * 255)^2
        const double c2 = 58.5225;   // (0.03 * 255)^2
        const int win = 8;

        double total = 0;
        var count = 0;
        for (var y = 0; y + win <= height; y += win)
        {
            for (var x = 0; x + win <= width; x += win)
            {
                double meanA = 0, meanB = 0;
                for (var j = 0; j < win; j++)
                {
                    for (var i = 0; i < win; i++)
                    {
                        var idx = ((y + j) * width) + x + i;
                        meanA += la[idx];
                        meanB += lb[idx];
                    }
                }

                var wn = win * win;
                meanA /= wn;
                meanB /= wn;

                double varA = 0, varB = 0, cov = 0;
                for (var j = 0; j < win; j++)
                {
                    for (var i = 0; i < win; i++)
                    {
                        var idx = ((y + j) * width) + x + i;
                        var da = la[idx] - meanA;
                        var db = lb[idx] - meanB;
                        varA += da * da;
                        varB += db * db;
                        cov += da * db;
                    }
                }

                varA /= wn - 1;
                varB /= wn - 1;
                cov /= wn - 1;

                var ssim = (((2 * meanA * meanB) + c1) * ((2 * cov) + c2)) /
                              (((meanA * meanA) + (meanB * meanB) + c1) * (varA + varB + c2));
                total += ssim;
                count++;
            }
        }

        return count == 0 ? 1.0 : total / count;
    }

    private static double[] Luma(byte[] rgba, int width, int height)
    {
        var luma = new double[width * height];
        for (var i = 0; i < luma.Length; i++)
        {
            var o = i * 4;
            luma[i] = (0.299 * rgba[o]) + (0.587 * rgba[o + 1]) + (0.114 * rgba[o + 2]);
        }

        return luma;
    }
}