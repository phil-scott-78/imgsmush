// SPDX-License-Identifier: MIT

using Xunit;

namespace ImgSmush.Tests;

/// <summary>
/// Oracle-free tests for <see cref="Smush.DecodeWebp"/>: lossless round-trips through the
/// ImgSmush encoder (VP8L is exact, so decoded pixels must match the originals byte for
/// byte) plus the documented rejection contract. Pure-managed; runs on every OS. The
/// ImageSharp differential over real-world files lives in the WebP oracle suite.
/// </summary>
public class WebpDecoderTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 13)]
    [InlineData(13, 1)]
    [InlineData(16, 16)]
    [InlineData(17, 13)]
    [InlineData(64, 48)]
    public void RoundTrip_OpaqueGradient_DecodesExactly(int width, int height)
    {
        var original = TestImages.Gradient(width, height);

        var webp = Smush.ToWebp(original, width, height, new WebpOptions { Lossless = true });
        var decoded = Smush.DecodeWebp(webp, out var dw, out var dh);

        Assert.Equal(width, dw);
        Assert.Equal(height, dh);
        Assert.Equal(original, decoded);
    }

    [Theory]
    [InlineData(20, 20)]
    [InlineData(50, 40)]
    public void RoundTrip_GradientWithAlpha_DecodesExactly(int width, int height)
    {
        var original = TestImages.GradientWithAlpha(width, height);

        var webp = Smush.ToWebp(original, width, height, new WebpOptions { Lossless = true });
        var decoded = Smush.DecodeWebp(webp, out var dw, out var dh);

        Assert.Equal(width, dw);
        Assert.Equal(height, dh);
        Assert.Equal(original, decoded);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(2024)]
    [InlineData(0xBEEF)]
    public void RoundTrip_RandomNoise_DecodesExactly(int seed)
    {
        var rng = new Random(seed);
        var width = rng.Next(1, 60);
        var height = rng.Next(1, 60);
        var original = new byte[width * height * 4];
        rng.NextBytes(original);

        var webp = Smush.ToWebp(original, width, height, new WebpOptions { Lossless = true });
        var decoded = Smush.DecodeWebp(webp, out var dw, out var dh);

        Assert.Equal(width, dw);
        Assert.Equal(height, dh);
        Assert.Equal(original, decoded);
    }

    [Fact]
    public void RoundTrip_FullyTransparent_PreservesHiddenColor()
    {
        const int width = 24;
        const int height = 18;
        var rng = new Random(99);
        var original = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            original[i * 4] = (byte)rng.Next(256);
            original[i * 4 + 1] = (byte)rng.Next(256);
            original[i * 4 + 2] = (byte)rng.Next(256);
            original[i * 4 + 3] = 0;
        }

        var webp = Smush.ToWebp(original, width, height, new WebpOptions { Lossless = true });
        var decoded = Smush.DecodeWebp(webp, out _, out _);

        Assert.Equal(original, decoded);
    }

    [Fact]
    public void RoundTrip_DecodedImage_FeedsBackIntoQuantize()
    {
        const int width = 80;
        const int height = 60;
        var original = TestImages.Gradient(width, height);

        var webp = Smush.ToWebp(original, width, height, new WebpOptions { Lossless = true });
        var decoded = Smush.DecodeWebp(webp, out var dw, out var dh);

        var result = Smush.Quantize(decoded, dw, dh, new SmushOptions { MaxColors = 64 });
        Assert.Equal(width, result.Width);
        Assert.Equal(height, result.Height);
    }

    [Fact]
    public void NotAWebp_Throws_ArgumentException()
    {
        byte[] notWebp = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
        Assert.Throws<ArgumentException>(() => Smush.DecodeWebp(notWebp, out _, out _));
    }

    [Fact]
    public void RiffButNotWebp_Throws_ArgumentException()
    {
        // "RIFF" + size + "WAVE" (a different RIFF form) must be rejected as not-a-WebP.
        byte[] wav = [0x52, 0x49, 0x46, 0x46, 0x10, 0, 0, 0, 0x57, 0x41, 0x56, 0x45, 0, 0, 0, 0];
        Assert.Throws<ArgumentException>(() => Smush.DecodeWebp(wav, out _, out _));
    }

    [Fact]
    public void Truncated_Throws_InvalidData()
    {
        var original = TestImages.Gradient(40, 40);
        var webp = Smush.ToWebp(original, 40, 40, new WebpOptions { Lossless = true });

        var cut = webp.AsSpan(0, webp.Length - 20).ToArray();

        Assert.Throws<InvalidDataException>(() => Smush.DecodeWebp(cut, out _, out _));
    }

    [Fact]
    public void Lossy_RoundTrips_WithHighPsnr()
    {
        const int w = 48;
        const int h = 32;
        var original = TestImages.Gradient(w, h);

        var lossyWebp = Smush.ToWebp(original, w, h, new WebpOptions { Lossless = false, Quality = 90 });
        var decoded = Smush.DecodeWebp(lossyWebp, out var dw, out var dh);

        Assert.Equal(w, dw);
        Assert.Equal(h, dh);

        // Lossy: compare by PSNR rather than exact bytes. A smooth gradient at Q90 is easy.
        double mse = 0;
        for (var i = 0; i < w * h * 4; i++)
        {
            double d = original[i] - decoded[i];
            mse += d * d;
        }

        mse /= w * h * 4;
        var psnr = 10 * Math.Log10(255.0 * 255.0 / mse);
        Assert.True(psnr > 30, $"Lossy round-trip PSNR {psnr:F1} dB is too low.");
    }

    [Fact]
    public void Vp8xWrappedLossless_DecodesExactly()
    {
        // Some muxers wrap a VP8L bitstream in an extended (VP8X) container. Build one by
        // hand from our own lossless bitstream and confirm the decoder finds the inner VP8L.
        const int width = 24;
        const int height = 16;
        var original = TestImages.GradientWithAlpha(width, height);

        var simple = Smush.ToWebp(original, width, height, new WebpOptions { Lossless = true });
        var vp8l = ExtractChunk(simple, "VP8L"u8);

        var vp8xPayload = new byte[10];
        vp8xPayload[0] = 0x10; // alpha flag (no animation)
        WriteUInt24Le(vp8xPayload, 4, (uint)(width - 1));
        WriteUInt24Le(vp8xPayload, 7, (uint)(height - 1));

        using var ms = new MemoryStream();
        Span<byte> u32 = stackalloc byte[4];
        var body = new MemoryStream();
        WriteChunk(body, "VP8X"u8, vp8xPayload);
        WriteChunk(body, "VP8L"u8, vp8l);
        var bodyBytes = body.ToArray();

        ms.Write("RIFF"u8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)(4 + bodyBytes.Length));
        ms.Write(u32);
        ms.Write("WEBP"u8);
        ms.Write(bodyBytes);

        var decoded = Smush.DecodeWebp(ms.ToArray(), out var dw, out var dh);
        Assert.Equal(width, dw);
        Assert.Equal(height, dh);
        Assert.Equal(original, decoded);
    }

    [Fact]
    public void Animated_Throws_NotSupported()
    {
        // Minimal RIFF/WEBP with a VP8X chunk whose animation flag (0x02) is set.
        var vp8xPayload = new byte[10];
        vp8xPayload[0] = 0x02; // animation flag
        var animated = BuildContainer("VP8X"u8, vp8xPayload);

        Assert.Throws<NotSupportedException>(() => Smush.DecodeWebp(animated, out _, out _));
    }

    private static byte[] ExtractChunk(byte[] webp, ReadOnlySpan<byte> fourCc)
    {
        var pos = 12;
        while (pos + 8 <= webp.Length)
        {
            var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(webp.AsSpan(pos + 4, 4));
            if (webp.AsSpan(pos, 4).SequenceEqual(fourCc))
            {
                return webp.AsSpan(pos + 8, size).ToArray();
            }

            pos += 8 + size + (size & 1);
        }

        throw new InvalidOperationException("Chunk not found.");
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> fourCc, ReadOnlySpan<byte> payload)
    {
        Span<byte> u32 = stackalloc byte[4];
        output.Write(fourCc);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)payload.Length);
        output.Write(u32);
        output.Write(payload);
        if ((payload.Length & 1) == 1)
        {
            output.WriteByte(0);
        }
    }

    private static void WriteUInt24Le(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
    }

    private static byte[] BuildContainer(ReadOnlySpan<byte> fourCc, ReadOnlySpan<byte> payload)
    {
        using var ms = new MemoryStream();
        Span<byte> u32 = stackalloc byte[4];

        var bodyLength = 4 + 8 + payload.Length + (payload.Length & 1); // "WEBP" + chunk header + payload + pad
        ms.Write("RIFF"u8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)bodyLength);
        ms.Write(u32);
        ms.Write("WEBP"u8);

        ms.Write(fourCc);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)payload.Length);
        ms.Write(u32);
        ms.Write(payload);
        if ((payload.Length & 1) == 1)
        {
            ms.WriteByte(0);
        }

        return ms.ToArray();
    }
}
