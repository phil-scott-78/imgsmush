// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Jpeg;

/// <summary>
/// A pure-managed baseline JPEG reader (ITU-T T.81 / ISO 10918-1, JFIF). Walks the
/// segment markers, parses the frame/quantization/Huffman/scan headers, decodes the
/// baseline (sequential Huffman, 8-bit) entropy stream a macroblock at a time, runs the
/// inverse DCT, upsamples chroma, converts JFIF full-range YCbCr to RGB, and applies any
/// EXIF orientation — the natural input-side companion to <see cref="PngDecoder"/> and
/// <see cref="Webp.WebpDecoder"/>.
/// </summary>
/// <remarks>
/// Scope: baseline and extended-sequential Huffman (SOF0/SOF1), grayscale and YCbCr (and
/// Adobe-untransformed RGB), any chroma subsampling, restart intervals, and EXIF
/// orientation. Progressive (SOF2), lossless, arithmetic-coded, 12-bit, and CMYK/YCCK
/// JPEGs are rejected with <see cref="NotSupportedException"/>.
/// </remarks>
internal static class JpegDecoder
{
    /// <summary>Decodes a baseline JPEG into tightly-packed RGBA8 bytes.</summary>
    /// <exception cref="ArgumentException">Not a JPEG (missing SOI marker).</exception>
    /// <exception cref="NotSupportedException">A non-baseline JPEG (progressive/arithmetic/lossless/CMYK).</exception>
    /// <exception cref="InvalidDataException">The JPEG is malformed, corrupt, or truncated.</exception>
    internal static byte[] Decode(ReadOnlySpan<byte> jpeg, out int width, out int height)
    {
        if (jpeg.Length < 2 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            throw new ArgumentException("Not a JPEG file (missing SOI marker).", nameof(jpeg));
        }

        var quant = new int[4][];                          // dequant tables, zigzag order
        var dcTables = new JpegHuffmanTable?[4];
        var acTables = new JpegHuffmanTable?[4];
        JpegFrame? frame = null;
        var restartInterval = 0;
        var adobeTransform = -1;
        var exifOrientation = 1;

        var pos = 2;
        while (pos + 1 < jpeg.Length)
        {
            // Advance to the next marker: markers are 0xFF followed by a non-0x00, non-0xFF code.
            if (jpeg[pos] != 0xFF)
            {
                pos++;
                continue;
            }

            while (pos < jpeg.Length && jpeg[pos] == 0xFF)
            {
                pos++; // skip the 0xFF and any fill 0xFFs
            }

            if (pos >= jpeg.Length)
            {
                break;
            }

            var marker = jpeg[pos++];

            if (marker == 0xD9)
            {
                break; // EOI
            }

            // Standalone markers without a length payload: TEM and stray restart markers.
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
            {
                continue;
            }

            if (pos + 2 > jpeg.Length)
            {
                throw new InvalidDataException("Truncated JPEG: missing segment length.");
            }

            var segLen = (jpeg[pos] << 8) | jpeg[pos + 1];
            if (segLen < 2 || pos + segLen > jpeg.Length)
            {
                throw new InvalidDataException("JPEG segment length is invalid or runs past end of file.");
            }

            var segment = jpeg.Slice(pos + 2, segLen - 2);
            var segEnd = pos + segLen;

            switch (marker)
            {
                case 0xC0: // SOF0  baseline DCT, Huffman
                case 0xC1: // SOF1  extended sequential DCT, Huffman (same decode path)
                    frame = ParseFrame(segment);
                    break;

                case 0xC2:
                    throw new NotSupportedException("Progressive JPEG is not supported.");
                case 0xC3:
                    throw new NotSupportedException("Lossless JPEG is not supported.");
                case 0xC5:
                case 0xC6:
                case 0xC7:
                    throw new NotSupportedException("Differential JPEG is not supported.");
                case 0xC9:
                case 0xCA:
                case 0xCB:
                case 0xCD:
                case 0xCE:
                case 0xCF:
                    throw new NotSupportedException("Arithmetic-coded JPEG is not supported.");
                case 0xCC:
                    throw new NotSupportedException("Arithmetic-coded JPEG is not supported (DAC).");

                case 0xC4: // DHT
                    ParseHuffmanTables(segment, dcTables, acTables);
                    break;

                case 0xDB: // DQT
                    ParseQuantTables(segment, quant);
                    break;

                case 0xDD: // DRI
                    if (segment.Length < 2)
                    {
                        throw new InvalidDataException("JPEG DRI segment is too short.");
                    }

                    restartInterval = (segment[0] << 8) | segment[1];
                    break;

                case 0xDA: // SOS — scan header, then the entropy stream follows segEnd
                    if (frame is null)
                    {
                        throw new InvalidDataException("JPEG SOS appears before SOF.");
                    }

                    pos = DecodeScan(jpeg, segment, segEnd, frame, quant, dcTables, acTables, restartInterval);
                    continue; // pos already advanced past the entropy data

                case 0xE1: // APP1 — may carry the EXIF orientation tag
                    if (JpegOrientation.TryReadExifOrientation(segment, out var orient))
                    {
                        exifOrientation = orient;
                    }

                    break;

                case 0xEE: // APP14 — Adobe colour transform flag
                    if (segment.Length >= 12 && segment[..5].SequenceEqual("Adobe"u8))
                    {
                        adobeTransform = segment[11];
                    }

                    break;

                // APP0 (JFIF), COM, and other application segments carry no data we need.
            }

            pos = segEnd;
        }

        if (frame is null)
        {
            throw new InvalidDataException("JPEG has no frame header (SOF).");
        }

        var rgba = frame.Components.Length == 1
            ? EmitGrayscale(frame)
            : EmitColor(frame, isRgb: adobeTransform == 0);

        width = frame.Width;
        height = frame.Height;
        return JpegOrientation.Apply(rgba, ref width, ref height, exifOrientation);
    }

    // ---- Header parsing -------------------------------------------------------------------

    private static JpegFrame ParseFrame(ReadOnlySpan<byte> seg)
    {
        if (seg.Length < 6)
        {
            throw new InvalidDataException("JPEG SOF segment is too short.");
        }

        var precision = seg[0];
        if (precision != 8)
        {
            throw new NotSupportedException($"Only 8-bit JPEG is supported (got {precision}-bit).");
        }

        var height = (seg[1] << 8) | seg[2];
        var width = (seg[3] << 8) | seg[4];
        var count = seg[5];
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException("JPEG has non-positive dimensions.");
        }

        if (count is not (1 or 3))
        {
            throw count == 4
                ? new NotSupportedException("CMYK/YCCK JPEG is not supported.")
                : new InvalidDataException($"Unsupported JPEG component count {count}.");
        }

        if (seg.Length < 6 + (count * 3))
        {
            throw new InvalidDataException("JPEG SOF component list is truncated.");
        }

        var comps = new JpegComponent[count];
        var hmax = 1;
        var vmax = 1;
        for (var i = 0; i < count; i++)
        {
            var o = 6 + (i * 3);
            var id = seg[o];
            var h = seg[o + 1] >> 4;
            var v = seg[o + 1] & 0x0F;
            var q = seg[o + 2];
            if (h is < 1 or > 4 || v is < 1 or > 4)
            {
                throw new InvalidDataException("JPEG component sampling factor out of range.");
            }

            if (q > 3)
            {
                throw new InvalidDataException("JPEG component quant-table id out of range.");
            }

            comps[i] = new JpegComponent { Id = id, H = h, V = v, QuantId = q };
            hmax = Math.Max(hmax, h);
            vmax = Math.Max(vmax, v);
        }

        var mcusPerLine = CeilDiv(width, 8 * hmax);
        var mcusPerColumn = CeilDiv(height, 8 * vmax);

        foreach (var c in comps)
        {
            c.BlocksPerLine = mcusPerLine * c.H;
            c.BlocksPerColumn = mcusPerColumn * c.V;
            c.Stride = c.BlocksPerLine * 8;

            var planeBytes = (long)c.Stride * c.BlocksPerColumn * 8;
            if (planeBytes > int.MaxValue)
            {
                throw new InvalidDataException("JPEG image is too large to decode.");
            }

            c.Samples = new byte[planeBytes];
            c.ValidWidth = CeilDiv(width * c.H, hmax);
            c.ValidHeight = CeilDiv(height * c.V, vmax);
        }

        return new JpegFrame
        {
            Width = width,
            Height = height,
            Hmax = hmax,
            Vmax = vmax,
            McusPerLine = mcusPerLine,
            McusPerColumn = mcusPerColumn,
            Components = comps,
        };
    }

    private static void ParseQuantTables(ReadOnlySpan<byte> seg, int[][] quant)
    {
        var p = 0;
        while (p < seg.Length)
        {
            var pq = seg[p] >> 4;   // 0 = 8-bit, 1 = 16-bit
            var tq = seg[p] & 0x0F; // table id
            p++;
            if (tq > 3)
            {
                throw new InvalidDataException("JPEG DQT table id out of range.");
            }

            var table = new int[64];
            if (pq == 0)
            {
                if (p + 64 > seg.Length)
                {
                    throw new InvalidDataException("Truncated JPEG DQT (8-bit) table.");
                }

                for (var i = 0; i < 64; i++)
                {
                    table[i] = seg[p + i];
                }

                p += 64;
            }
            else if (pq == 1)
            {
                if (p + 128 > seg.Length)
                {
                    throw new InvalidDataException("Truncated JPEG DQT (16-bit) table.");
                }

                for (var i = 0; i < 64; i++)
                {
                    table[i] = (seg[p + (i * 2)] << 8) | seg[p + (i * 2) + 1];
                }

                p += 128;
            }
            else
            {
                throw new InvalidDataException("JPEG DQT has an invalid precision.");
            }

            quant[tq] = table; // stored in zigzag order, matching the coefficient order
        }
    }

    private static void ParseHuffmanTables(ReadOnlySpan<byte> seg, JpegHuffmanTable?[] dc, JpegHuffmanTable?[] ac)
    {
        var p = 0;
        while (p < seg.Length)
        {
            var tc = seg[p] >> 4;   // 0 = DC, 1 = AC
            var th = seg[p] & 0x0F; // table id
            p++;
            if (tc > 1 || th > 3 || p + 16 > seg.Length)
            {
                throw new InvalidDataException("JPEG DHT header is invalid or truncated.");
            }

            var bits = seg.Slice(p, 16);
            var total = 0;
            for (var i = 0; i < 16; i++)
            {
                total += bits[i];
            }

            p += 16;
            if (total > 256 || p + total > seg.Length)
            {
                throw new InvalidDataException("Truncated JPEG DHT value list.");
            }

            var table = new JpegHuffmanTable(bits, seg.Slice(p, total));
            p += total;

            if (tc == 0)
            {
                dc[th] = table;
            }
            else
            {
                ac[th] = table;
            }
        }
    }

    // ---- Scan / entropy decode ------------------------------------------------------------

    private static int DecodeScan(
        ReadOnlySpan<byte> jpeg,
        ReadOnlySpan<byte> header,
        int entropyStart,
        JpegFrame frame,
        int[][] quant,
        JpegHuffmanTable?[] dcTables,
        JpegHuffmanTable?[] acTables,
        int restartInterval)
    {
        if (header.Length < 1)
        {
            throw new InvalidDataException("JPEG SOS header is too short.");
        }

        var ns = header[0];
        if (ns < 1 || header.Length < 1 + (ns * 2) + 3)
        {
            throw new InvalidDataException("JPEG SOS header is malformed.");
        }

        var scan = new JpegComponent[ns];
        for (var i = 0; i < ns; i++)
        {
            var cs = header[1 + (i * 2)];
            var td = header[1 + (i * 2) + 1] >> 4;
            var ta = header[1 + (i * 2) + 1] & 0x0F;

            var comp = FindComponent(frame.Components, cs)
                       ?? throw new InvalidDataException($"JPEG SOS references unknown component {cs}.");
            comp.DcTableId = td;
            comp.AcTableId = ta;
            comp.DcPredictor = 0;
            scan[i] = comp;

            if (td > 3 || ta > 3 || dcTables[td] is null || acTables[ta] is null)
            {
                throw new InvalidDataException("JPEG SOS references a missing Huffman table.");
            }

            // The component's quant table (QuantId is range-checked at SOF) must have been sent
            // by a DQT; otherwise dequantization would dereference a null table.
            if (quant[comp.QuantId] is null)
            {
                throw new InvalidDataException($"JPEG references a missing quantization table {comp.QuantId}.");
            }
        }

        var reader = new JpegBitReader(jpeg, entropyStart);

        if (ns == 1)
        {
            DecodeNonInterleaved(ref reader, scan[0], frame, quant, dcTables!, acTables!, restartInterval);
        }
        else
        {
            DecodeInterleaved(ref reader, scan, frame, quant, dcTables!, acTables!, restartInterval);
        }

        return reader.Position;
    }

    private static void DecodeInterleaved(
        ref JpegBitReader reader,
        JpegComponent[] scan,
        JpegFrame frame,
        int[][] quant,
        JpegHuffmanTable[] dc,
        JpegHuffmanTable[] ac,
        int restartInterval)
    {
        var total = frame.McusPerLine * frame.McusPerColumn;
        var mcu = 0;
        for (var my = 0; my < frame.McusPerColumn; my++)
        {
            for (var mx = 0; mx < frame.McusPerLine; mx++)
            {
                foreach (var c in scan)
                {
                    for (var by = 0; by < c.V; by++)
                    {
                        for (var bx = 0; bx < c.H; bx++)
                        {
                            DecodeBlock(ref reader, c, quant[c.QuantId], dc[c.DcTableId], ac[c.AcTableId],
                                (my * c.V) + by, (mx * c.H) + bx);
                        }
                    }
                }

                mcu++;
                if (restartInterval > 0 && mcu % restartInterval == 0 && mcu < total)
                {
                    reader.RestartSync();
                    foreach (var c in scan)
                    {
                        c.DcPredictor = 0;
                    }
                }
            }
        }
    }

    private static void DecodeNonInterleaved(
        ref JpegBitReader reader,
        JpegComponent c,
        JpegFrame frame,
        int[][] quant,
        JpegHuffmanTable[] dc,
        JpegHuffmanTable[] ac,
        int restartInterval)
    {
        // A non-interleaved (Ns=1) scan is partitioned by the COMPONENT's own sample
        // dimensions, not the MCU-padded grid: ceil(xi/8) x ceil(yi/8) where
        // xi = ceil(W*Hi/Hmax) = ValidWidth (T.81 A.2.2; cf. libjpeg per_scan_setup and
        // stb_image). Using the interleaved BlocksPerLine here would over-read the stream.
        var blocksPerLine = CeilDiv(c.ValidWidth, 8);
        var blocksPerColumn = CeilDiv(c.ValidHeight, 8);
        var total = blocksPerLine * blocksPerColumn;
        var n = 0;
        for (var row = 0; row < blocksPerColumn; row++)
        {
            for (var col = 0; col < blocksPerLine; col++)
            {
                DecodeBlock(ref reader, c, quant[c.QuantId], dc[c.DcTableId], ac[c.AcTableId], row, col);

                n++;
                if (restartInterval > 0 && n % restartInterval == 0 && n < total)
                {
                    reader.RestartSync();
                    c.DcPredictor = 0;
                }
            }
        }
    }

    private static void DecodeBlock(
        ref JpegBitReader reader,
        JpegComponent c,
        int[] quant,
        JpegHuffmanTable dc,
        JpegHuffmanTable ac,
        int blockRow,
        int blockCol)
    {
        Span<int> coef = stackalloc int[64];
        coef.Clear();

        // DC: a Huffman-coded magnitude category, then the difference from the predictor.
        var t = dc.Decode(ref reader);
        c.DcPredictor += reader.ReceiveExtend(t);
        coef[0] = c.DcPredictor * quant[0];

        // AC: (runlength-of-zeros, magnitude category) pairs until EOB or 64 coefficients.
        var k = 1;
        while (k < 64)
        {
            var rs = ac.Decode(ref reader);
            var r = rs >> 4;
            var s = rs & 0x0F;
            if (s == 0)
            {
                if (r != 15)
                {
                    break; // EOB
                }

                k += 16; // ZRL: a run of sixteen zeros
                continue;
            }

            k += r;
            if (k >= 64)
            {
                break; // malformed run; stop this block
            }

            coef[JpegIdct.ZigZag[k]] = reader.ReceiveExtend(s) * quant[k];
            k++;
        }

        var offset = (blockRow * 8 * c.Stride) + (blockCol * 8);
        JpegIdct.Inverse(coef, c.Samples, offset, c.Stride);
    }

    // ---- Output assembly ------------------------------------------------------------------

    private static byte[] EmitGrayscale(JpegFrame frame)
    {
        var c = frame.Components[0];
        var rgba = new byte[frame.Width * frame.Height * 4];
        for (var y = 0; y < frame.Height; y++)
        {
            var src = y * c.Stride;
            var dst = y * frame.Width * 4;
            for (var x = 0; x < frame.Width; x++)
            {
                var g = c.Samples[src + x];
                var o = dst + (x * 4);
                rgba[o] = g;
                rgba[o + 1] = g;
                rgba[o + 2] = g;
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] EmitColor(JpegFrame frame, bool isRgb)
    {
        var w = frame.Width;
        var h = frame.Height;
        var rgba = new byte[w * h * 4];

        var c0 = frame.Components[0];
        var c1 = frame.Components[1];
        var c2 = frame.Components[2];

        // Nearest-neighbour (box) chroma upsampling: each output pixel takes the chroma
        // sample covering it, with no interpolation across sample boundaries. This keeps
        // subsampled edges crisp (a hard edge that lands on the chroma grid stays hard
        // rather than ramping) and matches the common decoder behaviour. Precompute the
        // chroma column per output x once; the chroma row is derived per output row.
        var col0 = BuildColumnMap(c0, w, frame.Hmax);
        var col1 = BuildColumnMap(c1, w, frame.Hmax);
        var col2 = BuildColumnMap(c2, w, frame.Hmax);

        var row0 = new int[w];
        var row1 = new int[w];
        var row2 = new int[w];

        for (var y = 0; y < h; y++)
        {
            FillRow(c0, col0, RowIndex(c0, y, frame.Vmax), row0, w);
            FillRow(c1, col1, RowIndex(c1, y, frame.Vmax), row1, w);
            FillRow(c2, col2, RowIndex(c2, y, frame.Vmax), row2, w);

            if (isRgb)
            {
                var dst = y * w * 4;
                for (var x = 0; x < w; x++)
                {
                    var o = dst + (x * 4);
                    rgba[o] = (byte)row0[x];
                    rgba[o + 1] = (byte)row1[x];
                    rgba[o + 2] = (byte)row2[x];
                    rgba[o + 3] = 255;
                }
            }
            else
            {
                JpegColor.ConvertRow(rgba, y * w * 4, row0, row1, row2, w);
            }
        }

        return rgba;
    }

    /// <summary>Gathers one component's samples for an output row using the box column map.</summary>
    private static void FillRow(JpegComponent c, int[] colMap, int rowIndex, int[] dst, int width)
    {
        var baseOffset = rowIndex * c.Stride;
        var samples = c.Samples;
        for (var x = 0; x < width; x++)
        {
            dst[x] = samples[baseOffset + colMap[x]];
        }
    }

    // Output column x maps to chroma column floor(x * H / Hmax), clamped to the valid extent.
    private static int[] BuildColumnMap(JpegComponent c, int outWidth, int hmax)
    {
        var map = new int[outWidth];
        var last = c.ValidWidth - 1;
        for (var x = 0; x < outWidth; x++)
        {
            map[x] = Math.Min((x * c.H) / hmax, last);
        }

        return map;
    }

    private static int RowIndex(JpegComponent c, int y, int vmax) =>
        Math.Min((y * c.V) / vmax, c.ValidHeight - 1);

    private static JpegComponent? FindComponent(JpegComponent[] comps, int id)
    {
        foreach (var c in comps)
        {
            if (c.Id == id)
            {
                return c;
            }
        }

        return null;
    }

    private static int CeilDiv(int a, int b) => (a + b - 1) / b;
}

/// <summary>A parsed JPEG frame: dimensions, sampling geometry, and the component planes.</summary>
internal sealed class JpegFrame
{
    internal int Width { get; init; }

    internal int Height { get; init; }

    internal int Hmax { get; init; }

    internal int Vmax { get; init; }

    internal int McusPerLine { get; init; }

    internal int McusPerColumn { get; init; }

    internal JpegComponent[] Components { get; init; } = [];
}

/// <summary>One JPEG colour component: sampling factors, its dequant/Huffman selectors, and its sample plane.</summary>
internal sealed class JpegComponent
{
    internal int Id { get; init; }

    internal int H { get; init; }

    internal int V { get; init; }

    internal int QuantId { get; init; }

    // Set per scan from the SOS header.
    internal int DcTableId { get; set; }

    internal int AcTableId { get; set; }

    internal int DcPredictor { get; set; }

    // Geometry, filled after the frame header is parsed.
    internal int BlocksPerLine { get; set; }

    internal int BlocksPerColumn { get; set; }

    internal int Stride { get; set; }

    internal int ValidWidth { get; set; }

    internal int ValidHeight { get; set; }

    internal byte[] Samples { get; set; } = [];
}
