// SPDX-License-Identifier: MIT

namespace ImgSmush;

/// <summary>
/// One produced variant of a responsive set: the encoded bytes plus the metadata a
/// caller needs to build markup (actual dimensions, format, size, quality).
/// </summary>
public sealed class ResponsiveVariant
{
    internal ResponsiveVariant(
        string name,
        int width,
        int height,
        int density,
        ResponsiveFormat format,
        byte[] bytes,
        bool isClamped,
        int? colorCount,
        int? quality)
    {
        Name = name;
        Width = width;
        Height = height;
        Density = density;
        Format = format;
        Bytes = bytes;
        IsClamped = isClamped;
        ColorCount = colorCount;
        Quality = quality;
    }

    /// <summary>The originating target's name.</summary>
    public string Name { get; }

    /// <summary>The ACTUAL width produced (may differ from the request if clamped to source).</summary>
    public int Width { get; }

    /// <summary>The ACTUAL height produced.</summary>
    public int Height { get; }

    /// <summary>The requested device-pixel-ratio density.</summary>
    public int Density { get; }

    /// <summary>The format actually used.</summary>
    public ResponsiveFormat Format { get; }

    /// <summary>The encoded file bytes.</summary>
    public byte[] Bytes { get; }

    /// <summary>Encoded size in bytes.</summary>
    public int ByteLength => Bytes.Length;

    /// <summary>True if a no-upscale policy clamped the requested size down to the source size.</summary>
    public bool IsClamped { get; }

    /// <summary>Palette size for palette formats (PNG / lossless); <see langword="null"/> for lossy.</summary>
    public int? ColorCount { get; }

    /// <summary>Achieved quality (0..100) for palette formats; <see langword="null"/> for lossy.</summary>
    public int? Quality { get; }

    /// <summary>The lower-case file extension for the format (<c>png</c> or <c>webp</c>).</summary>
    public string Extension => Format == ResponsiveFormat.Png ? "png" : "webp";

    /// <summary>The IANA media type for the format.</summary>
    public string MimeType => Format == ResponsiveFormat.Png ? "image/png" : "image/webp";

    /// <summary>The default file name (<c>{name}-{w}x{h}.{ext}</c>).</summary>
    public string FileName => ResolveFileName(ResponsiveSet.DefaultNameTemplate);

    /// <summary>Writes the encoded bytes to <paramref name="path"/>.</summary>
    /// <param name="path">Destination file path.</param>
    public void Save(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        File.WriteAllBytes(path, Bytes);
    }

    /// <summary>
    /// Expands a name template. Placeholders: <c>{name} {w} {h} {density} {ext}</c>.
    /// </summary>
    internal string ResolveFileName(string template)
    {
        return template
            .Replace("{name}", Name, StringComparison.Ordinal)
            .Replace("{w}", Width.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{h}", Height.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{density}", Density.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{ext}", Extension, StringComparison.Ordinal);
    }
}

/// <summary>A target that was omitted from a responsive set, with the reason.</summary>
public sealed class SkippedTarget
{
    internal SkippedTarget(string name, string reason)
    {
        Name = name;
        Reason = reason;
    }

    /// <summary>The originating target's name.</summary>
    public string Name { get; }

    /// <summary>Why it was skipped.</summary>
    public string Reason { get; }
}

/// <summary>
/// The result of <see cref="Smush.GenerateResponsiveSet"/>: the produced variants
/// (in declared order), any skipped targets, and convenience output helpers. The
/// library returns metadata and bytes only; building <c>srcset</c> / <c>&lt;picture&gt;</c>
/// markup is left to the caller.
/// </summary>
public sealed class ResponsiveSet
{
    /// <summary>The default <see cref="SaveAll"/> / <see cref="ResponsiveVariant.FileName"/> template.</summary>
    public const string DefaultNameTemplate = "{name}-{w}x{h}.{ext}";

    internal ResponsiveSet(
        int sourceWidth,
        int sourceHeight,
        IReadOnlyList<ResponsiveVariant> variants,
        IReadOnlyList<SkippedTarget> skippedTargets)
    {
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        Variants = variants;
        SkippedTargets = skippedTargets;
    }

    /// <summary>Source width in pixels.</summary>
    public int SourceWidth { get; }

    /// <summary>Source height in pixels.</summary>
    public int SourceHeight { get; }

    /// <summary>The produced variants, in the order their targets were declared.</summary>
    public IReadOnlyList<ResponsiveVariant> Variants { get; }

    /// <summary>Targets omitted under <see cref="UpscalePolicy.Skip"/>, with reasons.</summary>
    public IReadOnlyList<SkippedTarget> SkippedTargets { get; }

    /// <summary>Gets a variant by target name (ordinal). Throws if absent.</summary>
    /// <param name="name">The target name.</param>
    /// <exception cref="KeyNotFoundException">No variant with that name exists.</exception>
    public ResponsiveVariant this[string name]
    {
        get
        {
            if (TryGet(name, out var variant))
            {
                return variant!;
            }

            throw new KeyNotFoundException($"No responsive variant named '{name}'.");
        }
    }

    /// <summary>Tries to get a variant by target name (ordinal).</summary>
    /// <param name="name">The target name.</param>
    /// <param name="variant">The matching variant, or <see langword="null"/>.</param>
    /// <returns>True if found.</returns>
    public bool TryGet(string name, out ResponsiveVariant? variant)
    {
        for (var i = 0; i < Variants.Count; i++)
        {
            if (string.Equals(Variants[i].Name, name, StringComparison.Ordinal))
            {
                variant = Variants[i];
                return true;
            }
        }

        variant = null;
        return false;
    }

    /// <summary>
    /// Writes every variant to <paramref name="directory"/> using
    /// <paramref name="nameTemplate"/> (default <see cref="DefaultNameTemplate"/>) and
    /// returns the written paths, parallel to <see cref="Variants"/>. Throws before
    /// writing anything if two variants resolve to the same file name.
    /// </summary>
    /// <param name="directory">Destination directory (created if missing).</param>
    /// <param name="nameTemplate">Name template; placeholders <c>{name} {w} {h} {density} {ext}</c>.</param>
    /// <returns>The written file paths.</returns>
    public IReadOnlyList<string> SaveAll(string directory, string? nameTemplate = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var template = nameTemplate ?? DefaultNameTemplate;

        var paths = new string[Variants.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Variants.Count; i++)
        {
            var fileName = Variants[i].ResolveFileName(template);
            if (!seen.Add(fileName))
            {
                throw new ArgumentException(
                    $"Name template '{template}' produced a duplicate file name '{fileName}'.",
                    nameof(nameTemplate));
            }

            paths[i] = Path.Combine(directory, fileName);
        }

        Directory.CreateDirectory(directory);
        for (var i = 0; i < Variants.Count; i++)
        {
            File.WriteAllBytes(paths[i], Variants[i].Bytes);
        }

        return paths;
    }
}