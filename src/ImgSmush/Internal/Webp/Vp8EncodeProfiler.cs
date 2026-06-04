// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Dev-only, opt-in per-phase timing for <see cref="Vp8Encoder"/>, exposed to the
/// <c>Calibration</c> tool via <c>InternalsVisibleTo</c> (the same pattern as
/// <see cref="Vp8DecodeProfiler"/>). A no-op unless <see cref="Enabled"/> is set — the
/// encoder only does an <c>if (Enabled)</c> check per phase, never per pixel — and the
/// timing path allocates nothing on the hot loop. Phases are aggregated across all
/// macroblocks.
/// </summary>
internal static class Vp8EncodeProfiler
{
    private static readonly Dictionary<string, (double Ms, long Count)> Totals = [];

    /// <summary>When true, <see cref="Vp8Encoder"/> accumulates per-phase time.</summary>
    internal static bool Enabled;

    internal static IReadOnlyDictionary<string, (double Ms, long Count)> Records => Totals;

    internal static void Reset() => Totals.Clear();

    private static void Add(string name, double ms)
    {
        Totals.TryGetValue(name, out var cur);
        Totals[name] = (cur.Ms + ms, cur.Count + 1);
    }

    /// <summary>A stack-allocated phase timer; no-op (and zero-alloc) unless <see cref="Enabled"/>.</summary>
    internal struct PhaseTimer
    {
        private long _start;

        internal void Start()
        {
            if (Enabled)
            {
                _start = Stopwatch.GetTimestamp();
            }
        }

        internal readonly void Stop(string name)
        {
            if (Enabled)
            {
                Add(name, (Stopwatch.GetTimestamp() - _start) * 1000.0 / Stopwatch.Frequency);
            }
        }
    }
}
