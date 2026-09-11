# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

ImgSmush is a **pure-C#, MIT-licensed, dependency-free** image codec. It quantizes
32-bit RGBA into 8-bit indexed PNGs, encodes WebP (lossy VP8 + lossless alpha, or
lossless VP8L), downscales in linear light, and generates responsive image sets. The
shipping library (`src/ImgSmush`) is **BCL-only**: no `PackageReference`, no
`ProjectReference`, no native binaries, no P/Invoke — so it is AOT-compatible and runs
in the browser via WebAssembly.

## Build & test

The solution uses the XML `.slnx` format (`ImgSmush.slnx`), not a classic `.sln`.

```sh
dotnet build ImgSmush.slnx -c Debug
dotnet test  ImgSmush.slnx -c Debug
```

The library (and its test projects) multi-target **net8.0** and **net10.0** — the hot
paths use cross-platform SIMD (`System.Runtime.Intrinsics` / `Vector256`), e.g. the VP8
YUV→RGB conversion. Samples, the Blazor demo, benchmarks, and Calibration stay on
**net10.0**.

Per-project commands mirror CI:

```sh
# Library only
dotnet build src/ImgSmush/ImgSmush.csproj -c Release

# Pure-managed engine tests (no oracle, runs on any OS)
dotnet test tests/ImgSmush.Tests/ImgSmush.Tests.csproj -c Release

# WebP tests, excluding the opt-in native differential
dotnet test tests/ImgSmush.Webp.Tests/ImgSmush.Webp.Tests.csproj -c Release --filter "Category!=NativeOracle"

# A single test class / method (xUnit)
dotnet test tests/ImgSmush.Tests/ImgSmush.Tests.csproj --filter "FullyQualifiedName~ManagedEngineTests"
```

The native libwebp (`cwebp`) differential is **opt-in** and tagged
`Category=NativeOracle`; run it with `IMGSMUSH_REQUIRE_CWEBP=1` and
`--filter "Category=NativeOracle"` (it soft-skips locally if `cwebp` is not on PATH).

Benchmarks: `dotnet run -c Release` in `bench/ImgSmush.Benchmarks` (BenchmarkDotNet
requires a Release SUT).

## The clean-room constraint (read before touching `src/`)

This is the single most important rule in the repo. The encoders/quantizer are a
**clean-room implementation written solely from public specs** — RFC 6386 (VP8), the
WebP Lossless Bitstream Specification (VP8L), and the WebP Container Specification.
The library ships **no GPL code and no native dependency**.

- **Never add a `PackageReference`, `ProjectReference`, or native/P-Invoke dependency
  to `src/ImgSmush/ImgSmush.csproj`.** Keeping it BCL-only is what makes it AOT- and
  WASM-portable and license-clean. New code must use only the BCL.
- libimagequant, ImageSharp, and libwebp are used **only as black-box decode/quality
  oracles in the test suite**, never as a source for the implementation. Test-only
  dependencies live in the test projects, not the library.
- ImageSharp is pinned to **v2 (Apache-2.0)** in the WebP tests deliberately, to keep
  test dependencies under a permissive license matching the library's MIT stance.

## Architecture

### Public surface — the `Smush` static partial class

`Smush` is one `public static partial class` split across `Smush.cs` (Quantize, ToPng,
ToWebp), `Smush.Resize.cs`, `Smush.Responsive.cs`, and `Smush.Decode.cs` (the three **input**
entry points: `DecodePng` reads a non-interlaced PNG into RGBA8 via the internal
`PngDecoder`, the inverse of `PngEncoder`; `DecodeWebp` reads a still WebP — lossless VP8L
or lossy VP8 (+ALPH alpha), the inverse of `ToWebp` — via `WebpDecoder`; `DecodeJpeg` reads a
baseline JPEG via `JpegDecoder`, the one decoder with **no** ImgSmush encoder counterpart).
Everything else under `src/ImgSmush/Internal/**` is `internal`. Public option records
(`SmushOptions`, `WebpOptions`, `ResponsiveOptions`) each expose `.Validated()`, which
returns a copy with every field clamped to its valid range; the entry points call it
automatically and a `null` options argument means defaults.

### Quantization pipeline (`Smush.Quantize`)

The order matters and several stages share assumptions:

1. `Histogram.Build` — RGBA → an `FPixel` histogram, gamma-corrected through a
   `GammaLut`. `FPixel` is a `Vector4` of `(R,G,B,A)`: gamma-corrected **straight**
   (non-premultiplied by default) RGB, linear A. Unique posterized colors are
   accumulated in a hand-rolled **insertion-ordered open-addressed table**
   (`Histogram.ColorTable`) that grows from a small floor with the image's *actual*
   color count — intentionally **not** a `Dictionary<uint,float>` pre-sized to the pixel
   count, which parked a multi-MB Large-Object-Heap array on every image (even an 8-color
   logo). If you touch it, keep the small initial capacity and the insertion order:
   downstream median-cut/k-means tie-breaking depends on the entry order.
2. Histogram weights are normalized to **sum to 1** (KMeans and the feedback scorer
   assume total weighted error lands in `[0,1]`; median-cut is scale-invariant).
3. `MedianCut.Cut` produces the initial palette (`ColorBox` centroids).
4. `KMeans.Run` refines it; iteration count comes from `opts.Speed`.
5. `QuantizationFeedback.SelectBest` picks the better of the median-cut vs k-means
   palette, scores quality, and **gates `MinQuality`** (throws `SmushException` carrying
   a `QuantizationFailureReason` if unmet).
6. `PaletteRemap.BuildResult` emits palette bytes and remaps pixels — plain nearest
   color when `DitheringLevel == 0`, otherwise edge-modulated serpentine
   Floyd–Steinberg (`RemapDither` + `ContrastMap`). This shared path is also used by the
   fixed-palette responsive flow, so there is one "given a palette, build a
   `SmushResult`" code path. Allocation here is kept O(width), not O(width·height):
   `RemapDither` slides a 2-row luminance window and derives each pixel's edge weight
   **inline** via `ContrastMap` (now a stateless helper — there is *no* stored full-image
   contrast map), ping-pongs per-row error buffers, and `PngEncoder` streams filtered
   scanlines straight into `ZLibStream` instead of buffering the whole image. Preserve
   that discipline — don't reintroduce full-image scratch buffers.

`NearestMap` is the vantage-point-tree nearest-color search used in steps 4–6.

**Metric consistency invariant:** the same `KMeansMetric` must be used in the k-means
assignment, the nearest-color search, the feedback error, and the final remap — so the
objective the centroid mean minimizes matches the assignment metric. `EngineTuning`
(`GammaMode`, `KMeansMetric`, `PremultiplyAlpha`) holds process-wide static switches
that default to shipping behavior; they are **not** part of the public `SmushOptions`
surface and are exposed via `InternalsVisibleTo("Calibration")` for dev-only tooling.
Set them only before a quantize call, never concurrently with one.

### WebP encoder (`src/ImgSmush/Internal/Webp`)

- `Vp8Encoder` — VP8 lossy keyframe encoder (RFC 6386): segmentation, B_PRED intra
  modes, RD mode decision, trellis quantization, driven through `Vp8BoolEncoder`.
- `Vp8lEncoder` — VP8L lossless (literal + color-indexed), `Vp8lBitWriter`,
  `Vp8lLz77`, `CanonicalHuffman`.
- `AlphaEncoder` — losslessly-compressed alpha channel for lossy WebP.
- `WebpContainerWriter` — the RIFF/WebP container (lossy and lossless).

### WebP decoder (`src/ImgSmush/Internal/Webp`, the read side of `Smush.DecodeWebp`)

Clean-room from the same specs as the encoders, and it **reuses the encoder primitives**
(inverse `Vp8Transform`, `Vp8Predict`, `Vp8Quant`, `Vp8Tokens`/`Vp8DefaultProbs`, `Vp8Color`,
`Vp8lLz77`, `CanonicalHuffman`) rather than duplicating them — those are the bitstream
ground-truth the decoder must mirror exactly.

- `WebpDecoder` — RIFF/chunk walk, FourCC dispatch, animation rejection (the inverse of
  `WebpContainerWriter`).
- `Vp8lReader` (+ `Vp8lBitReader`, `Vp8lHuffmanTable`, `Vp8lTransforms`) — **full** VP8L
  lossless decode: all four transforms, color cache, and meta-Huffman, not just the subset
  the encoder emits. `Vp8lReader.DecodeAlpha` decodes a lossy file's `ALPH` plane.
- `Vp8Decoder` (+ `.Reconstruct`, `.Color`, `Vp8BoolDecoder`, `Vp8LoopFilter`) — VP8 lossy
  keyframe decode: header/macroblock parse, intra reconstruction, the RFC §15 in-loop
  deblocking filter, 4:2:0 fancy chroma upsampling, and the `ALPH` alpha channel.

Both paths are verified **bit-exact against the ImageSharp v2 oracle** on a committed
real-world corpus (`tests/.../Assets/webp/`, BSD-3 + WPT, see its `NOTICE`). When touching
the decoder, keep that differential green — for lossy it covers segmentation, multi-partition,
every VP8 version, max quantizer + max loop filter, and all four `ALPH` filter methods. The
test-only `Vp8BoolDecoder`/`Vp8lBitReader`/`Vp8lDecoder` helpers predate the production
decoders and now share their names, so a few test files alias them with `using` to disambiguate.

### JPEG decoder (`src/ImgSmush/Internal/Jpeg`, the read side of `Smush.DecodeJpeg`)

Clean-room from ITU-T T.81 / ISO 10918-1 + JFIF + EXIF. Unlike PNG/WebP this decoder has
**no encoder counterpart** in the library — JPEG is read-only (WebP lossy supersedes it as an
output). It does **not** reuse the VP8 primitives: VP8's 4x4 integer transform is not JPEG's
8x8 DCT, VP8L Huffman is LSB-first vs JPEG's MSB-first DC/AC run-length, and VP8 colour is
studio-swing BT.601 vs JFIF full-range — so each is implemented fresh.

- `JpegDecoder` — the marker walk (SOI/DQT/DHT/SOF/DRI/SOS/APPn/EOI), frame/scan parse, the
  baseline MCU decode for both interleaved and non-interleaved scans, restart intervals,
  nearest-neighbour (box) chroma upsampling, and output assembly. **Scope:** baseline +
  extended-sequential Huffman (SOF0/SOF1), 8-bit, grayscale / YCbCr / Adobe-untransformed RGB,
  any subsampling. Progressive (SOF2), lossless, arithmetic, 12-bit, and CMYK/YCCK are rejected
  with `NotSupportedException`. **Non-interleaved block count is `ceil(ValidWidth/8)` (the
  component's own dimensions, T.81 A.2.2), *not* the MCU-padded grid — don't "fix" it to
  `BlocksPerLine`.**
- `JpegBitReader` (ref struct), `JpegHuffmanTable` (canonical min/max-code decode),
  `JpegIdct` (zigzag + a separable float 8x8 IDCT — the inverse is only spec'd to an accuracy
  tolerance, T.83), `JpegColor` (JFIF full-range YCbCr→RGB, scalar + a `Vector256` row path),
  `JpegOrientation` (EXIF tag parse + the 8 orientation transforms, applied so output is upright).

Verified against the **ImageSharp v2 JPEG oracle**, but the gate is **tolerance-based, not
bit-exact** (PSNR + mean/max per-channel error): the IDCT tolerance and decoder-specific chroma
upsampling mean no two decoders agree to the bit. The corpus is **generated at test time** by
ImageSharp's encoder (subsampling/quality/grayscale/odd dims), so it ships no binaries. Box
upsampling is chosen to match ImageSharp; restart-interval (DRI) coverage is currently the
mechanical `JpegBitReader.RestartSync` unit test only (ImageSharp's encoder emits no DRI).

### Resize & responsive

`Internal/Resize` (`Resampler`, `ResampleKernels`, `WeightTable`, `SrgbLinearLut`) is
**downscale-only**, in **linear light with premultiplied alpha**. The responsive flow
(`Smush.Responsive.cs`, `ResponsiveOptions`/`ResponsiveTarget`/`ResponsiveSet`) decodes
the source to linear light **once** and resamples every target directly from the
full-resolution original (never chaining a resize off an already-shrunk image), then
quantizes/encodes each size from fresh pixels. Lossy WebP is capped at 16383 px/axis.

## Test strategy

- `tests/ImgSmush.Tests` — pure-managed engine tests, **no oracle**, runs on every OS.
- `tests/ImgSmush.Webp.Tests` — drives the WebP encoders through a **test-only
  self-decode gate** (a VP8/VP8L decoder living in the test project, e.g.
  `Vp8lDecoder.cs`, `Vp8BoolDecoder.cs`) for bit-exact round-trips, plus ImageSharp v2
  as an independent decode/PSNR oracle. The `NativeOracle` category (cwebp differential)
  is excluded by default.
- `tests/ImgSmush.Jpeg.Tests` — drives `Smush.DecodeJpeg` against an ImageSharp v2 JPEG
  oracle, but **tolerance-based** (PSNR + mean/max per-channel error), since JPEG decode is
  not bit-reproducible across decoders. The corpus is **generated at test time** by
  ImageSharp's encoder (hermetic, no committed binaries). Focused unit tests cover the bit
  reader, EXIF orientation, and format rejection.

When adding encoder features, add the corresponding self-decode round-trip assertion —
that bit-exact gate is the primary correctness signal, since the library can't lean on a
reference encoder it's allowed to ship.

> Note: the quantizer is **not** bit-deterministic run-to-run — `KMeans.Run` uses
> `Parallel.For`, so cross-thread float-reduction order shifts the palette by ~±0.05% of
> output size (same PSNR). WebP output is byte-stable. Don't write tests asserting exact
> quantized bytes across runs; assert structure, round-trips, or quality thresholds.

## Dev tooling: the Calibration profiler

`tools/Calibration` is a dev-only, non-shipping harness that lives **outside
`ImgSmush.slnx`** so it never reaches the library's build or CI. Its assembly name is
`Calibration`, which trips the `InternalsVisibleTo("Calibration")` hook, so it can drive
the internal pipelines directly (flip `EngineTuning` switches, toggle `Vp8DecodeProfiler`).
It covers **both directions**:

- **Encode** (`dotnet run -c Release --project tools/Calibration`, the default mode): a
  **per-stage allocation + time breakdown** of the PNG path — it replays `Smush.Quantize`'s
  stages around `GC.GetTotalAllocatedBytes`, the fastest way to find allocation hot spots
  without a profiler. `... -- loop 300` runs a tight `ToPng` loop for an external sampling
  profiler (e.g. `ultra`).
- **Decode / "loading"** (`... -- decode`): per-format throughput + allocation for
  `Smush.DecodeWebp`/`DecodePng` (VP8 lossy, lossy+alpha, VP8L photo/graphic, PNG), plus a
  **VP8-lossy phase breakdown** (header / macroblock decode / loop filter / yuv+upsample /
  alpha) via the gated `Vp8DecodeProfiler` hook in `src/.../Webp` (a no-op unless
  `Enabled`). `... -- decode-loop <fmt> <n>` is the tight-loop target for `ultra`. Note the
  built-in decode content is intentionally **smoother** than the encode photo so the loop
  filter and chroma upsampler engage realistically (pure noise makes the filter a near-no-op).

BCL-only, like the library.

## Samples & demo

- `samples/Quantize` — minimal CLI sample.
- `samples/ImgSmush.WebDemo` — Blazor WebAssembly demo (the live site). AOT is gated to
  **Release** only (`RunAOTCompilation`), while `WasmEnableThreads` is on in both configs;
  a Debug `dotnet run` stays interpreted by design. Threading needs COOP/COEP headers for
  `SharedArrayBuffer`. Deployed to GitHub Pages by `.github/workflows/pages.yml` on pushes
  to `main` touching the demo or `src/ImgSmush`.

`.design/` is a Claude Design handoff bundle (HTML/CSS prototypes), not production code.

## Release

`.github/workflows/release.yml` packs `src/ImgSmush` and publishes to NuGet via Trusted
Publishing (OIDC) on a `v*` tag push. The version comes from the tag name (`v0.1.0` →
`0.1.0`); `Version` in the csproj is the local default.
