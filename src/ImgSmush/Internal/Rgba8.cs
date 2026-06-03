// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush.Internal;

/// <summary>
/// Simple 8-bit RGBA output carrier used when emitting palette colors.
/// </summary>
internal readonly struct Rgba8
{
    /// <summary>Creates an RGBA8 value.</summary>
    /// <param name="r">Red channel, 0..255.</param>
    /// <param name="g">Green channel, 0..255.</param>
    /// <param name="b">Blue channel, 0..255.</param>
    /// <param name="a">Alpha channel, 0..255.</param>
    public Rgba8(byte r, byte g, byte b, byte a)
    {
        R = r;
        G = g;
        B = b;
        A = a;
    }

    /// <summary>Red channel, 0..255.</summary>
    public byte R { get; }

    /// <summary>Green channel, 0..255.</summary>
    public byte G { get; }

    /// <summary>Blue channel, 0..255.</summary>
    public byte B { get; }

    /// <summary>Alpha channel, 0..255.</summary>
    public byte A { get; }
}
