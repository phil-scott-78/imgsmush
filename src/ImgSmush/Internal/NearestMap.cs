// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal;

/// <summary>
/// Nearest-palette-entry lookup. Backed by a Vantage-Point tree for palettes
/// larger than <see cref="BruteForceThreshold"/>; brute-force linear scan
/// otherwise.
/// </summary>
/// <remarks>
/// PERFORMANCE: the tree is built into a flat, struct-of-arrays node pool
/// (parallel arrays indexed by an <c>int</c> node id) rather than a graph of
/// heap-allocated node objects. The whole structure - palette snapshot, node
/// pool, working index/dist scratch - can be <see cref="Rebuild"/>-ed in place,
/// so k-means can reuse a single <see cref="NearestMap"/> instance across all its
/// Lloyd iterations instead of allocating a fresh tree (and all its nodes) every
/// pass. Buffers only grow; they are never shrunk, so steady-state iteration is
/// allocation-free.
/// </remarks>
internal sealed class NearestMap
{
    /// <summary>
    /// Palette size at or below which a linear scan is used instead of a
    /// VP-tree. Tunable.
    /// </summary>
    public const int BruteForceThreshold = 8;

    /// <summary>Sentinel "no child" node id.</summary>
    private const int NoNode = -1;

    /// <summary>VP candidate sample cap for vantage-point selection.</summary>
    private const int VantageCandidateCap = 16;

    // --- Palette snapshot (grown, never shrunk; only [0, _count) is live) ---
    private FPixel[] _palette = [];
    private int _count;

    // --- Flat VP-tree node pool (struct-of-arrays, indexed by node id) ---
    private int[] _nodeVantageIndex = [];
    private float[] _nodeRadius = [];   // squared median distance
    private int[] _nodeInner = [];      // child node id or NoNode
    private int[] _nodeOuter = [];      // child node id or NoNode
    private int _nodeCount;
    private int _rootNode = NoNode;     // NoNode => brute force

    // --- Build-time scratch (reused across rebuilds) ---
    private int[] _indices = [];
    private float[] _dists = [];
    private float[] _medianScratch = [];

    /// <summary>
    /// Builds a nearest-color index from a palette snapshot.
    /// </summary>
    /// <param name="palette">Palette entries in index order.</param>
    public NearestMap(ReadOnlySpan<FPixel> palette)
    {
        Rebuild(palette);
    }

    /// <summary>
    /// Rebuilds this map in place from a new palette snapshot, reusing all
    /// internal buffers where they are large enough. Equivalent in result to
    /// constructing a fresh <see cref="NearestMap"/> from <paramref name="palette"/>,
    /// but allocation-free once the buffers have grown to the palette size.
    /// </summary>
    /// <param name="palette">Palette entries in index order.</param>
    public void Rebuild(ReadOnlySpan<FPixel> palette)
    {
        var n = palette.Length;
        if (_palette.Length < n)
        {
            _palette = new FPixel[n];
        }

        palette.CopyTo(_palette);
        _count = n;
        _nodeCount = 0;
        _rootNode = NoNode;

        // Brute-force fallback for tiny palettes: build no tree.
        if (n <= BruteForceThreshold)
        {
            return;
        }

        if (_indices.Length < n)
        {
            _indices = new int[n];
            _dists = new float[n];
            _medianScratch = new float[n];
        }

        // A VP-tree over n points has at most n nodes (one vantage point each).
        if (_nodeVantageIndex.Length < n)
        {
            _nodeVantageIndex = new int[n];
            _nodeRadius = new float[n];
            _nodeInner = new int[n];
            _nodeOuter = new int[n];
        }

        for (var i = 0; i < n; i++)
        {
            _indices[i] = i;
        }

        _rootNode = BuildNode(0, n);
    }

    /// <summary>
    /// Finds the palette entry nearest to <paramref name="query"/> in perceptual
    /// distance.
    /// </summary>
    /// <param name="query">The color to look up.</param>
    /// <returns>The palette index and squared perceptual distance.</returns>
    public (int Index, float DistanceSquared) Search(FPixel query)
    {
        if (_count == 0)
        {
            return (-1, float.PositiveInfinity);
        }

        if (_rootNode == NoNode)
        {
            return BruteForce(query);
        }

        var bestIndex = -1;
        var bestDist = float.PositiveInfinity;
        SearchNode(_rootNode, query, ref bestIndex, ref bestDist);
        return (bestIndex, bestDist);
    }

    private (int Index, float DistanceSquared) BruteForce(FPixel query)
    {
        var palette = _palette;
        var bestIndex = 0;
        var bestDist = query.Diff(palette[0]);
        for (var i = 1; i < _count; i++)
        {
            var d = query.Diff(palette[i]);
            if (d < bestDist)
            {
                bestDist = d;
                bestIndex = i;
            }
        }

        return (bestIndex, bestDist);
    }

    private void SearchNode(int node, FPixel query, ref int bestIndex, ref float bestDist)
    {
        // Iterative-friendly recursion over the flat node pool. `node == NoNode`
        // marks a missing child.
        while (node != NoNode)
        {
            var vantage = _nodeVantageIndex[node];

            // Distance from the query to this node's vantage point (squared space).
            var d = query.Diff(_palette[vantage]);
            if (d < bestDist)
            {
                bestDist = d;
                bestIndex = vantage;
            }

            var inner = _nodeInner[node];
            var outer = _nodeOuter[node];

            // Leaf: both children missing, nothing to recurse into.
            if (inner == NoNode && outer == NoNode)
            {
                return;
            }

            // VP-tree pruning via triangle inequality. d and Radius are squared
            // quantities, so compare in linear distance space.
            var radius = _nodeRadius[node];
            var sqrtD = MathF.Sqrt(d);
            var sqrtR = MathF.Sqrt(radius);

            if (d <= radius)
            {
                // Query is inside the vantage ball: prefer the inner subtree.
                SearchNode(inner, query, ref bestIndex, ref bestDist);

                // Visit outer only if it can still improve the best.
                if (sqrtD + MathF.Sqrt(bestDist) >= sqrtR)
                {
                    node = outer;
                    continue;
                }

                return;
            }
            else
            {
                SearchNode(outer, query, ref bestIndex, ref bestDist);
                if (sqrtD - sqrtR <= MathF.Sqrt(bestDist))
                {
                    node = inner;
                    continue;
                }

                return;
            }
        }
    }

    /// <summary>
    /// Recursively builds a VP-tree node from the slice
    /// <c>_indices[offset, offset+count)</c> and returns its node id. The
    /// <c>_indices</c> scratch is partitioned in place around the median radius.
    /// </summary>
    private int BuildNode(int offset, int count)
    {
        var indices = _indices;

        if (count == 1)
        {
            var leaf = _nodeCount++;
            _nodeVantageIndex[leaf] = indices[offset];
            _nodeRadius[leaf] = 0f;
            _nodeInner[leaf] = NoNode;
            _nodeOuter[leaf] = NoNode;
            return leaf;
        }

        // Choose a spread-maximizing vantage point, then move it
        // to the front of the slice and exclude it from the remaining set.
        var vpLocal = ChooseVantagePoint(offset, count);
        var vp = indices[vpLocal];
        (indices[vpLocal], indices[offset]) = (indices[offset], indices[vpLocal]);

        var remStart = offset + 1;
        var remCount = count - 1;
        var vpColor = _palette[vp];

        // Compute squared distances from the vantage point to each remaining
        // index, find the median, then partition: d <= median -> inner.
        var dists = _dists;
        for (var i = 0; i < remCount; i++)
        {
            dists[i] = vpColor.Diff(_palette[indices[remStart + i]]);
        }

        var median = MedianValue(dists, remCount);

        // Stable in-place partition of the remaining slice around the median.
        var innerCount = PartitionByRadius(indices, remStart, dists, remCount, median);

        // Reserve this node's id BEFORE recursing so child ids never collide.
        var self = _nodeCount++;
        _nodeVantageIndex[self] = vp;
        _nodeRadius[self] = median;

        _nodeInner[self] = innerCount > 0
            ? BuildNode(remStart, innerCount)
            : NoNode;

        var outerCount = remCount - innerCount;
        _nodeOuter[self] = outerCount > 0
            ? BuildNode(remStart + innerCount, outerCount)
            : NoNode;

        return self;
    }

    /// <summary>
    /// Picks the vantage point that maximizes mean squared distance to a small
    /// candidate sample. Returns a position within
    /// <c>[offset, offset+count)</c>.
    /// </summary>
    private int ChooseVantagePoint(int offset, int count)
    {
        var indices = _indices;
        var candidates = Math.Min(count, VantageCandidateCap);

        var bestLocal = offset;
        var bestScore = -1f;

        // Evaluate the first `candidates` entries as vantage candidates; for each,
        // score by mean squared distance to the same candidate sample.
        for (var c = 0; c < candidates; c++)
        {
            var cIdx = offset + c;
            var cColor = _palette[indices[cIdx]];

            double sum = 0;
            for (var o = 0; o < candidates; o++)
            {
                if (o == c)
                {
                    continue;
                }

                sum += cColor.Diff(_palette[indices[offset + o]]);
            }

            var score = candidates > 1 ? (float)(sum / (candidates - 1)) : 0f;
            if (score > bestScore)
            {
                bestScore = score;
                bestLocal = cIdx;
            }
        }

        return bestLocal;
    }

    /// <summary>
    /// Returns the median (lower median for even counts) of the first
    /// <paramref name="length"/> entries of <paramref name="values"/>. Operates on
    /// a reusable scratch copy so the caller's array is preserved.
    /// </summary>
    private float MedianValue(float[] values, int length)
    {
        if (length == 0)
        {
            return 0f;
        }

        var scratch = _medianScratch;
        Array.Copy(values, scratch, length);
        Array.Sort(scratch, 0, length);
        return scratch[(length - 1) / 2];
    }

    /// <summary>
    /// Partitions the slice <c>indices[remStart, remStart+remCount)</c> (and the
    /// parallel <paramref name="dists"/>) so that entries with squared distance
    /// <c>&lt;= median</c> come first. Returns the count of inner entries. The
    /// split is biased to keep at least one entry on each side when possible so
    /// the recursion always makes progress.
    /// </summary>
    private static int PartitionByRadius(
        int[] indices, int remStart, float[] dists, int remCount, float median)
    {
        var i = 0;
        for (var j = 0; j < remCount; j++)
        {
            if (dists[j] <= median)
            {
                var ri = remStart + i;
                var rj = remStart + j;
                (indices[ri], indices[rj]) = (indices[rj], indices[ri]);
                (dists[i], dists[j]) = (dists[j], dists[i]);
                i++;
            }
        }

        // Guard against a degenerate split (all entries equal to the median land
        // in `inner`, leaving `outer` empty): force at least one entry into the
        // outer subtree so the recursion terminates.
        if (i == remCount && remCount > 1)
        {
            i = remCount - 1;
        }

        return i;
    }
}