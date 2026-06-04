// SPDX-License-Identifier: MIT
// Phase 0 gate for the VP8 lossy path: prove the boolean arithmetic coder
// (RFC 6386 §7) round-trips, with heavy emphasis on the carry/flush logic that
// the design review flagged as the #1 correctness risk. Encoder is the shipped
// ImgSmush.Internal.Webp.Vp8BoolEncoder; decoder is the test-only RFC §7.2
// Vp8BoolDecoder. Their agreement is the correctness evidence.

using ImgSmush.Internal.Webp;
using ImgSmush.Webp.Tests.Webp;
using Xunit;

// The library now ships a production Vp8BoolDecoder; this round-trip gate uses the test-only
// reference decoder (with ReadBool/literal helpers tailored to these tests).
using Vp8BoolDecoder = ImgSmush.Webp.Tests.Webp.Vp8BoolDecoder;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8BoolCoderTests
{
    private static void AssertBoolRoundTrip(IReadOnlyList<int> probs, IReadOnlyList<int> bits)
    {
        Assert.Equal(probs.Count, bits.Count);

        var enc = new Vp8BoolEncoder(64);
        for (var i = 0; i < probs.Count; i++)
        {
            enc.WriteBool(probs[i], bits[i]);
        }

        enc.Finish();

        var dec = new Vp8BoolDecoder(enc.WrittenBytes);
        for (var i = 0; i < probs.Count; i++)
        {
            var got = dec.ReadBool(probs[i]);
            // Encoder treats any non-zero as 1; normalise the expectation the same way.
            var expected = bits[i] != 0 ? 1 : 0;
            Assert.Equal(expected, got);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(1234567)]
    [InlineData(0xC0FFEE)]
    public void RoundTrip_UniformRandom(int seed)
    {
        var rng = new Random(seed);
        const int n = 200_000;
        var probs = new int[n];
        var bits = new int[n];
        for (var i = 0; i < n; i++)
        {
            probs[i] = rng.Next(1, 256);   // 1..255
            bits[i] = rng.Next(0, 2);
        }

        AssertBoolRoundTrip(probs, bits);
    }

    [Theory]
    // Extreme probabilities + biased bits maximise long 0xFF byte runs and the
    // backward carry ripple in add_one_to_output.
    [InlineData(255, 0.97)]
    [InlineData(254, 0.95)]
    [InlineData(1, 0.03)]
    [InlineData(2, 0.05)]
    [InlineData(128, 0.5)]
    public void RoundTrip_ExtremeProb_ForcesCarries(int prob, double pOne)
    {
        var rng = new Random(unchecked(prob * 9176 + (int)(pOne * 1000)));
        const int n = 500_000;
        var probs = new int[n];
        var bits = new int[n];
        for (var i = 0; i < n; i++)
        {
            probs[i] = prob;
            bits[i] = rng.NextDouble() < pOne ? 1 : 0;
        }

        AssertBoolRoundTrip(probs, bits);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(99)]
    [InlineData(424242)]
    public void RoundTrip_MixedProbAndBias(int seed)
    {
        // Vary the probability each step across the whole legal range, including the
        // extremes, with a wandering bias — a broad stress of split/renorm/carry.
        var rng = new Random(seed);
        int[] probMenu = { 1, 2, 3, 8, 32, 64, 96, 128, 160, 200, 240, 252, 253, 254, 255 };
        const int n = 300_000;
        var probs = new int[n];
        var bits = new int[n];
        var bias = 0.5;
        for (var i = 0; i < n; i++)
        {
            probs[i] = probMenu[rng.Next(probMenu.Length)];
            bias += (rng.NextDouble() - 0.5) * 0.05;
            bias = Math.Clamp(bias, 0.02, 0.98);
            bits[i] = rng.NextDouble() < bias ? 1 : 0;
        }

        AssertBoolRoundTrip(probs, bits);
    }

    [Theory]
    [InlineData(255, 1)]   // all ones, near-deterministic -> tiny range, long renorms
    [InlineData(254, 1)]
    [InlineData(1, 0)]     // all zeros at low prob
    [InlineData(2, 0)]
    [InlineData(128, 1)]
    [InlineData(128, 0)]
    public void RoundTrip_DegenerateRuns(int prob, int bit)
    {
        const int n = 100_000;
        var probs = new int[n];
        var bits = new int[n];
        for (var i = 0; i < n; i++)
        {
            probs[i] = prob;
            bits[i] = bit;
        }

        AssertBoolRoundTrip(probs, bits);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(128, 0)]
    [InlineData(128, 1)]
    [InlineData(255, 0)]
    [InlineData(255, 1)]
    public void RoundTrip_SingleBool(int prob, int bit)
    {
        AssertBoolRoundTrip(new[] { prob }, new[] { bit });
    }

    [Fact]
    public void Finish_OnEmptyEncoder_ProducesFlushBytesAndDoesNotThrow()
    {
        var enc = new Vp8BoolEncoder();
        enc.Finish();
        Assert.True(enc.Length >= 1); // flush always emits the trailing interval bytes
    }

    [Fact]
    public void Finish_CalledTwice_Throws()
    {
        var enc = new Vp8BoolEncoder();
        enc.WriteBool(128, 1);
        enc.Finish();
        Assert.Throws<InvalidOperationException>(() => enc.Finish());
    }

    [Theory]
    [InlineData(11)]
    [InlineData(2024)]
    public void RoundTrip_Literals(int seed)
    {
        var rng = new Random(seed);
        var enc = new Vp8BoolEncoder();
        const int n = 5000;
        var values = new uint[n];
        var widths = new int[n];
        for (var i = 0; i < n; i++)
        {
            var bits = rng.Next(1, 25); // 1..24 bit literals
            var mask = bits == 32 ? uint.MaxValue : (1u << bits) - 1u;
            var v = (uint)rng.NextInt64() & mask;
            values[i] = v;
            widths[i] = bits;
            enc.WriteLiteral(v, bits);
        }

        enc.Finish();

        var dec = new Vp8BoolDecoder(enc.WrittenBytes);
        for (var i = 0; i < n; i++)
        {
            Assert.Equal(values[i], dec.ReadLiteral(widths[i]));
        }
    }

    [Theory]
    [InlineData(33)]
    [InlineData(777)]
    public void RoundTrip_SignedLiterals(int seed)
    {
        var rng = new Random(seed);
        var enc = new Vp8BoolEncoder();
        const int n = 5000;
        var values = new int[n];
        var widths = new int[n];
        for (var i = 0; i < n; i++)
        {
            var bits = rng.Next(1, 16);
            var magnitude = rng.Next(0, 1 << bits);
            var v = rng.Next(0, 2) == 0 ? magnitude : -magnitude;
            values[i] = v;
            widths[i] = bits;
            enc.WriteSignedLiteral(v, bits);
        }

        enc.Finish();

        var dec = new Vp8BoolDecoder(enc.WrittenBytes);
        for (var i = 0; i < n; i++)
        {
            var got = dec.ReadSignedLiteral(widths[i]);
            // -0 and +0 both encode to magnitude 0 + a sign bit; decode yields 0 either way.
            Assert.Equal(values[i] == 0 ? 0 : values[i], got == 0 ? 0 : got);
            Assert.Equal(Math.Abs(values[i]), Math.Abs(got));
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(56789)]
    public void RoundTrip_MixedBoolsLiteralsAndFlags(int seed)
    {
        var rng = new Random(seed);
        var enc = new Vp8BoolEncoder();

        // Record a script of operations so the decoder can replay them identically.
        var ops = new List<(int kind, int a, uint b)>();
        const int n = 50_000;
        for (var i = 0; i < n; i++)
        {
            var kind = rng.Next(0, 3);
            switch (kind)
            {
                case 0:
                    var prob = rng.Next(1, 256);
                    var bit = rng.Next(0, 2);
                    enc.WriteBool(prob, bit);
                    ops.Add((0, prob, (uint)bit));
                    break;
                case 1:
                    var width = rng.Next(1, 17);
                    var mask = (1u << width) - 1u;
                    var val = (uint)rng.Next() & mask;
                    enc.WriteLiteral(val, width);
                    ops.Add((1, width, val));
                    break;
                default:
                    var flag = rng.Next(0, 2) == 1;
                    enc.WriteFlag(flag);
                    ops.Add((2, 0, flag ? 1u : 0u));
                    break;
            }
        }

        enc.Finish();

        var dec = new Vp8BoolDecoder(enc.WrittenBytes);
        foreach (var (kind, a, b) in ops)
        {
            switch (kind)
            {
                case 0:
                    Assert.Equal(b != 0 ? 1 : 0, dec.ReadBool(a));
                    break;
                case 1:
                    Assert.Equal(b, dec.ReadLiteral(a));
                    break;
                default:
                    Assert.Equal(b != 0, dec.ReadFlag());
                    break;
            }
        }
    }
}