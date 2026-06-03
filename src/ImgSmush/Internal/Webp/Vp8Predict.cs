// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room VP8 lossy encoder written from RFC 6386 §12. The
// prediction must be byte-identical to the decoder's, so it operates on the same
// reconstructed neighbours the decoder sees. libwebp / dwebp / ImageSharp are
// black-box oracles only. See LICENSE.

namespace ImgSmush.Internal.Webp;

/// <summary>Whole-block intra prediction modes (RFC 6386 §16.1 order).</summary>
internal enum Vp8IntraMode
{
    /// <summary>DC (average) prediction.</summary>
    Dc = 0,

    /// <summary>Vertical prediction (copy the row above).</summary>
    Vertical = 1,

    /// <summary>Horizontal prediction (copy the column to the left).</summary>
    Horizontal = 2,

    /// <summary>TrueMotion prediction.</summary>
    TrueMotion = 3,
}

/// <summary>
/// VP8 whole-block intra prediction for 16x16 luma and 8x8 chroma blocks (RFC 6386
/// §12.2). The caller supplies the reconstructed neighbours: the row directly
/// <c>above</c>, the column to the <c>left</c>, and the
/// above-left corner. At frame edges the decoder's border convention applies — the
/// above row reads as 127 and the left column as 129 — which the caller bakes into
/// the neighbour arrays; the <c>hasAbove</c>/<c>hasLeft</c> flags only affect the DC
/// average.
/// </summary>
internal static class Vp8Predict
{
    /// <summary>Predicts a <paramref name="size"/> x <paramref name="size"/> block.</summary>
    /// <param name="mode">The intra prediction mode.</param>
    /// <param name="size">Block edge length (16 for luma, 8 for chroma).</param>
    /// <param name="above">The <paramref name="size"/> reconstructed pixels above the block.</param>
    /// <param name="left">The <paramref name="size"/> reconstructed pixels left of the block.</param>
    /// <param name="aboveLeft">The reconstructed above-left corner pixel.</param>
    /// <param name="hasAbove">Whether a real reconstructed row exists above (false at the top edge).</param>
    /// <param name="hasLeft">Whether a real reconstructed column exists to the left (false at the left edge).</param>
    /// <param name="output">Receives the <paramref name="size"/> x <paramref name="size"/> predicted block, row-major.</param>
    internal static void Predict(
        Vp8IntraMode mode,
        int size,
        ReadOnlySpan<byte> above,
        ReadOnlySpan<byte> left,
        int aboveLeft,
        bool hasAbove,
        bool hasLeft,
        Span<byte> output)
    {
        switch (mode)
        {
            case Vp8IntraMode.Dc:
                output.Slice(0, size * size).Fill((byte)DcValue(size, above, left, hasAbove, hasLeft));
                break;

            case Vp8IntraMode.Vertical:
                for (int r = 0; r < size; r++)
                {
                    above.Slice(0, size).CopyTo(output.Slice(r * size, size));
                }

                break;

            case Vp8IntraMode.Horizontal:
                for (int r = 0; r < size; r++)
                {
                    output.Slice(r * size, size).Fill(left[r]);
                }

                break;

            case Vp8IntraMode.TrueMotion:
                for (int r = 0; r < size; r++)
                {
                    int rowBase = r * size;
                    int leftR = left[r];
                    for (int c = 0; c < size; c++)
                    {
                        int v = leftR + above[c] - aboveLeft;
                        output[rowBase + c] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                    }
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown intra mode.");
        }
    }

    private static int DcValue(int size, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left, bool hasAbove, bool hasLeft)
    {
        int shift = size == 16 ? 4 : 3; // log2(size)
        if (hasAbove && hasLeft)
        {
            int sum = 0;
            for (int i = 0; i < size; i++)
            {
                sum += above[i] + left[i];
            }

            return (sum + size) >> (shift + 1);
        }

        if (hasAbove)
        {
            int sum = 0;
            for (int i = 0; i < size; i++)
            {
                sum += above[i];
            }

            return (sum + (size / 2)) >> shift;
        }

        if (hasLeft)
        {
            int sum = 0;
            for (int i = 0; i < size; i++)
            {
                sum += left[i];
            }

            return (sum + (size / 2)) >> shift;
        }

        return 128;
    }
}
