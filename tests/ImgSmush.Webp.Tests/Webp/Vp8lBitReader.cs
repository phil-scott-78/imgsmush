// SPDX-License-Identifier: MIT
// TEST-ONLY LSB-first VP8L bit reader + canonical-Huffman decoder, used to verify
// Vp8lBitWriter and CanonicalHuffman by exact round-trip. Never shipped.

using ImgSmush.Internal.Webp;

namespace ImgSmush.Webp.Tests.Webp;

/// <summary>Reads a VP8L bitstream least-significant-bit first (WebP Lossless Spec §2).</summary>
internal sealed class Vp8lBitReader
{
    private readonly byte[] _in;
    private long _bitPos;

    internal Vp8lBitReader(ReadOnlySpan<byte> data)
    {
        _in = data.ToArray();
    }

    internal int ReadBit()
    {
        int byteIndex = (int)(_bitPos >> 3);
        int bit = (int)(_bitPos & 7);
        _bitPos++;
        return byteIndex < _in.Length ? (_in[byteIndex] >> bit) & 1 : 0;
    }

    internal uint ReadBits(int numBits)
    {
        uint v = 0;
        for (int i = 0; i < numBits; i++)
        {
            v |= (uint)ReadBit() << i; // LSB-first: first bit read is bit 0
        }

        return v;
    }

    /// <summary>
    /// Decodes one symbol of a canonical Huffman code. Codes were written bit-reversed
    /// and LSB-first, so reading bit-by-bit and accumulating MSB-first reconstructs the
    /// canonical (MSB-first) code, which is matched against <paramref name="canonicalCodes"/>.
    /// </summary>
    internal int DecodeSymbol(IReadOnlyDictionary<int, int> codeToSymbol, ReadOnlySpan<byte> codeLengths, ushort[] canonicalCodes)
    {
        _ = codeLengths;
        _ = canonicalCodes;
        int code = 0;
        for (int len = 1; len <= CanonicalHuffman.MaxCodeLength; len++)
        {
            code = (code << 1) | ReadBit();
            if (codeToSymbol.TryGetValue((len << 16) | code, out int sym))
            {
                return sym;
            }
        }

        throw new InvalidOperationException("No Huffman code matched within the 15-bit limit.");
    }

    /// <summary>Builds a (length, canonical-code) → symbol lookup for <see cref="DecodeSymbol"/>.</summary>
    internal static Dictionary<int, int> BuildDecodeTable(ReadOnlySpan<byte> codeLengths, ushort[] canonicalCodes)
    {
        var table = new Dictionary<int, int>();
        for (int sym = 0; sym < codeLengths.Length; sym++)
        {
            int len = codeLengths[sym];
            if (len != 0)
            {
                table[(len << 16) | canonicalCodes[sym]] = sym;
            }
        }

        return table;
    }
}
