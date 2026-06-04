// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Webp;

/// <summary>
/// A canonical Huffman decoder for one VP8L alphabet — the read-side inverse of
/// <see cref="CanonicalHuffman"/> (which only builds codes). It reads its code-length
/// table from the stream (the "simple" 1–2 symbol form or the "normal" RLE-coded form,
/// WebP Lossless Spec §6.2) and then decodes symbols.
/// </summary>
/// <remarks>
/// Decoding uses a two-level lookup table (a root table of <see cref="RootBits"/> bits plus
/// per-prefix sub-tables for longer codes — the standard length-limited prefix-code decode,
/// as in zlib's inflate). One peek + one indexed read resolves a short code; a long code
/// costs a second indexed read. This replaces the earlier bit-by-bit canonical scan, which
/// did up to 15 iterations per symbol — the dominant cost of the lossless path. Because VP8L
/// stores codes bit-reversed in an LSB-first stream, the table is built with a reversed-key
/// increment so the first stream bits index it directly. A code with a single used symbol
/// still decodes with <em>zero</em> bits (the encoder relies on this for the constant channels
/// of a color-indexed image).
/// </remarks>
internal sealed class Vp8lHuffmanTable
{
    private const int RootBits = 8;
    private const int MaxCodeLength = 15;

    /// <summary>Permutation in which the 19 code-length-code lengths are stored (Spec §6.2.1).</summary>
    private static ReadOnlySpan<byte> CodeLengthCodeOrder =>
    [
        17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
    ];

    // Two-level table, entries packed as (codeLength << 24) | value. A root entry whose
    // length exceeds _rootBits is a sub-table pointer: value is the sub-table's base offset
    // minus the root index, and (length - _rootBits) is the sub-table's index width.
    private readonly int[] _table;
    private readonly int _rootBits;
    private readonly int _rootMask;
    private readonly int _single; // >= 0 for a zero-bit single-symbol code, else -1.

    private Vp8lHuffmanTable(int singleSymbol)
    {
        _single = singleSymbol;
        _table = [];
    }

    private Vp8lHuffmanTable(ReadOnlySpan<byte> codeLengths)
    {
        _single = -1;

        // A code with a single used symbol decodes with ZERO bits, whether it arrived in
        // the simple OR the normal (RLE) form (WebP Lossless Spec §6.2.1: a lone leaf node
        // "is marked with the length of 1 ... [though] no bits are consumed"). The encoder
        // only ever emits the simple form here, so this normal-form case appears solely in
        // foreign files — without it, the lone symbol would burn one spurious bit and desync.
        var used = 0;
        var lone = 0;
        var maxLen = 0;
        for (var i = 0; i < codeLengths.Length; i++)
        {
            if (codeLengths[i] != 0)
            {
                used++;
                lone = i;
                if (codeLengths[i] > maxLen)
                {
                    maxLen = codeLengths[i];
                }
            }
        }

        if (used == 1)
        {
            _single = lone;
            _table = [];
            return;
        }

        if (used == 0)
        {
            _table = []; // empty code: any use is malformed and throws on Decode.
            return;
        }

        _table = BuildTable(codeLengths, maxLen, out _rootBits);
        _rootMask = (1 << _rootBits) - 1;
    }

    /// <summary>Decodes one symbol, throwing <see cref="InvalidDataException"/> if no code matches.</summary>
    internal int Decode(Vp8lBitReader reader)
    {
        if (_single >= 0)
        {
            return _single; // zero-bit code
        }

        if (_table.Length == 0)
        {
            throw new InvalidDataException("VP8L: empty Huffman code.");
        }

        var rootIndex = (int)reader.PeekBits(_rootBits) & _rootMask;
        var entry = _table[rootIndex];
        var length = entry >> 24;
        if (length <= _rootBits)
        {
            reader.Consume(length);
            return entry & 0xFFFFFF;
        }

        // Long code: the root entry points to a sub-table indexed by the next bits.
        reader.Consume(_rootBits);
        var subBits = length - _rootBits;
        var subIndex = rootIndex + (entry & 0xFFFFFF) + ((int)reader.PeekBits(subBits) & ((1 << subBits) - 1));
        var sub = _table[subIndex];
        reader.Consume(sub >> 24);
        return sub & 0xFFFFFF;
    }

    /// <summary>
    /// Builds the two-level lookup table from per-symbol code lengths (the standard
    /// length-limited canonical decode build, with a reversed-bit key so it indexes directly
    /// from an LSB-first stream of bit-reversed codes).
    /// </summary>
    private static int[] BuildTable(ReadOnlySpan<byte> codeLengths, int maxLen, out int rootBits)
    {
        rootBits = Math.Min(RootBits, maxLen);

        Span<int> count = stackalloc int[MaxCodeLength + 1];
        for (var i = 0; i < codeLengths.Length; i++)
        {
            count[codeLengths[i]]++;
        }

        count[0] = 0;

        // Symbols ordered by (length, symbol) — the canonical assignment order.
        Span<int> nextSlot = stackalloc int[MaxCodeLength + 2];
        for (var len = 1; len <= maxLen; len++)
        {
            nextSlot[len + 1] = nextSlot[len] + count[len];
        }

        var sorted = new int[nextSlot[maxLen + 1]];
        for (var sym = 0; sym < codeLengths.Length; sym++)
        {
            int len = codeLengths[sym];
            if (len != 0)
            {
                sorted[nextSlot[len]++] = sym;
            }
        }

        var rootSize = 1 << rootBits;
        var table = new int[rootSize];
        var key = 0;     // reversed-bit prefix
        var symbol = 0;

        // Root level: codes no longer than rootBits resolve in the root table.
        for (int len = 1, step = 2; len <= rootBits; len++, step <<= 1)
        {
            for (; count[len] > 0; count[len]--)
            {
                Replicate(table, key, step, rootSize, (len << 24) | sorted[symbol++]);
                key = NextKey(key, len);
            }
        }

        // Longer codes spill into a sub-table per distinct root prefix.
        var mask = rootSize - 1;
        var low = -1;
        var tableBase = 0;
        var subSize = 0;
        for (int len = rootBits + 1, step = 2; len <= maxLen; len++, step <<= 1)
        {
            for (; count[len] > 0; count[len]--)
            {
                if ((key & mask) != low)
                {
                    low = key & mask;
                    var subBits = NextTableBitSize(count, len, rootBits);
                    subSize = 1 << subBits;
                    tableBase = table.Length;
                    Array.Resize(ref table, table.Length + subSize);
                    table[low] = ((rootBits + subBits) << 24) | (tableBase - low);
                }

                Replicate(table, tableBase + (key >> rootBits), step, subSize, ((len - rootBits) << 24) | sorted[symbol++]);
                key = NextKey(key, len);
            }
        }

        return table;
    }

    // Fills table[start + k*step] = code for all k in the half-open [0, end), back to front.
    private static void Replicate(int[] table, int start, int step, int end, int code)
    {
        var pos = end;
        do
        {
            pos -= step;
            table[start + pos] = code;
        }
        while (pos > 0);
    }

    // Increments a reversed-bit key of width len (carries propagate from the MSB downward).
    private static int NextKey(int key, int len)
    {
        var step = 1 << (len - 1);
        while ((key & step) != 0)
        {
            step >>= 1;
        }

        return step != 0 ? (key & (step - 1)) + step : key;
    }

    // Width (in bits) of the sub-table needed for the codes of length >= len under one prefix.
    private static int NextTableBitSize(ReadOnlySpan<int> count, int len, int rootBits)
    {
        var left = 1 << (len - rootBits);
        while (len < MaxCodeLength)
        {
            left -= count[len];
            if (left <= 0)
            {
                break;
            }

            len++;
            left <<= 1;
        }

        return len - rootBits;
    }

    /// <summary>
    /// Reads one Huffman code definition from the stream for an alphabet of
    /// <paramref name="alphabetSize"/> symbols (Spec §6.2).
    /// </summary>
    internal static Vp8lHuffmanTable Read(Vp8lBitReader reader, int alphabetSize)
    {
        if (reader.ReadBits(1) != 0)
        {
            return ReadSimpleCode(reader, alphabetSize);
        }

        return ReadNormalCode(reader, alphabetSize);
    }

    private static Vp8lHuffmanTable ReadSimpleCode(Vp8lBitReader reader, int alphabetSize)
    {
        var numSymbols = (int)reader.ReadBits(1) + 1;
        var isFirst8 = reader.ReadBits(1) != 0;
        var symbol0 = (int)reader.ReadBits(isFirst8 ? 8 : 1);
        if (symbol0 >= alphabetSize)
        {
            throw new InvalidDataException("VP8L: simple-code symbol out of range.");
        }

        if (numSymbols == 1)
        {
            return new Vp8lHuffmanTable(symbol0);
        }

        var symbol1 = (int)reader.ReadBits(8);
        if (symbol1 >= alphabetSize)
        {
            throw new InvalidDataException("VP8L: simple-code symbol out of range.");
        }

        var lengths = new byte[alphabetSize];
        lengths[symbol0] = 1;
        lengths[symbol1] = 1;
        return new Vp8lHuffmanTable(lengths);
    }

    private static Vp8lHuffmanTable ReadNormalCode(Vp8lBitReader reader, int alphabetSize)
    {
        // The 19 code-length-code lengths arrive in a fixed permutation, 3 bits each.
        var clLengths = new byte[19];
        var numCodeLengths = (int)reader.ReadBits(4) + 4;
        for (var i = 0; i < numCodeLengths; i++)
        {
            clLengths[CodeLengthCodeOrder[i]] = (byte)reader.ReadBits(3);
        }

        var clTable = new Vp8lHuffmanTable(clLengths);

        // Optional cap on how many symbols carry an explicit length (the rest are 0).
        int maxSymbol;
        if (reader.ReadBits(1) != 0)
        {
            var lengthNbits = 2 + (2 * (int)reader.ReadBits(3));
            maxSymbol = 2 + (int)reader.ReadBits(lengthNbits);
            if (maxSymbol > alphabetSize)
            {
                throw new InvalidDataException("VP8L: max_symbol exceeds the alphabet size.");
            }
        }
        else
        {
            maxSymbol = alphabetSize;
        }

        var lengths = new byte[alphabetSize];
        var symbol = 0;
        var prevLength = 8;
        while (symbol < alphabetSize && maxSymbol-- > 0)
        {
            var clSym = clTable.Decode(reader);
            if (clSym < 16)
            {
                lengths[symbol++] = (byte)clSym;
                if (clSym != 0)
                {
                    prevLength = clSym;
                }
            }
            else
            {
                int repeat;
                int fill;
                if (clSym == 16)
                {
                    repeat = (int)reader.ReadBits(2) + 3;
                    fill = prevLength;
                }
                else if (clSym == 17)
                {
                    repeat = (int)reader.ReadBits(3) + 3;
                    fill = 0;
                }
                else
                {
                    repeat = (int)reader.ReadBits(7) + 11;
                    fill = 0;
                }

                while (repeat-- > 0 && symbol < alphabetSize)
                {
                    lengths[symbol++] = (byte)fill;
                }
            }
        }

        return new Vp8lHuffmanTable(lengths);
    }
}
