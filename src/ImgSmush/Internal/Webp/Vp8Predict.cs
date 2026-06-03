// SPDX-License-Identifier: MIT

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
                for (var r = 0; r < size; r++)
                {
                    above.Slice(0, size).CopyTo(output.Slice(r * size, size));
                }

                break;

            case Vp8IntraMode.Horizontal:
                for (var r = 0; r < size; r++)
                {
                    output.Slice(r * size, size).Fill(left[r]);
                }

                break;

            case Vp8IntraMode.TrueMotion:
                for (var r = 0; r < size; r++)
                {
                    var rowBase = r * size;
                    int leftR = left[r];
                    for (var c = 0; c < size; c++)
                    {
                        var v = leftR + above[c] - aboveLeft;
                        output[rowBase + c] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                    }
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown intra mode.");
        }
    }

    /// <summary>B_PRED 4x4 sub-block intra modes (RFC 6386 §11.2 order).</summary>
    internal enum Vp8SubMode
    {
        /// <summary>DC of the 4 above + 4 left pixels.</summary>
        Dc = 0,

        /// <summary>TrueMotion (propagate second differences).</summary>
        Tm = 1,

        /// <summary>Vertical, smoothed.</summary>
        Ve = 2,

        /// <summary>Horizontal, smoothed.</summary>
        He = 3,

        /// <summary>Left-down 45° diagonal.</summary>
        Ld = 4,

        /// <summary>Right-down 45° diagonal.</summary>
        Rd = 5,

        /// <summary>Vertical-right diagonal.</summary>
        Vr = 6,

        /// <summary>Vertical-left diagonal.</summary>
        Vl = 7,

        /// <summary>Horizontal-down diagonal.</summary>
        Hd = 8,

        /// <summary>Horizontal-up diagonal.</summary>
        Hu = 9,
    }

    /// <summary>Number of 4x4 sub-block intra modes.</summary>
    internal const int NumSubModes = 10;

    private static int Avg3(int x, int y, int z) => (x + y + y + z + 2) >> 2;

    private static int Avg2(int x, int y) => (x + y + 1) >> 1;

    /// <summary>
    /// Predicts a single 4x4 luma sub-block for B_PRED (RFC 6386 §12.3). The reference's
    /// row "A" holds the 4 pixels above (<paramref name="above"/>[0..3]) followed by the 4
    /// above-and-to-the-right pixels (<paramref name="above"/>[4..7]); "L" is the 4 pixels
    /// to the left, and "P" the above-left corner. The caller is responsible for supplying
    /// the correct above-right pixels for right-edge sub-blocks and the 127/129 border
    /// values at frame edges (RFC §12.3). Output is the 4x4 block, row-major.
    /// </summary>
    internal static void PredictSubBlock(Vp8SubMode mode, ReadOnlySpan<byte> above, byte aboveLeft, ReadOnlySpan<byte> left, Span<byte> output)
    {
        // A[0..7] = above row (+ above-right), P = corner, L[0..3] = left column.
        // E[9] are the "edge" pixels used by the southeast/horizontal diagonals:
        //   E = { L[3], L[2], L[1], L[0], P, A[0], A[1], A[2], A[3] }.
        int p = aboveLeft;
        Span<int> a = stackalloc int[8];
        for (var i = 0; i < 8; i++)
        {
            a[i] = above[i];
        }

        Span<int> l = stackalloc int[4];
        for (var i = 0; i < 4; i++)
        {
            l[i] = left[i];
        }

        Span<int> e = stackalloc int[9];
        e[0] = l[3];
        e[1] = l[2];
        e[2] = l[1];
        e[3] = l[0];
        e[4] = p;
        e[5] = a[0];
        e[6] = a[1];
        e[7] = a[2];
        e[8] = a[3];

        switch (mode)
        {
            case Vp8SubMode.Dc:
                {
                    var v = 4;
                    for (var i = 0; i < 4; i++)
                    {
    
                    v += a[i] + l[i];
                    }

                    v >>= 3;
                    output.Slice(0, 16).Fill((byte)v);
                    break;
                }

            case Vp8SubMode.Tm:
                {
                    for (var r = 0; r < 4; r++)
                    {
                        for (var c = 0; c < 4; c++)
                        {
                            var x = l[r] + a[c] - p;
    
                        output[(r * 4) + c] = (byte)(x < 0 ? 0 : x > 255 ? 255 : x);
                        }
                    }

                    break;
                }

            case Vp8SubMode.Ve:
                {
                    // All 4 rows = smoothed top row. avg3p(A + c) = avg3(A[c-1], A[c], A[c+1]); A[-1] = P.
                    Span<int> top = stackalloc int[4];
                    top[0] = Avg3(p, a[0], a[1]);
                    top[1] = Avg3(a[0], a[1], a[2]);
                    top[2] = Avg3(a[1], a[2], a[3]);
                    top[3] = Avg3(a[2], a[3], a[4]);
                    for (var r = 0; r < 4; r++)
                    {
                        for (var c = 0; c < 4; c++)
                        {
    
                        output[(r * 4) + c] = (byte)top[c];
                        }
                    }

                    break;
                }

            case Vp8SubMode.He:
                {
                    // All 4 columns = smoothed left column; bottom row uses avg3(L[2],L[3],L[3]).
                    var r0 = Avg3(p, l[0], l[1]);
                    var r1 = Avg3(l[0], l[1], l[2]);
                    var r2 = Avg3(l[1], l[2], l[3]);
                    var r3 = Avg3(l[2], l[3], l[3]);
                    Span<int> rows = stackalloc int[4] { r0, r1, r2, r3 };
                    for (var r = 0; r < 4; r++)
                    {
                        for (var c = 0; c < 4; c++)
                        {
    
                        output[(r * 4) + c] = (byte)rows[r];
                        }
                    }

                    break;
                }

            case Vp8SubMode.Ld:
                {
                    output[0] = (byte)Avg3(a[0], a[1], a[2]);                 // B[0][0]
                    var b01 = (byte)Avg3(a[1], a[2], a[3]);
                    output[1] = b01; output[4] = b01;                        // B[0][1]=B[1][0]
                    var b02 = (byte)Avg3(a[2], a[3], a[4]);
                    output[2] = b02; output[5] = b02; output[8] = b02;       // B[0][2]=B[1][1]=B[2][0]
                    var b03 = (byte)Avg3(a[3], a[4], a[5]);
                    output[3] = b03; output[6] = b03; output[9] = b03; output[12] = b03;
                    var b13 = (byte)Avg3(a[4], a[5], a[6]);
                    output[7] = b13; output[10] = b13; output[13] = b13;
                    var b23 = (byte)Avg3(a[5], a[6], a[7]);
                    output[11] = b23; output[14] = b23;
    
                output[15] = (byte)Avg3(a[6], a[7], a[7]);               // A[8] does not exist
                    break;
                }

            case Vp8SubMode.Rd:
                {
                    var b30 = (byte)Avg3(e[0], e[1], e[2]);
                    output[12] = b30;
                    var b31 = (byte)Avg3(e[1], e[2], e[3]);
                    output[13] = b31; output[8] = b31;
                    var b32 = (byte)Avg3(e[2], e[3], e[4]);
                    output[14] = b32; output[9] = b32; output[4] = b32;
                    var b33 = (byte)Avg3(e[3], e[4], e[5]);
                    output[15] = b33; output[10] = b33; output[5] = b33; output[0] = b33;
                    var b23 = (byte)Avg3(e[4], e[5], e[6]);
                    output[11] = b23; output[6] = b23; output[1] = b23;
                    var b13 = (byte)Avg3(e[5], e[6], e[7]);
                    output[7] = b13; output[2] = b13;
    
                output[3] = (byte)Avg3(e[6], e[7], e[8]);
                    break;
                }

            case Vp8SubMode.Vr:
                {
                    output[12] = (byte)Avg3(e[1], e[2], e[3]);               // B[3][0]
                    output[8] = (byte)Avg3(e[2], e[3], e[4]);                // B[2][0]
                    var b31 = (byte)Avg3(e[3], e[4], e[5]);
                    output[13] = b31; output[4] = b31;                       // B[3][1]=B[1][0]
                    var b21 = (byte)Avg2(e[4], e[5]);
                    output[9] = b21; output[0] = b21;                        // B[2][1]=B[0][0]
                    var b32 = (byte)Avg3(e[4], e[5], e[6]);
                    output[14] = b32; output[5] = b32;                       // B[3][2]=B[1][1]
                    var b22 = (byte)Avg2(e[5], e[6]);
                    output[10] = b22; output[1] = b22;                       // B[2][2]=B[0][1]
                    var b33 = (byte)Avg3(e[5], e[6], e[7]);
                    output[15] = b33; output[6] = b33;                       // B[3][3]=B[1][2]
                    var b23 = (byte)Avg2(e[6], e[7]);
                    output[11] = b23; output[2] = b23;                       // B[2][3]=B[0][2]
                    output[7] = (byte)Avg3(e[6], e[7], e[8]);                // B[1][3]
    
                output[3] = (byte)Avg2(e[7], e[8]);                      // B[0][3]
                    break;
                }

            case Vp8SubMode.Vl:
                {
                    output[0] = (byte)Avg2(a[0], a[1]);                      // B[0][0]
                    output[4] = (byte)Avg3(a[0], a[1], a[2]);                // B[1][0]
                    var b20 = (byte)Avg2(a[1], a[2]);
                    output[8] = b20; output[1] = b20;                        // B[2][0]=B[0][1]
                    var b11 = (byte)Avg3(a[1], a[2], a[3]);
                    output[5] = b11; output[12] = b11;                       // B[1][1]=B[3][0]
                    var b21 = (byte)Avg2(a[2], a[3]);
                    output[9] = b21; output[2] = b21;                        // B[2][1]=B[0][2]
                    var b31 = (byte)Avg3(a[2], a[3], a[4]);
                    output[13] = b31; output[6] = b31;                       // B[3][1]=B[1][2]
                    var b22 = (byte)Avg2(a[3], a[4]);
                    output[10] = b22; output[3] = b22;                       // B[2][2]=B[0][3]
                    var b32 = (byte)Avg3(a[3], a[4], a[5]);
                    output[14] = b32; output[7] = b32;                       // B[3][2]=B[1][3]
                    output[11] = (byte)Avg3(a[4], a[5], a[6]);               // B[2][3]
    
                output[15] = (byte)Avg3(a[5], a[6], a[7]);               // B[3][3]
                    break;
                }

            case Vp8SubMode.Hd:
                {
                    output[12] = (byte)Avg2(e[0], e[1]);                     // B[3][0]
                    output[13] = (byte)Avg3(e[0], e[1], e[2]);               // B[3][1]
                    var b20 = (byte)Avg2(e[1], e[2]);
                    output[8] = b20; output[14] = b20;                       // B[2][0]=B[3][2]
                    var b21 = (byte)Avg3(e[1], e[2], e[3]);
                    output[9] = b21; output[15] = b21;                       // B[2][1]=B[3][3]
                    var b22 = (byte)Avg2(e[2], e[3]);
                    output[10] = b22; output[4] = b22;                       // B[2][2]=B[1][0]
                    var b23 = (byte)Avg3(e[2], e[3], e[4]);
                    output[11] = b23; output[5] = b23;                       // B[2][3]=B[1][1]
                    var b12 = (byte)Avg2(e[3], e[4]);
                    output[6] = b12; output[0] = b12;                        // B[1][2]=B[0][0]
                    var b13 = (byte)Avg3(e[3], e[4], e[5]);
                    output[7] = b13; output[1] = b13;                        // B[1][3]=B[0][1]
                    output[2] = (byte)Avg3(e[4], e[5], e[6]);                // B[0][2]
    
                output[3] = (byte)Avg3(e[5], e[6], e[7]);                // B[0][3]
                    break;
                }

            case Vp8SubMode.Hu:
                {
                    output[0] = (byte)Avg2(l[0], l[1]);                      // B[0][0]
                    output[1] = (byte)Avg3(l[0], l[1], l[2]);                // B[0][1]
                    var b02 = (byte)Avg2(l[1], l[2]);
                    output[2] = b02; output[4] = b02;                        // B[0][2]=B[1][0]
                    var b03 = (byte)Avg3(l[1], l[2], l[3]);
                    output[3] = b03; output[5] = b03;                        // B[0][3]=B[1][1]
                    var b12 = (byte)Avg2(l[2], l[3]);
                    output[6] = b12; output[8] = b12;                        // B[1][2]=B[2][0]
                    var b13 = (byte)Avg3(l[2], l[3], l[3]);
                    output[7] = b13; output[9] = b13;                        // B[1][3]=B[2][1]
                    var lb = (byte)l[3];
    
                output[10] = lb; output[11] = lb; output[12] = lb; output[13] = lb; output[14] = lb; output[15] = lb;
                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown sub-block mode.");
        }
    }

    private static int DcValue(int size, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left, bool hasAbove, bool hasLeft)
    {
        var shift = size == 16 ? 4 : 3; // log2(size)
        if (hasAbove && hasLeft)
        {
            var sum = 0;
            for (var i = 0; i < size; i++)
            {
                sum += above[i] + left[i];
            }

            return (sum + size) >> (shift + 1);
        }

        if (hasAbove)
        {
            var sum = 0;
            for (var i = 0; i < size; i++)
            {
                sum += above[i];
            }

            return (sum + (size / 2)) >> shift;
        }

        if (hasLeft)
        {
            var sum = 0;
            for (var i = 0; i < size; i++)
            {
                sum += left[i];
            }

            return (sum + (size / 2)) >> shift;
        }

        return 128;
    }
}