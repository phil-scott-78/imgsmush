// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush.Internal;

/// <summary>
/// One entry in the finalized histogram: a gamma-corrected color (straight RGB by
/// default; premultiplied when <see cref="EngineTuning.PremultiplyAlpha"/> is set)
/// plus a weight. See Spec 02 §5.2.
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
