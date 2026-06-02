// SPDX-License-Identifier: MIT
// Part of PngSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace PngSmush.Internal;

/// <summary>
/// Nearest-palette-entry lookup. Backed by a Vantage-Point tree for palettes
/// larger than <see cref="BruteForceThreshold"/>; brute-force linear scan
/// otherwise. See Spec 04 §2.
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
    /// VP-tree. Tunable against the oracle.
    /// </summary>
    public const int BruteForceThreshold = 8;

    /// <summary>Sentinel "no child" node id.</summary>
    private const int NoNode = -1;

    /// <summary>VP candidate sample cap for vantage-point selection (Spec 04 §2.5).</summary>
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
        int n = palette.Length;
        if (_palette.Length < n)
        {
            _palette = new FPixel[n];
        }

        palette.CopyTo(_palette);
        _count = n;
        _nodeCount = 0;
        _rootNode = NoNode;

        // Brute-force fallback for tiny palettes (Spec 04 §2.2): build no tree.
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

        for (int i = 0; i < n; i++)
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

        int bestIndex = -1;
        float bestDist = float.PositiveInfinity;
        SearchNode(_rootNode, query, ref bestIndex, ref bestDist);
        return (bestIndex, bestDist);
    }

    private (int Index, float DistanceSquared) BruteForce(FPixel query)
    {
        FPixel[] palette = _palette;
        int bestIndex = 0;
        float bestDist = query.Diff(palette[0]);
        for (int i = 1; i < _count; i++)
        {
            float d = query.Diff(palette[i]);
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
            int vantage = _nodeVantageIndex[node];

            // Distance from the query to this node's vantage point (squared space).
            float d = query.Diff(_palette[vantage]);
            if (d < bestDist)
            {
                bestDist = d;
                bestIndex = vantage;
            }

            int inner = _nodeInner[node];
            int outer = _nodeOuter[node];

            // Leaf: both children missing, nothing to recurse into.
            if (inner == NoNode && outer == NoNode)
            {
                return;
            }

            // VP-tree pruning via triangle inequality. d and Radius are squared
            // quantities, so compare in linear distance space (Spec 04 §2.6).
            float radius = _nodeRadius[node];
            float sqrtD = MathF.Sqrt(d);
            float sqrtR = MathF.Sqrt(radius);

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
        int[] indices = _indices;

        if (count == 1)
        {
            int leaf = _nodeCount++;
            _nodeVantageIndex[leaf] = indices[offset];
            _nodeRadius[leaf] = 0f;
            _nodeInner[leaf] = NoNode;
            _nodeOuter[leaf] = NoNode;
            return leaf;
        }

        // Choose a spread-maximizing vantage point (Spec 04 §2.5), then move it
        // to the front of the slice and exclude it from the remaining set.
        int vpLocal = ChooseVantagePoint(offset, count);
        int vp = indices[vpLocal];
        (indices[vpLocal], indices[offset]) = (indices[offset], indices[vpLocal]);

        int remStart = offset + 1;
        int remCount = count - 1;
        FPixel vpColor = _palette[vp];

        // Compute squared distances from the vantage point to each remaining
        // index, find the median, then partition: d <= median -> inner.
        float[] dists = _dists;
        for (int i = 0; i < remCount; i++)
        {
            dists[i] = vpColor.Diff(_palette[indices[remStart + i]]);
        }

        float median = MedianValue(dists, remCount);

        // Stable in-place partition of the remaining slice around the median.
        int innerCount = PartitionByRadius(indices, remStart, dists, remCount, median);

        // Reserve this node's id BEFORE recursing so child ids never collide.
        int self = _nodeCount++;
        _nodeVantageIndex[self] = vp;
        _nodeRadius[self] = median;

        _nodeInner[self] = innerCount > 0
            ? BuildNode(remStart, innerCount)
            : NoNode;

        int outerCount = remCount - innerCount;
        _nodeOuter[self] = outerCount > 0
            ? BuildNode(remStart + innerCount, outerCount)
            : NoNode;

        return self;
    }

    /// <summary>
    /// Picks the vantage point that maximizes mean squared distance to a small
    /// candidate sample (Spec 04 §2.5). Returns a position within
    /// <c>[offset, offset+count)</c>.
    /// </summary>
    private int ChooseVantagePoint(int offset, int count)
    {
        int[] indices = _indices;
        int candidates = Math.Min(count, VantageCandidateCap);

        int bestLocal = offset;
        float bestScore = -1f;

        // Evaluate the first `candidates` entries as vantage candidates; for each,
        // score by mean squared distance to the same candidate sample.
        for (int c = 0; c < candidates; c++)
        {
            int cIdx = offset + c;
            FPixel cColor = _palette[indices[cIdx]];

            double sum = 0;
            for (int o = 0; o < candidates; o++)
            {
                if (o == c)
                {
                    continue;
                }

                sum += cColor.Diff(_palette[indices[offset + o]]);
            }

            float score = candidates > 1 ? (float)(sum / (candidates - 1)) : 0f;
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

        float[] scratch = _medianScratch;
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
        int i = 0;
        for (int j = 0; j < remCount; j++)
        {
            if (dists[j] <= median)
            {
                int ri = remStart + i;
                int rj = remStart + j;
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
