// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room VP8 lossy (key-frame, intra-only) encoder written
// from RFC 6386. It predicts, forward-transforms, quantizes, reconstructs (exactly
// as the decoder will) and entropy-codes each macroblock, then assembles the frame.
// Per macroblock it makes a rate-distortion choice between the four whole-block intra
// modes (with a Y2 WHT block) and B_PRED (16 independent 4x4 sub-block modes, no Y2);
// the quality->quantizer map is calibrated to libwebp. It then trellis (rate-distortion)
// quantizes the chosen mode and splits the frame into up to four activity-based segments
// with per-segment quantizers. Scope: in-loop deblocking filter signalled with defaults,
// default token probabilities (no per-frame update), one DCT partition, no per-macroblock
// skip flag. libwebp / dwebp / ImageSharp are black-box oracles only. See LICENSE.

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

    // Segmentation (RFC 6386 §9.3, §10): up to 4 segments with per-segment base-quantizer
    // deltas. The MB->segment map is derived from luma activity (smoother MBs quantized
    // finer, busier ones coarser). When disabled, every MB uses segment 0 = the base.
    private readonly bool _useSegmentation;
    private readonly byte[] _segmentId;            // one per macroblock, raster order
    private readonly Vp8Quant[] _segQuant = new Vp8Quant[4];
    private readonly int[] _segQIndex = new int[4]; // absolute base-qindex per segment (clamped)
    private readonly byte[] _segTreeProbs = new byte[3];
    private Vp8Quant _qCur;                         // the current macroblock's quantizer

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

    // B_PRED sub-block mode contexts (RFC 6386 §11.3): the above row spans the frame
    // (4 sub-block columns per macroblock), the left column is reset each macroblock row.
    // Both default to B_DC_PRED (= 0), which the zero-initialised arrays already provide.
    private readonly byte[] _aboveBMode;
    private readonly byte[] _leftBMode = new byte[4];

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
        _aboveBMode = new byte[4 * img.MbWidth];

        _segmentId = new byte[img.MbWidth * img.MbHeight];
        _qCur = _q;
        _useSegmentation = AnalyzeSegments();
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

    /// <summary>
    /// Maps quality 0..100 to a VP8 base quantizer index 0..127. Calibrated to libwebp:
    /// the closed form below reproduces, exactly for every quality 0..100, the
    /// <c>Base Q</c> (<c>y_ac_qi</c>) that a single-segment <c>cwebp -segments 1 -sns 0</c>
    /// writes — verified as a black-box oracle (cwebp output parsed with webpinfo), never
    /// from libwebp source. A two-segment power law (gentle 2/3 slope below quality 0.75,
    /// steeper 2c-1 above) under a cube-root compression curve. The base index is an
    /// encoder choice, so this is a quality decision, not a correctness requirement.
    /// </summary>
    internal static int QualityToQIndex(int quality)
    {
        double c = Math.Clamp(quality, 0, 100) / 100.0;
        double linearC = c < 0.75 ? c * (2.0 / 3.0) : (2.0 * c) - 1.0;
        double compression = Math.Pow(linearC, 1.0 / 3.0);
        return Math.Clamp((int)(127.0 * (1.0 - compression)), 0, 127);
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

    // Spread (in base-qindex points) between the smoothest and busiest segment quantizers.
    // An encoder choice: smooth regions show artifacts, so quantize them finer; busy regions
    // mask them, so quantize coarser. Tuned black-box vs cwebp.
    private const int SegmentDeltaMax = 12;

    /// <summary>
    /// Assigns each macroblock to one of four segments by luma activity (variance) quartile and
    /// derives the per-segment quantizer deltas and segment-tree probabilities. Returns false
    /// (segmentation disabled, single base quantizer) when there are too few macroblocks or the
    /// image is too flat to benefit. An encoder-side analysis; the bitstream format is RFC §9.3/§10.
    /// </summary>
    private bool AnalyzeSegments()
    {
        for (int i = 0; i < 4; i++)
        {
            _segQIndex[i] = _qIndex;
            _segQuant[i] = _q;
        }

        int mbW = _img.MbWidth;
        int mbCount = mbW * _img.MbHeight;
        if (mbCount < 4)
        {
            return false;
        }

        var activity = new int[mbCount];
        Span<int> block = stackalloc int[256];
        for (int mbY = 0; mbY < _img.MbHeight; mbY++)
        {
            for (int mbX = 0; mbX < mbW; mbX++)
            {
                ExtractBlock(_img.Y, _img.PaddedWidth, mbX * 16, mbY * 16, 16, block);
                long sum = 0;
                for (int i = 0; i < 256; i++)
                {
                    sum += block[i];
                }

                int mean = (int)(sum / 256);
                long variance = 0;
                for (int i = 0; i < 256; i++)
                {
                    int d = block[i] - mean;
                    variance += (long)d * d;
                }

                activity[(mbY * mbW) + mbX] = (int)(variance / 256);
            }
        }

        int[] sorted = (int[])activity.Clone();
        Array.Sort(sorted);
        int t1 = sorted[mbCount / 4];
        int t2 = sorted[mbCount / 2];
        int t3 = sorted[(3 * mbCount) / 4];
        if (t1 == t3)
        {
            return false; // too flat: a 4-way split would be degenerate
        }

        Span<int> counts = stackalloc int[4];
        for (int m = 0; m < mbCount; m++)
        {
            int a = activity[m];
            int seg = a <= t1 ? 0 : a <= t2 ? 1 : a <= t3 ? 2 : 3;
            _segmentId[m] = (byte)seg;
            counts[seg]++;
        }

        // Spread scales with the base quantizer: a fixed delta would, at high quality (small
        // base), drive the finest segment to qindex 0 (a near-lossless bit explosion) and
        // over-coarsen the busiest. Keep it proportional and bounded.
        int spread = Math.Clamp((_qIndex * SegmentDeltaMax) / 64, 2, SegmentDeltaMax);
        Span<int> raw = stackalloc int[4] { 0, spread / 3, (2 * spread) / 3, spread };
        for (int i = 0; i < 4; i++)
        {
            int qi = Math.Clamp(_qIndex + raw[i], 0, 127);
            _segQIndex[i] = qi;
            _segQuant[i] = Vp8Quant.ForBaseIndex(qi);
        }

        int n01 = counts[0] + counts[1];
        int n23 = counts[2] + counts[3];
        _segTreeProbs[0] = SegmentProb(n01, mbCount);
        _segTreeProbs[1] = SegmentProb(counts[0], n01);
        _segTreeProbs[2] = SegmentProb(counts[2], n23);
        return true;
    }

    // Probability (out of 256, clamped to [1,255]) that the segment-tree bit is 0.
    private static byte SegmentProb(int zeros, int total)
        => total == 0 ? (byte)128 : (byte)Math.Clamp((int)Math.Round(256.0 * zeros / total), 1, 255);

    private byte[] Run(int width, int height)
    {
        WriteFrameHeader();

        for (int mbY = 0; mbY < _img.MbHeight; mbY++)
        {
            Array.Clear(_leftY);
            Array.Clear(_leftU);
            Array.Clear(_leftV);
            Array.Clear(_leftBMode);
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
        _header.WriteFlag(_useSegmentation); // segmentation_enabled
        if (_useSegmentation)
        {
            WriteSegmentationHeader();
        }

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

    /// <summary>Writes update_segmentation() (RFC 6386 §9.3 / §19.2): absolute-mode per-segment
    /// quantizers and the segment-map tree probabilities. Loop-filter values are left at default.
    /// Absolute mode (segment_feature_mode = 1) matches libwebp's own output, which the test
    /// oracle (ImageSharp 2.1.x) decodes; delta mode is equally valid per RFC but ImageSharp
    /// mis-decodes it (dwebp accepts both).</summary>
    private void WriteSegmentationHeader()
    {
        _header.WriteFlag(true); // update_mb_segmentation_map = 1
        _header.WriteFlag(true); // update_segment_feature_data = 1
        _header.WriteFlag(true); // segment_feature_mode = 1 (absolute)

        for (int i = 0; i < 4; i++) // per-segment absolute quantizer (L(7) value + sign, always >= 0)
        {
            _header.WriteFlag(true);
            _header.WriteSignedLiteral(_segQIndex[i], 7);
        }

        for (int i = 0; i < 4; i++) // per-segment loop-filter update: none
        {
            _header.WriteFlag(false);
        }

        for (int i = 0; i < 3; i++) // mb_segment_tree_probs
        {
            _header.WriteFlag(true);
            _header.WriteLiteral(_segTreeProbs[i], 8);
        }
    }

    // Keyframe luma mode index for B_PRED (the -4 leaf of KfYModeTree).
    private const int BPredYMode = 4;

    // 16x16 luma mode -> derived constant sub-block mode for the B_PRED context of
    // ensuing macroblocks (RFC 6386 §11.3): DC->B_DC, V->B_VE, H->B_HE, TM->B_TM.
    private static ReadOnlySpan<byte> YModeToBMode => [0, 2, 3, 1];

    private void EncodeMacroblock(int mbX, int mbY)
    {
        int bx = mbX * 16;
        int by = mbY * 16;
        int cbx = mbX * 8;
        int cby = mbY * 8;
        bool hasAbove = mbY > 0;
        bool hasLeft = mbX > 0;

        // Select this macroblock's segment quantizer; all subsequent quant/reconstruct use it.
        int segId = _useSegmentation ? _segmentId[(mbY * _img.MbWidth) + mbX] : 0;
        _qCur = _segQuant[segId];

        // --- Luma: rate-distortion choice between the best whole-block mode and B_PRED. ---
        Span<int> srcY = stackalloc int[256];
        ExtractBlock(_img.Y, _img.PaddedWidth, bx, by, 16, srcY);

        // Candidate 1: best 16x16 whole-block mode (luma DC hoisted into a Y2 WHT block).
        Span<int> y2Levels = stackalloc int[16];
        Span<int> yAcLevels = stackalloc int[256]; // plane 0: [subblock*16 + coeff], DC unused
        Span<byte> recon16 = stackalloc byte[256];
        int yMode = BestLumaModeRd(srcY, bx, by, hasAbove, hasLeft, mbX, y2Levels, yAcLevels, recon16, out double cost16);

        // Candidate 2: B_PRED (16 independent 4x4 sub-block modes, no Y2, plane-3 luma).
        Span<int> bLevels = stackalloc int[256]; // plane 3: [subblock*16 + coeff], DC at 0
        Span<byte> reconB = stackalloc byte[256];
        Span<byte> subModes = stackalloc byte[16];
        double costB = BestBPredRd(srcY, bx, by, mbX, bLevels, reconB, subModes);

        // Mode decisions above use round-to-nearest quantization for a fast, fair comparison.
        // The chosen luma mode is then finalized with trellis-refined levels (§6.5) so the coded
        // levels and the committed reconstruction match; B_PRED is already trellis-refined inline.
        bool useBPred = costB < cost16;
        if (!useBPred)
        {
            Span<byte> predY = stackalloc byte[256];
            BuildPrediction(_recY, _strideY, bx, by, 16, yMode, hasAbove, hasLeft, predY);
            TransformQuantReconstructLuma(srcY, predY, y2Levels, yAcLevels, recon16, mbX, trellis: true);
        }

        CommitBlockToPlane(_recY, _strideY, bx, by, useBPred ? reconB : recon16, 16);

        // --- Chroma: one rate-distortion choice shared by U and V (independent of luma). ---
        Span<int> srcU = stackalloc int[64];
        Span<int> srcV = stackalloc int[64];
        ExtractBlock(_img.U, _img.ChromaWidth, cbx, cby, 8, srcU);
        ExtractBlock(_img.V, _img.ChromaWidth, cbx, cby, 8, srcV);

        Span<int> uLevels = stackalloc int[64]; // [subblock*16 + coeff], 4 subblocks
        Span<int> vLevels = stackalloc int[64];
        Span<byte> reconU = stackalloc byte[64];
        Span<byte> reconV = stackalloc byte[64];
        int uvMode = BestChromaModeRd(cbx, cby, hasAbove, hasLeft, mbX, srcU, srcV, uLevels, vLevels, reconU, reconV);

        // Finalize chroma with trellis-refined levels.
        Span<byte> predU = stackalloc byte[64];
        Span<byte> predV = stackalloc byte[64];
        BuildPrediction(_recU, _strideC, cbx, cby, 8, uvMode, hasAbove, hasLeft, predU);
        BuildPrediction(_recV, _strideC, cbx, cby, 8, uvMode, hasAbove, hasLeft, predV);
        TransformQuantReconstructChroma(srcU, predU, uLevels, reconU, _aboveU, _leftU, mbX, trellis: true);
        TransformQuantReconstructChroma(srcV, predV, vLevels, reconV, _aboveV, _leftV, mbX, trellis: true);
        CommitBlockToPlane(_recU, _strideC, cbx, cby, reconU, 8);
        CommitBlockToPlane(_recV, _strideC, cbx, cby, reconV, 8);

        // --- Entropy: modes to the header partition, residuals to the token partition. ---
        // segment_id is the first field of the macroblock header (RFC §19.3), before the modes.
        if (_useSegmentation)
        {
            Vp8Tokens.WriteSegmentId(_header, segId, _segTreeProbs);
        }

        if (useBPred)
        {
            Vp8Tokens.WriteYMode(_header, BPredYMode);
            WriteSubBlockModes(mbX, subModes);
            Vp8Tokens.WriteUvMode(_header, uvMode);
            CodeResidualsBPred(mbX, bLevels, uLevels, vLevels);
            for (int sx = 0; sx < 4; sx++)
            {
                _aboveBMode[(mbX * 4) + sx] = subModes[12 + sx]; // bottom row -> above context
            }

            for (int sy = 0; sy < 4; sy++)
            {
                _leftBMode[sy] = subModes[(sy * 4) + 3];         // right column -> left context
            }
        }
        else
        {
            Vp8Tokens.WriteYMode(_header, yMode);
            Vp8Tokens.WriteUvMode(_header, uvMode);
            CodeResiduals(mbX, y2Levels, yAcLevels, uLevels, vLevels);
            byte derived = YModeToBMode[yMode];
            for (int sx = 0; sx < 4; sx++)
            {
                _aboveBMode[(mbX * 4) + sx] = derived;
            }

            for (int sy = 0; sy < 4; sy++)
            {
                _leftBMode[sy] = derived;
            }
        }
    }

    /// <summary>Writes the 16 keyframe sub-block modes for a B_PRED macroblock (RFC §11.3 context).</summary>
    private void WriteSubBlockModes(int mbX, ReadOnlySpan<byte> subModes)
    {
        for (int sy = 0; sy < 4; sy++)
        {
            for (int sx = 0; sx < 4; sx++)
            {
                int k = (sy * 4) + sx;
                int aboveMode = sy > 0 ? subModes[k - 4] : _aboveBMode[(mbX * 4) + sx];
                int leftMode = sx > 0 ? subModes[k - 1] : _leftBMode[sy];
                Vp8Tokens.WriteBMode(_header, aboveMode, leftMode, subModes[k]);
            }
        }
    }

    // Rate-distortion lambda for a quantizer step. The mode decision minimises
    // D + lambda * R (reconstruction SSE + estimated token bits). Higher quantization
    // (larger step) raises lambda so rate is weighted more, matching the intuition that
    // a bit buys more distortion reduction when coefficients are coarse. The base index
    // and mode are encoder choices, so the constant is a tunable quality decision.
    // Empirically tuned: a quality/size sweep across gradient, photo, and edge content
    // showed pure distortion (scale 0) wastes ~15-30% of the bitrate for <0.25 dB, while
    // any scale in [0.01, 0.05] sits in a flat rate-distortion optimum. 0.02 is the robust
    // midpoint. lambda grows as step^2 so coarser quantization weights rate more.
    private const double RdLambdaScale = 0.02;

    private static double RdLambda(int step) => RdLambdaScale * step * step;

    private static double TrellisLambda(int step) => TrellisLambdaScale * step * step;

    /// <summary>
    /// Picks the luma whole-block mode minimising D + lambda*R, filling the chosen mode's
    /// Y2/AC levels and its 16x16 reconstruction (block-raster) for the caller to commit.
    /// </summary>
    private int BestLumaModeRd(ReadOnlySpan<int> srcY, int bx, int by, bool hasAbove, bool hasLeft, int mbX, Span<int> bestY2Levels, Span<int> bestYAcLevels, Span<byte> bestReconY, out double bestCost)
    {
        Span<byte> predY = stackalloc byte[256];
        Span<int> y2Levels = stackalloc int[16];
        Span<int> yAcLevels = stackalloc int[256];
        Span<byte> reconY = stackalloc byte[256];

        int bestMode = 0;
        bestCost = double.MaxValue;
        double lambda = RdLambda(_qCur.Y1Ac);
        for (int mode = 0; mode < 4; mode++)
        {
            BuildPrediction(_recY, _strideY, bx, by, 16, mode, hasAbove, hasLeft, predY);
            TransformQuantReconstructLuma(srcY, predY, y2Levels, yAcLevels, reconY, mbX, trellis: false);
            double dist = Sse(srcY, reconY);
            double rate = LumaRate(y2Levels, yAcLevels, mbX) + Vp8Tokens.YModeCost(mode);
            double cost = dist + (lambda * rate);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestMode = mode;
                y2Levels.CopyTo(bestY2Levels);
                yAcLevels.CopyTo(bestYAcLevels);
                reconY.CopyTo(bestReconY);
            }
        }

        return bestMode;
    }

    /// <summary>
    /// Picks the chroma mode (shared by U and V) minimising D + lambda*R, filling both
    /// planes' levels and reconstructions (block-raster) for the caller to commit.
    /// </summary>
    private int BestChromaModeRd(int cbx, int cby, bool hasAbove, bool hasLeft, int mbX, ReadOnlySpan<int> srcU, ReadOnlySpan<int> srcV, Span<int> bestULevels, Span<int> bestVLevels, Span<byte> bestReconU, Span<byte> bestReconV)
    {
        Span<byte> predU = stackalloc byte[64];
        Span<byte> predV = stackalloc byte[64];
        Span<int> uLevels = stackalloc int[64];
        Span<int> vLevels = stackalloc int[64];
        Span<byte> reconU = stackalloc byte[64];
        Span<byte> reconV = stackalloc byte[64];

        int bestMode = 0;
        double bestCost = double.MaxValue;
        double lambda = RdLambda(_qCur.UvAc);
        for (int mode = 0; mode < 4; mode++)
        {
            BuildPrediction(_recU, _strideC, cbx, cby, 8, mode, hasAbove, hasLeft, predU);
            BuildPrediction(_recV, _strideC, cbx, cby, 8, mode, hasAbove, hasLeft, predV);
            TransformQuantReconstructChroma(srcU, predU, uLevels, reconU, _aboveU, _leftU, mbX, trellis: false);
            TransformQuantReconstructChroma(srcV, predV, vLevels, reconV, _aboveV, _leftV, mbX, trellis: false);
            double dist = Sse(srcU, reconU) + Sse(srcV, reconV);
            double rate = ChromaPlaneRate(uLevels, mbX, _aboveU, _leftU)
                + ChromaPlaneRate(vLevels, mbX, _aboveV, _leftV)
                + Vp8Tokens.UvModeCost(mode);
            double cost = dist + (lambda * rate);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestMode = mode;
                uLevels.CopyTo(bestULevels);
                vLevels.CopyTo(bestVLevels);
                reconU.CopyTo(bestReconU);
                reconV.CopyTo(bestReconV);
            }
        }

        return bestMode;
    }

    /// <summary>
    /// Evaluates B_PRED: each of the 16 luma 4x4 sub-blocks is predicted from its
    /// already-reconstructed neighbours (serial, raster order), the best sub-block mode is
    /// chosen by D + lambda*R, and the sub-block is reconstructed before the next is
    /// predicted. Fills <paramref name="bLevels"/> (plane-3 luma levels, DC included),
    /// <paramref name="reconB"/> (16x16 reconstruction), and <paramref name="subModes"/>
    /// (the 16 chosen modes), and returns the total macroblock rate-distortion cost.
    /// </summary>
    private double BestBPredRd(ReadOnlySpan<int> srcY, int bx, int by, int mbX, Span<int> bLevels, Span<byte> reconB, Span<byte> subModes)
    {
        Span<byte> topRow = stackalloc byte[21];
        BuildBPredTopRow(bx, by, mbX, topRow);

        double lambda = RdLambda(_qCur.Y1Ac);
        double distTotal = 0;
        double rateTotal = 0; // sub-block mode signalling + residual token bits

        Span<byte> a = stackalloc byte[8];
        Span<byte> l = stackalloc byte[4];
        Span<int> src4 = stackalloc int[16];
        Span<int> residual = stackalloc int[16];
        Span<int> coeffs = stackalloc int[16];
        Span<int> levels = stackalloc int[16];
        Span<int> deq = stackalloc int[16];
        Span<int> recRes = stackalloc int[16];
        Span<byte> pred = stackalloc byte[16];
        Span<byte> recon = stackalloc byte[16];
        Span<byte> nzGrid = stackalloc byte[16];

        for (int sy = 0; sy < 4; sy++)
        {
            for (int sx = 0; sx < 4; sx++)
            {
                int k = (sy * 4) + sx;
                GatherSubBlockNeighbors(sx, sy, by, mbX, topRow, reconB, a, out byte p, l);

                for (int r = 0; r < 4; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        src4[(r * 4) + c] = srcY[((sy * 4) + r) * 16 + (sx * 4) + c];
                    }
                }

                int aboveMode = sy > 0 ? subModes[k - 4] : _aboveBMode[(mbX * 4) + sx];
                int leftMode = sx > 0 ? subModes[k - 1] : _leftBMode[sy];
                int ctxSb = (sy > 0 ? nzGrid[k - 4] : _aboveY[(mbX * 4) + sx])
                    + (sx > 0 ? nzGrid[k - 1] : _leftY[sy]);

                int bestMode = 0;
                double bestCost = double.MaxValue;
                double bestDist = 0;
                double bestRate = 0;
                for (int m = 0; m < Vp8Predict.NumSubModes; m++)
                {
                    Vp8Predict.PredictSubBlock((Vp8Predict.Vp8SubMode)m, a, p, l, pred);
                    for (int i = 0; i < 16; i++)
                    {
                        residual[i] = src4[i] - pred[i];
                    }

                    Vp8Transform.ForwardDct(residual, coeffs);
                    levels[0] = Vp8Quant.Quantize(coeffs[0], _qCur.Y1Dc);
                    for (int j = 1; j < 16; j++)
                    {
                        levels[j] = Vp8Quant.Quantize(coeffs[j], _qCur.Y1Ac);
                    }

                    deq[0] = Vp8Quant.Dequantize(levels[0], _qCur.Y1Dc);
                    for (int j = 1; j < 16; j++)
                    {
                        deq[j] = Vp8Quant.Dequantize(levels[j], _qCur.Y1Ac);
                    }

                    Vp8Transform.InverseDct(deq, recRes);
                    long dist = 0;
                    for (int i = 0; i < 16; i++)
                    {
                        int v = pred[i] + recRes[i];
                        v = v < 0 ? 0 : v > 255 ? 255 : v;
                        recon[i] = (byte)v;
                        int e = src4[i] - v;
                        dist += (long)e * e;
                    }

                    double rate = Vp8Tokens.BModeCost(aboveMode, leftMode, m)
                        + BlockTokenCost(plane: 3, levels, firstCoeff: 0, ctxSb);
                    double cost = dist + (lambda * rate);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestMode = m;
                        bestDist = dist;
                        bestRate = rate;
                    }
                }

                // Finalize the winning sub-block with trellis-refined levels (§6.5). Reconstructing
                // from the same levels we code keeps the next sub-block's prediction decoder-exact.
                Vp8Predict.PredictSubBlock((Vp8Predict.Vp8SubMode)bestMode, a, p, l, pred);
                for (int i = 0; i < 16; i++)
                {
                    residual[i] = src4[i] - pred[i];
                }

                Vp8Transform.ForwardDct(residual, coeffs);
                levels[0] = Vp8Quant.Quantize(coeffs[0], _qCur.Y1Dc);
                for (int j = 1; j < 16; j++)
                {
                    levels[j] = Vp8Quant.Quantize(coeffs[j], _qCur.Y1Ac);
                }

                TrellisRefine(levels, coeffs, plane: 3, firstCoeff: 0, ctxSb, _qCur.Y1Dc, _qCur.Y1Ac, TrellisLambda(_qCur.Y1Ac));

                deq[0] = Vp8Quant.Dequantize(levels[0], _qCur.Y1Dc);
                for (int j = 1; j < 16; j++)
                {
                    deq[j] = Vp8Quant.Dequantize(levels[j], _qCur.Y1Ac);
                }

                Vp8Transform.InverseDct(deq, recRes);

                subModes[k] = (byte)bestMode;
                bool anyNz = false;
                for (int i = 0; i < 16; i++)
                {
                    bLevels[(k * 16) + i] = levels[i];
                    if (levels[i] != 0)
                    {
                        anyNz = true;
                    }
                }

                nzGrid[k] = (byte)(anyNz ? 1 : 0);
                for (int r = 0; r < 4; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        int v = pred[(r * 4) + c] + recRes[(r * 4) + c];
                        reconB[((sy * 4) + r) * 16 + (sx * 4) + c] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                    }
                }

                distTotal += bestDist;
                rateTotal += bestRate;
            }
        }

        return distTotal + (lambda * (rateTotal + Vp8Tokens.YModeCost(BPredYMode)));
    }

    /// <summary>
    /// Builds the 21 reconstructed pixels above a macroblock for B_PRED: the above-left
    /// corner (index 0), the 16 pixels directly above (1..16), and the 4 above-and-right
    /// "extra" pixels (17..20). The extra pixels use the macroblock's (-1,16..19) position,
    /// replicated from (-1,15) for the rightmost macroblock and 127 on the top row (RFC §12.3).
    /// </summary>
    private void BuildBPredTopRow(int bx, int by, int mbX, Span<byte> topRow)
    {
        int rowBase = by * _strideY; // storage row for pixel y = by - 1 (border row when by == 0)
        topRow[0] = _recY[rowBase + bx];
        for (int c = 0; c < 16; c++)
        {
            topRow[1 + c] = _recY[rowBase + bx + 1 + c];
        }

        if (by == 0)
        {
            topRow[17] = topRow[18] = topRow[19] = topRow[20] = 127;
        }
        else if (mbX == _img.MbWidth - 1)
        {
            byte rep = topRow[16]; // the (-1, 15) pixel
            topRow[17] = topRow[18] = topRow[19] = topRow[20] = rep;
        }
        else
        {
            for (int i = 0; i < 4; i++)
            {
                topRow[17 + i] = _recY[rowBase + bx + 17 + i];
            }
        }
    }

    /// <summary>
    /// Gathers a 4x4 sub-block's prediction neighbours: the 8-pixel above row (4 above + 4
    /// above-right) in <paramref name="a"/>, the corner <paramref name="p"/>, and the
    /// 4-pixel left column in <paramref name="l"/>. Reads already-reconstructed pixels from
    /// <paramref name="reconB"/> (current macroblock) or the bordered plane / top row
    /// (neighbours). Right-edge sub-blocks (sx == 3) always take the macroblock's above-right.
    /// </summary>
    private void GatherSubBlockNeighbors(int sx, int sy, int by, int mbX, ReadOnlySpan<byte> topRow, ReadOnlySpan<byte> reconB, Span<byte> a, out byte p, Span<byte> l)
    {
        int bx = mbX * 16;

        if (sy == 0)
        {
            for (int c = 0; c < 4; c++)
            {
                a[c] = topRow[1 + (sx * 4) + c];
            }

            if (sx == 3)
            {
                for (int i = 0; i < 4; i++)
                {
                    a[4 + i] = topRow[17 + i];
                }
            }
            else
            {
                for (int i = 0; i < 4; i++)
                {
                    a[4 + i] = topRow[1 + ((sx + 1) * 4) + i];
                }
            }

            p = sx == 0 ? topRow[0] : topRow[sx * 4];
        }
        else
        {
            int aboveRow = ((sy * 4) - 1) * 16;
            for (int c = 0; c < 4; c++)
            {
                a[c] = reconB[aboveRow + (sx * 4) + c];
            }

            if (sx == 3)
            {
                for (int i = 0; i < 4; i++)
                {
                    a[4 + i] = topRow[17 + i];
                }
            }
            else
            {
                for (int i = 0; i < 4; i++)
                {
                    a[4 + i] = reconB[aboveRow + ((sx + 1) * 4) + i];
                }
            }

            p = sx == 0 ? _recY[((by + (sy * 4)) * _strideY) + bx] : reconB[aboveRow + (sx * 4) - 1];
        }

        if (sx == 0)
        {
            for (int r = 0; r < 4; r++)
            {
                l[r] = _recY[((by + (sy * 4) + r + 1) * _strideY) + bx];
            }
        }
        else
        {
            for (int r = 0; r < 4; r++)
            {
                l[r] = reconB[(((sy * 4) + r) * 16) + (sx * 4) - 1];
            }
        }
    }

    /// <summary>Codes the residuals of a B_PRED macroblock: 16 plane-3 luma blocks (no Y2) + chroma.</summary>
    private void CodeResidualsBPred(int mbX, ReadOnlySpan<int> bLevels, ReadOnlySpan<int> uLevels, ReadOnlySpan<int> vLevels)
    {
        // No Y2 block: per RFC §13.3 the Y2 above/left context is left untouched, so it
        // carries the value from the most recent macroblock in this column/row that had Y2.
        for (int sy = 0; sy < 4; sy++)
        {
            for (int sx = 0; sx < 4; sx++)
            {
                int k = (sy * 4) + sx;
                int aIdx = (mbX * 4) + sx;
                int ctx = _aboveY[aIdx] + _leftY[sy];
                byte nz = (byte)(CodeBlock(plane: 3, bLevels.Slice(k * 16, 16), firstCoeff: 0, ctx) ? 1 : 0);
                _aboveY[aIdx] = nz;
                _leftY[sy] = nz;
            }
        }

        CodeChromaResiduals(mbX, _aboveU, _leftU, uLevels);
        CodeChromaResiduals(mbX, _aboveV, _leftV, vLevels);
    }

    /// <summary>Forward-transforms, quantizes and reconstructs a 16x16 luma block (DC via Y2 WHT).
    /// When <paramref name="trellis"/> is set, levels are rate-distortion-refined (§6.5) before
    /// reconstruction, using the macroblock's seeding non-zero context at <paramref name="mbX"/>.</summary>
    private void TransformQuantReconstructLuma(ReadOnlySpan<int> srcY, ReadOnlySpan<byte> predY, Span<int> y2Levels, Span<int> yAcLevels, Span<byte> reconY, int mbX, bool trellis)
    {
        Span<int> y2In = stackalloc int[16];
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
                yAcLevels[k * 16] = 0; // DC lives in Y2; never coded for plane 0 (firstCoeff 1)
                for (int j = 1; j < 16; j++)
                {
                    yAcLevels[(k * 16) + j] = Vp8Quant.Quantize(coeffs[j], _qCur.Y1Ac);
                }

                if (trellis)
                {
                    int ctx = _aboveY[(mbX * 4) + sx] + _leftY[sy];
                    TrellisRefine(yAcLevels.Slice(k * 16, 16), coeffs, plane: 0, firstCoeff: 1, ctx, dcStep: 0, _qCur.Y1Ac, TrellisLambda(_qCur.Y1Ac));
                }
            }
        }

        Span<int> y2Coeffs = stackalloc int[16];
        Vp8Transform.ForwardWht(y2In, y2Coeffs);
        y2Levels[0] = Vp8Quant.Quantize(y2Coeffs[0], _qCur.Y2Dc);
        for (int j = 1; j < 16; j++)
        {
            y2Levels[j] = Vp8Quant.Quantize(y2Coeffs[j], _qCur.Y2Ac);
        }

        if (trellis)
        {
            int ctxY2 = _aboveY2[mbX] + _leftY2;
            TrellisRefine(y2Levels, y2Coeffs, plane: 1, firstCoeff: 0, ctxY2, _qCur.Y2Dc, _qCur.Y2Ac, TrellisLambda(_qCur.Y2Ac));
        }

        Span<int> y2Deq = stackalloc int[16];
        y2Deq[0] = Vp8Quant.Dequantize(y2Levels[0], _qCur.Y2Dc);
        for (int j = 1; j < 16; j++)
        {
            y2Deq[j] = Vp8Quant.Dequantize(y2Levels[j], _qCur.Y2Ac);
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
                    recCoeffs[j] = Vp8Quant.Dequantize(yAcLevels[(k * 16) + j], _qCur.Y1Ac);
                }

                Vp8Transform.InverseDct(recCoeffs, recResidual);
                StoreReconstructionToBlock(reconY, 16, sx * 4, sy * 4, predY, 16, recResidual);
            }
        }
    }

    /// <summary>Forward-transforms, quantizes and reconstructs an 8x8 chroma plane (2x2 sub-blocks).
    /// When <paramref name="trellis"/> is set, levels are rate-distortion-refined before reconstruction.</summary>
    private void TransformQuantReconstructChroma(ReadOnlySpan<int> src, ReadOnlySpan<byte> pred, Span<int> levels, Span<byte> recon, byte[] above, byte[] left, int mbX, bool trellis)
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

                levels[(k * 16) + 0] = Vp8Quant.Quantize(coeffs[0], _qCur.UvDc);
                for (int j = 1; j < 16; j++)
                {
                    levels[(k * 16) + j] = Vp8Quant.Quantize(coeffs[j], _qCur.UvAc);
                }

                if (trellis)
                {
                    int ctx = above[(mbX * 2) + sx] + left[sy];
                    TrellisRefine(levels.Slice(k * 16, 16), coeffs, plane: 2, firstCoeff: 0, ctx, _qCur.UvDc, _qCur.UvAc, TrellisLambda(_qCur.UvAc));
                }

                recCoeffs[0] = Vp8Quant.Dequantize(levels[(k * 16) + 0], _qCur.UvDc);
                for (int j = 1; j < 16; j++)
                {
                    recCoeffs[j] = Vp8Quant.Dequantize(levels[(k * 16) + j], _qCur.UvAc);
                }

                Vp8Transform.InverseDct(recCoeffs, recResidual);
                StoreReconstructionToBlock(recon, 8, sx * 4, sy * 4, pred, 8, recResidual);
            }
        }
    }

    /// <summary>Estimated token bits for the luma residual (Y2 plane 1 + 16 AC blocks plane 0).</summary>
    private double LumaRate(ReadOnlySpan<int> y2Levels, ReadOnlySpan<int> yAcLevels, int mbX)
    {
        double cost = BlockTokenCost(plane: 1, y2Levels, firstCoeff: 0, _aboveY2[mbX] + _leftY2);
        for (int sy = 0; sy < 4; sy++)
        {
            for (int sx = 0; sx < 4; sx++)
            {
                int k = (sy * 4) + sx;
                int ctx = _aboveY[(mbX * 4) + sx] + _leftY[sy];
                cost += BlockTokenCost(plane: 0, yAcLevels.Slice(k * 16, 16), firstCoeff: 1, ctx);
            }
        }

        return cost;
    }

    /// <summary>Estimated token bits for one chroma plane's residual (4 sub-blocks, plane 2).</summary>
    private double ChromaPlaneRate(ReadOnlySpan<int> levels, int mbX, byte[] above, byte[] left)
    {
        double cost = 0;
        for (int sy = 0; sy < 2; sy++)
        {
            for (int sx = 0; sx < 2; sx++)
            {
                int k = (sy * 2) + sx;
                int ctx = above[(mbX * 2) + sx] + left[sy];
                cost += BlockTokenCost(plane: 2, levels.Slice(k * 16, 16), firstCoeff: 0, ctx);
            }
        }

        return cost;
    }

    /// <summary>
    /// Estimated cost in bits of coding one transform block's coefficients. Mirrors
    /// <see cref="CodeBlock"/> exactly but accumulates entropy cost instead of writing —
    /// keep the two in sync. Uses the macroblock's seeding non-zero context (no intra-MB
    /// propagation), which is sufficient for mode selection; the coded bits are exact.
    /// </summary>
    private static double BlockTokenCost(int plane, ReadOnlySpan<int> levels, int firstCoeff, int ctx)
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

        double cost = 0;
        bool skipEob = false;
        int curCtx = ctx;
        for (int i = firstCoeff; i < 16; i++)
        {
            ReadOnlySpan<byte> probs = defaults.Slice(Vp8DefaultProbs.Index(plane, bands[i], curCtx), 11);
            if (i > last)
            {
                cost += Vp8Tokens.CoeffTokenCost(probs, Vp8Tokens.DctEob, skipEob);
                break;
            }

            int level = levels[zigzag[i]];
            int abs = level < 0 ? -level : level;
            int token = Vp8Tokens.ClassifyToken(abs);
            cost += Vp8Tokens.CoeffTokenCost(probs, token, skipEob);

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
                    cost += Vp8Tokens.BoolCost(cp[j], bit);
                }
            }

            cost += 1.0; // sign flag at prob 128 = exactly one bit
            curCtx = abs == 1 ? 1 : 2;
            skipEob = false;
        }

        return cost;
    }

    // Rate-distortion-optimized ("trellis") quantization scale: lambda = scale * acStep².
    // A standalone, generic RDOQ derived from first principles (not from libwebp). The
    // distortion is in the (large) scaled forward-DCT domain, so this scale is smaller than
    // the pixel-domain mode lambda. Tuned black-box vs cwebp: 0.01 sits at the knee of the
    // rate-distortion curve — it trims ~10-18% of the midrange bitrate at unchanged PSNR and
    // SSIM matching cwebp's, while larger values start degrading SSIM faster per byte saved.
    private const double TrellisLambdaScale = 0.01;

    /// <summary>
    /// Refines round-to-nearest quantized <paramref name="levels"/> (raster order) to lower
    /// the rate-distortion cost <c>D_coeff + λ·R</c>, where D is the coefficient-domain
    /// squared error and R the exact token cost (<see cref="BlockTokenCost"/>). A greedy
    /// descent: for each coefficient (high scan position first) it tries reducing the
    /// magnitude by one and zeroing it, accepting any move that lowers the cost. Every move
    /// strictly lowers the estimate, so the result is never worse than round-to-nearest, and
    /// any integer levels remain decodable — this is an encoder choice with no bitstream
    /// format implications. Reducing a coefficient toward zero both saves token bits and can
    /// pull the end-of-block earlier; zeroing also shifts the next coefficient's context.
    /// </summary>
    private void TrellisRefine(Span<int> levels, ReadOnlySpan<int> coeffs, int plane, int firstCoeff, int ctx, int dcStep, int acStep, double lambda)
    {
        ReadOnlySpan<byte> zigzag = Vp8Tokens.ZigZag;
        double best = TrellisCost(levels, coeffs, plane, firstCoeff, ctx, dcStep, acStep, lambda);

        bool improved = true;
        int guard = 0;
        while (improved && guard++ < 8)
        {
            improved = false;
            for (int i = 15; i >= firstCoeff; i--)
            {
                int r = zigzag[i];
                int lvl = levels[r];
                if (lvl == 0)
                {
                    continue;
                }

                int towardZero = lvl - (lvl > 0 ? 1 : -1);
                int chosen = lvl;
                double chosenCost = best;

                levels[r] = towardZero;
                double c = TrellisCost(levels, coeffs, plane, firstCoeff, ctx, dcStep, acStep, lambda);
                if (c < chosenCost)
                {
                    chosen = towardZero;
                    chosenCost = c;
                }

                if (towardZero != 0)
                {
                    levels[r] = 0;
                    c = TrellisCost(levels, coeffs, plane, firstCoeff, ctx, dcStep, acStep, lambda);
                    if (c < chosenCost)
                    {
                        chosen = 0;
                        chosenCost = c;
                    }
                }

                levels[r] = chosen;
                if (chosen != lvl)
                {
                    best = chosenCost;
                    improved = true;
                }
            }
        }
    }

    /// <summary>Rate-distortion cost of a block's levels for the trellis: coefficient-domain SSE + λ·tokens.</summary>
    private static double TrellisCost(ReadOnlySpan<int> levels, ReadOnlySpan<int> coeffs, int plane, int firstCoeff, int ctx, int dcStep, int acStep, double lambda)
    {
        ReadOnlySpan<byte> zigzag = Vp8Tokens.ZigZag;
        double dist = 0;
        for (int i = firstCoeff; i < 16; i++)
        {
            int r = zigzag[i];
            int step = i == 0 ? dcStep : acStep;
            double e = coeffs[r] - ((double)levels[r] * step);
            dist += e * e;
        }

        return dist + (lambda * BlockTokenCost(plane, levels, firstCoeff, ctx));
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

    /// <summary>Reconstructs one 4x4 sub-block into a block-local raster buffer (clamped).</summary>
    private static void StoreReconstructionToBlock(Span<byte> reconBlock, int blockStride, int localX, int localY, ReadOnlySpan<byte> pred, int predStride, ReadOnlySpan<int> residual)
    {
        for (int cy = 0; cy < 4; cy++)
        {
            int predRow = (localY + cy) * predStride;
            int recRow = ((localY + cy) * blockStride) + localX;
            for (int cx = 0; cx < 4; cx++)
            {
                int v = pred[predRow + localX + cx] + residual[(cy * 4) + cx];
                reconBlock[recRow + cx] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
            }
        }
    }

    /// <summary>Copies a reconstructed block (block-local raster) into a bordered plane at (px, py).</summary>
    private static void CommitBlockToPlane(byte[] recPlane, int stride, int px, int py, ReadOnlySpan<byte> reconBlock, int blockSize)
    {
        for (int y = 0; y < blockSize; y++)
        {
            int src = y * blockSize;
            int dst = ((py + y + 1) * stride) + px + 1;
            for (int x = 0; x < blockSize; x++)
            {
                recPlane[dst + x] = reconBlock[src + x];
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

        // Pad the VP8 bitstream to an even length, matching libwebp: cwebp emits an
        // even-sized VP8 frame for every input (verified across qualities, opaque and
        // alpha alike). The trailing byte lands past the last token in the final DCT
        // partition, which conforming decoders ignore (the partition extent is driven by
        // the macroblock count, not by reaching the physical end). Beyond matching the
        // reference, this keeps the VP8 RIFF chunk even so decoders that don't skip the
        // chunk's RIFF pad byte in the extended (VP8X + alpha) layout still parse it.
        int payload = 3 + 7 + _header.Length + _tokens.Length;
        int total = (payload & 1) == 1 ? payload + 1 : payload;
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
