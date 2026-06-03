// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room VP8 lossy (key-frame, intra-only) encoder written
// from RFC 6386. It predicts, forward-transforms, quantizes, reconstructs (exactly
// as the decoder will) and entropy-codes each macroblock, then assembles the frame.
// v1 scope: whole-block intra modes, single segment, loop filter disabled, default
// token probabilities, one DCT partition, no skip flag. libwebp / dwebp / ImageSharp
// are black-box oracles only. See LICENSE.

using System.Buffers.Binary;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8 lossy key-frame encoder. Produces the payload of a <c>VP8 </c> chunk.
/// </summary>
internal sealed class Vp8Encoder
{
    private readonly Vp8YuvImage _img;
    private readonly Vp8Quant _q;
    private readonly int _qIndex;
    private readonly int _filterLevel;

    // Reconstruction planes with a 1-pixel top/left border (top row = 127, left col
    // = 129) so intra prediction reads decoder-correct edge values directly.
    private readonly byte[] _recY;
    private readonly byte[] _recU;
    private readonly byte[] _recV;
    private readonly int _strideY;
    private readonly int _strideC;

    // Non-zero entropy contexts (RFC 6386 §13.3): per-plane "above" rows (frame wide)
    // and "left" columns (reset each macroblock row).
    private readonly byte[] _aboveY;
    private readonly byte[] _aboveU;
    private readonly byte[] _aboveV;
    private readonly byte[] _aboveY2;
    private readonly byte[] _leftY = new byte[4];
    private readonly byte[] _leftU = new byte[2];
    private readonly byte[] _leftV = new byte[2];
    private byte _leftY2;

    private readonly Vp8BoolEncoder _header = new(8192);
    private readonly Vp8BoolEncoder _tokens = new(8192);

    private Vp8Encoder(Vp8YuvImage img, int qIndex, int filterLevelOverride)
    {
        _img = img;
        _qIndex = qIndex;
        _q = Vp8Quant.ForBaseIndex(qIndex);
        _filterLevel = filterLevelOverride >= 0 ? Math.Clamp(filterLevelOverride, 0, 63) : FilterLevelForQIndex(qIndex);

        _strideY = img.PaddedWidth + 1;
        _strideC = img.ChromaWidth + 1;
        _recY = new byte[_strideY * (img.PaddedHeight + 1)];
        _recU = new byte[_strideC * (img.ChromaHeight + 1)];
        _recV = new byte[_strideC * (img.ChromaHeight + 1)];
        InitBorder(_recY, _strideY, img.PaddedHeight + 1);
        InitBorder(_recU, _strideC, img.ChromaHeight + 1);
        InitBorder(_recV, _strideC, img.ChromaHeight + 1);

        _aboveY = new byte[4 * img.MbWidth];
        _aboveU = new byte[2 * img.MbWidth];
        _aboveV = new byte[2 * img.MbWidth];
        _aboveY2 = new byte[img.MbWidth];
    }

    /// <summary>
    /// Encodes a tightly-packed RGBA image as a bare VP8 key-frame bitstream.
    /// </summary>
    /// <param name="rgba">Tightly-packed R,G,B,A bytes, row-major, width*height*4 long.</param>
    /// <param name="width">Image width in pixels (1..16383).</param>
    /// <param name="height">Image height in pixels (1..16383).</param>
    /// <param name="quality">Quality 0..100 (higher = better, lower quantization).</param>
    /// <returns>The bare VP8 bitstream (a <c>VP8 </c> chunk payload).</returns>
    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality) =>
        Encode(rgba, width, height, quality, filterLevelOverride: -1);

    /// <summary>Encodes with an explicit loop-filter level (-1 = auto from the quantizer). For tuning.</summary>
    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality, int filterLevelOverride)
    {
        if (width is < 1 or > 16383)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "VP8 width must be in [1, 16383].");
        }

        if (height is < 1 or > 16383)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "VP8 height must be in [1, 16383].");
        }

        Vp8YuvImage img = Vp8Color.FromRgba(rgba, width, height);
        var encoder = new Vp8Encoder(img, QualityToQIndex(quality), filterLevelOverride);
        return encoder.Run(width, height);
    }

    /// <summary>Maps quality 0..100 to a VP8 base quantizer index 0..127 (monotone; tuned later).</summary>
    internal static int QualityToQIndex(int quality)
    {
        int q = Math.Clamp(quality, 0, 100);
        return Math.Clamp((int)Math.Round((100 - q) * 1.27), 0, 127);
    }

    /// <summary>
    /// Derives an in-loop deblocking filter level (0..63) from the quantizer index.
    /// Higher quantization blocks more, so it gets a stronger filter; near-lossless
    /// frames get little or none. The decoder applies the filter (intra prediction
    /// uses pre-filter pixels), so this is signalled in the header.
    /// </summary>
    internal static int FilterLevelForQIndex(int qIndex)
    {
        int level = (qIndex * 3 / 8) - 1;
        return Math.Clamp(level, 0, 63);
    }

    private byte[] Run(int width, int height)
    {
        WriteFrameHeader();

        for (int mbY = 0; mbY < _img.MbHeight; mbY++)
        {
            Array.Clear(_leftY);
            Array.Clear(_leftU);
            Array.Clear(_leftV);
            _leftY2 = 0;
            for (int mbX = 0; mbX < _img.MbWidth; mbX++)
            {
                EncodeMacroblock(mbX, mbY);
            }
        }

        _header.Finish();
        _tokens.Finish();
        return Assemble(width, height);
    }

    private void WriteFrameHeader()
    {
        _header.WriteFlag(false); // color_space = 0
        _header.WriteFlag(false); // clamping_type = 0
        _header.WriteFlag(false); // segmentation_enabled = 0
        _header.WriteFlag(false); // filter_type = 0 (normal loop filter)
        _header.WriteLiteral((uint)_filterLevel, 6); // loop_filter_level
        _header.WriteLiteral(0, 3); // sharpness_level = 0
        _header.WriteFlag(false); // mb_lf_adjustments: loop_filter_adj_enable = 0
        _header.WriteLiteral(0, 2); // log2_nbr_of_dct_partitions = 0

        // quant_indices()
        _header.WriteLiteral((uint)_qIndex, 7); // y_ac_qi (base index)
        _header.WriteFlag(false); // y_dc_delta not present
        _header.WriteFlag(false); // y2_dc_delta not present
        _header.WriteFlag(false); // y2_ac_delta not present
        _header.WriteFlag(false); // uv_dc_delta not present
        _header.WriteFlag(false); // uv_ac_delta not present

        _header.WriteFlag(false); // refresh_entropy_probs = 0 (key frame)

        // token_prob_update(): code "no update" for every coefficient probability.
        ReadOnlySpan<byte> upd = Vp8DefaultProbs.CoeffUpdateProbs;
        for (int i = 0; i < upd.Length; i++)
        {
            _header.WriteBool(upd[i], 0);
        }

        _header.WriteFlag(false); // mb_no_skip_coeff = 0 (every MB codes its residual)
    }

    private void EncodeMacroblock(int mbX, int mbY)
    {
        int bx = mbX * 16;
        int by = mbY * 16;
        int cbx = mbX * 8;
        int cby = mbY * 8;
        bool hasAbove = mbY > 0;
        bool hasLeft = mbX > 0;

        // --- Luma: pick the best whole-block mode, predict, transform, quantize, reconstruct. ---
        Span<int> srcY = stackalloc int[256];
        ExtractBlock(_img.Y, _img.PaddedWidth, bx, by, 16, srcY);

        int yMode = BestMode(_recY, _strideY, bx, by, 16, hasAbove, hasLeft, srcY);
        Span<byte> predY = stackalloc byte[256];
        BuildPrediction(_recY, _strideY, bx, by, 16, yMode, hasAbove, hasLeft, predY);

        Span<int> y2In = stackalloc int[16];
        Span<int> yAcLevels = stackalloc int[256]; // [subblock*16 + coeff]
        Span<int> coeffs = stackalloc int[16];
        Span<int> residual = stackalloc int[16];

        for (int sy = 0; sy < 4; sy++)
        {
            for (int sx = 0; sx < 4; sx++)
            {
                int k = (sy * 4) + sx;
                ExtractResidual(srcY, predY, sx * 4, sy * 4, 16, residual);
                Vp8Transform.ForwardDct(residual, coeffs);
                y2In[k] = coeffs[0];
                for (int j = 1; j < 16; j++)
                {
                    yAcLevels[(k * 16) + j] = Vp8Quant.Quantize(coeffs[j], _q.Y1Ac);
                }
            }
        }

        Span<int> y2Coeffs = stackalloc int[16];
        Span<int> y2Levels = stackalloc int[16];
        Vp8Transform.ForwardWht(y2In, y2Coeffs);
        y2Levels[0] = Vp8Quant.Quantize(y2Coeffs[0], _q.Y2Dc);
        for (int j = 1; j < 16; j++)
        {
            y2Levels[j] = Vp8Quant.Quantize(y2Coeffs[j], _q.Y2Ac);
        }

        // Reconstruct luma DC via the Y2 WHT, then each sub-block.
        Span<int> y2Deq = stackalloc int[16];
        y2Deq[0] = Vp8Quant.Dequantize(y2Levels[0], _q.Y2Dc);
        for (int j = 1; j < 16; j++)
        {
            y2Deq[j] = Vp8Quant.Dequantize(y2Levels[j], _q.Y2Ac);
        }

        Span<int> recDc = stackalloc int[16];
        Vp8Transform.InverseWht(y2Deq, recDc);

        Span<int> recCoeffs = stackalloc int[16];
        Span<int> recResidual = stackalloc int[16];
        for (int sy = 0; sy < 4; sy++)
        {
            for (int sx = 0; sx < 4; sx++)
            {
                int k = (sy * 4) + sx;
                recCoeffs[0] = recDc[k];
                for (int j = 1; j < 16; j++)
                {
                    recCoeffs[j] = Vp8Quant.Dequantize(yAcLevels[(k * 16) + j], _q.Y1Ac);
                }

                Vp8Transform.InverseDct(recCoeffs, recResidual);
                StoreReconstruction(_recY, _strideY, bx + (sx * 4), by + (sy * 4), predY, sx * 4, sy * 4, 16, recResidual);
            }
        }

        // --- Chroma: one mode for U and V. ---
        Span<int> srcU = stackalloc int[64];
        Span<int> srcV = stackalloc int[64];
        ExtractBlock(_img.U, _img.ChromaWidth, cbx, cby, 8, srcU);
        ExtractBlock(_img.V, _img.ChromaWidth, cbx, cby, 8, srcV);

        int uvMode = BestChromaMode(cbx, cby, hasAbove, hasLeft, srcU, srcV);
        Span<byte> predU = stackalloc byte[64];
        Span<byte> predV = stackalloc byte[64];
        BuildPrediction(_recU, _strideC, cbx, cby, 8, uvMode, hasAbove, hasLeft, predU);
        BuildPrediction(_recV, _strideC, cbx, cby, 8, uvMode, hasAbove, hasLeft, predV);

        Span<int> uLevels = stackalloc int[64]; // [subblock*16 + coeff], 4 subblocks
        Span<int> vLevels = stackalloc int[64];
        EncodeChromaPlane(_recU, srcU, predU, cbx, cby, uLevels);
        EncodeChromaPlane(_recV, srcV, predV, cbx, cby, vLevels);

        // --- Entropy: modes to the header partition, residuals to the token partition. ---
        Vp8Tokens.WriteYMode(_header, yMode);
        Vp8Tokens.WriteUvMode(_header, uvMode);
        CodeResiduals(mbX, y2Levels, yAcLevels, uLevels, vLevels);
    }

    private void EncodeChromaPlane(byte[] recPlane, ReadOnlySpan<int> src, ReadOnlySpan<byte> pred, int cbx, int cby, Span<int> levels)
    {
        Span<int> coeffs = stackalloc int[16];
        Span<int> residual = stackalloc int[16];
        Span<int> recCoeffs = stackalloc int[16];
        Span<int> recResidual = stackalloc int[16];

        for (int sy = 0; sy < 2; sy++)
        {
            for (int sx = 0; sx < 2; sx++)
            {
                int k = (sy * 2) + sx;
                ExtractResidual(src, pred, sx * 4, sy * 4, 8, residual);
                Vp8Transform.ForwardDct(residual, coeffs);

                levels[(k * 16) + 0] = Vp8Quant.Quantize(coeffs[0], _q.UvDc);
                for (int j = 1; j < 16; j++)
                {
                    levels[(k * 16) + j] = Vp8Quant.Quantize(coeffs[j], _q.UvAc);
                }

                recCoeffs[0] = Vp8Quant.Dequantize(levels[(k * 16) + 0], _q.UvDc);
                for (int j = 1; j < 16; j++)
                {
                    recCoeffs[j] = Vp8Quant.Dequantize(levels[(k * 16) + j], _q.UvAc);
                }

                Vp8Transform.InverseDct(recCoeffs, recResidual);
                StoreReconstruction(recPlane, _strideC, cbx + (sx * 4), cby + (sy * 4), pred, sx * 4, sy * 4, 8, recResidual);
            }
        }
    }

    private void CodeResiduals(int mbX, ReadOnlySpan<int> y2Levels, ReadOnlySpan<int> yAcLevels, ReadOnlySpan<int> uLevels, ReadOnlySpan<int> vLevels)
    {
        // Y2 block (plane 1).
        int ctxY2 = _aboveY2[mbX] + _leftY2;
        byte nzY2 = (byte)(CodeBlock(plane: 1, y2Levels, firstCoeff: 0, ctxY2) ? 1 : 0);
        _aboveY2[mbX] = nzY2;
        _leftY2 = nzY2;

        // 16 luma AC blocks (plane 0), raster sub-block order, DC lives in Y2.
        for (int sy = 0; sy < 4; sy++)
        {
            for (int sx = 0; sx < 4; sx++)
            {
                int k = (sy * 4) + sx;
                int aIdx = (mbX * 4) + sx;
                int ctx = _aboveY[aIdx] + _leftY[sy];
                byte nz = (byte)(CodeBlock(plane: 0, yAcLevels.Slice(k * 16, 16), firstCoeff: 1, ctx) ? 1 : 0);
                _aboveY[aIdx] = nz;
                _leftY[sy] = nz;
            }
        }

        CodeChromaResiduals(mbX, _aboveU, _leftU, uLevels);
        CodeChromaResiduals(mbX, _aboveV, _leftV, vLevels);
    }

    private void CodeChromaResiduals(int mbX, byte[] above, byte[] left, ReadOnlySpan<int> levels)
    {
        for (int sy = 0; sy < 2; sy++)
        {
            for (int sx = 0; sx < 2; sx++)
            {
                int k = (sy * 2) + sx;
                int aIdx = (mbX * 2) + sx;
                int ctx = above[aIdx] + left[sy];
                byte nz = (byte)(CodeBlock(plane: 2, levels.Slice(k * 16, 16), firstCoeff: 0, ctx) ? 1 : 0);
                above[aIdx] = nz;
                left[sy] = nz;
            }
        }
    }

    /// <summary>Codes one transform block's coefficients (RFC 6386 §13.3). Returns whether any were non-zero.</summary>
    private bool CodeBlock(int plane, ReadOnlySpan<int> levels, int firstCoeff, int ctx)
    {
        ReadOnlySpan<byte> zigzag = Vp8Tokens.ZigZag;
        ReadOnlySpan<byte> bands = Vp8Tokens.CoeffBands;
        ReadOnlySpan<byte> defaults = Vp8DefaultProbs.DefaultCoeffProbs;

        int last = -1;
        for (int i = firstCoeff; i < 16; i++)
        {
            if (levels[zigzag[i]] != 0)
            {
                last = i;
            }
        }

        bool skipEob = false;
        int curCtx = ctx;
        for (int i = firstCoeff; i < 16; i++)
        {
            ReadOnlySpan<byte> probs = defaults.Slice(Vp8DefaultProbs.Index(plane, bands[i], curCtx), 11);
            if (i > last)
            {
                Vp8Tokens.WriteCoeffToken(_tokens, probs, Vp8Tokens.DctEob, skipEob);
                break;
            }

            int level = levels[zigzag[i]];
            int abs = level < 0 ? -level : level;
            int token = Vp8Tokens.ClassifyToken(abs);
            Vp8Tokens.WriteCoeffToken(_tokens, probs, token, skipEob);

            if (token == Vp8Tokens.Dct0)
            {
                curCtx = 0;
                skipEob = true;
                continue;
            }

            if (token >= Vp8Tokens.DctCat1)
            {
                int catIdx = token - Vp8Tokens.DctCat1;
                int extra = abs - Vp8Tokens.CategoryBase[catIdx];
                int nbits = Vp8Tokens.CategoryExtraBits[catIdx];
                byte[] cp = Vp8Tokens.CategoryProbs[catIdx];
                for (int j = 0; j < nbits; j++)
                {
                    int bit = (extra >> (nbits - 1 - j)) & 1;
                    _tokens.WriteBool(cp[j], bit);
                }
            }

            _tokens.WriteBool(128, level < 0 ? 1 : 0); // sign
            curCtx = abs == 1 ? 1 : 2;
            skipEob = false;
        }

        return last >= 0;
    }

    private int BestMode(byte[] recPlane, int stride, int bx, int by, int size, bool hasAbove, bool hasLeft, ReadOnlySpan<int> src)
    {
        Span<byte> pred = stackalloc byte[size * size];
        int bestMode = 0;
        long bestSse = long.MaxValue;
        for (int mode = 0; mode < 4; mode++)
        {
            BuildPrediction(recPlane, stride, bx, by, size, mode, hasAbove, hasLeft, pred);
            long sse = Sse(src, pred);
            if (sse < bestSse)
            {
                bestSse = sse;
                bestMode = mode;
            }
        }

        return bestMode;
    }

    private int BestChromaMode(int cbx, int cby, bool hasAbove, bool hasLeft, ReadOnlySpan<int> srcU, ReadOnlySpan<int> srcV)
    {
        Span<byte> predU = stackalloc byte[64];
        Span<byte> predV = stackalloc byte[64];
        int bestMode = 0;
        long bestSse = long.MaxValue;
        for (int mode = 0; mode < 4; mode++)
        {
            BuildPrediction(_recU, _strideC, cbx, cby, 8, mode, hasAbove, hasLeft, predU);
            BuildPrediction(_recV, _strideC, cbx, cby, 8, mode, hasAbove, hasLeft, predV);
            long sse = Sse(srcU, predU) + Sse(srcV, predV);
            if (sse < bestSse)
            {
                bestSse = sse;
                bestMode = mode;
            }
        }

        return bestMode;
    }

    private static void BuildPrediction(byte[] recPlane, int stride, int bx, int by, int size, int mode, bool hasAbove, bool hasLeft, Span<byte> output)
    {
        Span<byte> above = stackalloc byte[16];
        Span<byte> left = stackalloc byte[16];

        // Stored at (y+1, x+1); the border row/col give decoder-correct edge values.
        int topRow = by * stride;          // storage row for pixel y = by-1
        for (int i = 0; i < size; i++)
        {
            above[i] = recPlane[topRow + bx + 1 + i];
        }

        for (int i = 0; i < size; i++)
        {
            left[i] = recPlane[((by + 1 + i) * stride) + bx];
        }

        int corner = recPlane[topRow + bx];
        Vp8Predict.Predict((Vp8IntraMode)mode, size, above[..size], left[..size], corner, hasAbove, hasLeft, output);
    }

    private static void StoreReconstruction(byte[] recPlane, int stride, int px, int py, ReadOnlySpan<byte> pred, int localX, int localY, int predStride, ReadOnlySpan<int> residual)
    {
        for (int cy = 0; cy < 4; cy++)
        {
            int predRow = (localY + cy) * predStride;
            int recRow = ((py + cy + 1) * stride) + px + 1;
            for (int cx = 0; cx < 4; cx++)
            {
                int v = pred[predRow + localX + cx] + residual[(cy * 4) + cx];
                recPlane[recRow + cx] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
            }
        }
    }

    private static void ExtractBlock(byte[] plane, int planeStride, int bx, int by, int size, Span<int> output)
    {
        for (int y = 0; y < size; y++)
        {
            int row = (by + y) * planeStride;
            for (int x = 0; x < size; x++)
            {
                output[(y * size) + x] = plane[row + bx + x];
            }
        }
    }

    private static void ExtractResidual(ReadOnlySpan<int> src, ReadOnlySpan<byte> pred, int localX, int localY, int blockStride, Span<int> residual)
    {
        for (int cy = 0; cy < 4; cy++)
        {
            int row = (localY + cy) * blockStride;
            for (int cx = 0; cx < 4; cx++)
            {
                int idx = row + localX + cx;
                residual[(cy * 4) + cx] = src[idx] - pred[idx];
            }
        }
    }

    private static long Sse(ReadOnlySpan<int> src, ReadOnlySpan<byte> pred)
    {
        long sse = 0;
        for (int i = 0; i < src.Length; i++)
        {
            int d = src[i] - pred[i];
            sse += (long)d * d;
        }

        return sse;
    }

    private static void InitBorder(byte[] plane, int stride, int rows)
    {
        for (int x = 0; x < stride; x++)
        {
            plane[x] = 127; // top border row (and the top-left corner)
        }

        for (int y = 1; y < rows; y++)
        {
            plane[y * stride] = 129; // left border column
        }
    }

    private byte[] Assemble(int width, int height)
    {
        int firstPartSize = _header.Length;
        uint tag = 0u                       // key_frame = 0
            | (0u << 1)                     // version = 0
            | (1u << 4)                     // show_frame = 1
            | ((uint)firstPartSize << 5);   // first partition size (19 bits)

        int total = 3 + 7 + _header.Length + _tokens.Length;
        var result = new byte[total];
        result[0] = (byte)(tag & 0xFF);
        result[1] = (byte)((tag >> 8) & 0xFF);
        result[2] = (byte)((tag >> 16) & 0xFF);

        result[3] = 0x9D;
        result[4] = 0x01;
        result[5] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8, 2), (ushort)height);

        _header.WrittenBytes.CopyTo(result.AsSpan(10));
        _tokens.WrittenBytes.CopyTo(result.AsSpan(10 + _header.Length));
        return result;
    }
}
