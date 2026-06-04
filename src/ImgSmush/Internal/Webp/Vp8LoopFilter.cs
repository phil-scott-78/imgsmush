// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8 in-loop deblocking filter (RFC 6386 §15). Applied as a post-reconstruction pass:
/// VP8 delays filtering by one macroblock row so intra prediction never reads filtered
/// pixels, making a single whole-frame pass over the unfiltered reconstruction equivalent.
/// Macroblocks are processed in raster order; within each, vertical edges (left macroblock
/// edge then interior columns) are filtered before horizontal edges (top edge then interior
/// rows), in place. Pixels live in bordered planes: image pixel (x, y) is at (y+1, x+1).
/// </summary>
internal static class Vp8LoopFilter
{
    internal static void FilterFrame(
        byte[] y, byte[] u, byte[] v, int strideY, int strideC,
        int mbW, int mbH, bool simpleFilter, int sharpness, byte[] mbLevel, bool[] mbInner)
    {
        for (var mbY = 0; mbY < mbH; mbY++)
        {
            for (var mbX = 0; mbX < mbW; mbX++)
            {
                var idx = (mbY * mbW) + mbX;
                int level = mbLevel[idx];
                if (level == 0)
                {
                    continue;
                }

                var interior = InteriorLimit(level, sharpness);
                var hev = HevThreshold(level);
                var mbEdge = ((level + 2) * 2) + interior;
                var subEdge = (level * 2) + interior;
                var inner = mbInner[idx];

                if (simpleFilter)
                {
                    FilterLumaSimple(y, strideY, mbX, mbY, inner, mbEdge, subEdge);
                }
                else
                {
                    FilterPlaneNormal(y, strideY, mbX * 16, mbY * 16, 16, mbX > 0, mbY > 0, inner, hev, interior, mbEdge, subEdge);
                    FilterPlaneNormal(u, strideC, mbX * 8, mbY * 8, 8, mbX > 0, mbY > 0, inner, hev, interior, mbEdge, subEdge);
                    FilterPlaneNormal(v, strideC, mbX * 8, mbY * 8, 8, mbX > 0, mbY > 0, inner, hev, interior, mbEdge, subEdge);
                }
            }
        }
    }

    private static int InteriorLimit(int level, int sharpness)
    {
        var interior = level;
        if (sharpness > 0)
        {
            interior >>= sharpness > 4 ? 2 : 1;
            if (interior > 9 - sharpness)
            {
                interior = 9 - sharpness;
            }
        }

        return interior == 0 ? 1 : interior;
    }

    // Keyframe high-edge-variance threshold (RFC §15.4); the decoder only handles keyframes.
    private static int HevThreshold(int level) => level >= 40 ? 2 : level >= 15 ? 1 : 0;

    /// <summary>Normal filter over one plane's macroblock: <paramref name="size"/> is 16 (luma) or 8 (chroma).</summary>
    private static void FilterPlaneNormal(
        byte[] p, int stride, int bx, int by, int size, bool hasLeft, bool hasTop, bool inner,
        int hev, int interior, int mbEdge, int subEdge)
    {
        // Vertical edges (filter across columns: step = 1, advance down rows).
        if (hasLeft)
        {
            for (var r = 0; r < size; r++)
            {
                MbFilter(p, Index(stride, bx, by + r), 1, hev, interior, mbEdge);
            }
        }

        if (inner)
        {
            for (var ex = bx + 4; ex < bx + size; ex += 4)
            {
                for (var r = 0; r < size; r++)
                {
                    SubblockFilter(p, Index(stride, ex, by + r), 1, hev, interior, subEdge);
                }
            }
        }

        // Horizontal edges (filter across rows: step = stride, advance across columns).
        if (hasTop)
        {
            for (var c = 0; c < size; c++)
            {
                MbFilter(p, Index(stride, bx + c, by), stride, hev, interior, mbEdge);
            }
        }

        if (inner)
        {
            for (var ey = by + 4; ey < by + size; ey += 4)
            {
                for (var c = 0; c < size; c++)
                {
                    SubblockFilter(p, Index(stride, bx + c, ey), stride, hev, interior, subEdge);
                }
            }
        }
    }

    private static void FilterLumaSimple(byte[] p, int stride, int mbX, int mbY, bool inner, int mbEdge, int subEdge)
    {
        var bx = mbX * 16;
        var by = mbY * 16;

        if (mbX > 0)
        {
            for (var r = 0; r < 16; r++)
            {
                SimpleFilter(p, Index(stride, bx, by + r), 1, mbEdge);
            }
        }

        if (inner)
        {
            for (var ex = bx + 4; ex < bx + 16; ex += 4)
            {
                for (var r = 0; r < 16; r++)
                {
                    SimpleFilter(p, Index(stride, ex, by + r), 1, subEdge);
                }
            }
        }

        if (mbY > 0)
        {
            for (var c = 0; c < 16; c++)
            {
                SimpleFilter(p, Index(stride, bx + c, by), stride, mbEdge);
            }
        }

        if (inner)
        {
            for (var ey = by + 4; ey < by + 16; ey += 4)
            {
                for (var c = 0; c < 16; c++)
                {
                    SimpleFilter(p, Index(stride, bx + c, ey), stride, subEdge);
                }
            }
        }
    }

    // Plane index of image pixel (x, y) in a 1-pixel-bordered plane.
    private static int Index(int stride, int x, int y) => ((y + 1) * stride) + x + 1;

    private static bool FilterYes(int interior, int edge, int p3, int p2, int p1, int p0, int q0, int q1, int q2, int q3) =>
        (Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) / 2) <= edge
        && Math.Abs(p3 - p2) <= interior
        && Math.Abs(p2 - p1) <= interior
        && Math.Abs(p1 - p0) <= interior
        && Math.Abs(q3 - q2) <= interior
        && Math.Abs(q2 - q1) <= interior
        && Math.Abs(q1 - q0) <= interior;

    private static bool HighEdgeVariance(int thresh, int p1, int p0, int q0, int q1) =>
        Math.Abs(p1 - p0) > thresh || Math.Abs(q1 - q0) > thresh;

    private static int Clamp127(int v) => v < -128 ? -128 : v > 127 ? 127 : v;

    private static byte S2u(int v) => (byte)(v + 128 < 0 ? 0 : v + 128 > 255 ? 255 : v + 128);

    /// <summary>RFC §15.2 <c>common_adjust</c>: the shared 2/4-tap core. Returns the rounded adjustment.</summary>
    private static int CommonAdjust(byte[] p, int q0i, int step, bool useOuterTaps)
    {
        var p1 = p[q0i - (2 * step)] - 128;
        var p0 = p[q0i - step] - 128;
        var q0 = p[q0i] - 128;
        var q1 = p[q0i + step] - 128;

        var a = Clamp127((useOuterTaps ? Clamp127(p1 - q1) : 0) + (3 * (q0 - p0)));
        var b = Clamp127(a + 3) >> 3;
        a = Clamp127(a + 4) >> 3;

        p[q0i] = S2u(q0 - a);
        p[q0i - step] = S2u(p0 + b);
        return a;
    }

    private static void SimpleFilter(byte[] p, int q0i, int step, int edge)
    {
        var p1 = p[q0i - (2 * step)];
        var p0 = p[q0i - step];
        var q0 = p[q0i];
        var q1 = p[q0i + step];
        if ((Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) / 2) <= edge)
        {
            CommonAdjust(p, q0i, step, useOuterTaps: true);
        }
    }

    private static void SubblockFilter(byte[] p, int q0i, int step, int hev, int interior, int edge)
    {
        var p3 = p[q0i - (4 * step)];
        var p2 = p[q0i - (3 * step)];
        var p1 = p[q0i - (2 * step)];
        var p0 = p[q0i - step];
        var q0 = p[q0i];
        var q1 = p[q0i + step];
        var q2 = p[q0i + (2 * step)];
        var q3 = p[q0i + (3 * step)];

        if (!FilterYes(interior, edge, p3, p2, p1, p0, q0, q1, q2, q3))
        {
            return;
        }

        var highVariance = HighEdgeVariance(hev, p1, p0, q0, q1);
        var a = (CommonAdjust(p, q0i, step, highVariance) + 1) >> 1;
        if (!highVariance)
        {
            p[q0i + step] = S2u((q1 - 128) - a);
            p[q0i - (2 * step)] = S2u((p1 - 128) + a);
        }
    }

    private static void MbFilter(byte[] p, int q0i, int step, int hev, int interior, int edge)
    {
        var p3 = p[q0i - (4 * step)];
        var p2 = p[q0i - (3 * step)];
        var p1 = p[q0i - (2 * step)];
        var p0 = p[q0i - step];
        var q0 = p[q0i];
        var q1 = p[q0i + step];
        var q2 = p[q0i + (2 * step)];
        var q3 = p[q0i + (3 * step)];

        if (!FilterYes(interior, edge, p3, p2, p1, p0, q0, q1, q2, q3))
        {
            return;
        }

        if (HighEdgeVariance(hev, p1, p0, q0, q1))
        {
            CommonAdjust(p, q0i, step, useOuterTaps: true);
            return;
        }

        var sp2 = p2 - 128;
        var sp1 = p1 - 128;
        var sp0 = p0 - 128;
        var sq0 = q0 - 128;
        var sq1 = q1 - 128;
        var sq2 = q2 - 128;

        var w = Clamp127(Clamp127(sp1 - sq1) + (3 * (sq0 - sp0)));

        var a = Clamp127(((27 * w) + 63) >> 7);
        p[q0i] = S2u(sq0 - a);
        p[q0i - step] = S2u(sp0 + a);

        a = Clamp127(((18 * w) + 63) >> 7);
        p[q0i + step] = S2u(sq1 - a);
        p[q0i - (2 * step)] = S2u(sp1 + a);

        a = Clamp127(((9 * w) + 63) >> 7);
        p[q0i + (2 * step)] = S2u(sq2 - a);
        p[q0i - (3 * step)] = S2u(sp2 + a);
    }
}
