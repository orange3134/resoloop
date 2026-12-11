#:property PublishAot=false
using System.Reflection;

// Run in the installed tool's dependency context. A reference to the source project
// would let a developer build supply codecs missing from the packaged CLI.
var core = Assembly.Load("RLoop.Core");
if (Path.GetDirectoryName(core.Location) != AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))
    throw new InvalidOperationException($"Unexpected decoder assembly: {core.Location}");

var decode = core.GetType("RLoop.Core.TextureDecoder", throwOnError: true)!.GetMethod("Decode")!;
var pixels = core.GetType("RLoop.Core.TexturePixels", throwOnError: true)!;
foreach (var (file, alpha) in new[] { ("lossless.webp", 96), ("deflate.tiff", 255), ("alpha.avif", 96) })
{
    var image = decode.Invoke(null, [Path.Combine(args[0], file)])!;
    var rgba = (byte[])pixels.GetProperty("Rgba")!.GetValue(image)!;
    if ((int)pixels.GetProperty("Width")!.GetValue(image)! != 8 || (int)pixels.GetProperty("Height")!.GetValue(image)! != 8
        || rgba.Length != 8 * 8 * 4 || rgba[0] < 180 || rgba[2] > 60 || rgba[^2] < 180 || Math.Abs(rgba[^1] - alpha) > 2)
        throw new InvalidDataException($"Unexpected packaged decoder output for {file}");
    Console.WriteLine($"Decoded {file} (8x8 RGBA)");
}
