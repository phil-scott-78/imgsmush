# Spec 01 — Internal Color Model and Perceptual Color Difference

**Scope:** Everything below the public API surface that deals with how a pixel is
represented internally, how 8-bit input channels are linearised for computation,
and how the distance between two colors is measured.  This spec is referenced by
every other spec in this series.

---

## 1. The Internal Pixel Type: FPixel

### 1.1 Structure

An `FPixel` holds a single pixel as four 32-bit IEEE-754 single-precision floats
`(r, g, b, a)`.  The expected range is approximately `[0, 1]` (values slightly
outside this range can appear after arithmetic and must not be clamped prematurely).

```
struct FPixel
{
    float R;   // red channel,   premultiplied, gamma-corrected
    float G;   // green channel, premultiplied, gamma-corrected
    float B;   // blue channel,  premultiplied, gamma-corrected
    float A;   // alpha channel, linear (NOT gamma-corrected)
}
```

In C# this maps naturally to `System.Numerics.Vector4` where the component
order is `(X=R, Y=G, Z=B, W=A)`.

### 1.2 Why premultiplied alpha?

Color quantization works by clustering pixels and computing palette-center
averages.  A semi-transparent pixel with alpha = 0 (fully transparent) has
effectively no color contribution regardless of its stored RGB.  If we averaged
straight-alpha colors naively, transparent pixels would drag palette centers
toward arbitrary RGB values that will never be visible.

With premultiplied alpha (`R_pm = R_straight * A`) a fully-transparent pixel
contributes `(0, 0, 0, 0)`, which is a neutral addend in any weighted average.
The averaging of a cluster is then a simple component-wise mean of the
premultiplied floats, and no special-case handling of alpha is needed.

A secondary benefit is that the perceptual-difference formula (Section 3) can
reason about "what does this pixel look like when composited over black vs.
white?" directly from premultiplied values without an extra multiply.

### 1.3 Conversion from RGBA8 input

Input arrives as tightly-packed `byte[]` with channels in order `R, G, B, A`
(one byte each, 0..255).  The conversion is:

```
a_linear = byte_A / 255f
r_pm     = GammaLut.Forward[byte_R] * a_linear
g_pm     = GammaLut.Forward[byte_G] * a_linear
b_pm     = GammaLut.Forward[byte_B] * a_linear

fpixel = new FPixel(r_pm, g_pm, b_pm, a_linear)
```

Alpha itself is NOT gamma-corrected; it is already a linear opacity.

### 1.4 Conversion back to RGBA8 (palette emission)

When writing a palette entry, each premultiplied gamma-corrected component is
divided by alpha to recover the straight-alpha value before quantising back to 8
bits.  Division by zero (fully-transparent entry) is handled by outputting `(0,
0, 0, 0)`.

```
if (fpixel.A < 1e-6f)
    return RGBA8(0, 0, 0, 0)

r_straight = fpixel.R / fpixel.A    // undo premult
g_straight = fpixel.G / fpixel.A
b_straight = fpixel.B / fpixel.A

byte_R = GammaLut.Inverse(r_straight)
byte_G = GammaLut.Inverse(g_straight)
byte_B = GammaLut.Inverse(b_straight)
byte_A = (byte)Math.Round(fpixel.A * 255f)
```

---

## 2. GammaLut — Forward and Inverse Gamma Tables

### 2.1 Purpose

Human vision is approximately logarithmic.  Camera sensors and display pipelines
are designed around sRGB, which is close to a power law with exponent ~2.2.
Storing pixel values in display-referred (non-linear) space means that the
perceptual midpoint of an 8-bit channel is near byte value 128, not byte value
186 (which would be the linear midpoint).

Quantization errors computed in linear light are dominated by bright pixel
differences.  Quantization errors computed in the perceptual (gamma-corrected)
domain weight dark and bright regions more evenly, which produces
visually-preferable results.

Therefore `FPixel` stores gamma-corrected values, and all error metrics operate
in that space.

### 2.2 Forward LUT (byte -> float, used at decode time)

`GammaLut.Forward` is a 256-entry `float[]` array where index `i` (0..255) maps
to the gamma-corrected, normalised floating-point representation of that byte
value.

The transformation for a user-supplied gamma `g > 0` is a strict power law:

```
Forward[i] = (i / 255.0) ^ (1.0 / g)
```

When the user specifies `Gamma = 0` (the default), the implementation uses a
single effective gamma of **2.2** as a well-understood sRGB approximation:

```
const double DefaultGamma = 2.2;    // (our tunable choice, tune against oracle)

Forward[i] = (i / 255.0) ^ (1.0 / DefaultGamma)
           = (i / 255.0) ^ 0.454545...
```

> **Direction note:** the exponent `1/g` raises a value in `[0,1]` *toward 1*
> (i.e. it brightens / expands the range), because gamma-encoding is a
> compressive operation.  Applying `x^(1/g)` is the *encoding/display* direction:
> it converts linear light into display-referred values.  Our FPixels live in this
> display-referred space.  The *decoding/linear* direction would be `x^g`, which
> is applied in the inverse path.

Pseudocode for LUT construction:

```csharp
// Sketch — not the final implementation
static float[] BuildForwardLut(double gamma)
{
    double g = gamma <= 0.0 ? 2.2 : gamma;
    double exp = 1.0 / g;
    var lut = new float[256];
    for (int i = 0; i < 256; i++)
        lut[i] = (float)Math.Pow(i / 255.0, exp);
    return lut;
}
```

### 2.3 Inverse path (float -> byte, used when emitting palette colors)

There is no inverse LUT array; the inverse is computed on demand because palette
emission only touches at most 256 entries and a look-up table would require an
impractical 2^32 entries for float inputs.

Given a straight-alpha gamma-corrected float `v` in `[0, 1]`:

```
// Decoding direction: undo the encoding exponent -> linear light
linear = Clamp(v, 0f, 1f) ^ gamma        // gamma = 2.2 for the default
byte   = (byte)Round(linear * 255.0)
```

Pseudocode:

```csharp
// Sketch
static byte FloatToByte(float v, double gamma)
{
    double g = gamma <= 0.0 ? 2.2 : gamma;
    double linear = Math.Pow(Math.Clamp(v, 0f, 1f), g);
    return (byte)Math.Round(linear * 255.0);
}
```

Note: for the default gamma of 2.2, `Forward[FloatToByte(Forward[i])] ≈ Forward[i]`
should hold to within one-byte quantization error for all `i`.  Use this as a
unit-test sanity check.

---

## 3. Perceptual Color Difference

### 3.1 The core insight: blending on black and on white

A semi-transparent pixel is always seen composited over some background.  We do
not know the actual background at quantization time.  The worst-case visible
error occurs over either a fully-black or a fully-white background.

For a single color channel `c` and two premultiplied colors `p` and `q`:

- **Composited over black:** the displayed value is simply the premultiplied
  channel, so the per-channel error is `(p.c - q.c)`.
- **Composited over white:** the displayed value is `premultiplied + (1 - alpha)`,
  so the per-channel difference becomes `(p.c - q.c) + (q.a - p.a)`.

Defining:

```
alphaDiff   = q.a - p.a
blackDiff_c = p.c - q.c
whiteDiff_c = blackDiff_c + alphaDiff
```

The squared per-channel error for the worst case is:

```
channelSq_c = max(blackDiff_c^2, whiteDiff_c^2)
```

Taking the max ensures the metric accounts for the background that produces the
highest perceptual error.

### 3.2 Total color difference

The total perceptual difference between two `FPixel` values sums over the three
color channels (alpha is already represented through the black/white term):

```
diff(p, q) =   channelSq_R(p, q)
             + channelSq_G(p, q)
             + channelSq_B(p, q)
```

Note that there is **no separate alpha penalty** — the alpha difference is
already embedded in the white-background term for each color channel.  This
avoids double-counting.

### 3.3 Expanded scalar form

```
ad  = q.A - p.A

dr_b = p.R - q.R;   dr_w = dr_b + ad;   diff_R = max(dr_b*dr_b, dr_w*dr_w)
dg_b = p.G - q.G;   dg_w = dg_b + ad;   diff_G = max(dg_b*dg_b, dg_w*dg_w)
db_b = p.B - q.B;   db_w = db_b + ad;   diff_B = max(db_b*db_b, db_w*db_w)

total = diff_R + diff_G + diff_B
```

### 3.4 Vector4 form

Using `System.Numerics.Vector4` (XYZW = RGBA):

```csharp
// Sketch — illustrates intent, not final implementation
static float ColorDifference(Vector4 p, Vector4 q)
{
    float alphaDiff = q.W - p.W;
    Vector4 alphaDiffVec = new Vector4(alphaDiff, alphaDiff, alphaDiff, 0f);

    Vector4 blackDiff = p - q;                    // difference composited on black
    Vector4 whiteDiff = blackDiff + alphaDiffVec; // difference composited on white

    // Component-wise max of the two squared differences, then sum RGB only
    Vector4 sqBlack = blackDiff * blackDiff;
    Vector4 sqWhite = whiteDiff * whiteDiff;
    Vector4 worst   = Vector4.Max(sqBlack, sqWhite);

    // Sum only R, G, B (indices 0..2); ignore W
    return worst.X + worst.Y + worst.Z;
}
```

Because `alphaDiffVec.W = 0`, `worst.W` is always `(q.W - p.W)^2` for the
alpha channel, but we discard it.  (Some implementations choose to include a
small alpha penalty here; this spec omits it to keep the formula clean.  If
tuning reveals systematic hue shift with large alpha transitions, re-evaluate.)

### 3.5 Why not use Lab/Oklab?

A perceptual color space such as Lab or Oklab would be more accurate in absolute
terms but requires a costly forward/backward transform per pixel.  The
premultiplied-gamma approach achieves similar qualitative behavior — good
dark-region sensitivity, reduced bright-region dominance — at a fraction of the
computation cost.  The oracle (native DLL) was designed around this simpler
model.

---

## 4. MSE and Quality Mapping

### 4.1 Mean Squared Error

After quantization, each pixel `i` is assigned a palette entry `P[idx[i]]`.  The
per-pixel difference is `ColorDifference(pixel[i], P[idx[i]])` as defined in
Section 3.  The mean squared error for the whole image is:

```
MSE = (1 / N) * sum_{i=0}^{N-1} ColorDifference(pixel[i], P[idx[i]])
```

where `N = width * height`.

Because `ColorDifference` already returns a squared quantity (sum of squared
channel differences), MSE is directly the mean of these per-pixel values.  No
additional squaring is needed.

### 4.2 Quality from MSE

Quality `Q ∈ [0, 100]` is a monotonically decreasing function of MSE.  Higher
MSE means lower quality.  We use the following mapping:

```
MSE_min = 0.0          // perfect reconstruction
MSE_max = 1.0          // (our tunable choice, tune against oracle)
                       // Represents the MSE of a completely wrong palette.

Q = Clamp(Round(100 * (1 - MSE / MSE_max)^0.5), 0, 100)
```

The square-root softens the curve so that small improvements at the high end of
quality (low MSE) still register as visible quality gains, which aligns with how
the oracle reports values in practice.

Concrete examples with `MSE_max = 1.0`:

| MSE      | Quality |
|----------|---------|
| 0.000    | 100     |
| 0.010    | 90      |
| 0.040    | 80      |
| 0.090    | 70      |
| 0.160    | 60      |
| 0.250    | 50      |
| 1.000    | 0       |

### 4.3 Target MSE from quality

The inverse mapping is used to convert a user-supplied `MaxQuality` or
`MinQuality` integer into a numeric MSE threshold that the quantizer optimises
against:

```
TargetMSE(q) = MSE_max * (1 - q/100)^2
```

Examples:

| Quality | TargetMSE |
|---------|-----------|
| 100     | 0.000     |
| 90      | 0.010     |
| 80      | 0.040     |
| 50      | 0.250     |
| 0       | 1.000     |

### 4.4 Calibration note

The value `MSE_max = 1.0` is a clean theoretical upper bound (since each channel
difference squared is at most 1 and there are 3 channels, the maximum per-pixel
diff is 3, so the true theoretical max is 3.0).  The choice of 1.0 compresses
the quality scale toward the high end, which matches typical real-world usage
(most images have very low MSE).

When comparing against the oracle, the primary check is **monotonicity and rank
preservation**: images with lower MSE according to our metric should score higher
quality, and images that the oracle scores close to each other should also be
close in our scale.  Exact numerical agreement with the oracle's reported quality
is not required and is not achievable without access to its internals; instead,
tune `MSE_max` to minimise the mean absolute deviation across a calibration set.

**(Our tunable choice, tune against oracle)**

---

## 5. Contracts — C# Types and Methods Exposed by This Area

All types live in namespace `PngSmush.Internal` unless stated
otherwise.  They are `internal` — no public surface is added here beyond the
already-specified `Smush` entry point.

```csharp
// Internal pixel representation
internal readonly struct FPixel
{
    internal Vector4 Value { get; }               // XYZW = RGBA, premult, gamma-corrected RGB

    internal static FPixel FromRgba8(byte r, byte g, byte b, byte a, in GammaLut lut);
    internal Rgba8 ToRgba8(in GammaLut lut);
    internal float ColorDifference(FPixel other);
}

// Gamma look-up tables, constructed once per Quantize call
internal readonly struct GammaLut
{
    // 256-entry forward table: byte index -> gamma-corrected float
    internal ReadOnlySpan<float> Forward { get; }

    // Inverse: gamma-corrected straight-alpha float -> byte
    internal byte InverseChannel(float v);

    internal static GammaLut Build(double gamma);   // gamma=0 => 2.2 default
}

// MSE<->Quality helpers (static, no state)
internal static class QualityMath
{
    internal const double MseMax = 1.0;             // tunable against oracle

    internal static int MseToQuality(double mse);
    internal static double QualityToTargetMse(int quality);
}

// Simple 8-bit RGBA output carrier
internal readonly struct Rgba8
{
    internal byte R, G, B, A;
}
```

These types are used by the median-cut, Voronoi-iteration, and dithering specs;
those specs depend on `FPixel.ColorDifference` but not on `GammaLut` internals.

---

## 6. Summary of Constants and Tunable Values

| Constant / formula | Value | Rationale |
|--------------------|-------|-----------|
| Default gamma | 2.2 | Standard sRGB approximation |
| MSE_max | 1.0 | Theoretical upper bound, compresses scale toward high quality end |
| Quality formula | `100 * (1 - MSE/MSE_max)^0.5` | Softened linear, subjectively matches oracle shape |
| Target MSE formula | `MSE_max * (1 - q/100)^2` | Exact inverse of quality formula |

All values marked "(our tunable choice, tune against oracle)" should be adjusted
by running the test suite against the black-box oracle on a representative corpus
of images and minimising mean absolute quality deviation.
