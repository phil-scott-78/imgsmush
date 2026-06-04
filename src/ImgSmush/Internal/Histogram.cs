// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Numerics;

namespace ImgSmush.Internal;

/// <summary>
/// Builds a weighted color histogram from an RGBA8 image (packing, posterization
/// by speed, gamma expansion, premultiplication).
/// </summary>
internal static class Histogram
{
    // Knuth's multiplicative hashing constant (2^32 / golden ratio). Multiplying the
    // packed color key by this and taking the high bits (Fibonacci hashing) spreads
    // colors — whose low bytes (alpha) are often constant — evenly across the table.
    private const uint HashMultiplier = 2654435769u;

    /// <summary>
    /// Builds a histogram from an RGBA8 image.
    /// </summary>
    /// <param name="rgba">Tightly-packed RGBA8 pixels, row-major.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="opts">Quantization options (Speed, Gamma used here).</param>
    /// <param name="gammaLut">Pre-built gamma expansion tables.</param>
    /// <param name="importanceMap">
    /// Optional per-pixel weight map; <see langword="null"/> = uniform weights.
    /// </param>
    /// <returns>
    /// Flat array of unique color entries, ready for median-cut / k-means.
    /// </returns>
    public static HistItem[] Build(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions opts,
        in GammaLut gammaLut,
        IImportanceMap? importanceMap = null)
    {
        var pixelCount = width * height;
        if (pixelCount <= 0 || rgba.Length < pixelCount * 4)
        {
            return [];
        }

        var bitsDropped = BitsDroppedForSpeed(opts.Speed);

        // Posterization mask, replicated across all four bytes so a whole packed pixel
        // can be masked in one operation.
        var channelMask = (byte)(0xFF << bitsDropped);
        var packedMask = channelMask * 0x01010101u;

        // Accumulate unique posterized colors in an open-addressed table that starts
        // small and grows with the image's ACTUAL color count, instead of pre-sizing to
        // the pixel count (which previously forced a multi-MB Large-Object-Heap allocation
        // even for a handful of colors). For typical low-color graphics the table stays
        // small enough to live entirely in gen0. Insertion order is preserved, so
        // median-cut / k-means see the same entry order as before.
        var table = new ColorTable(InitialCapacity);

        var stride = width * 4;

        // Hoist the importance-map branch out of the per-pixel loop: the common case
        // (uniform weights) then carries no null-check or virtual call.
        if (importanceMap is null)
        {
            for (var row = 0; row < height; row++)
            {
                var rowSpan = rgba.Slice(row * stride, stride);
                for (var p = 0; p < stride; p += 4)
                {
                    // One read of the RGBA pixel as R<<24 | G<<16 | B<<8 | A (big-endian
                    // read => identical key on every platform), then posterize.
                    var key = BinaryPrimitives.ReadUInt32BigEndian(rowSpan.Slice(p, 4)) & packedMask;
                    table.Add(key, 1f);
                }
            }
        }
        else
        {
            for (var row = 0; row < height; row++)
            {
                var rowSpan = rgba.Slice(row * stride, stride);
                for (var col = 0; col < width; col++)
                {
                    var key = BinaryPrimitives.ReadUInt32BigEndian(rowSpan.Slice(col * 4, 4)) & packedMask;
                    table.Add(key, importanceMap.GetWeight(row, col));
                }
            }
        }

        // Drain the table (insertion order) into the finalized histogram, converting
        // each packed key to a gamma-corrected FPixel.
        var entries = table.Entries;
        var count = table.Count;
        var histItems = new HistItem[count];
        for (var i = 0; i < count; i++)
        {
            var key = entries[i].Key;
            var r = (byte)(key >> 24);
            var g = (byte)(key >> 16);
            var b = (byte)(key >> 8);
            var a = (byte)key;

            histItems[i] = new HistItem
            {
                Color = FPixel.FromRgba8(r, g, b, a, gammaLut),
                Weight = entries[i].Weight,
            };
        }

        return histItems;
    }

    /// <summary>
    /// Number of low-order bits dropped per channel for the given speed
    /// (0..4). Tunable.
    /// </summary>
    /// <param name="speed">Speed setting, 1..10.</param>
    /// <returns>Bits dropped per channel, 0..4.</returns>
    public static int BitsDroppedForSpeed(int speed)
    {
        // Speed is clamped defensively so out-of-range callers still get a sane
        // bucket count.
        return speed switch
        {
            <= 3 => 0,
            4 or 5 => 1,
            6 or 7 => 2,
            8 or 9 => 3,
            _ => 4,
        };
    }

    // Initial power-of-two capacity for the color table. A small floor that most icons,
    // logos, and UI graphics never have to grow past (so their table stays in gen0);
    // richer images double up from here, tracking their actual color count rather than
    // their pixel count.
    private const int InitialCapacity = 1 << 12;   // 4096 colors

    /// <summary>One unique color: packed RGBA key, accumulated weight, collision link.</summary>
    private struct Entry
    {
        public uint Key;
        public float Weight;
        public int Next;   // index of the next entry in the same bucket chain, or -1
    }

    /// <summary>
    /// Insertion-ordered, open-addressed color accumulator. Entries live in a flat array
    /// in first-seen order (chained per bucket); the bucket array is a power-of-two so
    /// lookups mask with a shift. ~12 bytes/entry + 4 bytes/bucket, versus the BCL
    /// <see cref="Dictionary{TKey, TValue}"/>'s 16-byte entries plus separate buckets.
    /// </summary>
    private sealed class ColorTable
    {
        private int[] _buckets;
        private Entry[] _entries;
        private int _shift;

        public ColorTable(int initialCapacity)
        {
            _buckets = new int[initialCapacity];
            _buckets.AsSpan().Fill(-1);
            _entries = new Entry[initialCapacity];
            _shift = 32 - BitOperations.Log2((uint)initialCapacity);
        }

        public int Count { get; private set; }

        public Entry[] Entries => _entries;

        public void Add(uint key, float weight)
        {
            var bucket = (int)(key * HashMultiplier >> _shift);
            for (var i = _buckets[bucket]; i >= 0; i = _entries[i].Next)
            {
                if (_entries[i].Key == key)
                {
                    _entries[i].Weight += weight;
                    return;
                }
            }

            if (Count == _entries.Length)
            {
                Grow();
                bucket = (int)(key * HashMultiplier >> _shift);
            }

            ref var slot = ref _entries[Count];
            slot.Key = key;
            slot.Weight = weight;
            slot.Next = _buckets[bucket];
            _buckets[bucket] = Count;
            Count++;
        }

        private void Grow()
        {
            var newCapacity = _entries.Length << 1;
            Array.Resize(ref _entries, newCapacity);
            _buckets = new int[newCapacity];
            _buckets.AsSpan().Fill(-1);
            _shift--;

            // Re-chain existing entries into the larger bucket array (order preserved).
            for (var i = 0; i < Count; i++)
            {
                var bucket = (int)(_entries[i].Key * HashMultiplier >> _shift);
                _entries[i].Next = _buckets[bucket];
                _buckets[bucket] = i;
            }
        }
    }
}
