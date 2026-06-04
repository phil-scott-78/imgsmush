// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Reads a VP8L bitstream <em>least-significant-bit first</em> — the exact inverse of
/// <see cref="Vp8lBitWriter"/> (WebP Lossless Spec §2). The first bit read is bit 0 of
/// the first byte, and multi-bit values are returned with the first-read bit as the
/// least significant bit.
/// </summary>
/// <remarks>
/// Bits are pulled into a 64-bit accumulator a byte at a time, so the common single-bit
/// reads of the Huffman decoder stay branch-cheap. Reading past the end of the buffer
/// yields zero bits and latches <see cref="Eof"/>; the decoder treats a latched EOF as a
/// truncated stream (<see cref="System.IO.InvalidDataException"/>). The largest single
/// read is 32 bits, and the accumulator is topped up to at least 57 bits whenever input
/// remains, so a non-EOF read always has enough bits.
/// </remarks>
internal sealed class Vp8lBitReader
{
    private readonly byte[] _data;
    private readonly int _end;
    private int _bytePos;
    private ulong _buffer;
    private int _bitCount;
    private bool _eof;

    /// <summary>Creates a reader over <paramref name="data"/>[<paramref name="start"/> .. start+length).</summary>
    internal Vp8lBitReader(byte[] data, int start, int length)
    {
        _data = data;
        _bytePos = start;
        _end = start + length;
    }

    /// <summary>True once a read ran past the end of the buffer (the stream is truncated).</summary>
    internal bool Eof => _eof;

    /// <summary>
    /// Reads the low <paramref name="numBits"/> bits (0..32), least-significant bit first.
    /// On underrun the missing high bits read as zero and <see cref="Eof"/> latches.
    /// </summary>
    internal uint ReadBits(int numBits)
    {
        if (numBits == 0)
        {
            return 0;
        }

        if (_bitCount < numBits)
        {
            Fill();
            if (_bitCount < numBits)
            {
                // Truncated: return whatever bits remain, zero-extended, and latch EOF.
                var avail = _bitCount;
                var partial = (uint)(_buffer & Mask(avail));
                _buffer = 0;
                _bitCount = 0;
                _eof = true;
                return partial;
            }
        }

        var value = (uint)(_buffer & Mask(numBits));
        _buffer >>= numBits;
        _bitCount -= numBits;
        return value;
    }

    /// <summary>
    /// Returns the next <paramref name="numBits"/> bits (least-significant first) <em>without</em>
    /// consuming them — for the table-driven Huffman decoder, which looks at a fixed window, finds
    /// the symbol, then consumes only its true code length via <see cref="Consume"/>. Past the end
    /// the missing high bits read as zero (and the following <see cref="Consume"/> latches EOF).
    /// </summary>
    internal uint PeekBits(int numBits)
    {
        if (_bitCount < numBits)
        {
            Fill();
        }

        return (uint)(_buffer & Mask(numBits));
    }

    /// <summary>Drops <paramref name="numBits"/> already-peeked bits; latches <see cref="Eof"/> on underrun.</summary>
    internal void Consume(int numBits)
    {
        if (_bitCount < numBits)
        {
            _eof = true;
            _buffer = 0;
            _bitCount = 0;
            return;
        }

        _buffer >>= numBits;
        _bitCount -= numBits;
    }

    /// <summary>Reads a single bit (least-significant bit first); 0 on underrun.</summary>
    internal int ReadBit()
    {
        if (_bitCount == 0)
        {
            Fill();
            if (_bitCount == 0)
            {
                _eof = true;
                return 0;
            }
        }

        var bit = (int)(_buffer & 1);
        _buffer >>= 1;
        _bitCount--;
        return bit;
    }

    private static ulong Mask(int numBits) => numBits >= 64 ? ~0UL : (1UL << numBits) - 1UL;

    private void Fill()
    {
        // Keep the accumulator topped up to within one byte of 64 bits.
        while (_bitCount <= 56 && _bytePos < _end)
        {
            _buffer |= (ulong)_data[_bytePos++] << _bitCount;
            _bitCount += 8;
        }
    }
}
