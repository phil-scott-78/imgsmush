// SPDX-License-Identifier: MIT
// Differential gate for Smush.DecodeWebp: decode real-world VP8L files with both our
// reader and ImageSharp v2 (the independent Apache-2.0 oracle) and require pixel-exact
// agreement. These files exercise the full VP8L feature set the encoder never emits —
// the predictor / cross-color / subtract-green transforms, the color cache, and
// meta-Huffman group images — so they are the primary correctness signal for the decoder.

using ImgSmush.Internal.Webp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class WebpDecoderOracleTests
{
    private static string AssetDir => Path.Combine(AppContext.BaseDirectory, "Assets", "webp");

    private static byte[] LoadAsset(string name)
    {
        var path = Path.Combine(AssetDir, name);
        Assert.True(File.Exists(path), $"Missing test asset: {path}");
        return File.ReadAllBytes(path);
    }

    /// <summary>Decodes the same bytes with ImgSmush and ImageSharp and asserts pixel-exact agreement.</summary>
    private static void AssertMatchesOracle(string name)
    {
        var bytes = LoadAsset(name);

        var ours = Smush.DecodeWebp(bytes, out var w, out var h);

        using var image = Image.Load<Rgba32>(bytes);
        Assert.Equal(image.Width, w);
        Assert.Equal(image.Height, h);

        var oracle = new Rgba32[w * h];
        image.CopyPixelDataTo(oracle);

        for (var i = 0; i < w * h; i++)
        {
            var o = i * 4;
            if (ours[o] != oracle[i].R || ours[o + 1] != oracle[i].G ||
                ours[o + 2] != oracle[i].B || ours[o + 3] != oracle[i].A)
            {
                var x = i % w;
                var y = i / w;
                Assert.Fail(
                    $"{name}: pixel mismatch at ({x},{y}) [index {i}/{w * h}]. " +
                    $"ours=({ours[o]},{ours[o + 1]},{ours[o + 2]},{ours[o + 3]}) " +
                    $"oracle=({oracle[i].R},{oracle[i].G},{oracle[i].B},{oracle[i].A}).");
            }
        }
    }

    [Theory]
    [InlineData("lossless1.webp")]                  // literal + LZ77 baseline
    [InlineData("lossless3.webp")]                  // subtract-green
    [InlineData("lossless_color_transform.webp")]   // cross-color + predictor + meta-Huffman (1000x307)
    [InlineData("color_cache_bits_11.webp")]        // color cache + meta-Huffman
    [InlineData("dual_transform.webp")]             // chained transforms
    [InlineData("near_lossless_75.webp")]           // near-lossless + predictor + meta-Huffman
    [InlineData("bad_palette_index.webp")]          // out-of-range palette indices -> transparent black
    public void Vp8lFile_MatchesImageSharpExactly(string name) => AssertMatchesOracle(name);

    [Theory]
    [InlineData(2)]   // 8 indices per sample (1 bit each)
    [InlineData(4)]   // 4 per sample (2 bits)
    [InlineData(16)]  // 2 per sample (4 bits)
    [InlineData(64)]  // 1 per sample (8 bits)
    [InlineData(256)]
    public void ColorIndexedRoundTrip_AllBundleSizes_DecodeExactly(int colorCount)
    {
        const int width = 37;
        const int height = 19;
        var rng = new Random(colorCount * 7);

        var palette = new byte[colorCount * 4];
        rng.NextBytes(palette);

        var indices = new byte[width * height];
        for (var i = 0; i < indices.Length; i++)
        {
            indices[i] = (byte)rng.Next(colorCount);
        }

        var vp8l = Vp8lEncoder.EncodeColorIndexed(palette, indices, width, height);
        var webp = WebpContainerWriter.EncodeLossless(vp8l, width, height);

        var decoded = Smush.DecodeWebp(webp, out var dw, out var dh);
        Assert.Equal(width, dw);
        Assert.Equal(height, dh);

        for (var p = 0; p < width * height; p++)
        {
            var c = indices[p];
            Assert.Equal(palette[c * 4], decoded[p * 4]);
            Assert.Equal(palette[c * 4 + 1], decoded[p * 4 + 1]);
            Assert.Equal(palette[c * 4 + 2], decoded[p * 4 + 2]);
            Assert.Equal(palette[c * 4 + 3], decoded[p * 4 + 3]);
        }
    }

    [Theory]
    [InlineData("test.webp")]                       // lossy VP8, opaque photo
    [InlineData("small_1x1.webp")]                  // 1x1 edge case
    [InlineData("small_13x1.webp")]                 // 13x1 (internal vertical edges)
    [InlineData("small_1x13.webp")]                 // 1x13 (internal horizontal edges)
    [InlineData("small_31x13.webp")]                // 31x13, multiple DCT partitions
    [InlineData("lossy_q0_f100.webp")]              // max quantizer + segmentation + max loop filter
    [InlineData("lossy_extreme_probabilities.webp")] // VP8 version 2, token-decoder stress, 800x534
    public void LossyFile_MatchesImageSharpExactly(string name) => AssertMatchesOracle(name);

    [Theory]
    [InlineData("lossy_alpha1.webp")]               // lossy + lossless alpha (ALPH compression 1)
    [InlineData("lossy_alpha2.webp")]
    [InlineData("lossy_alpha3.webp")]
    [InlineData("lossy_alpha4.webp")]               // 100x100 (chroma upsample at the visible edge)
    [InlineData("alpha_no_compression.webp")]       // ALPH compression 0 (raw alpha)
    [InlineData("alpha_filter_1.webp")]             // ALPH horizontal filter
    [InlineData("alpha_filter_2.webp")]             // ALPH vertical filter
    [InlineData("alpha_filter_3.webp")]             // ALPH gradient filter
    public void LossyWithAlpha_MatchesImageSharpExactly(string name) => AssertMatchesOracle(name);

    [Fact]
    public void SourcedAnimatedFile_Throws_NotSupported()
    {
        var bytes = LoadAsset("webp-animated.webp");
        Assert.Throws<NotSupportedException>(() => Smush.DecodeWebp(bytes, out _, out _));
    }
}
