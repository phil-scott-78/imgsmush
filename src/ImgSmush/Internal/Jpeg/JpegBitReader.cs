// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Jpeg;

/// <summary>
/// MSB-first entropy bit reader for a baseline JPEG scan (ITU-T T.81 §F.2.2). Reads
/// big-endian bits out of the entropy-coded segment, transparently unstuffing the
/// <c>0xFF 0x00</c> byte stuffing and stopping at any marker. Restart markers
/// (<c>0xFFD0</c>..<c>0xFFD7</c>) are resynchronised explicitly via
/// <see cref="RestartSync"/>; every other marker ends the segment.
/// </summary>
/// <remarks>
/// A <see langword="ref struct"/> over the source span: it carries no heap state and is
/// threaded through the scan decode by <c>ref</c>. Because it fetches exactly one data
/// byte at a time (only when the accumulator runs dry) the accumulator never holds a
/// whole un-consumed byte, so <see cref="Position"/> after a byte-align is simply the
/// next unread byte — which is what the outer marker walk resumes from.
/// </remarks>
internal ref struct JpegBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;       // index of the next byte to fetch from _data
    private uint _acc;      // bit accumulator, valid bits right-aligned
    private int _accBits;   // number of valid low bits in _acc (0..8 between reads)
    private bool _eod;      // bumped into a marker (or ran out of bytes): no more bits
    private int _marker;    // the marker byte seen at end-of-data (0 = none, -1 = EOF)

    internal JpegBitReader(ReadOnlySpan<byte> data, int pos)
    {
        _data = data;
        _pos = pos;
        _acc = 0;
        _accBits = 0;
        _eod = false;
        _marker = 0;
    }

    /// <summary>The next unread byte index — the resume point for the marker walk after a scan.</summary>
    internal int Position => _pos;

    /// <summary>True once a marker (or end-of-input) has halted the bit stream.</summary>
    internal readonly bool HitMarker => _eod;

    /// <summary>The marker byte that ended the segment (0 if none, -1 at end-of-input).</summary>
    internal readonly int Marker => _marker;

    // Pull exactly one data byte into the accumulator, unstuffing 0xFF00 and halting at markers.
    private void FetchByte()
    {
        if (_eod)
        {
            return; // no more real bits; callers treat the shortfall as zero fill bits
        }

        if (_pos >= _data.Length)
        {
            _eod = true;
            _marker = -1;
            return;
        }

        int b = _data[_pos];
        if (b == 0xFF)
        {
            var n = _pos + 1 < _data.Length ? _data[_pos + 1] : 0;
            if (n == 0x00)
            {
                _pos += 2; // a stuffed literal 0xFF
            }
            else
            {
                _eod = true;     // a real marker: stop, leaving _pos pointing at the 0xFF
                _marker = n;
                return;
            }
        }
        else
        {
            _pos += 1;
        }

        _acc = (_acc << 8) | (uint)b;
        _accBits += 8;
    }

    /// <summary>Reads one bit (0 past end-of-data, matching a well-formed stream's fill bits).</summary>
    internal int ReadBit()
    {
        if (_accBits == 0)
        {
            FetchByte();
            if (_accBits == 0)
            {
                return 0;
            }
        }

        _accBits--;
        return (int)((_acc >> _accBits) & 1u);
    }

    /// <summary>Reads <paramref name="count"/> bits MSB-first as an unsigned value (T.81 RECEIVE).</summary>
    internal int Receive(int count)
    {
        var v = 0;
        while (count-- > 0)
        {
            v = (v << 1) | ReadBit();
        }

        return v;
    }

    /// <summary>
    /// Reads <paramref name="count"/> bits and sign-extends them per T.81 §F.2.2.1 (EXTEND):
    /// a value whose leading bit is 0 is negative.
    /// </summary>
    internal int ReceiveExtend(int count)
    {
        if (count == 0)
        {
            return 0;
        }

        var v = Receive(count);
        if (v < (1 << (count - 1)))
        {
            v += (-1 << count) + 1;
        }

        return v;
    }

    /// <summary>
    /// Discards the current partial byte (the 1-fill bits) and consumes the next restart
    /// marker, leaving the reader aligned to resume the following interval. Lenient: tolerates
    /// fill <c>0xFF</c> bytes and a marker that was already reached while fetching.
    /// </summary>
    internal void RestartSync()
    {
        _accBits = 0;
        _acc = 0;
        _eod = false;
        _marker = 0;

        while (_pos + 1 < _data.Length)
        {
            if (_data[_pos] != 0xFF)
            {
                _pos++;
                continue;
            }

            var n = _data[_pos + 1];
            if (n is >= 0xD0 and <= 0xD7)
            {
                _pos += 2; // the expected RSTn
                return;
            }

            if (n == 0xFF)
            {
                _pos++; // a fill byte before the marker
                continue;
            }

            if (n == 0x00)
            {
                _pos += 2; // stray stuffed byte; keep scanning
                continue;
            }

            // Any other marker where a restart was expected: a malformed/short stream.
            _eod = true;
            _marker = n;
            return;
        }

        _eod = true;
        _marker = -1;
    }
}
