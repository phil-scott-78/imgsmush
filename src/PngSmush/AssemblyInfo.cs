// SPDX-License-Identifier: MIT
// Part of PngSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using System.Runtime.CompilerServices;

// Expose the internal calibration switches (EngineTuning, GammaMode, KMeansMetric)
// to the dev-only calibration tool so it can sweep the deferred design decisions
// against the native oracle. These remain internal - they are NOT part of the
// public SmushOptions surface.
[assembly: InternalsVisibleTo("Calibration")]
