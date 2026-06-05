// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Jpeg;

/// <summary>
/// A JPEG Huffman table built from a <c>DHT</c> segment's 16 code-length counts (BITS)
/// and the run of symbol values (HUFFVAL), per ITU-T T.81 Annex C. Decoding uses the
/// canonical min/max-code procedure of Annex F (Figure F.16): grow the code one bit at a
/// time until it falls within the range of codes of the current length, then index HUFFVAL.
/// </summary>
internal sealed class JpegHuffmanTable
{
    // Indexed by code length 1..16. _maxCode[l] == -1 marks "no codes of this length".
    private readonly int[] _maxCode = new int[17];
    private readonly int[] _minCode = new int[17];
    private readonly int[] _valPtr = new int[17];
    private readonly byte[] _values;

    /// <summary>Builds the table from a DHT entry.</summary>
    /// <param name="bits">The 16 BITS counts (codes of length 1..16).</param>
    /// <param name="values">The HUFFVAL symbols, length == sum(<paramref name="bits"/>).</param>
    internal JpegHuffmanTable(ReadOnlySpan<byte> bits, ReadOnlySpan<byte> values)
    {
        if (bits.Length != 16)
        {
            throw new InvalidDataException("JPEG DHT: BITS must be 16 bytes.");
        }

        _values = values.ToArray();

        // Generate the per-symbol code sizes (T.81 Figure C.1), then the canonical codes
        // (Figure C.2), and finally the decode tables (Figure F.15).
        var total = _values.Length;
        var huffSize = new int[total];
        var k = 0;
        for (var l = 1; l <= 16; l++)
        {
            for (var i = 0; i < bits[l - 1]; i++)
            {
                huffSize[k++] = l;
            }
        }

        var huffCode = new int[total];
        var code = 0;
        var p = 0;
        if (total > 0)
        {
            var si = huffSize[0];
            while (p < total)
            {
                while (p < total && huffSize[p] == si)
                {
                    huffCode[p++] = code++;
                }

                code <<= 1;
                si++;
            }
        }

        p = 0;
        for (var l = 1; l <= 16; l++)
        {
            if (bits[l - 1] == 0)
            {
                _maxCode[l] = -1;
            }
            else
            {
                _valPtr[l] = p;
                _minCode[l] = huffCode[p];
                p += bits[l - 1];
                _maxCode[l] = huffCode[p - 1];
            }
        }
    }

    /// <summary>Decodes the next Huffman-coded symbol from the bit stream (T.81 Figure F.16).</summary>
    internal int Decode(ref JpegBitReader reader)
    {
        var code = reader.ReadBit();
        var l = 1;
        while (code > _maxCode[l])
        {
            code = (code << 1) | reader.ReadBit();
            if (++l > 16)
            {
                throw new InvalidDataException("JPEG: invalid Huffman code (no matching symbol).");
            }
        }

        return _values[_valPtr[l] + (code - _minCode[l])];
    }
}
