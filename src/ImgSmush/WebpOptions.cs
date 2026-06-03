// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image codec. See LICENSE.

namespace ImgSmush;

/// <summary>
/// Options for WebP encoding via <see cref="Smush.ToWebp(System.ReadOnlySpan{byte}, int, int, WebpOptions?)"/>.
/// </summary>
public sealed class WebpOptions
{
    /// <summary>
    /// When <see langword="true"/>, encode a lossless WebP (VP8L). When
    /// <see langword="false"/> (the default), encode a lossy WebP (VP8) with a
    /// losslessly-compressed alpha channel when the image has transparency.
    /// </summary>
    public bool Lossless { get; set; }

    /// <summary>
    /// Lossy quality, 0..100 (higher is better quality and larger files). Ignored
    /// when <see cref="Lossless"/> is set. Default 75.
    /// </summary>
    public int Quality { get; set; } = 75;

    /// <summary>Returns a copy with every field clamped to its valid range.</summary>
    /// <returns>A validated copy.</returns>
    public WebpOptions Validated() => new()
    {
        Lossless = Lossless,
        Quality = System.Math.Clamp(Quality, 0, 100),
    };
}
