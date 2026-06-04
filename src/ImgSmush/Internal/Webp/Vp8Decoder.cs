// SPDX-License-Identifier: MIT

using System.Buffers.Binary;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Decodes a VP8 lossy keyframe (RFC 6386) to tightly-packed RGBA8 — the read-side inverse
/// of <see cref="Vp8Encoder"/>, written clean-room from RFC 6386. Reuses the encoder's
/// inverse transforms (<see cref="Vp8Transform"/>), intra prediction (<see cref="Vp8Predict"/>),
/// dequant tables (<see cref="Vp8Quant"/>), coefficient model (<see cref="Vp8Tokens"/> /
/// <see cref="Vp8DefaultProbs"/>) and colour conversion (<see cref="Vp8Color"/>); the
/// boolean decode, header/residual parse, reconstruction loop, in-loop deblocking filter,
/// chroma upsampling and alpha are decode-side additions.
/// </summary>
/// <remarks>
/// Scope is the still-image subset: a single intra <strong>keyframe</strong> (inter frames are
/// rejected with <see cref="NotSupportedException"/>). All VP8 versions are decoded — the version
/// only selects the inter-prediction reconstruction filter, which a keyframe never uses — and the
/// 1/2/4/8 DCT token partitions, segmentation, and the simple or normal loop filter are all
/// supported. This is everything a still WebP from this library or from <c>cwebp</c> produces.
/// </remarks>
internal sealed partial class Vp8Decoder
{
    private int _width;
    private int _height;
    private int _mbW;
    private int _mbH;
    private int _paddedW;
    private int _paddedH;
    private int _chromaW;
    private int _chromaH;

    // Bordered reconstruction planes: pixel (y, x) lives at (y + 1, x + 1); row 0 is 127 and
    // column 0 is 129 (the VP8 intra-prediction border).
    private byte[] _y = [];
    private byte[] _u = [];
    private byte[] _v = [];
    private int _sY;
    private int _sC;

    // Frame header state.
    private bool _segmentationEnabled;
    private bool _updateSegmentMap;
    private bool _segAbsolute;
    private readonly int[] _segQuant = new int[4];
    private readonly int[] _segFilter = new int[4];
    private readonly byte[] _segTreeProbs = [255, 255, 255];

    private bool _simpleFilter;
    private int _filterLevel;
    private int _sharpness;
    private bool _filterAdjEnable;
    private readonly int[] _refLfDelta = new int[4];
    private readonly int[] _modeLfDelta = new int[4];

    private bool _mbNoSkipCoeff;
    private int _probSkipFalse;
    private readonly byte[] _coeffProbs = Vp8DefaultProbs.DefaultCoeffProbs.ToArray();
    private readonly Vp8Quant[] _quant = new Vp8Quant[4];

    // Non-zero (above/left) coefficient contexts and the B_PRED sub-block mode contexts.
    private byte[] _aboveY = [];
    private byte[] _aboveU = [];
    private byte[] _aboveV = [];
    private byte[] _aboveY2 = [];
    private byte[] _aboveBMode = [];
    private readonly byte[] _leftY = new byte[4];
    private readonly byte[] _leftU = new byte[2];
    private readonly byte[] _leftV = new byte[2];
    private byte _leftY2;
    private readonly byte[] _leftBMode = new byte[4];

    // Per-macroblock loop-filter inputs, filled during reconstruction.
    private byte[] _mbFilterLevel = [];
    private bool[] _mbFilterInner = [];

    private int _numTokenPartitions = 1;
    private Vp8BoolDecoder _header = null!;
    private Vp8BoolDecoder[] _tokenPartitions = [];
    private Vp8BoolDecoder _tokens = null!;

    /// <summary>
    /// Decodes a VP8 lossy bitstream (the payload of a <c>VP8 </c> chunk) plus an optional
    /// <c>ALPH</c> payload into tightly-packed RGBA8.
    /// </summary>
    internal static byte[] Decode(ReadOnlySpan<byte> vp8, ReadOnlySpan<byte> alph, out int width, out int height)
    {
        var decoder = new Vp8Decoder();
        return decoder.DecodeFrame(vp8, alph, out width, out height);
    }

    private byte[] DecodeFrame(ReadOnlySpan<byte> vp8, ReadOnlySpan<byte> alph, out int width, out int height)
    {
        if (vp8.Length < 10)
        {
            throw new InvalidDataException("VP8: frame too small.");
        }

        // Uncompressed 3-byte frame tag.
        var tag = (uint)(vp8[0] | (vp8[1] << 8) | (vp8[2] << 16));
        var keyFrame = (tag & 1) == 0;
        var version = (int)((tag >> 1) & 7);
        var firstPartSize = (int)((tag >> 5) & 0x7FFFF);

        if (!keyFrame)
        {
            throw new NotSupportedException("VP8: only keyframes are supported.");
        }

        // The version selects the (inter-prediction) reconstruction filter, which a keyframe
        // never uses; the loop filter is driven by the header's simple/level fields, as in
        // libwebp. So every version decodes the same intra keyframe.
        _ = version;

        if (vp8[3] != 0x9D || vp8[4] != 0x01 || vp8[5] != 0x2A)
        {
            throw new InvalidDataException("VP8: bad keyframe start code.");
        }

        var w = BinaryPrimitives.ReadUInt16LittleEndian(vp8.Slice(6, 2)) & 0x3FFF;
        var h = BinaryPrimitives.ReadUInt16LittleEndian(vp8.Slice(8, 2)) & 0x3FFF;
        if (w == 0 || h == 0)
        {
            throw new InvalidDataException("VP8: zero dimension.");
        }

        if (w > WebpContainerWriter.MaxDimension || h > WebpContainerWriter.MaxDimension)
        {
            throw new InvalidDataException("VP8: dimensions exceed the maximum.");
        }

        if (10 + firstPartSize > vp8.Length)
        {
            throw new InvalidDataException("VP8: first partition runs past end of frame.");
        }

        InitDimensions(w, h);

        var timer = default(Vp8DecodeProfiler.PhaseTimer);

        // The bitstream may be a slice of a larger buffer; copy once for the two bool decoders.
        timer.Start();
        var data = vp8.ToArray();
        _header = new Vp8BoolDecoder(data, 10, firstPartSize);
        ParseFrameHeader();
        SetupTokenPartitions(data, 10 + firstPartSize);
        timer.Stop("header parse");

        timer.Start();
        DecodeMacroblocks();
        timer.Stop("macroblock decode");

        // RFC 6386 §15.2: a frame loop_filter_level of 0 disables the filter for the whole
        // frame, regardless of any per-segment or per-mode/ref adjustments.
        timer.Start();
        if (_filterLevel > 0)
        {
            Vp8LoopFilter.FilterFrame(
                _y, _u, _v, _sY, _sC, _mbW, _mbH, _simpleFilter, _sharpness, _mbFilterLevel, _mbFilterInner);
        }

        timer.Stop("loop filter");

        timer.Start();
        var rgba = EmitRgba();
        timer.Stop("yuv->rgb + upsample");

        timer.Start();
        ApplyAlpha(rgba, alph);
        timer.Stop("alpha");

        width = _width;
        height = _height;
        return rgba;
    }

    private void InitDimensions(int width, int height)
    {
        _width = width;
        _height = height;
        _mbW = (width + 15) / 16;
        _mbH = (height + 15) / 16;
        _paddedW = _mbW * 16;
        _paddedH = _mbH * 16;
        _chromaW = _paddedW / 2;
        _chromaH = _paddedH / 2;

        _sY = _paddedW + 1;
        _sC = _chromaW + 1;
        _y = new byte[_sY * (_paddedH + 1)];
        _u = new byte[_sC * (_chromaH + 1)];
        _v = new byte[_sC * (_chromaH + 1)];
        InitBorder(_y, _sY, _paddedH + 1);
        InitBorder(_u, _sC, _chromaH + 1);
        InitBorder(_v, _sC, _chromaH + 1);

        _aboveY = new byte[4 * _mbW];
        _aboveU = new byte[2 * _mbW];
        _aboveV = new byte[2 * _mbW];
        _aboveY2 = new byte[_mbW];
        _aboveBMode = new byte[4 * _mbW];

        _mbFilterLevel = new byte[_mbW * _mbH];
        _mbFilterInner = new bool[_mbW * _mbH];
    }

    private static void InitBorder(byte[] plane, int stride, int rows)
    {
        for (var x = 0; x < stride; x++)
        {
            plane[x] = 127;
        }

        for (var y = 1; y < rows; y++)
        {
            plane[y * stride] = 129;
        }
    }

    private void ParseFrameHeader()
    {
        _ = _header.ReadFlag(); // color_space
        _ = _header.ReadFlag(); // clamping_type

        _segmentationEnabled = _header.ReadFlag();
        if (_segmentationEnabled)
        {
            ParseSegmentation();
        }

        _simpleFilter = _header.ReadFlag();
        _filterLevel = (int)_header.ReadLiteral(6);
        _sharpness = (int)_header.ReadLiteral(3);
        _filterAdjEnable = _header.ReadFlag();
        if (_filterAdjEnable && _header.ReadFlag()) // mode_ref_lf_delta_update
        {
            for (var i = 0; i < 4; i++)
            {
                if (_header.ReadFlag())
                {
                    _refLfDelta[i] = _header.ReadSignedLiteral(6);
                }
            }

            for (var i = 0; i < 4; i++)
            {
                if (_header.ReadFlag())
                {
                    _modeLfDelta[i] = _header.ReadSignedLiteral(6);
                }
            }
        }

        _numTokenPartitions = 1 << (int)_header.ReadLiteral(2);

        var baseQ = (int)_header.ReadLiteral(7);
        var yDc = ReadQuantDelta();
        var y2Dc = ReadQuantDelta();
        var y2Ac = ReadQuantDelta();
        var uvDc = ReadQuantDelta();
        var uvAc = ReadQuantDelta();
        for (var seg = 0; seg < 4; seg++)
        {
            var segBase = !_segmentationEnabled
                ? baseQ
                : _segAbsolute ? _segQuant[seg] : baseQ + _segQuant[seg];
            _quant[seg] = Vp8Quant.FromHeader(segBase, yDc, y2Dc, y2Ac, uvDc, uvAc);
        }

        _ = _header.ReadFlag(); // refresh_entropy_probs (keyframe)

        // token_prob_update: per coefficient probability, optionally a new 8-bit value.
        var updateProbs = Vp8DefaultProbs.CoeffUpdateProbs;
        for (var i = 0; i < updateProbs.Length; i++)
        {
            if (_header.ReadBool(updateProbs[i]) != 0)
            {
                _coeffProbs[i] = (byte)_header.ReadLiteral(8);
            }
        }

        _mbNoSkipCoeff = _header.ReadFlag();
        if (_mbNoSkipCoeff)
        {
            _probSkipFalse = (int)_header.ReadLiteral(8);
        }
    }

    private int ReadQuantDelta() => _header.ReadFlag() ? _header.ReadSignedLiteral(4) : 0;

    /// <summary>
    /// Sets up the DCT token partitions (RFC 6386 §9.5): after the first partition come
    /// <c>numPartitions - 1</c> little-endian 3-byte sizes, then the partitions back to back.
    /// Macroblock row <c>r</c> is coded in partition <c>r % numPartitions</c>.
    /// </summary>
    private void SetupTokenPartitions(byte[] data, int tableStart)
    {
        var n = _numTokenPartitions;
        _tokenPartitions = new Vp8BoolDecoder[n];
        var dataStart = tableStart + (3 * (n - 1));
        if (dataStart > data.Length)
        {
            throw new InvalidDataException("VP8: partition size table runs past end of frame.");
        }

        var off = dataStart;
        for (var i = 0; i < n; i++)
        {
            int size;
            if (i < n - 1)
            {
                var p = tableStart + (3 * i);
                size = data[p] | (data[p + 1] << 8) | (data[p + 2] << 16);
            }
            else
            {
                size = data.Length - off;
            }

            if (size < 0 || (long)off + size > data.Length)
            {
                throw new InvalidDataException("VP8: DCT partition runs past end of frame.");
            }

            _tokenPartitions[i] = new Vp8BoolDecoder(data, off, size);
            off += size;
        }
    }

    private void ParseSegmentation()
    {
        _updateSegmentMap = _header.ReadFlag();
        var updateData = _header.ReadFlag();
        if (updateData)
        {
            _segAbsolute = _header.ReadFlag();
            for (var i = 0; i < 4; i++)
            {
                _segQuant[i] = _header.ReadFlag() ? _header.ReadSignedLiteral(7) : 0;
            }

            for (var i = 0; i < 4; i++)
            {
                _segFilter[i] = _header.ReadFlag() ? _header.ReadSignedLiteral(6) : 0;
            }
        }

        if (_updateSegmentMap)
        {
            for (var i = 0; i < 3; i++)
            {
                _segTreeProbs[i] = _header.ReadFlag() ? (byte)_header.ReadLiteral(8) : (byte)255;
            }
        }
    }

    // 16x16 luma mode -> derived B_PRED sub-block mode for neighbouring macroblocks.
    private static ReadOnlySpan<byte> YModeToBMode => [0, 2, 3, 1];

    private const int BPredYMode = 4;

    private void DecodeMacroblocks()
    {
        for (var mbY = 0; mbY < _mbH; mbY++)
        {
            _tokens = _tokenPartitions[mbY % _numTokenPartitions];
            Array.Clear(_leftY);
            Array.Clear(_leftU);
            Array.Clear(_leftV);
            Array.Clear(_leftBMode);
            _leftY2 = 0;

            for (var mbX = 0; mbX < _mbW; mbX++)
            {
                DecodeMacroblock(mbX, mbY);
            }
        }
    }

    private void DecodeMacroblock(int mbX, int mbY)
    {
        var segId = _segmentationEnabled && _updateSegmentMap
            ? _header.ReadTree(Vp8Tokens.MbSegmentTree, _segTreeProbs)
            : 0;

        var skip = _mbNoSkipCoeff && _header.ReadBool(_probSkipFalse) != 0;

        Span<byte> subModes = stackalloc byte[16];
        var yMode = _header.ReadTree(Vp8Tokens.KfYModeTree, Vp8Tokens.KfYModeProb);
        var isBPred = yMode == BPredYMode;
        int uvMode;

        if (isBPred)
        {
            for (var sy = 0; sy < 4; sy++)
            {
                for (var sx = 0; sx < 4; sx++)
                {
                    var k = (sy * 4) + sx;
                    int aboveMode = sy > 0 ? subModes[k - 4] : _aboveBMode[(mbX * 4) + sx];
                    int leftMode = sx > 0 ? subModes[k - 1] : _leftBMode[sy];
                    var probs = Vp8Tokens.KfBModeProb.Slice(
                        ((aboveMode * Vp8Tokens.NumBModes) + leftMode) * (Vp8Tokens.NumBModes - 1),
                        Vp8Tokens.NumBModes - 1);
                    subModes[k] = (byte)_header.ReadTree(Vp8Tokens.BModeTree, probs);
                }
            }

            uvMode = _header.ReadTree(Vp8Tokens.KfUvModeTree, Vp8Tokens.KfUvModeProb);
            for (var sx = 0; sx < 4; sx++)
            {
                _aboveBMode[(mbX * 4) + sx] = subModes[12 + sx];
            }

            for (var sy = 0; sy < 4; sy++)
            {
                _leftBMode[sy] = subModes[(sy * 4) + 3];
            }
        }
        else
        {
            uvMode = _header.ReadTree(Vp8Tokens.KfUvModeTree, Vp8Tokens.KfUvModeProb);
            var derived = YModeToBMode[yMode];
            for (var sx = 0; sx < 4; sx++)
            {
                _aboveBMode[(mbX * 4) + sx] = derived;
            }

            for (var sy = 0; sy < 4; sy++)
            {
                _leftBMode[sy] = derived;
            }
        }

        var q = _quant[_segmentationEnabled ? segId : 0];
        var hasCoeffs = isBPred
            ? ReconstructBPred(mbX, mbY, subModes, uvMode, q, skip)
            : Reconstruct16(mbX, mbY, yMode, uvMode, q, skip);

        RecordFilterInfo(mbX, mbY, segId, isBPred, skip, hasCoeffs);
    }
}
