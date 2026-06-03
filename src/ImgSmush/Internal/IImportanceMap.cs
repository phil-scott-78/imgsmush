// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush.Internal;

/// <summary>
/// Supplies a per-pixel importance weight in <c>[0, +inf)</c>. A value of
/// <c>1.0</c> is neutral (equivalent to not using the map). Phase 1 always
/// passes <see langword="null"/> (uniform weights).
/// </summary>
internal interface IImportanceMap
{
    /// <summary>
    /// Returns the importance weight for the pixel at the given coordinates.
    /// </summary>
    /// <param name="row">Zero-based pixel row.</param>
    /// <param name="col">Zero-based pixel column.</param>
    /// <returns>A non-negative weight; <c>1.0</c> is neutral.</returns>
    float GetWeight(int row, int col);
}
