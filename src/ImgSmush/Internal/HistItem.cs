// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal;

/// <summary>
/// One entry in the finalized histogram: a gamma-corrected color (straight RGB by
/// default; premultiplied when <see cref="EngineTuning.PremultiplyAlpha"/> is set)
/// plus a weight.
/// </summary>
internal struct HistItem
{
    /// <summary>Gamma-corrected linear-light color (see <see cref="FPixel"/>).</summary>
    public FPixel Color;

    /// <summary>
    /// Total pixel weight for this entry (sum of importance weights). Used by the
    /// palette-finding algorithms and for quality scoring.
    /// </summary>
    public float Weight;
}