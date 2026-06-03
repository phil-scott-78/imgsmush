using BenchmarkDotNet.Attributes;

namespace ImgSmush.Benchmarks;

/// <summary>
/// Measures the clean-room <see cref="Smush"/> engine's time and allocations
/// across a couple of image sizes, both dithered and un-dithered, at
/// MaxColors = 256.
/// </summary>
/// <remarks>
/// Uses a <see cref="ShortRunJobAttribute"/> (few warmup/iteration counts) so a full run
/// completes in well under a minute; raise the iteration count for publication-
/// grade numbers. <see cref="MemoryDiagnoserAttribute"/> reports managed allocations.
/// </remarks>
[ShortRunJob]
[MemoryDiagnoser]
public class QuantizeBenchmarks
{
    /// <summary>Image edge length in pixels (square images).</summary>
    [Params(256, 512)]
    public int Size { get; set; }

    /// <summary>Whether to dither (Floyd-Steinberg) the remap.</summary>
    [Params(false, true)]
    public bool Dither { get; set; }

    private byte[] _rgba = [];
    private SmushOptions _smushOptions = new();

    [GlobalSetup]
    public void Setup()
    {
        _rgba = MakeNoise(Size, Size);

        var dithering = Dither ? 1.0f : 0.0f;
        _smushOptions = new SmushOptions
        {
            MaxColors = 256,
            DitheringLevel = dithering,
        };
    }

    [Benchmark(Description = "ImgSmush (managed)")]
    public int Managed()
    {
        var r = Smush.Quantize(_rgba, Size, Size, _smushOptions);
        return r.ColorCount;
    }

    /// <summary>
    /// Deterministic noisy "photo-like" RGBA buffer: a low-frequency gradient base
    /// perturbed by a fixed-seed LCG. Self-contained so the benchmark project does
    /// not depend on the test project.
    /// </summary>
    private static byte[] MakeNoise(int width, int height, uint seed = 0xC0FFEEu)
    {
        var data = new byte[width * height * 4];
        var state = seed;
        byte NextByte()
        {
            state = unchecked(1664525u * state + 1013904223u);
            return (byte)(state >> 24);
        }

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var baseR = width <= 1 ? 0 : x * 200 / (width - 1);
                var baseG = height <= 1 ? 0 : y * 200 / (height - 1);
                const int baseB = 100;
                data[i + 0] = (byte)Math.Clamp(baseR + (NextByte() % 56) - 28, 0, 255);
                data[i + 1] = (byte)Math.Clamp(baseG + (NextByte() % 56) - 28, 0, 255);
                data[i + 2] = (byte)Math.Clamp(baseB + (NextByte() % 56) - 28, 0, 255);
                data[i + 3] = 255;
            }
        }

        return data;
    }
}