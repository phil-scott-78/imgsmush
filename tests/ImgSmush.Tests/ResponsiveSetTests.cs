// SPDX-License-Identifier: MIT

using System.Text;
using Xunit;

namespace ImgSmush.Tests;

/// <summary>
/// Tests for <see cref="Smush.GenerateResponsiveSet"/>: dimension/aspect handling,
/// declaration order, no-upscale clamp/skip policies, validation, and the shared
/// master palette.
/// </summary>
public class ResponsiveSetTests
{
    private const int SrcW = 400;
    private const int SrcH = 300;

    private static byte[] Source() => TestImages.Gradient(SrcW, SrcH);

    [Fact]
    public void GenerateResponsiveSet_DerivesAspectPreservingSizesInOrder()
    {
        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.WebpLossy,
            Targets =
            {
                ResponsiveTarget.Original("original"),
                ResponsiveTarget.Width("lg", 200),
                ResponsiveTarget.Width("md", 100),
            },
        };

        var set = Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options);

        Assert.Equal(3, set.Variants.Count);
        Assert.Equal(new[] { "original", "lg", "md" }, set.Variants.Select(v => v.Name).ToArray());

        Assert.Equal((SrcW, SrcH), (set["original"].Width, set["original"].Height));
        Assert.Equal((200, 150), (set["lg"].Width, set["lg"].Height));
        Assert.Equal((100, 75), (set["md"].Width, set["md"].Height));

        foreach (var v in set.Variants)
        {
            Assert.True(v.ByteLength > 0);
            Assert.Equal(ResponsiveFormat.WebpLossy, v.Format);
            Assert.Equal("image/webp", v.MimeType);
        }
    }

    [Fact]
    public void GenerateResponsiveSet_ClampToSource_ProducesNativeAndFlagsClamped()
    {
        var options = new ResponsiveOptions
        {
            Upscale = UpscalePolicy.ClampToSource,
            Targets = { ResponsiveTarget.Width("xxl", 800) },
        };

        var set = Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options);

        var v = set["xxl"];
        Assert.True(v.IsClamped);
        Assert.Equal((SrcW, SrcH), (v.Width, v.Height));
        Assert.Empty(set.SkippedTargets);
    }

    [Fact]
    public void GenerateResponsiveSet_Skip_OmitsOversizedTargets()
    {
        var options = new ResponsiveOptions
        {
            Upscale = UpscalePolicy.Skip,
            Targets =
            {
                ResponsiveTarget.Width("md", 100),
                ResponsiveTarget.Width("huge", 800),
            },
        };

        var set = Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options);

        Assert.Single(set.Variants);
        Assert.Equal("md", set.Variants[0].Name);
        Assert.Single(set.SkippedTargets);
        Assert.Equal("huge", set.SkippedTargets[0].Name);
    }

    [Fact]
    public void GenerateResponsiveSet_AllSkipped_Throws()
    {
        var options = new ResponsiveOptions
        {
            Upscale = UpscalePolicy.Skip,
            Targets = { ResponsiveTarget.Width("huge", 4000) },
        };

        Assert.Throws<ArgumentException>(() => Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options));
    }

    [Fact]
    public void GenerateResponsiveSet_DuplicateNames_Throws()
    {
        var options = new ResponsiveOptions
        {
            Targets =
            {
                ResponsiveTarget.Width("md", 200),
                ResponsiveTarget.Width("md", 100),
            },
        };

        Assert.Throws<ArgumentException>(() => Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options));
    }

    [Fact]
    public void GenerateResponsiveSet_EmptyTargets_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, new ResponsiveOptions()));
    }

    [Fact]
    public void GenerateResponsiveSet_LossyBeyondVp8Limit_ThrowsPointingAtFormat()
    {
        // A 16384-wide source exceeds VP8's 16383 limit; the original lossy variant
        // must fail up front with a message about the format choice.
        const int w = 16384;
        const int h = 1;
        var src = new byte[w * h * 4];

        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.WebpLossy,
            Targets = { ResponsiveTarget.Original() },
        };

        var ex = Assert.Throws<ArgumentException>(
            () => Smush.GenerateResponsiveSet(src, w, h, options));
        Assert.Contains("lossy WebP", ex.Message);
    }

    [Fact]
    public void GenerateResponsiveSet_SharedPalette_AllPngVariantsShareIdenticalPalette()
    {
        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.Png,
            SharedPalette = true,
            // Auto-tune off so every variant uses the same MaxColors/Speed and the
            // only thing under test is palette sharing.
            AutoTune = false,
            Quantize = new SmushOptions { MaxColors = 64 },
            Targets =
            {
                ResponsiveTarget.Width("lg", 200),
                ResponsiveTarget.Width("md", 100),
                ResponsiveTarget.Width("sm", 50),
            },
        };

        var set = Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options);

        var reference = ExtractChunk(set["lg"].Bytes, "PLTE");
        Assert.NotEmpty(reference);
        foreach (var v in set.Variants)
        {
            Assert.Equal(reference, ExtractChunk(v.Bytes, "PLTE"));
            Assert.Equal(set["lg"].ColorCount, v.ColorCount);
        }
    }

    [Fact]
    public void GenerateResponsiveSet_PaletteFormat_ReportsColorCountAndQuality()
    {
        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.Png,
            Targets = { ResponsiveTarget.Width("md", 120) },
        };

        var v = Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options)["md"];
        Assert.NotNull(v.ColorCount);
        Assert.NotNull(v.Quality);
        Assert.InRange(v.ColorCount!.Value, 1, 256);
    }

    [Fact]
    public void SaveAll_WritesNamedFilesAndReturnsPaths()
    {
        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.Png,
            Targets =
            {
                ResponsiveTarget.Width("lg", 120),
                ResponsiveTarget.Width("sm", 40),
            },
        };
        var set = Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options);

        var dir = Path.Combine(Path.GetTempPath(), "imgsmush-saveall-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = set.SaveAll(dir);

            Assert.Equal(set.Variants.Count, paths.Count);
            Assert.EndsWith("lg-120x90.png", paths[0]);
            Assert.EndsWith("sm-40x30.png", paths[1]);
            foreach (var p in paths)
            {
                Assert.True(File.Exists(p), p);
                Assert.True(new FileInfo(p).Length > 0);
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void SaveAll_TemplateCollision_ThrowsBeforeWriting()
    {
        var options = new ResponsiveOptions
        {
            Format = ResponsiveFormat.Png,
            Targets =
            {
                ResponsiveTarget.Width("lg", 120),
                ResponsiveTarget.Width("sm", 40),
            },
        };
        var set = Smush.GenerateResponsiveSet(Source(), SrcW, SrcH, options);

        var dir = Path.Combine(Path.GetTempPath(), "imgsmush-collide-" + Guid.NewGuid().ToString("N"));
        try
        {
            // A template without {name}/{w}/{h} makes both variants resolve to one name.
            Assert.Throws<ArgumentException>(() => set.SaveAll(dir, "image.{ext}"));
            Assert.False(Directory.Exists(dir), "nothing should have been written");
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    /// <summary>Returns the data of the first PNG chunk of the given type (empty if absent).</summary>
    private static byte[] ExtractChunk(byte[] png, string type)
    {
        var pos = 8; // PNG signature
        while (pos + 8 <= png.Length)
        {
            var len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
            var chunkType = Encoding.ASCII.GetString(png, pos + 4, 4);
            if (chunkType == type)
            {
                return png[(pos + 8)..(pos + 8 + len)];
            }

            pos += 12 + len; // length(4) + type(4) + data(len) + crc(4)
        }

        return Array.Empty<byte>();
    }
}