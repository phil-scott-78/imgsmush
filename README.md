# PngSmush

A fast, MIT-licensed, dependency-free **pure-C#** image color quantizer: it turns
32-bit **RGBA** images into great-looking 8-bit **palette (indexed)** images, with
built-in indexed-PNG encoding. No native binaries, no P/Invoke — just managed BCL
code.

## Highlights

- **100% managed.** Pure BCL, no native dependencies, no `ProjectReference` or
  `PackageReference`. AOT-compatible (`IsAotCompatible`).
- **Multi-target.** Builds for **.NET 8** and **.NET 10**.
- **Quality pipeline.** Perceptual **median cut** for the initial palette,
  **k-means** (Voronoi) refinement, and **edge-aware Floyd–Steinberg** dithering
  that keeps flat regions clean while dithering edges.
- **Real indexed PNGs.** Writes standards-compliant palette PNGs with a `PLTE`
  chunk (and `tRNS` when the palette has transparency).
- **MIT licensed.** Permissive, ship it anywhere.

## Install

```sh
dotnet add package PngSmush
```

## Quick start

PngSmush works on raw RGBA pixels. **Bring your own decoder** (ImageSharp,
SkiaSharp, System.Drawing, …) to get an RGBA buffer; PngSmush has no built-in
image decoder.

```csharp
using PngSmush;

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
```

## API

| Member | Purpose |
| --- | --- |
| `Smush.Quantize(rgba, w, h, options?)` | Quantize RGBA → `SmushResult`. |
| `Smush.ToPng(rgba, w, h, options?)` | Quantize and return indexed-PNG bytes. |
| `SmushOptions` | `MaxColors` (2..256), `MinQuality` (0..100), `MaxQuality` (0..100), `Speed` (1=best..10=fastest), `DitheringLevel` (0..1), `Gamma` (0 = engine default). |
| `SmushResult` | `Palette`, `IndexedPixels`, `ColorCount`, `Width`, `Height`, `Quality`. |
| `SmushResult.EncodePng()` / `.SavePng(path)` | Encode/write an indexed PNG. |
| `SmushException` | Thrown when constraints can't be met; carries a `QuantizationFailureReason` (e.g. `QualityBelowMinimum`). |

`SmushOptions.Validated()` returns a copy with every field clamped to its valid
range; the quantizer applies it automatically, and a `null` options argument
uses the defaults.

## Quality & provenance

PngSmush is a **clean-room reimplementation** of well-known image-quantization
techniques — **median cut**, **k-means / Voronoi iteration**, **vantage-point
(VP-tree) nearest-color search**, and **Floyd–Steinberg error diffusion** — built
solely from the design specs in [`docs/port-spec`](docs/port-spec) and general
public descriptions of these algorithms.

During development, output quality was validated by differential testing against
[libimagequant](https://pngquant.org/lib/) used **purely as an external black-box
test oracle** — feeding both engines the same images and comparing results. In
rough terms, PngSmush **matches or beats** the oracle on fully opaque images and
lands **slightly behind** on images with heavy alpha/transparency. PngSmush
itself **ships no GPL code and has no native dependency.**

## License

PngSmush is licensed under the **MIT** license — see [LICENSE](LICENSE).

## Building from source

Prerequisites: the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```sh
dotnet build PngSmush.slnx -c Debug
dotnet test  PngSmush.slnx -c Debug
```

The algorithm design — color/gamma handling, histogram, median cut, k-means and
nearest-color search, remap and PNG encoding — is documented spec-by-spec in
[`docs/port-spec`](docs/port-spec).
