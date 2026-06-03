// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Resize;

/// <summary>
/// 1-D reconstruction-filter kernels and their native radii for the
/// <see cref="Resampler"/>. The kernel argument <c>t</c> is in native radius units
/// (the caller maps source-pixel offsets into this domain, accounting for any
/// downscale support widening). All formulas are standard public descriptions of
/// the named filters.
/// </summary>
internal static class ResampleKernels
{
    /// <summary>The native (non-widened) half-support of a filter, in source pixels.</summary>
    public static float Radius(ResampleFilter filter) => filter switch
    {
        ResampleFilter.Box => 0.5f,
        ResampleFilter.Triangle => 1f,
        ResampleFilter.CatmullRom => 2f,
        ResampleFilter.Mitchell => 2f,
        ResampleFilter.Lanczos2 => 2f,
        ResampleFilter.Lanczos3 => 3f,
        _ => 2f,
    };

    /// <summary>Evaluates the filter weight at kernel argument <paramref name="t"/>.</summary>
    public static float Kernel(ResampleFilter filter, float t)
    {
        var x = MathF.Abs(t);
        return filter switch
        {
            ResampleFilter.Box => x < 0.5f ? 1f : 0f,
            ResampleFilter.Triangle => x < 1f ? 1f - x : 0f,
            ResampleFilter.CatmullRom => Cubic(x, 0f, 0.5f),
            ResampleFilter.Mitchell => Cubic(x, 1f / 3f, 1f / 3f),
            ResampleFilter.Lanczos2 => Lanczos(x, 2f),
            ResampleFilter.Lanczos3 => Lanczos(x, 3f),
            _ => Cubic(x, 1f / 3f, 1f / 3f),
        };
    }

    /// <summary>
    /// The Mitchell-Netravali cubic family, parameterized by (B, C). Catmull-Rom is
    /// (0, 0.5); Mitchell is (1/3, 1/3). <paramref name="x"/> is non-negative.
    /// </summary>
    private static float Cubic(float x, float b, float c)
    {
        if (x < 1f)
        {
            return (((12f - (9f * b) - (6f * c)) * x * x * x)
                    + ((-18f + (12f * b) + (6f * c)) * x * x)
                    + (6f - (2f * b))) * (1f / 6f);
        }

        if (x < 2f)
        {
            return ((((-b - (6f * c)) * x * x * x)
                     + (((6f * b) + (30f * c)) * x * x)
                     + (((-12f * b) - (48f * c)) * x))
                    + ((8f * b) + (24f * c))) * (1f / 6f);
        }

        return 0f;
    }

    /// <summary>Lanczos windowed sinc of radius <paramref name="a"/>. <paramref name="x"/> is non-negative.</summary>
    private static float Lanczos(float x, float a)
    {
        if (x >= a)
        {
            return 0f;
        }

        if (x < 1e-6f)
        {
            return 1f;
        }

        var piX = MathF.PI * x;
        return (a * MathF.Sin(piX) * MathF.Sin(piX / a)) / (piX * piX);
    }
}