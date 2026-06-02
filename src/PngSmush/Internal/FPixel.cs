// SPDX-License-Identifier: MIT
// Part of PngSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using System.Numerics;

namespace PngSmush.Internal;

/// <summary>
/// Internal pixel representation: four single-precision floats
/// <c>(R, G, B, A)</c> stored in a <see cref="Vector4"/> where
/// <c>(X, Y, Z, W) = (R, G, B, A)</c>. RGB are gamma-corrected; A is linear
/// opacity in <c>[0, 1]</c>. By default RGB are kept STRAIGHT (not premultiplied)
/// because straight-RGB palette selection preserves colour resolution in low-alpha
/// regions and matches the oracle on heavy-alpha images; the legacy premultiplied
/// behaviour is still available via <see cref="EngineTuning.PremultiplyAlpha"/>.
/// See Spec 01.
/// </summary>
internal readonly struct FPixel
{
    /// <summary>Creates an <see cref="FPixel"/> from a raw vector.</summary>
    /// <param name="value">XYZW = RGBA (premultiplied, gamma-corrected RGB).</param>
    public FPixel(Vector4 value) => Value = value;

    /// <summary>Creates an <see cref="FPixel"/> from individual channels.</summary>
    /// <param name="r">Red, premultiplied, gamma-corrected.</param>
    /// <param name="g">Green, premultiplied, gamma-corrected.</param>
    /// <param name="b">Blue, premultiplied, gamma-corrected.</param>
    /// <param name="a">Alpha, linear.</param>
    public FPixel(float r, float g, float b, float a) => Value = new Vector4(r, g, b, a);

    /// <summary>
    /// The underlying vector. <c>XYZW = RGBA</c>: gamma-corrected RGB (straight by
    /// default; premultiplied only when <see cref="EngineTuning.PremultiplyAlpha"/>
    /// is set), linear A.
    /// </summary>
    public Vector4 Value { get; }

    /// <summary>Red channel (gamma-corrected; straight by default).</summary>
    public float R => Value.X;

    /// <summary>Green channel (gamma-corrected; straight by default).</summary>
    public float G => Value.Y;

    /// <summary>Blue channel (gamma-corrected; straight by default).</summary>
    public float B => Value.Z;

    /// <summary>Alpha channel (linear opacity).</summary>
    public float A => Value.W;

    /// <summary>
    /// Builds an <see cref="FPixel"/> from an 8-bit RGBA input pixel, applying
    /// gamma expansion (via <paramref name="lut"/>). RGB is kept straight by
    /// default; it is premultiplied by linear alpha only when
    /// <see cref="EngineTuning.PremultiplyAlpha"/> is set.
    /// </summary>
    /// <param name="r">Red byte, 0..255.</param>
    /// <param name="g">Green byte, 0..255.</param>
    /// <param name="b">Blue byte, 0..255.</param>
    /// <param name="a">Alpha byte, 0..255.</param>
    /// <param name="lut">Gamma look-up tables for the active gamma.</param>
    /// <returns>The premultiplied, gamma-corrected internal pixel.</returns>
    public static FPixel FromRgba8(byte r, byte g, byte b, byte a, in GammaLut lut)
    {
        ReadOnlySpan<float> forward = lut.Forward;
        float aLinear = a / 255f;

        // Gamma-expand RGB. By default premultiply by linear alpha (Phase-1
        // behaviour); under the experimental straight-alpha calibration mode keep
        // the gamma-corrected RGB straight so low-alpha pixels retain full RGB
        // resolution. Alpha stays linear either way.
        float scale = EngineTuning.PremultiplyAlpha ? aLinear : 1f;
        float rPm = forward[r] * scale;
        float gPm = forward[g] * scale;
        float bPm = forward[b] * scale;

        return new FPixel(rPm, gPm, bPm, aLinear);
    }

    /// <summary>
    /// Converts this premultiplied internal pixel back to an 8-bit RGBA value
    /// (un-premultiply, inverse gamma, round/clamp). See Spec 01 §1.4.
    /// </summary>
    /// <param name="lut">Gamma look-up tables for the active gamma.</param>
    /// <returns>The 8-bit RGBA palette color.</returns>
    public Rgba8 ToRgba8(in GammaLut lut)
    {
        float a = Value.W;

        // Fully (or near-fully) transparent -> canonical transparent black.
        if (a < 1e-6f)
        {
            return new Rgba8(0, 0, 0, 0);
        }

        // Recover straight-alpha gamma-corrected channels, then convert each
        // through the inverse gamma path. Under premultiplied mode divide out
        // alpha; under straight mode the stored channels are already straight.
        // Alpha is linear.
        float inv = EngineTuning.PremultiplyAlpha ? 1f / a : 1f;
        byte r = lut.InverseChannel(Value.X * inv);
        byte g = lut.InverseChannel(Value.Y * inv);
        byte b = lut.InverseChannel(Value.Z * inv);

        float aScaled = MathF.Round(Math.Clamp(a, 0f, 1f) * 255f, MidpointRounding.AwayFromZero);
        byte aByte = (byte)aScaled;

        return new Rgba8(r, g, b, aByte);
    }

    /// <summary>
    /// Color difference to <paramref name="other"/> under the engine's active
    /// metric (<see cref="EngineTuning.KMeansMetric"/>): either the perceptual
    /// over-black/over-white worst-case difference
    /// (<see cref="ColorDifferencePerceptual(FPixel)"/>) or plain squared
    /// Euclidean distance (<see cref="ColorDifferenceEuclidean(FPixel)"/>).
    /// </summary>
    /// <remarks>
    /// Routing every distance evaluation through this single method is what keeps
    /// the metric CONSISTENT across the nearest-color search, the k-means
    /// assignment + error, the feedback error, and the final remap: all of them
    /// call <see cref="Diff"/> / <see cref="ColorDifference"/>, so flipping the
    /// switch flips all four together. See Spec 01 §3.
    /// </remarks>
    /// <param name="other">The pixel to compare against.</param>
    /// <returns>A non-negative squared-difference scalar.</returns>
    public float ColorDifference(FPixel other)
    {
        return EngineTuning.KMeansMetric == KMeansMetric.Euclidean
            ? ColorDifferenceEuclidean(other)
            : ColorDifferencePerceptual(other);
    }

    /// <summary>
    /// Perceptual color difference to <paramref name="other"/>: the worst-case
    /// (over-black vs. over-white) squared per-channel difference summed over R,
    /// G, B. The Phase-1 default metric. See Spec 01 §3.
    /// </summary>
    /// <param name="other">The pixel to compare against.</param>
    /// <returns>A non-negative squared-difference scalar.</returns>
    public float ColorDifferencePerceptual(FPixel other)
    {
        Vector4 p = Value;
        Vector4 q = other.Value;

        // alphaDiff is added to every RGB channel of the over-black difference to
        // form the over-white difference; alpha's own slot stays zero so it is
        // not double-counted (see Spec 01 §3.4).
        float alphaDiff = q.W - p.W;
        Vector4 alphaDiffVec = new(alphaDiff, alphaDiff, alphaDiff, 0f);

        Vector4 blackDiff = p - q;                    // composited over black
        Vector4 whiteDiff = blackDiff + alphaDiffVec; // composited over white

        Vector4 sqBlack = blackDiff * blackDiff;
        Vector4 sqWhite = whiteDiff * whiteDiff;
        Vector4 worst = Vector4.Max(sqBlack, sqWhite);

        // Sum only R, G, B; the alpha penalty is embedded in the white term.
        return worst.X + worst.Y + worst.Z;
    }

    /// <summary>
    /// Plain squared Euclidean distance over all four (premultiplied,
    /// gamma-corrected RGB + linear A) channels. This is exactly the objective
    /// that the weighted centroid mean minimises, so when this metric is active
    /// the k-means assignment and update are consistent by construction.
    /// </summary>
    /// <param name="other">The pixel to compare against.</param>
    /// <returns>A non-negative squared-distance scalar.</returns>
    public float ColorDifferenceEuclidean(FPixel other) =>
        Vector4.DistanceSquared(Value, other.Value);

    /// <summary>
    /// Alias of <see cref="ColorDifference(FPixel)"/> matching the task's
    /// <c>float Diff(in FPixel)</c> contract.
    /// </summary>
    /// <param name="other">The pixel to compare against.</param>
    /// <returns>A non-negative squared-difference scalar.</returns>
    public float Diff(in FPixel other) => ColorDifference(other);
}
