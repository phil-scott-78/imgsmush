// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics;

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Dev-only, opt-in phase timing for <see cref="Vp8Decoder"/>, exposed to the
/// <c>Calibration</c> tool via <c>InternalsVisibleTo</c> (the same pattern as
/// <c>EngineTuning</c>). It is a no-op unless <see cref="Enabled"/> is set: the decoder
/// only ever does an <c>if (Enabled)</c> check per phase (a handful per frame, never per
/// pixel), and the timing path allocates nothing on the hot path. Not part of the public
/// surface, not used in normal decoding.
/// </summary>
internal static class Vp8DecodeProfiler
{
    private static readonly List<(string Name, long Bytes, double Ms)> Recorded = [];

    /// <summary>When true, <see cref="Vp8Decoder"/> records per-phase alloc and time.</summary>
    internal static bool Enabled;

    /// <summary>The phases recorded since the last <see cref="Reset"/>, in order.</summary>
    internal static IReadOnlyList<(string Name, long Bytes, double Ms)> Records => Recorded;

    internal static void Reset() => Recorded.Clear();

    internal static void Record(string name, long bytes, double ms) => Recorded.Add((name, bytes, ms));

    /// <summary>
    /// A stack-allocated phase timer. <see cref="Start"/> and <see cref="Stop"/> are
    /// no-ops (and allocate nothing) unless <see cref="Enabled"/> is set, so it can sit on
    /// the decode path without cost. Captures managed allocation and wall time.
    /// </summary>
    internal struct PhaseTimer
    {
        private long _allocAtStart;
        private long _startTimestamp;

        internal void Start()
        {
            if (!Enabled)
            {
                return;
            }

            _allocAtStart = GC.GetTotalAllocatedBytes();
            _startTimestamp = Stopwatch.GetTimestamp();
        }

        internal readonly void Stop(string name)
        {
            if (!Enabled)
            {
                return;
            }

            var ms = (Stopwatch.GetTimestamp() - _startTimestamp) * 1000.0 / Stopwatch.Frequency;
            Record(name, GC.GetTotalAllocatedBytes() - _allocAtStart, ms);
        }
    }
}
