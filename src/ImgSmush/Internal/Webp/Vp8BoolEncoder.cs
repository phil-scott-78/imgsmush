// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image codec. The VP8 lossy path is
// written solely from RFC 6386 (the VP8 Data Format and Decoding Guide) and the
// WebP specs in docs/port-spec; libwebp / cwebp / dwebp / ImageSharp are used
// only as black-box verification oracles, never as a source. See LICENSE.

using System.Diagnostics;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8 boolean arithmetic <em>encoder</em> (RFC 6386 §7.3). The entire VP8 payload
/// (frame header, per-macroblock modes, and DCT coefficient tokens) is one
/// arithmetic-coded stream, so this is the load-bearing correctness primitive for
/// the lossy path: a single mishandled carry corrupts everything written after it.
/// </summary>
/// <remarks>
/// <para>
/// This is a faithful transcription of the reference encoder in RFC 6386 §7.3.
/// The state mirrors the spec exactly:
/// </para>
/// <list type="bullet">
///   <item><description><c>_range</c> — current coding range, kept in <c>[128, 255]</c>.</description></item>
///   <item><description><c>_bottom</c> — the bottom of the coding interval; its top
///     8 bits (31..24) hold the next output byte being assembled.</description></item>
///   <item><description><c>_bitCount</c> — shifts remaining before the pending byte
///     commits (initialised to 24 per the spec).</description></item>
/// </list>
/// <para>
/// The carry is the subtle part: when <c>_bottom += split</c> overflows past bit 31,
/// the addition carried into bytes that were <em>already written</em>. The renorm
/// loop detects this (<c>_bottom &amp; 0x8000_0000</c>) and <see cref="AddOneToOutput"/>
/// ripples the +1 backward through any run of <c>0xFF</c> bytes — ordinary
/// long-addition carry. RFC 6386 guarantees the ripple never reaches before the
/// buffer start. See Spec 08 §3.
/// </para>
/// </remarks>
internal sealed class Vp8BoolEncoder
{
    private byte[] _out;
    private int _pos;
    private uint _range;    // current range, 128..255
    private uint _bottom;   // bits 31..24 hold the pending output byte
    private int _bitCount;  // shifts until the pending byte commits
    private bool _finished;

    /// <summary>Creates an encoder with an initial output capacity (it grows as needed).</summary>
    /// <param name="initialCapacity">Initial output buffer size in bytes.</param>
    internal Vp8BoolEncoder(int initialCapacity = 4096)
    {
        _out = new byte[initialCapacity < 16 ? 16 : initialCapacity];
        _pos = 0;
        _range = 255;
        _bottom = 0;
        _bitCount = 24;
        _finished = false;
    }

    /// <summary>Number of bytes written so far.</summary>
    internal int Length => _pos;

    /// <summary>The encoded bytes written so far (valid after <see cref="Finish"/>).</summary>
    internal ReadOnlySpan<byte> WrittenBytes => _out.AsSpan(0, _pos);

    /// <summary>Copies the encoded bytes into a fresh array.</summary>
    /// <returns>The encoded payload.</returns>
    internal byte[] ToArray() => _out.AsSpan(0, _pos).ToArray();

    /// <summary>
    /// Encodes one boolean <paramref name="bit"/> against probability
    /// <paramref name="prob"/> (the chance, out of 256, that the bit is 0).
    /// RFC 6386 §7.3 <c>write_bool</c>.
    /// </summary>
    /// <param name="prob">Probability of a 0 bit, 1..255.</param>
    /// <param name="bit">The bit to encode (0 or non-zero).</param>
    internal void WriteBool(int prob, int bit)
    {
        Debug.Assert(!_finished, "WriteBool after Finish");
        Debug.Assert(prob is >= 1 and <= 255, "prob must be in [1, 255]");

        uint split = 1u + (((_range - 1u) * (uint)prob) >> 8);
        if (bit != 0)
        {
            _bottom += split;
            _range -= split;
        }
        else
        {
            _range = split;
        }

        while (_range < 128u)
        {
            _range <<= 1;
            if ((_bottom & 0x8000_0000u) != 0)
            {
                AddOneToOutput(); // carry rippled into already-written bytes
            }

            _bottom <<= 1;
            if (--_bitCount == 0)
            {
                EnsureCapacity(_pos + 1);
                _out[_pos++] = (byte)(_bottom >> 24);
                _bottom &= (1u << 24) - 1u;
                _bitCount = 8;
            }
        }
    }

    /// <summary>Encodes a single flag as a prob-128 literal (RFC 6386 <c>L(1)</c>).</summary>
    /// <param name="value">The flag to encode.</param>
    internal void WriteFlag(bool value) => WriteBool(128, value ? 1 : 0);

    /// <summary>
    /// Encodes an unsigned literal of <paramref name="numBits"/> bits, most
    /// significant bit first, each bit as a prob-128 boolean (RFC 6386 <c>L(n)</c>).
    /// </summary>
    /// <param name="value">The value to encode (only the low <paramref name="numBits"/> bits are used).</param>
    /// <param name="numBits">Number of bits, 0..32.</param>
    internal void WriteLiteral(uint value, int numBits)
    {
        if ((uint)numBits > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(numBits), numBits, "numBits must be in [0, 32].");
        }

        for (int i = numBits - 1; i >= 0; i--)
        {
            WriteBool(128, (int)((value >> i) & 1u));
        }
    }

    /// <summary>
    /// Encodes a signed value as magnitude (<paramref name="magnitudeBits"/> bits)
    /// followed by a sign flag (RFC 6386 §9.6 <c>L(n) + L(1)</c>).
    /// </summary>
    /// <param name="value">The signed value.</param>
    /// <param name="magnitudeBits">Bits used for the magnitude, 0..31.</param>
    internal void WriteSignedLiteral(int value, int magnitudeBits)
    {
        int magnitude = value < 0 ? -value : value;
        WriteLiteral((uint)magnitude, magnitudeBits);
        WriteBool(128, value < 0 ? 1 : 0);
    }

    /// <summary>
    /// Flushes the remaining interval bits and finalises the stream. Must be called
    /// exactly once, after the last <see cref="WriteBool"/>. RFC 6386 §7.3
    /// <c>flush_bool_encoder</c>.
    /// </summary>
    internal void Finish()
    {
        if (_finished)
        {
            throw new InvalidOperationException("Finish has already been called.");
        }

        _finished = true;

        int c = _bitCount;
        uint v = _bottom;

        if ((v & (1u << (32 - c))) != 0)
        {
            AddOneToOutput();
        }

        v <<= c & 7;
        c >>= 3;
        while (--c >= 0)
        {
            v <<= 8;
        }

        c = 4;
        while (--c >= 0)
        {
            EnsureCapacity(_pos + 1);
            _out[_pos++] = (byte)(v >> 24);
            v <<= 8;
        }
    }

    /// <summary>
    /// Propagates a carry into the already-written bytes: walks backward turning a
    /// run of <c>0xFF</c> into <c>0x00</c> and incrementing the first non-<c>0xFF</c>
    /// byte. RFC 6386 §7.3 <c>add_one_to_output</c>.
    /// </summary>
    private void AddOneToOutput()
    {
        int q = _pos;
        while (_out[q - 1] == 0xFF)
        {
            _out[q - 1] = 0;
            q--;
        }

        _out[q - 1]++;
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _out.Length)
        {
            return;
        }

        int newSize = _out.Length * 2;
        if (newSize < needed)
        {
            newSize = needed;
        }

        Array.Resize(ref _out, newSize);
    }
}
