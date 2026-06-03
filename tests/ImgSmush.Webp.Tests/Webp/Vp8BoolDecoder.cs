// SPDX-License-Identifier: MIT
// TEST-ONLY clean-room VP8 boolean decoder (RFC 6386 §7.2). It exists purely to
// verify the ImgSmush Vp8BoolEncoder via round-trip; it is never shipped in the
// library. Written from the RFC, independent of the encoder's code path, so that
// agreement between the two is real evidence of bitstream correctness.

namespace ImgSmush.Webp.Tests.Webp;

/// <summary>
/// Reference VP8 boolean arithmetic decoder, RFC 6386 §7.2. The decoder reads the
/// first two bytes into <c>value</c>, keeps <c>range</c> in <c>[128, 255]</c>, and
/// renormalises by pulling in one input byte every eight shifts.
/// </summary>
internal sealed class Vp8BoolDecoder
{
    private readonly byte[] _in;
    private int _pos;
    private uint _range;
    private uint _value;
    private int _bitCount;

    internal Vp8BoolDecoder(ReadOnlySpan<byte> data)
    {
        _in = data.ToArray();
        _range = 255;
        _bitCount = 0;
        uint b0 = NextByte();
        uint b1 = NextByte();
        _value = (b0 << 8) | b1;
    }

    /// <summary>Decodes one boolean against probability <paramref name="prob"/> (RFC §7.2 <c>read_bool</c>).</summary>
    internal int ReadBool(int prob)
    {
        uint split = 1u + (((_range - 1u) * (uint)prob) >> 8);
        uint bigSplit = split << 8;

        int ret;
        if (_value >= bigSplit)
        {
            ret = 1;
            _range -= split;
            _value -= bigSplit;
        }
        else
        {
            ret = 0;
            _range = split;
        }

        while (_range < 128u)
        {
            _value <<= 1;
            _range <<= 1;
            if (++_bitCount == 8)
            {
                _bitCount = 0;
                _value |= NextByte();
            }
        }

        return ret;
    }

    internal bool ReadFlag() => ReadBool(128) != 0;

    internal uint ReadLiteral(int numBits)
    {
        uint v = 0;
        for (int i = 0; i < numBits; i++)
        {
            v = (v << 1) | (uint)ReadBool(128);
        }

        return v;
    }

    internal int ReadSignedLiteral(int magnitudeBits)
    {
        int magnitude = (int)ReadLiteral(magnitudeBits);
        return ReadBool(128) != 0 ? -magnitude : magnitude;
    }

    // Past the end of the buffer the decoder reads zero bytes; the encoder's flush
    // appends enough trailing bytes that valid streams never depend on this.
    private uint NextByte() => _pos < _in.Length ? _in[_pos++] : 0u;
}
