using PngSmush;

// Minimal end-to-end demo: synthesize an RGBA gradient, quantize it to a
// 64-color palette with PngSmush, and write an indexed PNG. PngSmush works on
// raw, tightly-packed RGBA bytes (R,G,B,A per pixel, row-major); bring your own
// decoder for real image files.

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
SmushResult result = Smush.Quantize(rgba, width, height, options);

var outputPath = Path.Combine(AppContext.BaseDirectory, "gradient-quantized.png");
result.SavePng(outputPath);

Console.WriteLine($"Palette colors:    {result.ColorCount}");
Console.WriteLine($"Achieved quality:  {result.Quality}");
Console.WriteLine($"Wrote indexed PNG: {outputPath}");

// Shortcut when you only want the encoded PNG bytes:
byte[] png = Smush.ToPng(rgba, width, height, options);
Console.WriteLine($"Encoded PNG bytes: {png.Length}");
