// SPDX-License-Identifier: MIT
// Opt-in differential against the libwebp reference encoder (cwebp), used as a
// black-box compression/quality baseline. Tagged Category=NativeOracle so the
// default hermetic CI excludes it; the opt-in native job installs libwebp and runs
// it (with IMGSMUSH_REQUIRE_CWEBP=1 so a missing binary fails rather than skips).
// Locally it soft-skips when cwebp is not on PATH.

using System.Diagnostics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using Xunit.Abstractions;

namespace ImgSmush.Webp.Tests;

[Trait("Category", "NativeOracle")]
public sealed class NativeOracleTests
{
    private readonly ITestOutputHelper _output;

    public NativeOracleTests(ITestOutputHelper output) => _output = output;

    private static bool CwebpAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cwebp", "-version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (p is null)
            {
                return false;
            }

            p.WaitForExit(5000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] PhotoLike(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = ((y * w) + x) * 4;
                rgba[o] = (byte)Math.Clamp((x * 200 / (w - 1)) + 30 + rng.Next(-16, 17), 0, 255);
                rgba[o + 1] = (byte)Math.Clamp((y * 200 / (h - 1)) + 30 + rng.Next(-16, 17), 0, 255);
                rgba[o + 2] = (byte)Math.Clamp(128 + rng.Next(-16, 17), 0, 255);
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] DecodeToRgba(byte[] webp, int w, int h)
    {
        using var img = Image.Load<Rgba32>(webp);
        var px = new Rgba32[w * h];
        img.CopyPixelDataTo(px);
        var rgba = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var o = i * 4;
            rgba[o] = px[i].R;
            rgba[o + 1] = px[i].G;
            rgba[o + 2] = px[i].B;
            rgba[o + 3] = px[i].A;
        }

        return rgba;
    }

    [Fact]
    public void Lossy_IsCompetitiveWithCwebp()
    {
        if (!CwebpAvailable())
        {
            if (Environment.GetEnvironmentVariable("IMGSMUSH_REQUIRE_CWEBP") == "1")
            {
                Assert.Fail("cwebp not found but IMGSMUSH_REQUIRE_CWEBP=1 (native oracle job).");
            }

            _output.WriteLine("cwebp not on PATH - skipping native differential.");
            return;
        }

        const int w = 192;
        const int h = 128;
        var rgba = PhotoLike(w, h, 5);

        var dir = Path.Combine(Path.GetTempPath(), "imgsmush_native_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var srcPng = Path.Combine(dir, "src.png");
            using (var srcImg = Image.LoadPixelData<Rgba32>(rgba, w, h))
            {
                srcImg.SaveAsPng(srcPng);
            }

            foreach (var q in new[] { 50, 75, 90 })
            {
                var ours = Smush.ToWebp(rgba, w, h, new WebpOptions { Quality = q });

                var refWebp = Path.Combine(dir, $"ref{q}.webp");
                RunCwebp($"-q {q} -quiet \"{srcPng}\" -o \"{refWebp}\"");
                var reference = File.ReadAllBytes(refWebp);

                var ourDec = DecodeToRgba(ours, w, h);
                var refDec = DecodeToRgba(reference, w, h);
                var ourPsnr = ImageMetrics.PsnrRgb(rgba, ourDec, w, h);
                var refPsnr = ImageMetrics.PsnrRgb(rgba, refDec, w, h);
                var ourSsim = ImageMetrics.SsimLuma(rgba, ourDec, w, h);
                var refSsim = ImageMetrics.SsimLuma(rgba, refDec, w, h);

                _output.WriteLine(
                    $"q{q}: ImgSmush {ours.Length}B psnr {ourPsnr:0.0} ssim {ourSsim:0.000} | " +
                    $"cwebp {reference.Length}B psnr {refPsnr:0.0} ssim {refSsim:0.000}");

                // Reported, with a loose competitiveness floor: ours should land within
                // a few dB of the reference at matched quality (the tuning gap lives here).
                Assert.True(ourPsnr > refPsnr - 6.0, $"q{q}: ImgSmush {ourPsnr:0.0} dB vs cwebp {refPsnr:0.0} dB");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    private static void RunCwebp(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("cwebp", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("Failed to start cwebp.");
        p.WaitForExit(30000);
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"cwebp failed: {p.StandardError.ReadToEnd()}");
        }
    }
}