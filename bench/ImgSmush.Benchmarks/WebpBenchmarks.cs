using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Jobs;
using ImgSmush;

namespace ImgSmush.Benchmarks;

/// <summary>
/// Measures the WebP encoders' time, allocations, and output size across image sizes:
/// lossy (VP8) and lossless (VP8L), plus palette-indexed lossless reusing the
/// quantizer. The returned length lets BenchmarkDotNet's <c>[Benchmark]</c> column
/// double as an emitted-size readout.
/// </summary>
[ShortRunJob]
[MemoryDiagnoser]
public class WebpBenchmarks
{
    /// <summary>Image edge length in pixels (square images).</summary>
    [Params(256, 512)]
    public int Size { get; set; }

    private byte[] _rgba = [];

    [GlobalSetup]
    public void Setup() => _rgba = MakeNoise(Size, Size);

    [Benchmark(Description = "WebP lossy (q75)")]
    public int LossyBytes() => Smush.ToWebp(_rgba, Size, Size, new WebpOptions { Quality = 75 }).Length;

    [Benchmark(Description = "WebP lossless")]
    public int LosslessBytes() => Smush.ToWebp(_rgba, Size, Size, new WebpOptions { Lossless = true }).Length;

    [Benchmark(Description = "WebP lossless (palette)")]
    public int PaletteLosslessBytes()
    {
        SmushResult r = Smush.Quantize(_rgba, Size, Size, new SmushOptions { MaxColors = 256, DitheringLevel = 0f });
        return r.EncodeWebpLossless().Length;
    }

    private static byte[] MakeNoise(int width, int height, uint seed = 0xC0FFEEu)
    {
        var data = new byte[width * height * 4];
        uint state = seed;
        byte NextByte()
        {
            state = unchecked((1664525u * state) + 1013904223u);
            return (byte)(state >> 24);
        }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                int baseR = width <= 1 ? 0 : x * 200 / (width - 1);
                int baseG = height <= 1 ? 0 : y * 200 / (height - 1);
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
