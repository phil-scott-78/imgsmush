// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Webp;

/// <summary>Residual decode, dequantization and intra reconstruction for <see cref="Vp8Decoder"/>.</summary>
internal sealed partial class Vp8Decoder
{
    // Coefficient "plane" (block type) indices into the probability table (RFC 6386 §13.3).
    private const int PlaneYAfterY2 = 0;
    private const int PlaneY2 = 1;
    private const int PlaneChroma = 2;
    private const int PlaneYNoY2 = 3;

    /// <summary>Reconstructs a 16x16 (whole-block intra) macroblock; returns whether any coefficient was non-zero.</summary>
    private bool Reconstruct16(int mbX, int mbY, int yMode, int uvMode, Vp8Quant q, bool skip)
    {
        var bx = mbX * 16;
        var by = mbY * 16;
        var hasAbove = mbY > 0;
        var hasLeft = mbX > 0;

        Span<byte> predY = stackalloc byte[256];
        BuildPrediction(_y, _sY, bx, by, 16, yMode, hasAbove, hasLeft, predY);

        var hasCoeffs = false;

        if (skip)
        {
            // No residual: reconstruction is the prediction. Clear the non-zero contexts.
            _aboveY2[mbX] = 0;
            _leftY2 = 0;
            for (var sx = 0; sx < 4; sx++)
            {
                _aboveY[(mbX * 4) + sx] = 0;
            }

            for (var sy = 0; sy < 4; sy++)
            {
                _leftY[sy] = 0;
            }

            Commit(_y, _sY, bx, by, predY, 16);
            ReconstructChroma(mbX, mbY, uvMode, q, skip: true);
            return false;
        }

        // Y2 (WHT of the 16 luma DCs) comes first.
        Span<int> y2 = stackalloc int[16];
        var ctxY2 = _aboveY2[mbX] + _leftY2;
        var nzY2 = DecodeBlock(PlaneY2, firstCoeff: 0, ctxY2, q.Y2Dc, q.Y2Ac, y2);
        _aboveY2[mbX] = (byte)(nzY2 ? 1 : 0);
        _leftY2 = (byte)(nzY2 ? 1 : 0);
        hasCoeffs |= nzY2;

        Span<int> recDc = stackalloc int[16];
        Vp8Transform.InverseWht(y2, recDc);

        Span<int> coeffs = stackalloc int[16];
        Span<int> residual = stackalloc int[16];
        Span<byte> recon = stackalloc byte[256];
        for (var sy = 0; sy < 4; sy++)
        {
            for (var sx = 0; sx < 4; sx++)
            {
                var k = (sy * 4) + sx;
                var aIdx = (mbX * 4) + sx;
                var ctx = _aboveY[aIdx] + _leftY[sy];
                var nz = DecodeBlock(PlaneYAfterY2, firstCoeff: 1, ctx, q.Y1Dc, q.Y1Ac, coeffs);
                _aboveY[aIdx] = (byte)(nz ? 1 : 0);
                _leftY[sy] = (byte)(nz ? 1 : 0);
                hasCoeffs |= nz;

                coeffs[0] = recDc[k]; // DC comes from the Y2 WHT, not the AC token stream
                Vp8Transform.InverseDct(coeffs, residual);
                StoreReconstruction(recon, 16, sx * 4, sy * 4, predY, 16, residual);
            }
        }

        Commit(_y, _sY, bx, by, recon, 16);
        hasCoeffs |= ReconstructChroma(mbX, mbY, uvMode, q, skip: false);
        return hasCoeffs;
    }

    /// <summary>Reconstructs a B_PRED (16 independent 4x4 sub-blocks) macroblock.</summary>
    private bool ReconstructBPred(int mbX, int mbY, ReadOnlySpan<byte> subModes, int uvMode, Vp8Quant q, bool skip)
    {
        var by = mbY * 16;

        Span<byte> topRow = stackalloc byte[21];
        BuildBPredTopRow(mbX, by, topRow);

        Span<byte> reconB = stackalloc byte[256]; // block-local raster of the whole 16x16 luma
        Span<byte> a = stackalloc byte[8];
        Span<byte> l = stackalloc byte[4];
        Span<byte> pred = stackalloc byte[16];
        Span<int> coeffs = stackalloc int[16];
        Span<int> residual = stackalloc int[16];

        var hasCoeffs = false;

        for (var sy = 0; sy < 4; sy++)
        {
            for (var sx = 0; sx < 4; sx++)
            {
                var k = (sy * 4) + sx;
                GatherSubBlockNeighbors(sx, sy, by, mbX, topRow, reconB, a, out var p, l);
                Vp8Predict.PredictSubBlock((Vp8Predict.Vp8SubMode)subModes[k], a, p, l, pred);

                var aIdx = (mbX * 4) + sx;
                var nz = false;
                if (!skip)
                {
                    var ctx = _aboveY[aIdx] + _leftY[sy];
                    nz = DecodeBlock(PlaneYNoY2, firstCoeff: 0, ctx, q.Y1Dc, q.Y1Ac, coeffs);
                    hasCoeffs |= nz;
                    Vp8Transform.InverseDct(coeffs, residual);
                }
                else
                {
                    residual.Clear();
                }

                _aboveY[aIdx] = (byte)(nz ? 1 : 0);
                _leftY[sy] = (byte)(nz ? 1 : 0);

                for (var r = 0; r < 4; r++)
                {
                    for (var c = 0; c < 4; c++)
                    {
                        var val = pred[(r * 4) + c] + residual[(r * 4) + c];
                        reconB[(((sy * 4) + r) * 16) + (sx * 4) + c] = (byte)(val < 0 ? 0 : val > 255 ? 255 : val);
                    }
                }
            }
        }

        Commit(_y, _sY, mbX * 16, by, reconB, 16);
        hasCoeffs |= ReconstructChroma(mbX, mbY, uvMode, q, skip);
        return hasCoeffs;
    }

    private bool ReconstructChroma(int mbX, int mbY, int uvMode, Vp8Quant q, bool skip)
    {
        var cbx = mbX * 8;
        var cby = mbY * 8;
        var hasAbove = mbY > 0;
        var hasLeft = mbX > 0;

        Span<byte> predU = stackalloc byte[64];
        Span<byte> predV = stackalloc byte[64];
        BuildPrediction(_u, _sC, cbx, cby, 8, uvMode, hasAbove, hasLeft, predU);
        BuildPrediction(_v, _sC, cbx, cby, 8, uvMode, hasAbove, hasLeft, predV);

        if (skip)
        {
            for (var sx = 0; sx < 2; sx++)
            {
                _aboveU[(mbX * 2) + sx] = 0;
                _aboveV[(mbX * 2) + sx] = 0;
            }

            _leftU[0] = _leftU[1] = 0;
            _leftV[0] = _leftV[1] = 0;
            Commit(_u, _sC, cbx, cby, predU, 8);
            Commit(_v, _sC, cbx, cby, predV, 8);
            return false;
        }

        var nz = ReconstructChromaPlane(_u, _sC, cbx, cby, predU, _aboveU, _leftU, mbX, q);
        nz |= ReconstructChromaPlane(_v, _sC, cbx, cby, predV, _aboveV, _leftV, mbX, q);
        return nz;
    }

    private bool ReconstructChromaPlane(
        byte[] plane, int stride, int cbx, int cby, ReadOnlySpan<byte> pred, byte[] above, byte[] left, int mbX, Vp8Quant q)
    {
        Span<int> coeffs = stackalloc int[16];
        Span<int> residual = stackalloc int[16];
        Span<byte> recon = stackalloc byte[64];
        var any = false;

        for (var sy = 0; sy < 2; sy++)
        {
            for (var sx = 0; sx < 2; sx++)
            {
                var aIdx = (mbX * 2) + sx;
                var ctx = above[aIdx] + left[sy];
                var nz = DecodeBlock(PlaneChroma, firstCoeff: 0, ctx, q.UvDc, q.UvAc, coeffs);
                above[aIdx] = (byte)(nz ? 1 : 0);
                left[sy] = (byte)(nz ? 1 : 0);
                any |= nz;

                Vp8Transform.InverseDct(coeffs, residual);
                StoreReconstruction(recon, 8, sx * 4, sy * 4, pred, 8, residual);
            }
        }

        Commit(plane, stride, cbx, cby, recon, 8);
        return any;
    }

    /// <summary>
    /// Decodes one transform block's coefficients (RFC 6386 §13.3), dequantizing and
    /// de-zig-zagging straight into the natural-order <paramref name="outCoeffs"/> the inverse
    /// transform expects. Returns whether any coefficient was non-zero.
    /// </summary>
    private bool DecodeBlock(int plane, int firstCoeff, int ctx, int dcStep, int acStep, Span<int> outCoeffs)
    {
        outCoeffs.Clear();
        var bands = Vp8Tokens.CoeffBands;
        var zigzag = Vp8Tokens.ZigZag;

        var hasNonZero = false;
        var skipEob = false;
        var curCtx = ctx;

        for (var i = firstCoeff; i < 16; i++)
        {
            var probs = _coeffProbs.AsSpan(Vp8DefaultProbs.Index(plane, bands[i], curCtx), 11);
            var token = _tokens.ReadTree(Vp8Tokens.CoeffTree, probs, skipEob ? 2 : 0);
            if (token == Vp8Tokens.DctEob)
            {
                break;
            }

            if (token == Vp8Tokens.Dct0)
            {
                curCtx = 0;
                skipEob = true;
                continue;
            }

            int magnitude;
            if (token < Vp8Tokens.DctCat1)
            {
                magnitude = token; // tokens 1..4 are their own magnitude
            }
            else
            {
                var cat = token - Vp8Tokens.DctCat1;
                var extraProbs = Vp8Tokens.CategoryProbs[cat];
                var extra = 0;
                foreach (var p in extraProbs)
                {
                    extra = (extra << 1) | _tokens.ReadBool(p);
                }

                magnitude = Vp8Tokens.CategoryBase[cat] + extra;
            }

            var level = _tokens.ReadBool(128) != 0 ? -magnitude : magnitude;
            var step = i == 0 ? dcStep : acStep;
            outCoeffs[zigzag[i]] = level * step;

            hasNonZero = true;
            curCtx = magnitude == 1 ? 1 : 2;
            skipEob = false;
        }

        return hasNonZero;
    }

    private void BuildPrediction(byte[] plane, int stride, int bx, int by, int size, int mode, bool hasAbove, bool hasLeft, Span<byte> output)
    {
        Span<byte> above = stackalloc byte[16];
        Span<byte> left = stackalloc byte[16];

        var topRow = by * stride;
        for (var i = 0; i < size; i++)
        {
            above[i] = plane[topRow + bx + 1 + i];
            left[i] = plane[((by + 1 + i) * stride) + bx];
        }

        int corner = plane[topRow + bx];
        Vp8Predict.Predict((Vp8IntraMode)mode, size, above[..size], left[..size], corner, hasAbove, hasLeft, output);
    }

    private void BuildBPredTopRow(int mbX, int by, Span<byte> topRow)
    {
        var bx = mbX * 16;
        var rowBase = by * _sY;
        topRow[0] = _y[rowBase + bx];
        for (var c = 0; c < 16; c++)
        {
            topRow[1 + c] = _y[rowBase + bx + 1 + c];
        }

        if (by == 0)
        {
            topRow[17] = topRow[18] = topRow[19] = topRow[20] = 127;
        }
        else if (mbX == _mbW - 1)
        {
            var rep = topRow[16];
            topRow[17] = topRow[18] = topRow[19] = topRow[20] = rep;
        }
        else
        {
            for (var i = 0; i < 4; i++)
            {
                topRow[17 + i] = _y[rowBase + bx + 17 + i];
            }
        }
    }

    private void GatherSubBlockNeighbors(int sx, int sy, int by, int mbX, ReadOnlySpan<byte> topRow, ReadOnlySpan<byte> reconB, Span<byte> a, out byte p, Span<byte> l)
    {
        var bx = mbX * 16;

        if (sy == 0)
        {
            for (var c = 0; c < 4; c++)
            {
                a[c] = topRow[1 + (sx * 4) + c];
            }

            if (sx == 3)
            {
                for (var i = 0; i < 4; i++)
                {
                    a[4 + i] = topRow[17 + i];
                }
            }
            else
            {
                for (var i = 0; i < 4; i++)
                {
                    a[4 + i] = topRow[1 + ((sx + 1) * 4) + i];
                }
            }

            p = sx == 0 ? topRow[0] : topRow[sx * 4];
        }
        else
        {
            var aboveRow = ((sy * 4) - 1) * 16;
            for (var c = 0; c < 4; c++)
            {
                a[c] = reconB[aboveRow + (sx * 4) + c];
            }

            if (sx == 3)
            {
                for (var i = 0; i < 4; i++)
                {
                    a[4 + i] = topRow[17 + i];
                }
            }
            else
            {
                for (var i = 0; i < 4; i++)
                {
                    a[4 + i] = reconB[aboveRow + ((sx + 1) * 4) + i];
                }
            }

            p = sx == 0 ? _y[((by + (sy * 4)) * _sY) + bx] : reconB[aboveRow + (sx * 4) - 1];
        }

        if (sx == 0)
        {
            for (var r = 0; r < 4; r++)
            {
                l[r] = _y[((by + (sy * 4) + r + 1) * _sY) + bx];
            }
        }
        else
        {
            for (var r = 0; r < 4; r++)
            {
                l[r] = reconB[(((sy * 4) + r) * 16) + (sx * 4) - 1];
            }
        }
    }

    private static void StoreReconstruction(Span<byte> reconBlock, int blockStride, int localX, int localY, ReadOnlySpan<byte> pred, int predStride, ReadOnlySpan<int> residual)
    {
        for (var cy = 0; cy < 4; cy++)
        {
            var predRow = (localY + cy) * predStride;
            var recRow = ((localY + cy) * blockStride) + localX;
            for (var cx = 0; cx < 4; cx++)
            {
                var val = pred[predRow + localX + cx] + residual[(cy * 4) + cx];
                reconBlock[recRow + cx] = (byte)(val < 0 ? 0 : val > 255 ? 255 : val);
            }
        }
    }

    private static void Commit(byte[] plane, int stride, int px, int py, ReadOnlySpan<byte> reconBlock, int blockSize)
    {
        for (var y = 0; y < blockSize; y++)
        {
            var src = y * blockSize;
            var dst = ((py + y + 1) * stride) + px + 1;
            for (var x = 0; x < blockSize; x++)
            {
                plane[dst + x] = reconBlock[src + x];
            }
        }
    }

    private void RecordFilterInfo(int mbX, int mbY, int segId, bool isBPred, bool skip, bool hasCoeffs)
    {
        // Per-macroblock loop-filter level (RFC 6386 §15.2): base level, then the optional
        // per-segment override and the ref/mode deltas, clamped to [0, 63].
        var level = _filterLevel;
        if (_segmentationEnabled)
        {
            level = _segAbsolute ? _segFilter[segId] : level + _segFilter[segId];
        }

        if (_filterAdjEnable)
        {
            level += _refLfDelta[0];      // intra (current-frame) reference
            if (isBPred)
            {
                level += _modeLfDelta[0]; // B_PRED mode delta
            }
        }

        level = level < 0 ? 0 : level > 63 ? 63 : level;

        var idx = (mbY * _mbW) + mbX;
        _mbFilterLevel[idx] = (byte)level;

        // Interior (sub-block) edges are filtered unless the macroblock is a 16x16 block with
        // no coded coefficients (RFC 6386 §15.2). B_PRED always filters interior edges.
        _ = skip;
        _mbFilterInner[idx] = isBPred || hasCoeffs;
    }
}
