// SPDX-License-Identifier: MIT

namespace ImgSmush;

/// <summary>
/// Resampling filter used when downscaling images (<see cref="Smush.Resize"/> and
/// <see cref="ResponsiveOptions.Filter"/>). All filters are applied in linear
/// light with downscale-aware support widening, so larger reductions automatically
/// low-pass more to avoid aliasing.
/// </summary>
public enum ResampleFilter
{
    /// <summary>Box (nearest-area) average. Fast, soft, no ringing.</summary>
    Box,

    /// <summary>Triangle (bilinear). Soft, no ringing.</summary>
    Triangle,

    /// <summary>Catmull-Rom cubic (B=0, C=0.5). Sharp, mild ringing.</summary>
    CatmullRom,

    /// <summary>
    /// Mitchell-Netravali cubic (B=C=1/3). The default: a good sharpness/ringing
    /// balance that minimizes the haloing that would otherwise become visible
    /// palette entries after quantization.
    /// </summary>
    Mitchell,

    /// <summary>Lanczos windowed sinc, radius 2. Sharper, some ringing.</summary>
    Lanczos2,

    /// <summary>Lanczos windowed sinc, radius 3. Sharpest, most ringing.</summary>
    Lanczos3,
}