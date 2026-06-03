// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room WebP encoder written from the published specs
// (WebP Lossless Bitstream Specification). libwebp / dwebp / ImageSharp are
// black-box oracles only. See LICENSE.

using System.Collections.Generic;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8L (WebP-lossless) bitstream encoder. Two correct, fully-decodable paths exist:
/// <list type="bullet">
///   <item><description><see cref="EncodeLiteral"/> — straight ARGB literals, no transform.</description></item>
///   <item><description><see cref="EncodeColorIndexed"/> — the <em>color-indexing</em> transform
///     (WebP Lossless Spec §4.4), where an ImgSmush quantizer palette becomes the WebP
///     palette and each pixel is its index carried in the green channel. This is the
///     natural reuse point for <c>SmushResult.Palette</c>/<c>IndexedPixels</c>.</description></item>
/// </list>
/// LZ77 backward references, the predictor transform, and pixel bundling are layered
/// on later to shrink output; each keeps the exact round-trip green.
/// </summary>
internal static class Vp8lEncoder
{
    /// <summary>Number of literal (green) codes before the LZ77 length codes (Spec §5.2.2).</summary>
    internal const int NumLiteralCodes = 256;

    /// <summary>Number of LZ77 length prefix codes (Spec §5.2.2).</summary>
    internal const int NumLengthCodes = 24;

    /// <summary>Number of LZ77 distance prefix codes (Spec §5.2.2).</summary>
    internal const int NumDistanceCodes = 40;

    /// <summary>Alphabet size of the first ("green") Huffman code with no color cache.</summary>
    internal const int GreenAlphabetSize = NumLiteralCodes + NumLengthCodes;

    /// <summary>The color-indexing transform code (Spec §4).</summary>
    private const int ColorIndexingTransform = 3;

    /// <summary>Permutation in which the 19 code-length-code lengths are stored (Spec §6.2.1).</summary>
    private static ReadOnlySpan<byte> CodeLengthCodeOrder =>
    [
        17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
    ];

    /// <summary>
    /// Encodes a tightly-packed RGBA image as a bare VP8L bitstream using straight
    /// ARGB literals (no transforms). The result is the payload of a <c>VP8L</c> chunk.
    /// </summary>
    /// <param name="rgba">Tightly-packed R,G,B,A bytes, row-major, width*height*4 long.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The bare VP8L bitstream bytes.</returns>
    internal static byte[] EncodeLiteral(ReadOnlySpan<byte> rgba, int width, int height) =>
        EncodeLiteralCore(rgba, width, height, writeHeader: true);

    /// <summary>
    /// Encodes a single-channel alpha plane (carried in the green channel of
    /// <paramref name="rgba"/>) as a <strong>headerless</strong> VP8L image-stream for
    /// the <c>ALPH</c> chunk: no signature, no dimensions, no version (the container
    /// supplies the size). WebP Container Spec, "Alpha".
    /// </summary>
    /// <param name="rgba">RGBA where green carries alpha, R=B=0, A=255, row-major.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The headerless VP8L image-stream bytes.</returns>
    internal static byte[] EncodeAlphaPlane(ReadOnlySpan<byte> rgba, int width, int height) =>
        EncodeLiteralCore(rgba, width, height, writeHeader: false);

    private static byte[] EncodeLiteralCore(ReadOnlySpan<byte> rgba, int width, int height, bool writeHeader)
    {
        ValidateDimensions(width, height);
        long pixelCount = (long)width * height;
        if (rgba.Length < pixelCount * 4)
        {
            throw new ArgumentException("rgba buffer is too small for the given dimensions.", nameof(rgba));
        }

        var argb = new uint[pixelCount];
        bool alphaIsUsed = false;
        for (long i = 0; i < pixelCount; i++)
        {
            int o = (int)(i * 4);
            byte r = rgba[o];
            byte g = rgba[o + 1];
            byte b = rgba[o + 2];
            byte a = rgba[o + 3];
            argb[i] = PackArgb(a, r, g, b);
            if (a != 255)
            {
                alphaIsUsed = true;
            }
        }

        var bw = new Vp8lBitWriter((int)Math.Min(int.MaxValue, (pixelCount * 3) + 1024));
        if (writeHeader)
        {
            WriteHeader(bw, width, height, alphaIsUsed);
        }

        bw.PutBits(0, 1); // no transforms
        EncodeEntropyImage(bw, argb, width, allowMetaHuffman: true);
        bw.AlignByte();
        return bw.ToArray();
    }

    /// <summary>
    /// Encodes a palette + per-pixel index image as a bare VP8L bitstream using the
    /// color-indexing transform. This reuses an ImgSmush quantizer result directly.
    /// </summary>
    /// <param name="paletteRgba">Palette as RGBA bytes, 4 per color, 1..256 colors.</param>
    /// <param name="indices">One palette index per pixel, row-major, each in [0, colorCount).</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The bare VP8L bitstream bytes.</returns>
    internal static byte[] EncodeColorIndexed(ReadOnlySpan<byte> paletteRgba, ReadOnlySpan<byte> indices, int width, int height)
    {
        ValidateDimensions(width, height);
        int colorCount = paletteRgba.Length / 4;
        if (colorCount is < 1 or > 256)
        {
            throw new ArgumentException("palette must have 1..256 colors.", nameof(paletteRgba));
        }

        long pixelCount = (long)width * height;
        if (indices.Length < pixelCount)
        {
            throw new ArgumentException("indices buffer is too small for the given dimensions.", nameof(indices));
        }

        // The palette as ARGB; alpha_is_used reflects the final image, i.e. the palette.
        var palette = new uint[colorCount];
        bool alphaIsUsed = false;
        for (int i = 0; i < colorCount; i++)
        {
            int o = i * 4;
            byte r = paletteRgba[o];
            byte g = paletteRgba[o + 1];
            byte b = paletteRgba[o + 2];
            byte a = paletteRgba[o + 3];
            palette[i] = PackArgb(a, r, g, b);
            if (a != 255)
            {
                alphaIsUsed = true;
            }
        }

        // Delta-code the palette (each entry minus the previous, per channel mod 256).
        var deltaPalette = new uint[colorCount];
        deltaPalette[0] = palette[0];
        for (int i = 1; i < colorCount; i++)
        {
            deltaPalette[i] = SubtractArgb(palette[i], palette[i - 1]);
        }

        // The main image: each palette index travels in the green channel. For small
        // palettes the decoder infers "pixel bundling" from the color-table size and
        // expects several indices packed into one green sample at a reduced width
        // (Spec §4.4): <=2 colors -> 8/pixel (1 bit each), <=4 -> 4/pixel (2 bits),
        // <=16 -> 2/pixel (4 bits), otherwise 1/pixel (8 bits).
        int bundleBits = BundleBitsForColorCount(colorCount);
        int pixelsPerPacked = 1 << bundleBits;
        int bitsPerIndex = 8 >> bundleBits;
        int packedWidth = (width + pixelsPerPacked - 1) >> bundleBits;
        var main = new uint[(long)packedWidth * height];
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            int packedRowBase = y * packedWidth;
            for (int c = 0; c < packedWidth; c++)
            {
                int packed = 0;
                int firstX = c * pixelsPerPacked;
                for (int j = 0; j < pixelsPerPacked; j++)
                {
                    int x = firstX + j;
                    if (x < width)
                    {
                        packed |= indices[rowBase + x] << (j * bitsPerIndex);
                    }
                }

                main[packedRowBase + c] = (uint)packed << 8;
            }
        }

        var bw = new Vp8lBitWriter((int)Math.Min(int.MaxValue, ((long)packedWidth * height) + 1024));
        WriteHeader(bw, width, height, alphaIsUsed);

        // Color-indexing transform.
        bw.PutBits(1, 1);                          // a transform follows
        bw.PutBits(ColorIndexingTransform, 2);     // type 3
        bw.PutBits((uint)(colorCount - 1), 8);     // color_table_size - 1
        EncodeEntropyImage(bw, deltaPalette, colorCount, allowMetaHuffman: false); // palette sub-image (N x 1)
        bw.PutBits(0, 1);                          // no further transforms

        EncodeEntropyImage(bw, main, packedWidth, allowMetaHuffman: true);
        bw.AlignByte();
        return bw.ToArray();
    }

    private static void WriteHeader(Vp8lBitWriter bw, int width, int height, bool alphaIsUsed)
    {
        bw.PutBits(0x2F, 8);                    // signature
        bw.PutBits((uint)(width - 1), 14);
        bw.PutBits((uint)(height - 1), 14);
        bw.PutBits(alphaIsUsed ? 1u : 0u, 1);   // alpha_is_used
        bw.PutBits(0, 3);                        // version
    }

    /// <summary>Match-search effort for the LZ77 parse (tunable; mapped from Speed later).</summary>
    private const int MaxChain = 64;

    /// <summary>
    /// Writes one entropy-coded image: no color cache, a single Huffman group, the
    /// five per-group Huffman codes, then an LZ77-parsed token stream of literals and
    /// backward references (Spec §5). <paramref name="xsize"/> is the image width used
    /// for 2D distance mapping.
    /// </summary>
    private static void EncodeEntropyImage(Vp8lBitWriter bw, ReadOnlySpan<uint> argb, int xsize, bool allowMetaHuffman)
    {
        bw.PutBits(0, 1); // no color cache
        if (allowMetaHuffman)
        {
            bw.PutBits(0, 1); // no meta-Huffman => single group
        }

        List<Vp8lLz77.Token> tokens = Vp8lLz77.Parse(argb, xsize, MaxChain);

        var greenHist = new int[GreenAlphabetSize];
        var redHist = new int[256];
        var blueHist = new int[256];
        var alphaHist = new int[256];
        var distanceHist = new int[NumDistanceCodes];

        foreach (Vp8lLz77.Token t in tokens)
        {
            if (t.Length == 0)
            {
                uint p = t.Data;
                greenHist[(int)((p >> 8) & 0xFF)]++;
                redHist[(int)((p >> 16) & 0xFF)]++;
                blueHist[(int)(p & 0xFF)]++;
                alphaHist[(int)((p >> 24) & 0xFF)]++;
            }
            else
            {
                greenHist[NumLiteralCodes + Vp8lLz77.PrefixEncode(t.Length).Code]++;
                distanceHist[Vp8lLz77.PrefixEncode((int)t.Data).Code]++;
            }
        }

        HuffmanCode green = WriteHuffmanCode(bw, greenHist);
        HuffmanCode red = WriteHuffmanCode(bw, redHist);
        HuffmanCode blue = WriteHuffmanCode(bw, blueHist);
        HuffmanCode alpha = WriteHuffmanCode(bw, alphaHist);
        HuffmanCode distance = WriteHuffmanCode(bw, distanceHist);

        foreach (Vp8lLz77.Token t in tokens)
        {
            if (t.Length == 0)
            {
                uint p = t.Data;
                int g = (int)((p >> 8) & 0xFF);
                int r = (int)((p >> 16) & 0xFF);
                int b = (int)(p & 0xFF);
                int a = (int)((p >> 24) & 0xFF);
                bw.PutBits(green.Codes[g], green.Lengths[g]);
                bw.PutBits(red.Codes[r], red.Lengths[r]);
                bw.PutBits(blue.Codes[b], blue.Lengths[b]);
                bw.PutBits(alpha.Codes[a], alpha.Lengths[a]);
            }
            else
            {
                (int lengthCode, int lengthExtraBits, int lengthExtraValue) = Vp8lLz77.PrefixEncode(t.Length);
                int greenSymbol = NumLiteralCodes + lengthCode;
                bw.PutBits(green.Codes[greenSymbol], green.Lengths[greenSymbol]);
                if (lengthExtraBits > 0)
                {
                    bw.PutBits((uint)lengthExtraValue, lengthExtraBits);
                }

                (int distCode, int distExtraBits, int distExtraValue) = Vp8lLz77.PrefixEncode((int)t.Data);
                bw.PutBits(distance.Codes[distCode], distance.Lengths[distCode]);
                if (distExtraBits > 0)
                {
                    bw.PutBits((uint)distExtraValue, distExtraBits);
                }
            }
        }
    }

    private static uint PackArgb(byte a, byte r, byte g, byte b) =>
        ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;

    private static uint SubtractArgb(uint x, uint y)
    {
        byte a = (byte)((x >> 24) - (y >> 24));
        byte r = (byte)((x >> 16) - (y >> 16));
        byte g = (byte)((x >> 8) - (y >> 8));
        byte b = (byte)(x - y);
        return PackArgb(a, r, g, b);
    }

    /// <summary>
    /// Pixel-bundling shift implied by a palette size (Spec §4.4): the decoder derives
    /// this purely from the color-table size, so the encoder must match it.
    /// </summary>
    internal static int BundleBitsForColorCount(int colorCount) =>
        colorCount <= 2 ? 3 : colorCount <= 4 ? 2 : colorCount <= 16 ? 1 : 0;

    private static void ValidateDimensions(int width, int height)
    {
        if (width is < 1 or > WebpContainerWriter.MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "width out of range.");
        }

        if (height is < 1 or > WebpContainerWriter.MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "height out of range.");
        }
    }

    private static HuffmanCode WriteHuffmanCode(Vp8lBitWriter bw, int[] histogram)
    {
        int alphabetSize = histogram.Length;

        int usedCount = 0;
        int first = 0;
        int second = 0;
        for (int s = 0; s < alphabetSize; s++)
        {
            if (histogram[s] > 0)
            {
                if (usedCount == 0)
                {
                    first = s;
                }
                else if (usedCount == 1)
                {
                    second = s;
                }

                usedCount++;
                if (usedCount >= 3)
                {
                    break;
                }
            }
        }

        if (usedCount <= 2 && first < 256 && second < 256)
        {
            var lengths = new byte[alphabetSize];

            // 0 or 1 distinct symbols -> single-symbol code: the symbol decodes with
            // ZERO bits, so emitting it costs nothing (crucial for the constant R/B/A
            // channels of a color-indexed image).
            if (usedCount <= 1)
            {
                int symbol = usedCount == 0 ? 0 : first;
                WriteSimpleCodeOneSymbol(bw, symbol);
                return new HuffmanCode(lengths, new ushort[alphabetSize]);
            }

            // Exactly two symbols: a 1-bit code each.
            int s0 = first;
            int s1 = second;
            if (s0 > s1)
            {
                (s0, s1) = (s1, s0);
            }

            WriteSimpleCodeTwoSymbols(bw, s0, s1);
            lengths[s0] = 1;
            lengths[s1] = 1;
            ushort[] codes = CanonicalHuffman.BuildReversedCodes(lengths);
            return new HuffmanCode(lengths, codes);
        }

        byte[] normalLengths = CanonicalHuffman.BuildCodeLengths(histogram, CanonicalHuffman.MaxCodeLength);
        WriteNormalCode(bw, normalLengths);
        ushort[] normalCodes = CanonicalHuffman.BuildReversedCodes(normalLengths);
        return new HuffmanCode(normalLengths, normalCodes);
    }

    private static void WriteSimpleCodeOneSymbol(Vp8lBitWriter bw, int symbol)
    {
        bw.PutBits(1, 1);  // simple code
        bw.PutBits(0, 1);  // num_symbols - 1 == 0 (one symbol)
        WriteFirstSimpleSymbol(bw, symbol);
    }

    private static void WriteSimpleCodeTwoSymbols(Vp8lBitWriter bw, int symbol0, int symbol1)
    {
        bw.PutBits(1, 1);  // simple code
        bw.PutBits(1, 1);  // num_symbols - 1 == 1 (two symbols)
        WriteFirstSimpleSymbol(bw, symbol0);
        bw.PutBits((uint)symbol1, 8);
    }

    private static void WriteFirstSimpleSymbol(Vp8lBitWriter bw, int symbol)
    {
        if (symbol <= 1)
        {
            bw.PutBits(0, 1);             // first symbol stored in 1 bit
            bw.PutBits((uint)symbol, 1);
        }
        else
        {
            bw.PutBits(1, 1);             // first symbol stored in 8 bits
            bw.PutBits((uint)symbol, 8);
        }
    }

    private static void WriteNormalCode(Vp8lBitWriter bw, byte[] codeLengths)
    {
        bw.PutBits(0, 1); // not a simple code

        List<CodeLengthToken> tokens = RleEncodeCodeLengths(codeLengths);

        var clHist = new int[19];
        foreach (CodeLengthToken t in tokens)
        {
            clHist[t.Symbol]++;
        }

        byte[] clLengths = CanonicalHuffman.BuildCodeLengths(clHist, 7);
        ushort[] clCodes = CanonicalHuffman.BuildReversedCodes(clLengths);

        int num = 19;
        while (num > 4 && clLengths[CodeLengthCodeOrder[num - 1]] == 0)
        {
            num--;
        }

        bw.PutBits((uint)(num - 4), 4);
        for (int i = 0; i < num; i++)
        {
            bw.PutBits(clLengths[CodeLengthCodeOrder[i]], 3);
        }

        bw.PutBits(0, 1); // max_symbol selector 0 => use the full alphabet

        foreach (CodeLengthToken t in tokens)
        {
            bw.PutBits(clCodes[t.Symbol], clLengths[t.Symbol]);
            switch (t.Symbol)
            {
                case 16:
                    bw.PutBits((uint)t.ExtraValue, 2);
                    break;
                case 17:
                    bw.PutBits((uint)t.ExtraValue, 3);
                    break;
                case 18:
                    bw.PutBits((uint)t.ExtraValue, 7);
                    break;
            }
        }
    }

    private static List<CodeLengthToken> RleEncodeCodeLengths(byte[] lengths)
    {
        var tokens = new List<CodeLengthToken>();
        int n = lengths.Length;
        int i = 0;
        while (i < n)
        {
            int value = lengths[i];
            int runStart = i;
            while (i < n && lengths[i] == value)
            {
                i++;
            }

            int runLength = i - runStart;
            if (value == 0)
            {
                while (runLength >= 11)
                {
                    int count = Math.Min(runLength, 138);
                    tokens.Add(new CodeLengthToken(18, count - 11));
                    runLength -= count;
                }

                while (runLength >= 3)
                {
                    int count = Math.Min(runLength, 10);
                    tokens.Add(new CodeLengthToken(17, count - 3));
                    runLength -= count;
                }

                while (runLength > 0)
                {
                    tokens.Add(new CodeLengthToken(0, 0));
                    runLength--;
                }
            }
            else
            {
                tokens.Add(new CodeLengthToken(value, 0));
                runLength--;
                while (runLength >= 3)
                {
                    int count = Math.Min(runLength, 6);
                    tokens.Add(new CodeLengthToken(16, count - 3));
                    runLength -= count;
                }

                while (runLength > 0)
                {
                    tokens.Add(new CodeLengthToken(value, 0));
                    runLength--;
                }
            }
        }

        return tokens;
    }

    private readonly struct CodeLengthToken
    {
        internal CodeLengthToken(int symbol, int extraValue)
        {
            Symbol = symbol;
            ExtraValue = extraValue;
        }

        internal int Symbol { get; }

        internal int ExtraValue { get; }
    }

    private readonly struct HuffmanCode
    {
        internal HuffmanCode(byte[] lengths, ushort[] codes)
        {
            Lengths = lengths;
            Codes = codes;
        }

        internal byte[] Lengths { get; }

        internal ushort[] Codes { get; }
    }
}
