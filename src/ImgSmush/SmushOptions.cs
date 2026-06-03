// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush;

/// <summary>
/// Options that control quantization. All ranges are validated/clamped by the
/// quantizer via <see cref="Validated"/>.
/// </summary>
public sealed class SmushOptions
{
    /// <summary>Maximum palette size, 2..256. Default 256.</summary>
    public int MaxColors { get; set; } = 256;

    /// <summary>Minimum acceptable quality, 0..100. Default 0.</summary>
    public int MinQuality { get; set; } = 0;

    /// <summary>Maximum target quality, 0..100. Default 100.</summary>
    public int MaxQuality { get; set; } = 100;

    /// <summary>
    /// Speed/quality trade-off, 1 (best quality, slowest) .. 10 (fastest).
    /// Default 4.
    /// </summary>
    public int Speed { get; set; } = 4;

    /// <summary>
    /// Dithering level, 0..1. Default 1. At <c>0</c> the remap is a plain
    /// per-pixel nearest-color assignment. Above <c>0</c> the remap applies
    /// serpentine (boustrophedon) Floyd-Steinberg error diffusion: the value
    /// scales how much quantization error is diffused to neighbouring pixels,
    /// further modulated per-pixel by an edge/contrast map so flat regions are
    /// not dithered into noise while edges keep the full benefit. <c>1</c> is the
    /// strongest dithering.
    /// </summary>
    public float DitheringLevel { get; set; } = 1f;

    /// <summary>
    /// Gamma. <c>0</c> (the default) selects the engine's sRGB / 2.2 default.
    /// </summary>
    public double Gamma { get; set; } = 0;

    /// <summary>
    /// Returns a copy of these options with every value clamped to its valid
    /// range.
    /// </summary>
    /// <returns>A new, range-validated <see cref="SmushOptions"/>.</returns>
    public SmushOptions Validated()
    {
        int maxColors = Math.Clamp(MaxColors, 2, 256);
        int minQuality = Math.Clamp(MinQuality, 0, 100);
        int maxQuality = Math.Clamp(MaxQuality, 0, 100);

        // Keep the quality window coherent: MinQuality must not exceed MaxQuality.
        if (minQuality > maxQuality)
        {
            minQuality = maxQuality;
        }

        return new SmushOptions
        {
            MaxColors = maxColors,
            MinQuality = minQuality,
            MaxQuality = maxQuality,
            Speed = Math.Clamp(Speed, 1, 10),
            DitheringLevel = Math.Clamp(DitheringLevel, 0f, 1f),
            // Gamma == 0 is the sentinel for "engine default"; negatives are
            // meaningless, so clamp them up to the sentinel.
            Gamma = Gamma < 0 ? 0 : Gamma,
        };
    }
}
