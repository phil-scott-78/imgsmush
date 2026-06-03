# ImgSmush

A fast, MIT-licensed, dependency-free **pure-C#** image codec: it turns 32-bit
**RGBA** images into great-looking 8-bit **palette (indexed) PNGs** and into
**WebP** — **lossy** (VP8) with a lossless alpha channel, or **lossless** (VP8L).
No native binaries, no P/Invoke — just managed BCL code.

## Highlights

- **100% managed.** Pure BCL, no native dependencies, no `ProjectReference` or
  `PackageReference`. AOT-compatible (`IsAotCompatible`).
- **Multi-target.** Builds for **.NET 8** and **.NET 10**.
- **Quality pipeline.** Perceptual **median cut** for the initial palette,
  **k-means** (Voronoi) refinement, and **edge-aware Floyd–Steinberg** dithering
  that keeps flat regions clean while dithering edges.
- **Real indexed PNGs.** Writes standards-compliant palette PNGs with a `PLTE`
  chunk (and `tRNS` when the palette has transparency).
- **WebP, from scratch.** A clean-room **VP8** lossy encoder (intra key frames,
  boolean coder, DCT/WHT, intra prediction) plus a **VP8L** lossless encoder
  (predictor/color-indexing transforms, LZ77, canonical Huffman) and the RIFF
  container — lossy images carry a losslessly-compressed alpha plane.
- **MIT licensed.** Permissive, ship it anywhere — the one .NET WebP encoder that is
  MIT, pure-managed, and zero-dependency.

## Install

```sh
dotnet add package ImgSmush
```

## Quick start

ImgSmush works on raw RGBA pixels. **Bring your own decoder** (ImageSharp,
SkiaSharp, System.Drawing, …) to get an RGBA buffer; ImgSmush has no built-in
image decoder.

```csharp
using ImgSmush;

// rgba = width * height * 4 bytes, tightly packed R,G,B,A per pixel, row-major.
byte[] rgba = LoadRgbaSomehow(out int w, out int h);

// 1) Quantize to a palette of up to 256 colors.
SmushResult result = Smush.Quantize(rgba, w, h, new SmushOptions
{
    MaxColors = 256,
    DitheringLevel = 1f,
});

Console.WriteLine($"{result.ColorCount} colors, quality {result.Quality}");

byte[] palette = result.Palette;        // RGBA, 4 bytes per color
byte[] indices = result.IndexedPixels;  // one palette index per pixel

// 2a) Write an indexed PNG straight from the result.
result.SavePng("out.png");

// 2b) ...or one-shot to PNG bytes (uses default options here).
byte[] png = Smush.ToPng(rgba, w, h);

// 3) Or encode WebP: lossy (VP8) with a lossless alpha channel...
byte[] webpLossy = Smush.ToWebp(rgba, w, h, new WebpOptions { Quality = 80 });

// ...lossless WebP (VP8L)...
byte[] webpLossless = Smush.ToWebp(rgba, w, h, new WebpOptions { Lossless = true });

// ...or a lossless WebP straight from a quantized palette (often smaller than the PNG).
byte[] webpPalette = result.EncodeWebpLossless();
```

## API

| Member | Purpose |
| --- | --- |
| `Smush.Quantize(rgba, w, h, options?)` | Quantize RGBA → `SmushResult`. |
| `Smush.ToPng(rgba, w, h, options?)` | Quantize and return indexed-PNG bytes. |
| `Smush.ToWebp(rgba, w, h, webpOptions?)` | Encode WebP: lossy (VP8) + lossless alpha, or lossless (VP8L). |
| `SmushOptions` | `MaxColors` (2..256), `MinQuality` (0..100), `MaxQuality` (0..100), `Speed` (1=best..10=fastest), `DitheringLevel` (0..1), `Gamma` (0 = engine default). |
| `WebpOptions` | `Lossless` (bool), `Quality` (0..100, lossy). |
| `SmushResult` | `Palette`, `IndexedPixels`, `ColorCount`, `Width`, `Height`, `Quality`. |
| `SmushResult.EncodePng()` / `.SavePng(path)` | Encode/write an indexed PNG. |
| `SmushResult.EncodeWebpLossless()` / `.SaveWebpLossless(path)` | Encode/write a lossless WebP from the palette (VP8L color-indexing). |
| `SmushException` | Thrown when constraints can't be met; carries a `QuantizationFailureReason` (e.g. `QualityBelowMinimum`). |

`SmushOptions.Validated()` returns a copy with every field clamped to its valid
range; the quantizer applies it automatically, and a `null` options argument
uses the defaults.

## Quality & provenance

ImgSmush is a **clean-room reimplementation** of well-known image-quantization
techniques — **median cut**, **k-means / Voronoi iteration**, **vantage-point
(VP-tree) nearest-color search**, and **Floyd–Steinberg error diffusion** — built
solely from the design specs in [`docs/port-spec`](docs/port-spec) and general
public descriptions of these algorithms.

During development, output quality was validated by differential testing against
[libimagequant](https://pngquant.org/lib/) used **purely as an external black-box
test oracle** — feeding both engines the same images and comparing results. In
rough terms, ImgSmush **matches or beats** the oracle on fully opaque images and
lands **slightly behind** on images with heavy alpha/transparency. ImgSmush
itself **ships no GPL code and has no native dependency.**

The **WebP** encoders are likewise clean-room, written solely from the published
specifications — **RFC 6386** (VP8), the **WebP Lossless Bitstream Specification**
(VP8L), and the **WebP Container Specification** — with
[ImageSharp](https://github.com/SixLabors/ImageSharp) (Apache-2.0, v2) and libwebp
used **only as black-box decode oracles** in the test suite, never as a source.
Every encoder output is verified by decoding it back: lossless and alpha round-trip
**exactly**, and lossy output decodes to high PSNR in an independent decoder.

## License

ImgSmush is licensed under the **MIT** license — see [LICENSE](LICENSE).

## Building from source

Prerequisites: the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```sh
dotnet build ImgSmush.slnx -c Debug
dotnet test  ImgSmush.slnx -c Debug
```

The algorithm design — color/gamma handling, histogram, median cut, k-means and
nearest-color search, remap and PNG encoding — is documented spec-by-spec in
[`docs/port-spec`](docs/port-spec).
