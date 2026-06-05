// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Jpeg;

/// <summary>
/// Reads the EXIF orientation tag from an <c>APP1</c> segment and applies the corresponding
/// transform so the decoded image comes out upright — phone cameras routinely store a
/// sideways sensor image plus an orientation flag rather than rotating the pixels.
/// </summary>
internal static class JpegOrientation
{
    /// <summary>
    /// Parses the EXIF (TIFF) orientation tag (0x0112) from an <c>APP1</c> payload.
    /// Returns <see langword="false"/> if the segment is not EXIF or carries no usable tag.
    /// </summary>
    internal static bool TryReadExifOrientation(ReadOnlySpan<byte> app1, out int orientation)
    {
        orientation = 1;

        if (app1.Length < 6 || !app1[..6].SequenceEqual("Exif\0\0"u8))
        {
            return false;
        }

        var tiff = app1[6..];
        if (tiff.Length < 8)
        {
            return false;
        }

        bool little;
        if (tiff[0] == 0x49 && tiff[1] == 0x49)
        {
            little = true; // "II" — Intel / little-endian
        }
        else if (tiff[0] == 0x4D && tiff[1] == 0x4D)
        {
            little = false; // "MM" — Motorola / big-endian
        }
        else
        {
            return false;
        }

        if (Read16(tiff, 2, little) != 0x002A)
        {
            return false;
        }

        var ifdOffset = Read32(tiff, 4, little);
        if (ifdOffset < 8 || ifdOffset + 2 > tiff.Length)
        {
            return false;
        }

        var entryCount = Read16(tiff, ifdOffset, little);
        var entryBase = ifdOffset + 2;
        for (var i = 0; i < entryCount; i++)
        {
            var e = entryBase + (i * 12);
            if (e + 12 > tiff.Length)
            {
                break;
            }

            if (Read16(tiff, e, little) == 0x0112) // Orientation
            {
                var value = Read16(tiff, e + 8, little); // a SHORT, stored in the value field
                if (value is >= 1 and <= 8)
                {
                    orientation = value;
                    return true;
                }

                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <paramref name="rgba"/> reoriented for the given EXIF orientation (1..8),
    /// swapping <paramref name="width"/>/<paramref name="height"/> for the 90°/270° cases.
    /// Orientation 1 (or anything out of range) is a no-op and returns the input unchanged.
    /// </summary>
    internal static byte[] Apply(byte[] rgba, ref int width, ref int height, int orientation)
    {
        if (orientation is <= 1 or > 8)
        {
            return rgba;
        }

        var w = width;
        var h = height;
        var swap = orientation >= 5; // 5,6,7,8 transpose/rotate by 90°
        var outW = swap ? h : w;
        var outH = swap ? w : h;

        var dst = new byte[outW * outH * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var (dx, dy) = orientation switch
                {
                    2 => (w - 1 - x, y),             // mirror horizontal
                    3 => (w - 1 - x, h - 1 - y),     // rotate 180°
                    4 => (x, h - 1 - y),             // mirror vertical
                    5 => (y, x),                     // transpose (main diagonal)
                    6 => (h - 1 - y, x),             // rotate 90° CW
                    7 => (h - 1 - y, w - 1 - x),     // transverse (anti-diagonal)
                    8 => (y, w - 1 - x),             // rotate 270° CW
                    _ => (x, y),
                };

                var s = ((y * w) + x) * 4;
                var d = ((dy * outW) + dx) * 4;
                dst[d] = rgba[s];
                dst[d + 1] = rgba[s + 1];
                dst[d + 2] = rgba[s + 2];
                dst[d + 3] = rgba[s + 3];
            }
        }

        width = outW;
        height = outH;
        return dst;
    }

    private static int Read16(ReadOnlySpan<byte> b, int offset, bool little)
    {
        if (offset < 0 || offset + 2 > b.Length)
        {
            return -1;
        }

        return little ? b[offset] | (b[offset + 1] << 8) : (b[offset] << 8) | b[offset + 1];
    }

    private static int Read32(ReadOnlySpan<byte> b, int offset, bool little)
    {
        if (offset < 0 || offset + 4 > b.Length)
        {
            return -1;
        }

        return little
            ? b[offset] | (b[offset + 1] << 8) | (b[offset + 2] << 16) | (b[offset + 3] << 24)
            : (b[offset] << 24) | (b[offset + 1] << 16) | (b[offset + 2] << 8) | b[offset + 3];
    }
}
