using System.Diagnostics;
using ImgSmush;
using ImgSmush.Internal;

// Dev-only allocation/timing profiler for the PNG (quantize + encode) path. Replicates
// Smush.Quantize stage-by-stage (via InternalsVisibleTo("Calibration")) and reports the
// managed allocation + wall time each stage costs, to pinpoint the heavy allocators.

const int W = 768;
const int H = 512;   // a Kodak-photo-sized image

var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "breakdown";
var rgba = MakePhoto(W, H);
var opts = new SmushOptions { MaxColors = 256 }.Validated();   // matches the benchmark

if (mode == "loop")
{
    var iters = args.Length > 1 && int.TryParse(args[1], out var n) ? n : 300;
    Smush.ToPng(rgba, W, H, opts);   // warm up (JIT)
    Console.WriteLine($"Looping Smush.ToPng x{iters} on {W}x{H} (for external profiling, e.g. ultra)...");
    long sink = 0;
    for (var i = 0; i < iters; i++)
    {
        sink += Smush.ToPng(rgba, W, H, opts).Length;
        if (i % 50 == 0)
        {
            Console.WriteLine($"  {i}/{iters}");
        }
    }

    Console.WriteLine($"done ({sink} bytes total).");
    return;
}

RunBreakdown(rgba, opts, W, H);
return;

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
static byte[] MakePhoto(int w, int h)
{
    var data = new byte[w * h * 4];
    var state = 0x1234_5678u;
    byte Next()
    {
        state = unchecked((1664525u * state) + 1013904223u);
        return (byte)(state >> 24);
    }

    for (var y = 0; y < h; y++)
    {
        for (var x = 0; x < w; x++)
        {
            var i = ((y * w) + x) * 4;
            var br = x * 200 / (w - 1);
            var bg = y * 200 / (h - 1);
            var bb = 90 + (((x + y) / 5) % 70);
            data[i + 0] = (byte)Math.Clamp(br + (Next() % 40) - 20, 0, 255);
            data[i + 1] = (byte)Math.Clamp(bg + (Next() % 40) - 20, 0, 255);
            data[i + 2] = (byte)Math.Clamp(bb + (Next() % 40) - 20, 0, 255);
            data[i + 3] = 255;
        }
    }

    return data;
}

internal struct ColorWeight
{
    public uint Key;
    public float W;
}
