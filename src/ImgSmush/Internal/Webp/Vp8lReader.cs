// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Decodes a VP8L (WebP-lossless) bitstream to tightly-packed RGBA8 — the read-side
/// inverse of <see cref="Vp8lEncoder"/>, written clean-room from the WebP Lossless
/// Bitstream Specification. Handles the full format: all four transforms, the color
/// cache, and meta-Huffman group images, not just the subset the encoder emits.
/// </summary>
/// <remarks>
/// The decode mirrors the spec's recursive <c>image-stream</c> structure: transforms and
/// meta-Huffman appear only at the top level, while transform sub-images, the palette,
/// and the meta-Huffman "entropy image" are themselves decoded as nested (level &gt; 0)
/// image streams. Inverse transforms are applied in the reverse of their stream order.
/// </remarks>
internal sealed class Vp8lReader
{
    private const int NumLiteralCodes = 256;
    private const int NumLengthCodes = 24;
    private const int NumDistanceCodes = 40;
    private const int MaxCacheBits = 11;
    private const uint HashMultiplier = 0x1E35A7BDu;

    private readonly Vp8lBitReader _reader;

    private Vp8lReader(Vp8lBitReader reader) => _reader = reader;

    /// <summary>
    /// Decodes a bare VP8L bitstream (the payload of a <c>VP8L</c> chunk, starting with
    /// the <c>0x2F</c> signature) into tightly-packed RGBA8 bytes.
    /// </summary>
    internal static byte[] Decode(byte[] data, int start, int length, out int width, out int height)
    {
        var reader = new Vp8lBitReader(data, start, length);

        if (reader.ReadBits(8) != 0x2F)
        {
            throw new InvalidDataException("VP8L: bad signature byte.");
        }

        width = (int)reader.ReadBits(14) + 1;
        height = (int)reader.ReadBits(14) + 1;
        _ = reader.ReadBits(1); // alpha_is_used — advisory; the pixels carry the real alpha.
        var version = (int)reader.ReadBits(3);
        if (version != 0)
        {
            throw new InvalidDataException($"VP8L: unsupported version {version}.");
        }

        if (reader.Eof)
        {
            throw new InvalidDataException("VP8L: truncated header.");
        }

        var argb = new Vp8lReader(reader).DecodeImageStream(width, height, isLevel0: true);
        if (reader.Eof)
        {
            throw new InvalidDataException("VP8L: truncated bitstream.");
        }

        var rgba = new byte[argb.Length * 4];
        for (var i = 0; i < argb.Length; i++)
        {
            var p = argb[i];
            var o = i * 4;
            rgba[o] = (byte)(p >> 16);     // R
            rgba[o + 1] = (byte)(p >> 8);  // G
            rgba[o + 2] = (byte)p;         // B
            rgba[o + 3] = (byte)(p >> 24); // A
        }

        return rgba;
    }

    /// <summary>
    /// Decodes a lossy WebP's <c>ALPH</c> alpha plane: a <em>headerless</em> VP8L image stream
    /// (no signature/dimensions — those come from the VP8 frame) whose green channel carries the
    /// alpha samples (WebP Container Spec, "Alpha").
    /// </summary>
    internal static byte[] DecodeAlpha(byte[] data, int width, int height)
    {
        var reader = new Vp8lBitReader(data, 0, data.Length);
        var argb = new Vp8lReader(reader).DecodeImageStream(width, height, isLevel0: true);
        if (reader.Eof)
        {
            throw new InvalidDataException("VP8L alpha: truncated bitstream.");
        }

        var alpha = new byte[(long)width * height];
        for (var i = 0; i < alpha.Length; i++)
        {
            alpha[i] = (byte)(argb[i] >> 8); // green channel
        }

        return alpha;
    }

    private enum TransformType
    {
        Predictor = 0,
        Color = 1,
        SubtractGreen = 2,
        ColorIndexing = 3,
    }

    private struct Transform
    {
        public TransformType Type;
        public int Bits;
        public int OutputWidth; // width the inverse produces (only meaningful for color-indexing)
        public uint[] Data;     // predictor modes / color elements, or the expanded palette
    }

    private struct HuffmanGroup
    {
        public Vp8lHuffmanTable Green;
        public Vp8lHuffmanTable Red;
        public Vp8lHuffmanTable Blue;
        public Vp8lHuffmanTable Alpha;
        public Vp8lHuffmanTable Distance;
    }

    /// <summary>
    /// Decodes one (possibly nested) VP8L image stream of logical size
    /// <paramref name="xsize"/> × <paramref name="ysize"/>. Transforms and meta-Huffman are
    /// read only when <paramref name="isLevel0"/> is true.
    /// </summary>
    private uint[] DecodeImageStream(int xsize, int ysize, bool isLevel0)
    {
        var transforms = isLevel0 ? new List<Transform>() : null;
        var curWidth = xsize;

        if (isLevel0)
        {
            // Each transform type may appear at most once (Spec §3); rejecting repeats also
            // caps this loop at four iterations, closing an allocation/CPU amplification path.
            var seenTransforms = 0;
            while (_reader.ReadBits(1) != 0)
            {
                var t = ReadTransform(curWidth, ysize);
                var bit = 1 << (int)t.Type;
                if ((seenTransforms & bit) != 0)
                {
                    throw new InvalidDataException("VP8L: duplicate transform type.");
                }

                seenTransforms |= bit;
                transforms!.Add(t);
                if (t.Type == TransformType.ColorIndexing)
                {
                    curWidth = Vp8lTransforms.SubSampleSize(curWidth, t.Bits);
                }
            }
        }

        var colorCacheBits = 0;
        if (_reader.ReadBits(1) != 0)
        {
            colorCacheBits = (int)_reader.ReadBits(4);
            if (colorCacheBits is < 1 or > MaxCacheBits)
            {
                throw new InvalidDataException("VP8L: color cache bits out of range.");
            }
        }

        var numGroups = 1;
        uint[]? entropyImage = null;
        var huffmanBits = 0;
        var huffmanXsize = 0;
        if (isLevel0 && _reader.ReadBits(1) != 0)
        {
            huffmanBits = (int)_reader.ReadBits(3) + 2;
            huffmanXsize = Vp8lTransforms.SubSampleSize(curWidth, huffmanBits);
            var huffmanYsize = Vp8lTransforms.SubSampleSize(ysize, huffmanBits);
            entropyImage = DecodeImageStream(huffmanXsize, huffmanYsize, isLevel0: false);

            var maxGroup = 0;
            for (var i = 0; i < entropyImage.Length; i++)
            {
                // The meta-Huffman group index lives in the red+green channels.
                var meta = (int)((entropyImage[i] >> 8) & 0xFFFF);
                entropyImage[i] = (uint)meta;
                if (meta > maxGroup)
                {
                    maxGroup = meta;
                }
            }

            numGroups = maxGroup + 1;

            // A valid group count cannot exceed the number of entropy-image pixels; bounding
            // it stops a crafted meta index (up to 65535) from forcing a huge group table.
            if (numGroups > entropyImage.Length)
            {
                throw new InvalidDataException("VP8L: meta-Huffman group index out of range.");
            }
        }

        var greenAlphabet = NumLiteralCodes + NumLengthCodes + (colorCacheBits > 0 ? 1 << colorCacheBits : 0);
        var groups = new HuffmanGroup[numGroups];
        for (var g = 0; g < numGroups; g++)
        {
            if (_reader.Eof)
            {
                throw new InvalidDataException("VP8L: truncated Huffman code table.");
            }

            groups[g] = new HuffmanGroup
            {
                Green = Vp8lHuffmanTable.Read(_reader, greenAlphabet),
                Red = Vp8lHuffmanTable.Read(_reader, NumLiteralCodes),
                Blue = Vp8lHuffmanTable.Read(_reader, NumLiteralCodes),
                Alpha = Vp8lHuffmanTable.Read(_reader, NumLiteralCodes),
                Distance = Vp8lHuffmanTable.Read(_reader, NumDistanceCodes),
            };
        }

        var data = DecodePixels(curWidth, ysize, groups, entropyImage, huffmanBits, huffmanXsize, colorCacheBits);

        if (transforms is not null)
        {
            var dataWidth = curWidth;
            for (var i = transforms.Count - 1; i >= 0; i--)
            {
                var t = transforms[i];
                switch (t.Type)
                {
                    case TransformType.Predictor:
                        Vp8lTransforms.InversePredictor(data, dataWidth, ysize, t.Data, t.Bits);
                        break;
                    case TransformType.Color:
                        Vp8lTransforms.InverseColor(data, dataWidth, ysize, t.Data, t.Bits);
                        break;
                    case TransformType.SubtractGreen:
                        Vp8lTransforms.AddGreenToBlueAndRed(data);
                        break;
                    case TransformType.ColorIndexing:
                        data = Vp8lTransforms.ColorIndexingInverse(data, dataWidth, t.OutputWidth, ysize, t.Data, t.Bits);
                        dataWidth = t.OutputWidth;
                        break;
                }
            }
        }

        return data;
    }

    private Transform ReadTransform(int xsize, int ysize)
    {
        var type = (TransformType)_reader.ReadBits(2);
        var t = new Transform { Type = type, OutputWidth = xsize, Data = [] };
        switch (type)
        {
            case TransformType.Predictor:
            case TransformType.Color:
                t.Bits = (int)_reader.ReadBits(3) + 2;
                t.Data = DecodeImageStream(
                    Vp8lTransforms.SubSampleSize(xsize, t.Bits),
                    Vp8lTransforms.SubSampleSize(ysize, t.Bits),
                    isLevel0: false);
                break;

            case TransformType.SubtractGreen:
                break;

            case TransformType.ColorIndexing:
                var numColors = (int)_reader.ReadBits(8) + 1;
                t.Bits = numColors > 16 ? 0 : numColors > 4 ? 1 : numColors > 2 ? 2 : 3;
                var deltas = DecodeImageStream(numColors, 1, isLevel0: false);
                t.Data = Vp8lTransforms.BuildColorMap(deltas, t.Bits);
                break;

            default:
                throw new InvalidDataException($"VP8L: unknown transform type {(int)type}.");
        }

        return t;
    }

    private uint[] DecodePixels(
        int width, int height, HuffmanGroup[] groups, uint[]? entropyImage, int huffmanBits, int huffmanXsize, int colorCacheBits)
    {
        var total = width * height;
        var argb = new uint[total];

        uint[]? cache = colorCacheBits > 0 ? new uint[1 << colorCacheBits] : null;
        var cacheShift = 32 - colorCacheBits;
        var multiGroup = groups.Length > 1;

        int x = 0, y = 0, pos = 0;
        while (pos < total)
        {
            var group = multiGroup
                ? groups[(int)entropyImage![((y >> huffmanBits) * huffmanXsize) + (x >> huffmanBits)]]
                : groups[0];

            var g = group.Green.Decode(_reader);
            if (g < NumLiteralCodes)
            {
                var red = group.Red.Decode(_reader);
                var blue = group.Blue.Decode(_reader);
                var alpha = group.Alpha.Decode(_reader);
                var pixel = ((uint)alpha << 24) | ((uint)red << 16) | ((uint)g << 8) | (uint)blue;
                argb[pos] = pixel;
                if (cache is not null)
                {
                    cache[(HashMultiplier * pixel) >> cacheShift] = pixel;
                }

                pos++;
                if (++x == width)
                {
                    x = 0;
                    y++;
                }
            }
            else if (g < NumLiteralCodes + NumLengthCodes)
            {
                var lengthCode = g - NumLiteralCodes;
                var length = Vp8lLz77.PrefixValue(lengthCode, (int)_reader.ReadBits(Vp8lLz77.PrefixExtraBits(lengthCode)));
                var distCode = group.Distance.Decode(_reader);
                var distValue = Vp8lLz77.PrefixValue(distCode, (int)_reader.ReadBits(Vp8lLz77.PrefixExtraBits(distCode)));
                var dist = Vp8lLz77.PlaneValueToDistance(distValue, width);

                if (dist > pos || length > total - pos)
                {
                    throw new InvalidDataException("VP8L: backward reference out of range.");
                }

                for (var k = 0; k < length; k++)
                {
                    var pixel = argb[pos - dist];
                    argb[pos] = pixel;
                    if (cache is not null)
                    {
                        cache[(HashMultiplier * pixel) >> cacheShift] = pixel;
                    }

                    pos++;
                    if (++x == width)
                    {
                        x = 0;
                        y++;
                    }
                }
            }
            else
            {
                if (cache is null)
                {
                    throw new InvalidDataException("VP8L: color-cache symbol without a color cache.");
                }

                var pixel = cache[g - NumLiteralCodes - NumLengthCodes];
                argb[pos] = pixel;
                cache[(HashMultiplier * pixel) >> cacheShift] = pixel;
                pos++;
                if (++x == width)
                {
                    x = 0;
                    y++;
                }
            }

            if (_reader.Eof)
            {
                throw new InvalidDataException("VP8L: truncated bitstream.");
            }
        }

        return argb;
    }
}
