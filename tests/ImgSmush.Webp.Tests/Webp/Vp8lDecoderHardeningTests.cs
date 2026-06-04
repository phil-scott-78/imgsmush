// SPDX-License-Identifier: MIT
// Regression + hardening tests for the production VP8L decoder that the encoder's own
// output cannot exercise: a single-symbol Huffman code written in NORMAL (RLE) form
// (the encoder always uses the simple form, so only foreign files hit this), and rejection
// of malformed transform/group structures from untrusted input.

using ImgSmush.Internal.Webp;
using Xunit;

namespace ImgSmush.Webp.Tests;

public sealed class Vp8lDecoderHardeningTests
{
    /// <summary>
    /// A single-symbol code in normal form must decode with ZERO bits consumed. The bitstream
    /// below hand-encodes a 40-symbol distance code whose only used symbol is index 0 (length 1)
    /// via the RLE form, then a 5-bit sentinel. If the decoder spuriously consumes a bit per
    /// symbol, the sentinel read-back fails (or the second decode throws).
    /// </summary>
    [Fact]
    public void SingleSymbolNormalFormCode_ConsumesZeroBits()
    {
        const uint sentinel = 0b10110; // 22, low 5 bits

        var bw = new Vp8lBitWriter();
        bw.PutBits(0, 1);   // not a simple code -> normal (RLE) form
        bw.PutBits(0, 4);   // num_code_lengths - 4 = 0  => 4 code-length-code entries

        // Code-length-code lengths in CodeLengthCodeOrder [17, 18, 0, 1]: mark symbols 18 and 1.
        bw.PutBits(0, 3);   // clLengths[17] = 0
        bw.PutBits(1, 3);   // clLengths[18] = 1
        bw.PutBits(0, 3);   // clLengths[0]  = 0
        bw.PutBits(1, 3);   // clLengths[1]  = 1  (so the cl-table has two 1-bit symbols: 1 and 18)

        bw.PutBits(0, 1);   // max_symbol selector 0 => read the full alphabet

        // cl-symbol stream: symbol 1 (sets lengths[0]=1), then symbol 18 + 7 extra bits to
        // fill the remaining 39 symbols with zero (repeat = 28 + 11 = 39).
        bw.PutBits(0, 1);   // canonical 1-bit code for cl-symbol 1
        bw.PutBits(1, 1);   // canonical 1-bit code for cl-symbol 18
        bw.PutBits(28, 7);  // repeat extra: 39 zeros

        bw.PutBits(sentinel, 5);
        bw.AlignByte();
        var bytes = bw.ToArray();

        var reader = new Vp8lBitReader(bytes, 0, bytes.Length);
        var table = Vp8lHuffmanTable.Read(reader, 40);

        // The lone symbol decodes repeatedly with no bit consumption...
        Assert.Equal(0, table.Decode(reader));
        Assert.Equal(0, table.Decode(reader));
        Assert.Equal(0, table.Decode(reader));

        // ...so the sentinel that followed the code definition is still intact.
        Assert.Equal(sentinel, reader.ReadBits(5));
    }

    [Fact]
    public void DuplicateTransform_Throws_InvalidData()
    {
        // Header + two SUBTRACT_GREEN transform declarations (type 2). The second is illegal.
        var bw = new Vp8lBitWriter();
        bw.PutBits(0x2F, 8);          // signature
        bw.PutBits(7, 14);            // width - 1  (8 px)
        bw.PutBits(7, 14);            // height - 1 (8 px)
        bw.PutBits(0, 1);            // alpha_is_used
        bw.PutBits(0, 3);            // version
        bw.PutBits(1, 1);           // transform present
        bw.PutBits(2, 2);           // SUBTRACT_GREEN
        bw.PutBits(1, 1);           // another transform present
        bw.PutBits(2, 2);           // SUBTRACT_GREEN again -> duplicate
        bw.AlignByte();
        var bytes = bw.ToArray();

        Assert.Throws<InvalidDataException>(() => Vp8lReader.Decode(bytes, 0, bytes.Length, out _, out _));
    }
}
