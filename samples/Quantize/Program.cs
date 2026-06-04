using ImgSmush;

// Minimal end-to-end demo: synthesize an RGBA gradient, quantize it to a
// 64-color palette with ImgSmush, and write an indexed PNG. ImgSmush works on
// raw, tightly-packed RGBA bytes (R,G,B,A per pixel, row-major); for PNG input
// it also ships a small decoder (Smush.DecodePng) -- demonstrated below.

const int width = 256;
const int height = 256;

var rgba = new byte[width * height * 4];
var i = 0;
for (var y = 0; y < height; y++)
{
    for (var x = 0; x < width; x++)
    {
        rgba[i++] = (byte)x;             // R
        rgba[i++] = (byte)y;             // G
        rgba[i++] = (byte)((x + y) / 2); // B
        rgba[i++] = 255;                 // A
    }
}

var options = new SmushOptions { MaxColors = 64, Speed = 3 };

// One call returns the palette + per-pixel index map and a quality score.
var result = Smush.Quantize(rgba, width, height, options);

var outputPath = Path.Combine(AppContext.BaseDirectory, "gradient-quantized.png");
result.SavePng(outputPath);

Console.WriteLine($"Palette colors:    {result.ColorCount}");
Console.WriteLine($"Achieved quality:  {result.Quality}");
Console.WriteLine($"Wrote indexed PNG: {outputPath}");

// Shortcut when you only want the encoded PNG bytes:
var png = Smush.ToPng(rgba, width, height, options);
Console.WriteLine($"Encoded PNG bytes: {png.Length}");

// Read a PNG back into tightly-packed RGBA with the built-in decoder, then feed
// it straight into the quantizer -- the inverse of ToPng. Handles every non-
// interlaced color type / bit depth.
var pngBytes = File.ReadAllBytes(outputPath);
var pixels = Smush.DecodePng(pngBytes, out var w, out var h);
Console.WriteLine($"Decoded PNG:       {w}x{h}, {pixels.Length} RGBA bytes");
var reQuantized = Smush.Quantize(pixels, w, h, options);
Console.WriteLine($"Re-quantized:      {reQuantized.ColorCount} colors, quality {reQuantized.Quality}");

// Responsive set: resize + convert + smush the one original into several sizes for a
// <picture> element. Downscaling happens in linear light from the full-res original;
// the set returns bytes + metadata (you build the markup yourself).
var set = Smush.GenerateResponsiveSet(rgba, width, height, new ResponsiveOptions
{
    Format = ResponsiveFormat.WebpLossy,
    Webp = new WebpOptions { Quality = 80 },
    Targets =
    {
        ResponsiveTarget.Original("original"),
        ResponsiveTarget.Width("md", 128),
        ResponsiveTarget.Width("sm", 64),
    },
});

Console.WriteLine();
Console.WriteLine("Responsive set:");
foreach (var v in set.Variants)
{
    Console.WriteLine($"  {v.Name,-8} {v.Width}x{v.Height,-4} {v.Format} {v.ByteLength} bytes");
}