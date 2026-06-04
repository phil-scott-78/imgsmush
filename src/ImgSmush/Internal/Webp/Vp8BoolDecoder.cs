// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Webp;

/// <summary>
/// The VP8 boolean arithmetic decoder (RFC 6386 §7) — the read-side inverse of
/// <see cref="Vp8BoolEncoder"/>. Each bool is decoded against an 8-bit probability; the
/// renormalisation pulls in one input byte every eight shifts. Two instances run at once
/// when decoding a frame: one over the first (header) partition and one over the token
/// partition.
/// </summary>
internal sealed class Vp8BoolDecoder
{
    private readonly byte[] _data;
    private readonly int _end;
    private int _pos;
    private uint _range;
    private uint _value;
    private int _bitCount;

    /// <summary>Creates a decoder over <paramref name="data"/>[<paramref name="start"/> .. start+length).</summary>
    internal Vp8BoolDecoder(byte[] data, int start, int length)
    {
        _data = data;
        _pos = start;
        _end = start + length;
        _range = 255;
        _bitCount = 0;
        var b0 = NextByte();
        var b1 = NextByte();
        _value = (b0 << 8) | b1;
    }

    /// <summary>Decodes one boolean against probability <paramref name="prob"/> (RFC §7.3 <c>read_bool</c>).</summary>
    internal int ReadBool(int prob)
    {
        var split = 1u + (((_range - 1u) * (uint)prob) >> 8);
        var bigSplit = split << 8;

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

    /// <summary>Decodes one equiprobable bit (probability 128).</summary>
    internal bool ReadFlag() => ReadBool(128) != 0;

    /// <summary>Decodes an <paramref name="numBits"/>-bit unsigned value, most-significant bit first.</summary>
    internal uint ReadLiteral(int numBits)
    {
        uint v = 0;
        for (var i = 0; i < numBits; i++)
        {
            v = (v << 1) | (uint)ReadBool(128);
        }

        return v;
    }

    /// <summary>Decodes a magnitude (<paramref name="magnitudeBits"/> bits) followed by a sign flag.</summary>
    internal int ReadSignedLiteral(int magnitudeBits)
    {
        var magnitude = (int)ReadLiteral(magnitudeBits);
        return ReadBool(128) != 0 ? -magnitude : magnitude;
    }

    /// <summary>
    /// Walks a VP8 token tree (RFC 6386 §8): at each internal node it reads one bool against
    /// the node's probability and follows the branch until a leaf (encoded as <c>-token</c>).
    /// <paramref name="startNode"/> lets the caller skip a leading branch (e.g. the EOB test).
    /// </summary>
    internal int ReadTree(ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> probs, int startNode = 0)
    {
        var i = startNode;
        int branch;
        while ((branch = tree[i + ReadBool(probs[i >> 1])]) > 0)
        {
            i = branch;
        }

        return -branch;
    }

    // Past the end of the partition the decoder reads zero bytes (RFC §7.3); valid streams
    // never depend on this because the bitstream carries trailing padding.
    private uint NextByte() => _pos < _end ? _data[_pos++] : 0u;
}
