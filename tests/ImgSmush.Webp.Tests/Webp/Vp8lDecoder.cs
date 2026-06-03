// SPDX-License-Identifier: MIT
// TEST-ONLY minimal VP8L decoder, written independently from the WebP Lossless
// Spec to give the encoder a fast, granular self-round-trip gate. It understands
// the baselines the encoder emits: straight ARGB literals and the color-indexing
// transform (no color cache / LZ77 / predictor yet). ImageSharp/dwebp remain the
// independent ground-truth oracles.

using ImgSmush.Internal.Webp;

namespace ImgSmush.Webp.Tests.Webp;

internal sealed class Vp8lDecoder
{
    private const int GreenAlphabetSize = 256 + 24; // no color cache
    private const int ColorIndexingTransform = 3;

    private static readonly byte[] CodeLengthCodeOrder =
    {
        17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
    };

    internal int Width { get; private set; }

    internal int Height { get; private set; }

    internal bool AlphaIsUsed { get; private set; }

    /// <summary>Decodes a bare VP8L bitstream to tightly-packed RGBA bytes.</summary>
    internal byte[] Decode(ReadOnlySpan<byte> vp8l)
    {
        var r = new Vp8lBitReader(vp8l);

        int signature = (int)r.ReadBits(8);
        if (signature != 0x2F)
        {
            throw new InvalidOperationException($"Bad VP8L signature 0x{signature:X2}.");
        }

        Width = (int)r.ReadBits(14) + 1;
        Height = (int)r.ReadBits(14) + 1;
        AlphaIsUsed = r.ReadBits(1) != 0;
        int version = (int)r.ReadBits(3);
        if (version != 0)
        {
            throw new InvalidOperationException($"Unsupported VP8L version {version}.");
        }

        // Transforms (level 0 only).
        uint[]? palette = null;
        int bundleBits = 0;
        while (r.ReadBits(1) != 0)
        {
            int type = (int)r.ReadBits(2);
            if (type != ColorIndexingTransform)
            {
                throw new NotSupportedException($"Transform type {type} not handled by the baseline decoder.");
            }

            int colorCount = (int)r.ReadBits(8) + 1;
            bundleBits = colorCount <= 2 ? 3 : colorCount <= 4 ? 2 : colorCount <= 16 ? 1 : 0;
            uint[] delta = DecodeEntropyImage(r, colorCount, colorCount, allowMetaHuffman: false);
            palette = new uint[colorCount];
            palette[0] = delta[0];
            for (int i = 1; i < colorCount; i++)
            {
                palette[i] = AddArgb(palette[i - 1], delta[i]);
            }
        }

        long pixelCount = (long)Width * Height;
        var rgba = new byte[pixelCount * 4];

        if (palette is null)
        {
            uint[] main = DecodeEntropyImage(r, (int)pixelCount, Width, allowMetaHuffman: true);
            for (long i = 0; i < pixelCount; i++)
            {
                Store(rgba, (int)(i * 4), main[i]);
            }

            return rgba;
        }

        int pixelsPerPacked = 1 << bundleBits;
        int bitsPerIndex = 8 >> bundleBits;
        int indexMask = (1 << bitsPerIndex) - 1;
        int packedWidth = (Width + pixelsPerPacked - 1) >> bundleBits;
        uint[] packed = DecodeEntropyImage(r, packedWidth * Height, packedWidth, allowMetaHuffman: true);

        for (int y = 0; y < Height; y++)
        {
            int packedRowBase = y * packedWidth;
            int rowBase = y * Width;
            for (int x = 0; x < Width; x++)
            {
                int c = x >> bundleBits;
                int sub = x & (pixelsPerPacked - 1);
                int green = (int)((packed[packedRowBase + c] >> 8) & 0xFF);
                int idx = (green >> (sub * bitsPerIndex)) & indexMask;
                Store(rgba, (rowBase + x) * 4, palette[idx]);
            }
        }

        return rgba;
    }

    private static void Store(byte[] rgba, int offset, uint pixel)
    {
        rgba[offset] = (byte)(pixel >> 16);     // R
        rgba[offset + 1] = (byte)(pixel >> 8);  // G
        rgba[offset + 2] = (byte)pixel;         // B
        rgba[offset + 3] = (byte)(pixel >> 24); // A
    }

    private static uint[] DecodeEntropyImage(Vp8lBitReader r, int count, int xsize, bool allowMetaHuffman)
    {
        if (r.ReadBits(1) != 0)
        {
            throw new NotSupportedException("Color cache not handled by the baseline decoder.");
        }

        if (allowMetaHuffman && r.ReadBits(1) != 0)
        {
            throw new NotSupportedException("Meta-Huffman not handled by the baseline decoder.");
        }

        CanonicalDecoder green = ReadHuffmanCode(r, GreenAlphabetSize);
        CanonicalDecoder red = ReadHuffmanCode(r, 256);
        CanonicalDecoder blue = ReadHuffmanCode(r, 256);
        CanonicalDecoder alpha = ReadHuffmanCode(r, 256);
        CanonicalDecoder distance = ReadHuffmanCode(r, 40);

        var argb = new uint[count];
        int pos = 0;
        while (pos < count)
        {
            int g = green.Decode(r);
            if (g < 256)
            {
                int rr = red.Decode(r);
                int bb = blue.Decode(r);
                int aa = alpha.Decode(r);
                argb[pos++] = ((uint)aa << 24) | ((uint)rr << 16) | ((uint)g << 8) | (uint)bb;
            }
            else
            {
                int lengthCode = g - 256;
                int length = Vp8lLz77.PrefixValue(lengthCode, (int)r.ReadBits(Vp8lLz77.PrefixExtraBits(lengthCode)));
                int distCode = distance.Decode(r);
                int distanceValue = Vp8lLz77.PrefixValue(distCode, (int)r.ReadBits(Vp8lLz77.PrefixExtraBits(distCode)));
                int dist = Vp8lLz77.PlaneValueToDistance(distanceValue, xsize);
                for (int k = 0; k < length; k++)
                {
                    argb[pos] = argb[pos - dist];
                    pos++;
                }
            }
        }

        return argb;
    }

    private static uint AddArgb(uint x, uint y)
    {
        byte a = (byte)((x >> 24) + (y >> 24));
        byte r = (byte)((x >> 16) + (y >> 16));
        byte g = (byte)((x >> 8) + (y >> 8));
        byte b = (byte)(x + y);
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    private static CanonicalDecoder ReadHuffmanCode(Vp8lBitReader r, int alphabetSize)
    {
        var lengths = new byte[alphabetSize];

        bool simple = r.ReadBits(1) != 0;
        if (simple)
        {
            int numSymbols = (int)r.ReadBits(1) + 1;
            bool first8 = r.ReadBits(1) != 0;
            int symbol0 = (int)r.ReadBits(first8 ? 8 : 1);
            if (numSymbols == 1)
            {
                // Single-symbol code: decodes with zero bits.
                return CanonicalDecoder.Single(symbol0);
            }

            int symbol1 = (int)r.ReadBits(8);
            lengths[symbol0] = 1;
            lengths[symbol1] = 1;
            return new CanonicalDecoder(lengths);
        }

        var clLengths = new byte[19];
        int numCodeLengths = (int)r.ReadBits(4) + 4;
        for (int i = 0; i < numCodeLengths; i++)
        {
            clLengths[CodeLengthCodeOrder[i]] = (byte)r.ReadBits(3);
        }

        var clDecoder = new CanonicalDecoder(clLengths);

        int maxSymbol;
        if (r.ReadBits(1) != 0)
        {
            int lengthNbits = 2 + (2 * (int)r.ReadBits(3));
            maxSymbol = 2 + (int)r.ReadBits(lengthNbits);
        }
        else
        {
            maxSymbol = alphabetSize;
        }

        int symbol = 0;
        int prev = 8;
        while (symbol < alphabetSize && maxSymbol-- > 0)
        {
            int clSym = clDecoder.Decode(r);
            if (clSym < 16)
            {
                lengths[symbol++] = (byte)clSym;
                if (clSym != 0)
                {
                    prev = clSym;
                }
            }
            else
            {
                int repeat;
                int fill;
                if (clSym == 16)
                {
                    repeat = (int)r.ReadBits(2) + 3;
                    fill = prev;
                }
                else if (clSym == 17)
                {
                    repeat = (int)r.ReadBits(3) + 3;
                    fill = 0;
                }
                else
                {
                    repeat = (int)r.ReadBits(7) + 11;
                    fill = 0;
                }

                while (repeat-- > 0 && symbol < alphabetSize)
                {
                    lengths[symbol++] = (byte)fill;
                }
            }
        }

        return new CanonicalDecoder(lengths);
    }

    private sealed class CanonicalDecoder
    {
        private readonly Dictionary<int, int> _map = new();
        private readonly int _maxLen;
        private readonly int _single = -1;

        internal CanonicalDecoder(byte[] lengths)
        {
            ushort[] canonical = CanonicalHuffman.BuildCanonicalCodes(lengths);
            for (int s = 0; s < lengths.Length; s++)
            {
                if (lengths[s] != 0)
                {
                    _map[(lengths[s] << 16) | canonical[s]] = s;
                    if (lengths[s] > _maxLen)
                    {
                        _maxLen = lengths[s];
                    }
                }
            }
        }

        private CanonicalDecoder(int singleSymbol) => _single = singleSymbol;

        internal static CanonicalDecoder Single(int symbol) => new(symbol);

        internal int Decode(Vp8lBitReader r)
        {
            if (_single >= 0)
            {
                return _single; // zero-bit code
            }

            int code = 0;
            for (int len = 1; len <= _maxLen; len++)
            {
                code = (code << 1) | r.ReadBit();
                if (_map.TryGetValue((len << 16) | code, out int sym))
                {
                    return sym;
                }
            }

            throw new InvalidOperationException("No VP8L Huffman code matched.");
        }
    }
}
