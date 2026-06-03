// SPDX-License-Identifier: MIT
// Guards VP8 segmentation. A grayscale image with a smooth half and a busy half drives the
// activity-based segment assignment to use several segments, so the per-segment quantizers,
// the segment-map tree, and the per-MB segment_id are all exercised. The key regression this
// catches: segmentation must use ABSOLUTE feature mode (segment_feature_mode = 1) — the mode
// libwebp emits and ImageSharp 2.1.x decodes. Delta mode is equally RFC-valid and dwebp
// accepts it, but ImageSharp mis-decodes it into garbage (~8 dB), which this floor would trip.

using ImgSmush.Internal.Webp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8SegmentationTests
{
    private static byte[] MixedActivity(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                int v = x < w / 2
                    ? 60 + (x * 120 / Math.Max(1, w / 2))                 // smooth gradient (low activity)
                    : ((x / 2) + (y / 2)) % 2 == 0 ? 210 : 40;            // busy checker (high activity)
                rgba[o] = (byte)v;
                rgba[o + 1] = (byte)v;
                rgba[o + 2] = (byte)v;
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    [Theory]
    [InlineData(96, 64, 50)]
    [InlineData(128, 96, 75)]
    [InlineData(192, 128, 90)]
    public void Segmented_RoundTripsThroughImageSharp(int w, int h, int quality)
    {
        byte[] rgba = MixedActivity(w, h);
        byte[] vp8 = Vp8Encoder.Encode(rgba, w, h, quality);
        byte[] webp = WebpContainerWriter.EncodeLossy(vp8, ReadOnlySpan<byte>.Empty, w, h);

        using Image<Rgba32> image = Image.Load<Rgba32>(webp); // mis-decodes to ~8 dB if delta mode is used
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
        // A segmentation desync (e.g. reverting to delta mode) collapses this far below the floor.
        Assert.True(psnr > 22.0, $"{w}x{h} q{quality}: segmented round-trip psnr {psnr:0.0}");
    }
}
