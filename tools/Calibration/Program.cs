using System.Diagnostics;
using ImgSmush;
using ImgSmush.Internal;
using ImgSmush.Internal.Webp;

// Dev-only allocation/timing profiler. Two halves, both driving the internals via
// InternalsVisibleTo("Calibration"):
//   * ENCODE  — replicates Smush.Quantize/ToPng stage-by-stage (the original tool).
//   * DECODE  — profiles Smush.DecodeWebp / DecodePng ("loading"): per-format throughput
//     and allocation, plus a VP8-lossy phase breakdown via Vp8DecodeProfiler.
//
// Modes (first arg):
//   encode | breakdown   PNG quantize/encode stage breakdown (default)
//   decode              decode profile: per-format time/alloc/throughput + VP8 phases
//   loop [n]            tight ToPng loop for an external sampling profiler (e.g. ultra)
//   decode-loop [fmt n] tight DecodeWebp/DecodePng loop for an external profiler

const int W = 768;
const int H = 512;   // a Kodak-photo-sized image

var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "encode";

switch (mode)
{
    case "encode-webp":
        RunWebpEncodeProfile(W, H);
        return;
    case "nearest":
        RunNearestBench(W, H);
        return;
    case "decode":
        RunDecodeProfile(W, H);
        return;
    case "decode-loop":
        RunDecodeLoop(W, H, args);
        return;
    case "loop":
        RunEncodeLoop(W, H, args.Length > 1 && int.TryParse(args[1], out var n) ? n : 300);
        return;
    default:
        RunBreakdown(MakePhoto(W, H), new SmushOptions { MaxColors = 256 }.Validated(), W, H);
        return;
}

// VP8/VP8L WebP encode throughput (Smush.ToWebp), the SUT for the lossy-encoder work.
static void RunWebpEncodeProfile(int width, int height)
{
    var photo = MakePhoto(width, height, noiseAmp: 6);
    var mp = width * height / 1_000_000.0;
    const int reps = 12;

    var configs = new (string Label, WebpOptions Opts)[]
    {
        ("VP8 lossy q75", new WebpOptions { Lossless = false, Quality = 75 }),
        ("VP8 lossy q90", new WebpOptions { Lossless = false, Quality = 90 }),
        ("VP8L lossless", new WebpOptions { Lossless = true }),
    };

    Console.WriteLine($"WebP encode profile — {width}x{height} ({mp:F2} MP), avg of {reps} reps\n");
    Console.WriteLine($"{"Config",-18} {"encode ms",10} {"MP/s",8} {"out KB",9} {"alloc KB",10}");
    Console.WriteLine(new string('-', 60));
    foreach (var (label, opts) in configs)
    {
        Smush.ToWebp(photo, width, height, opts); // warm up

        var a0 = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        var bytes = 0;
        for (var i = 0; i < reps; i++)
        {
            bytes = Smush.ToWebp(photo, width, height, opts).Length;
        }

        sw.Stop();
        var ms = sw.Elapsed.TotalMilliseconds / reps;
        var alloc = (GC.GetTotalAllocatedBytes(true) - a0) / (double)reps;
        Console.WriteLine($"{label,-18} {ms,10:F2} {mp / (ms / 1000.0),8:F1} {bytes / 1024.0,9:N1} {alloc / 1024.0,10:N0}");
    }

    // VP8 lossy q90 per-macroblock phase breakdown.
    const int phaseReps = 12;
    Vp8EncodeProfiler.Reset();
    Vp8EncodeProfiler.Enabled = true;
    for (var i = 0; i < phaseReps; i++)
    {
        Smush.ToWebp(photo, width, height, new WebpOptions { Lossless = false, Quality = 90 });
    }

    Vp8EncodeProfiler.Enabled = false;

    var total = Vp8EncodeProfiler.Records.Values.Sum(v => v.Ms);
    Console.WriteLine($"\nVP8 lossy q90 — per-macroblock phase breakdown ({phaseReps} reps):\n");
    Console.WriteLine($"{"Phase",-18} {"time ms",9} {"% time",8} {"calls",12}");
    Console.WriteLine(new string('-', 50));
    foreach (var (name, v) in Vp8EncodeProfiler.Records.OrderByDescending(kv => kv.Value.Ms))
    {
        Console.WriteLine($"{name,-18} {v.Ms / phaseReps,9:F2} {(total > 0 ? 100.0 * v.Ms / total : 0),7:F1}% {v.Count / phaseReps,12:N0}");
    }
}

// Isolated nearest-color search throughput, independent of the other quantize stages — so a
// SIMD-vs-VP-tree A/B is not confounded by machine load on the other stages.
static void RunNearestBench(int width, int height)
{
    var rgba = MakePhoto(width, height, noiseAmp: 12);
    var opts = new SmushOptions { MaxColors = 256 }.Validated();
    var lut = GammaLut.Build(opts.Gamma);
    var hist = Histogram.Build(rgba, width, height, opts, lut);
    var boxes = MedianCut.Cut(hist, opts.MaxColors);
    var palette = new FPixel[boxes.Count];
    for (var i = 0; i < boxes.Count; i++)
    {
        palette[i] = boxes[i].Centroid;
    }

    var map = new NearestMap(palette);
    long sink = 0;
    for (var i = 0; i < hist.Length; i++)
    {
        sink += map.Search(hist[i].Color).Index; // warm up
    }

    const int reps = 40;
    var sw = Stopwatch.StartNew();
    for (var r = 0; r < reps; r++)
    {
        for (var i = 0; i < hist.Length; i++)
        {
            sink += map.Search(hist[i].Color).Index;
        }
    }

    sw.Stop();
    var searches = (long)reps * hist.Length;
    Console.WriteLine($"nearest-search bench: palette={palette.Length} queries={hist.Length:N0} searches={searches:N0}");
    Console.WriteLine($"  {sw.Elapsed.TotalMilliseconds:F1} ms total | {searches / sw.Elapsed.TotalSeconds / 1e6:F1} M searches/s | {sw.Elapsed.TotalMilliseconds * 1e6 / searches:F2} ns/search  (sink {sink})");
}

static void RunEncodeLoop(int width, int height, int iters)
{
    var rgba = MakePhoto(width, height);
    var opts = new SmushOptions { MaxColors = 256 }.Validated();
    Smush.ToPng(rgba, width, height, opts);   // warm up (JIT)
    Console.WriteLine($"Looping Smush.ToPng x{iters} on {width}x{height} (for external profiling, e.g. ultra)...");
    long sink = 0;
    for (var i = 0; i < iters; i++)
    {
        sink += Smush.ToPng(rgba, width, height, opts).Length;
        if (i % 50 == 0)
        {
            Console.WriteLine($"  {i}/{iters}");
        }
    }

    Console.WriteLine($"done ({sink} bytes total).");
}

// ----------------------------------------------------------------------------------------
// DECODE ("loading") profiling
// ----------------------------------------------------------------------------------------

static void RunDecodeProfile(int width, int height)
{
    var inputs = BuildDecodeInputs(width, height);
    var mp = width * height / 1_000_000.0;
    const int reps = 60;

    Console.WriteLine($"Decode (\"loading\") profile — {width}x{height} ({mp:F2} MP), avg of {reps} reps\n");
    Console.WriteLine($"{"Format",-22} {"file KB",9} {"decode ms",10} {"MP/s",8} {"alloc KB",10} {"alloc/MP KB",12}");
    Console.WriteLine(new string('-', 76));

    foreach (var (label, bytes, decode) in inputs)
    {
        decode(); // warm up (JIT + caches)

        var a0 = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < reps; i++)
        {
            decode();
        }

        sw.Stop();
        var alloc = (GC.GetTotalAllocatedBytes(true) - a0) / (double)reps;
        var ms = sw.Elapsed.TotalMilliseconds / reps;
        var mps = mp / (ms / 1000.0);
        Console.WriteLine($"{label,-22} {bytes.Length / 1024.0,9:N1} {ms,10:F3} {mps,8:F1} {alloc / 1024.0,10:N0} {alloc / 1024.0 / mp,12:N0}");
    }

    Console.WriteLine(new string('-', 76));

    // --- VP8 lossy phase breakdown (the heaviest, most complex decode path) ---
    var vp8 = inputs.First(x => x.Label == "VP8 lossy").Bytes;
    const int phaseReps = 60;
    Vp8DecodeProfiler.Reset();
    Vp8DecodeProfiler.Enabled = true;
    for (var i = 0; i < phaseReps; i++)
    {
        Smush.DecodeWebp(vp8, out _, out _);
    }

    Vp8DecodeProfiler.Enabled = false;

    var phaseOrder = new List<string>();
    var phaseBytes = new Dictionary<string, long>();
    var phaseMs = new Dictionary<string, double>();
    foreach (var (name, b, m) in Vp8DecodeProfiler.Records)
    {
        if (!phaseBytes.ContainsKey(name))
        {
            phaseOrder.Add(name);
            phaseBytes[name] = 0;
            phaseMs[name] = 0;
        }

        phaseBytes[name] += b;
        phaseMs[name] += m;
    }

    var totalMs = phaseMs.Values.Sum();
    var totalBytes = phaseBytes.Values.Sum();
    Console.WriteLine($"\nVP8 lossy decode — phase breakdown ({phaseReps} reps):\n");
    Console.WriteLine($"{"Phase",-22} {"time ms",9} {"% time",8} {"alloc KB",10} {"% alloc",9}");
    Console.WriteLine(new string('-', 62));
    foreach (var name in phaseOrder.OrderByDescending(k => phaseMs[k]))
    {
        var ms = phaseMs[name] / phaseReps;
        var pctT = totalMs > 0 ? 100.0 * phaseMs[name] / totalMs : 0;
        var kb = phaseBytes[name] / 1024.0 / phaseReps;
        var pctA = totalBytes > 0 ? 100.0 * phaseBytes[name] / totalBytes : 0;
        Console.WriteLine($"{name,-22} {ms,9:F3} {pctT,7:F1}% {kb,10:N0} {pctA,8:F1}%");
    }

    Console.WriteLine(new string('-', 62));
    Console.WriteLine($"{"SUM",-22} {totalMs / phaseReps,9:F3} {"100.0%",8} {totalBytes / 1024.0 / phaseReps,10:N0} {"100.0%",9}");
}

static void RunDecodeLoop(int width, int height, string[] args)
{
    var fmt = args.Length > 1 ? args[1].ToLowerInvariant() : "vp8";
    var iters = args.Length > 2 && int.TryParse(args[2], out var n) ? n : 600;
    var inputs = BuildDecodeInputs(width, height);

    // inputs order: 0 VP8 lossy, 1 VP8 lossy+alpha, 2 VP8L photo, 3 VP8L graphic, 4 PNG.
    var pick = fmt switch
    {
        "alpha" => inputs[1],
        "vp8l" or "lossless" => inputs[2],
        "graphic" => inputs[3],
        "png" => inputs[4],
        _ => inputs[0], // "vp8" / default
    };

    pick.Decode(); // warm up
    Console.WriteLine($"Looping decode of [{pick.Label}] x{iters} on {width}x{height} (for external profiling, e.g. ultra)...");
    long sink = 0;
    for (var i = 0; i < iters; i++)
    {
        sink += pick.Decode();
        if (i % 100 == 0)
        {
            Console.WriteLine($"  {i}/{iters}");
        }
    }

    Console.WriteLine($"done ({sink} px total).");
}

// Builds a representative set of encoded inputs (via the library's own encoders, so the tool
// stays BCL-only and self-contained) and a decode thunk for each, returning the pixel count.
static (string Label, byte[] Bytes, Func<long> Decode)[] BuildDecodeInputs(int width, int height)
{
    // Smoother than the encode-path photo so the content is photo-like (the loop filter and
    // chroma upsampling engage the way they do on real images, not on pure noise).
    var photo = MakePhoto(width, height, noiseAmp: 6);
    var photoAlpha = MakePhotoWithAlpha(width, height);
    var graphic = MakeGraphic(width, height);

    var vp8 = Smush.ToWebp(photo, width, height, new WebpOptions { Lossless = false, Quality = 80 });
    var vp8Alpha = Smush.ToWebp(photoAlpha, width, height, new WebpOptions { Lossless = false, Quality = 80 });
    var vp8lPhoto = Smush.ToWebp(photo, width, height, new WebpOptions { Lossless = true });
    var vp8lGraphic = Smush.ToWebp(graphic, width, height, new WebpOptions { Lossless = true });
    var png = Smush.ToPng(photo, width, height, new SmushOptions { MaxColors = 256 });

    static Func<long> Webp(byte[] b) => () => { var r = Smush.DecodeWebp(b, out var w, out var h); return (long)w * h; };
    Func<long> Png() => () => { var r = Smush.DecodePng(png, out var w, out var h); return (long)w * h; };

    return
    [
        ("VP8 lossy", vp8, Webp(vp8)),
        ("VP8 lossy + alpha", vp8Alpha, Webp(vp8Alpha)),
        ("VP8L lossless photo", vp8lPhoto, Webp(vp8lPhoto)),
        ("VP8L lossless graphic", vp8lGraphic, Webp(vp8lGraphic)),
        ("PNG (indexed)", png, Png()),
    ];
}

static void RunBreakdown(byte[] rgba, SmushOptions opts, int width, int height)
{
    const int reps = 30;
    var order = new List<string>();
    var bytes = new Dictionary<string, long>();
    var times = new Dictionary<string, double>();

    void Record(string name, long b, double ms)
    {
        if (!bytes.ContainsKey(name))
        {
            order.Add(name);
            bytes[name] = 0;
            times[name] = 0;
        }

        bytes[name] += b;
        times[name] += ms;
    }

    T Measure<T>(string name, Func<T> f)
    {
        var a0 = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        var r = f();
        sw.Stop();
        Record(name, GC.GetTotalAllocatedBytes(true) - a0, sw.Elapsed.TotalMilliseconds);
        return r;
    }

    void MeasureVoid(string name, Action a) => Measure<object?>(name, () => { a(); return null; });

    // Warm up the whole path once so JIT/first-run costs don't land on a stage.
    Smush.ToPng(rgba, width, height, opts);

    long wholeAlloc = 0;
    for (var rep = 0; rep < reps; rep++)
    {
        // Cross-check: the whole ToPng call's allocation.
        var w0 = GC.GetTotalAllocatedBytes(true);

        // --- replicate Smush.Quantize, stage by stage ---
        var gammaLut = Measure("GammaLut.Build", () => GammaLut.Build(opts.Gamma));
        var histogram = Measure("Histogram.Build", () => Histogram.Build(rgba, width, height, opts, gammaLut));

        MeasureVoid("Weight normalize", () =>
        {
            double total = 0;
            for (var i = 0; i < histogram.Length; i++)
            {
                total += histogram[i].Weight;
            }

            if (total > 0)
            {
                var inv = (float)(1.0 / total);
                for (var i = 0; i < histogram.Length; i++)
                {
                    histogram[i].Weight *= inv;
                }
            }
        });

        var boxes = Measure("MedianCut.Cut", () => MedianCut.Cut(histogram, opts.MaxColors));
        var mcPalette = Measure("MedianCut centroids", () =>
        {
            var p = new FPixel[boxes.Count];
            for (var i = 0; i < boxes.Count; i++)
            {
                p[i] = boxes[i].Centroid;
            }

            return p;
        });

        var mcMap = Measure("NearestMap (median-cut)", () => new NearestMap(mcPalette));
        var mcError = Measure("KMeans.ComputeError", () => KMeans.ComputeError(histogram, mcMap));

        var kmPalette = Measure("KMeans palette copy", () =>
        {
            var p = new FPixel[mcPalette.Length];
            Array.Copy(mcPalette, p, mcPalette.Length);
            return p;
        });
        var iterations = KMeans.IterationsForSpeed(opts.Speed);
        var kmError = Measure("KMeans.Run", () => KMeans.Run(kmPalette, histogram, iterations));

        var sel = Measure("Feedback.SelectBest",
            () => QuantizationFeedback.SelectBest(mcPalette, mcError, kmPalette, kmError, histogram, opts.MinQuality));

        var result = Measure("PaletteRemap.BuildResult",
            () => PaletteRemap.BuildResult(sel.Item1, sel.Item2, rgba, width, height, opts, gammaLut));

        Measure("SmushResult.EncodePng", () => result.EncodePng());

        wholeAlloc += GC.GetTotalAllocatedBytes(true) - w0;
    }

    // --- report ---
    var totalStage = order.Sum(k => bytes[k]);
    Console.WriteLine($"PNG path allocation/time breakdown — {width}x{height} photo, MaxColors={opts.MaxColors}, "
                      + $"Speed={opts.Speed}, avg of {reps} reps\n");
    Console.WriteLine($"{"Stage",-26} {"alloc KB",10} {"% alloc",8} {"time ms",9}");
    Console.WriteLine(new string('-', 56));
    foreach (var name in order.OrderByDescending(k => bytes[k]))
    {
        var kb = bytes[name] / 1024.0 / reps;
        var pct = 100.0 * bytes[name] / totalStage;
        var ms = times[name] / reps;
        Console.WriteLine($"{name,-26} {kb,10:N0} {pct,7:F1}% {ms,9:F2}");
    }

    Console.WriteLine(new string('-', 56));
    Console.WriteLine($"{"SUM of stages",-26} {totalStage / 1024.0 / reps,10:N0} {"100.0%",8} {times.Values.Sum() / reps,9:F2}");
    Console.WriteLine($"{"whole ToPng (cross-check)",-26} {wholeAlloc / 1024.0 / reps,10:N0}");

    // --- Anatomy of the dominant stage (Histogram.Build) ---
    var gl = GammaLut.Build(opts.Gamma);
    var hist = Histogram.Build(rgba, width, height, opts, gl);
    var pixelCount = width * height;
    var presizeCapacity = Math.Min(pixelCount, 1 << 20);
    var histItemSize = System.Runtime.CompilerServices.Unsafe.SizeOf<HistItem>();

    long MeasureAlloc(Action a)
    {
        var b0 = GC.GetTotalAllocatedBytes(true);
        a();
        return GC.GetTotalAllocatedBytes(true) - b0;
    }

    // What the current pre-sized dictionary costs up front, before a single pixel is counted.
    var presizeBytes = MeasureAlloc(() =>
    {
        var d = new Dictionary<uint, float>(presizeCapacity);
        GC.KeepAlive(d);
    });

    // What a dictionary that starts empty and grows to the real unique-colour count costs.
    var grownBytes = MeasureAlloc(() =>
    {
        var d = new Dictionary<uint, float>();
        for (var i = 0; i < hist.Length; i++)
        {
            d[(uint)i] = 1f;
        }

        GC.KeepAlive(d);
    });

    Console.WriteLine();
    Console.WriteLine("Anatomy of Histogram.Build:");
    Console.WriteLine($"  pixels                         {pixelCount,12:N0}");
    Console.WriteLine($"  unique (posterized) colours    {hist.Length,12:N0}");
    Console.WriteLine($"  sizeof(HistItem)               {histItemSize,12:N0} bytes");
    Console.WriteLine($"  HistItem[] array               {(long)hist.Length * histItemSize / 1024.0,12:N0} KB");
    Console.WriteLine($"  Dictionary pre-sized to {presizeCapacity,8:N0} {presizeBytes / 1024.0,9:N0} KB  <- fixed cost, ignores actual colours");
    Console.WriteLine($"  Dictionary grown from empty    {grownBytes / 1024.0,12:N0} KB  <- cumulative incl. resize churn");

    // A purpose-built open-addressed table (8-byte slots: packed uint key + float weight)
    // is ~2x denser than the BCL Dictionary's 16-byte Entry, and needs no separate buckets.
    var slots = 1;
    while (slots < hist.Length / 0.6)
    {
        slots <<= 1;
    }

    var compactBytes = MeasureAlloc(() =>
    {
        var t = new ColorWeight[slots];
        GC.KeepAlive(t);
    });
    Console.WriteLine($"  compact 8B open-addr table     {compactBytes / 1024.0,12:N0} KB  <- {slots:N0} slots @ ~0.6 load (proposed)");
}

// Photo-like RGBA: smooth gradient base + seeded per-pixel noise (high unique-colour count,
// like a real photograph). Deterministic.
static byte[] MakePhoto(int w, int h, int noiseAmp = 20)
{
    var data = new byte[w * h * 4];
    var state = 0x1234_5678u;
    byte Next()
    {
        state = unchecked((1664525u * state) + 1013904223u);
        return (byte)(state >> 24);
    }

    var span = Math.Max(1, noiseAmp * 2);
    for (var y = 0; y < h; y++)
    {
        for (var x = 0; x < w; x++)
        {
            var i = ((y * w) + x) * 4;
            var br = x * 200 / (w - 1);
            var bg = y * 200 / (h - 1);
            var bb = 90 + (((x + y) / 5) % 70);
            data[i + 0] = (byte)Math.Clamp(br + (Next() % span) - noiseAmp, 0, 255);
            data[i + 1] = (byte)Math.Clamp(bg + (Next() % span) - noiseAmp, 0, 255);
            data[i + 2] = (byte)Math.Clamp(bb + (Next() % span) - noiseAmp, 0, 255);
            data[i + 3] = 255;
        }
    }

    return data;
}

// The photo with a diagonal alpha ramp, so the lossy encode emits an ALPH chunk (exercising
// the alpha-plane decode path).
static byte[] MakePhotoWithAlpha(int w, int h)
{
    var data = MakePhoto(w, h, noiseAmp: 6);
    for (var y = 0; y < h; y++)
    {
        for (var x = 0; x < w; x++)
        {
            data[(((y * w) + x) * 4) + 3] = (byte)(((x + y) * 255) / (w + h - 2));
        }
    }

    return data;
}

// A flat "graphic" with a small palette and large constant runs — the kind of content that
// compresses to mostly LZ77 back-references, exercising that side of the VP8L decoder.
static byte[] MakeGraphic(int w, int h)
{
    (byte R, byte G, byte B)[] palette =
    [
        (20, 24, 28), (240, 240, 235), (200, 40, 50), (40, 130, 200), (245, 200, 40), (60, 170, 90),
    ];
    var data = new byte[w * h * 4];
    for (var y = 0; y < h; y++)
    {
        for (var x = 0; x < w; x++)
        {
            var c = palette[(((x / 24) + (y / 24)) % palette.Length)];
            var i = ((y * w) + x) * 4;
            data[i + 0] = c.R;
            data[i + 1] = c.G;
            data[i + 2] = c.B;
            data[i + 3] = 255;
        }
    }

    return data;
}

// Only ever allocated as an array to measure a compact open-addressed table's footprint, so
// its fields are deliberately unread (CS0649).
#pragma warning disable CS0649
internal struct ColorWeight
{
    public uint Key;
    public float W;
}
#pragma warning restore CS0649
