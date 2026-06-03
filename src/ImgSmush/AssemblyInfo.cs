// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;

// Expose the internal tuning switches (EngineTuning, GammaMode, KMeansMetric) to
// the dev-only tooling. These remain internal - they are NOT part of the public
// SmushOptions surface.
[assembly: InternalsVisibleTo("Calibration")]

// Expose the internal WebP/VP8/VP8L encoder primitives (bool coder, bit writer,
// canonical Huffman, container/encoder internals) to the WebP test suite so it can
// drive the bit-exact self-decode round-trip gate. Test-only; not public surface.
[assembly: InternalsVisibleTo("ImgSmush.Webp.Tests")]