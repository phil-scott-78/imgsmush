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
        int n = width * height;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            int dr = a[o] - b[o];
            int dg = a[o + 1] - b[o + 1];
            int db = a[o + 2] - b[o + 2];
            sumSq += (long)(dr * dr) + (dg * dg) + (db * db);
        }

        double mse = sumSq / (double)(n * 3);
        return mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
    }

    /// <summary>
    /// Mean structural similarity over the luma channel using non-overlapping 8x8
    /// windows. Returns a value in roughly [0, 1] (1 = identical).
    /// </summary>
    internal static double SsimLuma(byte[] a, byte[] b, int width, int height)
    {
        double[] la = Luma(a, width, height);
        double[] lb = Luma(b, width, height);

        const double c1 = 6.5025;    // (0.01 * 255)^2
        const double c2 = 58.5225;   // (0.03 * 255)^2
        const int win = 8;

        double total = 0;
        int count = 0;
        for (int y = 0; y + win <= height; y += win)
        {
            for (int x = 0; x + win <= width; x += win)
            {
                double meanA = 0, meanB = 0;
                for (int j = 0; j < win; j++)
                {
                    for (int i = 0; i < win; i++)
                    {
                        int idx = ((y + j) * width) + x + i;
                        meanA += la[idx];
                        meanB += lb[idx];
                    }
                }

                int wn = win * win;
                meanA /= wn;
                meanB /= wn;

                double varA = 0, varB = 0, cov = 0;
                for (int j = 0; j < win; j++)
                {
                    for (int i = 0; i < win; i++)
                    {
                        int idx = ((y + j) * width) + x + i;
                        double da = la[idx] - meanA;
                        double db = lb[idx] - meanB;
                        varA += da * da;
                        varB += db * db;
                        cov += da * db;
                    }
                }

                varA /= wn - 1;
                varB /= wn - 1;
                cov /= wn - 1;

                double ssim = (((2 * meanA * meanB) + c1) * ((2 * cov) + c2)) /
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
        for (int i = 0; i < luma.Length; i++)
        {
            int o = i * 4;
            luma[i] = (0.299 * rgba[o]) + (0.587 * rgba[o + 1]) + (0.114 * rgba[o + 2]);
        }

        return luma;
    }
}
