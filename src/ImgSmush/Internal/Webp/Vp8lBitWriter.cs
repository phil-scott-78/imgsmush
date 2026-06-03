// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room WebP encoder written from the published specs
// (WebP Lossless Bitstream Specification, WebP Container Spec, RFC 6386). libwebp /
// dwebp / ImageSharp are black-box oracles only. See LICENSE.

using System.Diagnostics;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8L (WebP-lossless) bit writer. Unlike VP8's boolean arithmetic coder
/// (<see cref="Vp8BoolEncoder"/>), VP8L is a plain prefix-coded stream written
/// <em>least-significant-bit first</em>: the first bit emitted is bit 0 of the
/// first output byte, and each byte fills from bit 0 upward (WebP Lossless Spec §2).
/// </summary>
/// <remarks>
/// Bits accumulate in a 64-bit register and spill out a byte at a time. Because the
/// largest single write is a 32-bit value and at most 7 bits are ever left pending,
/// the accumulator never needs more than 39 bits — comfortably inside the register.
/// </remarks>
internal sealed class Vp8lBitWriter
{
    private byte[] _out;
    private int _pos;
    private ulong _accumulator;
    private int _used; // number of valid low bits currently in the accumulator (0..7 between calls)

    /// <summary>Creates a writer with an initial capacity (it grows as needed).</summary>
    /// <param name="initialCapacity">Initial output buffer size in bytes.</param>
    internal Vp8lBitWriter(int initialCapacity = 4096)
    {
        _out = new byte[initialCapacity < 16 ? 16 : initialCapacity];
    }

    /// <summary>Total number of bits written so far (committed bytes plus pending bits).</summary>
    internal long BitPosition => ((long)_pos * 8) + _used;

    /// <summary>Number of whole bytes committed so far.</summary>
    internal int Length => _pos;

    /// <summary>The committed bytes (call <see cref="AlignByte"/> first to flush a partial byte).</summary>
    internal ReadOnlySpan<byte> WrittenBytes => _out.AsSpan(0, _pos);

    /// <summary>Copies the committed bytes into a fresh array.</summary>
    /// <returns>The written payload.</returns>
    internal byte[] ToArray() => _out.AsSpan(0, _pos).ToArray();

    /// <summary>
    /// Writes the low <paramref name="numBits"/> bits of <paramref name="bits"/>,
    /// least significant bit first.
    /// </summary>
    /// <param name="bits">The value whose low bits are written.</param>
    /// <param name="numBits">Number of bits to write, 0..32.</param>
    internal void PutBits(uint bits, int numBits)
    {
        Debug.Assert(numBits is >= 0 and <= 32, "numBits must be in [0, 32]");
        if (numBits == 0)
        {
            return;
        }

        uint masked = numBits == 32 ? bits : bits & ((1u << numBits) - 1u);
        _accumulator |= (ulong)masked << _used;
        _used += numBits;
        while (_used >= 8)
        {
            EnsureCapacity(_pos + 1);
            _out[_pos++] = (byte)(_accumulator & 0xFF);
            _accumulator >>= 8;
            _used -= 8;
        }
    }

    /// <summary>
    /// Flushes any pending sub-byte bits as a final byte (zero-padded in the high
    /// bits). The VP8L stream is byte-aligned at the end.
    /// </summary>
    internal void AlignByte()
    {
        if (_used > 0)
        {
            EnsureCapacity(_pos + 1);
            _out[_pos++] = (byte)(_accumulator & 0xFF);
            _accumulator = 0;
            _used = 0;
        }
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
