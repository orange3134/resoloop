using System.Buffers.Binary;
using ImageMagick;

namespace RLoop.Core;

/// <summary>How texture assets reach Resonite: a path it opens itself, or pixels decoded by this CLI.</summary>
public enum TextureTransfer
{
    File,
    Data
}

/// <summary>RGBA8 pixels in the order ImportTexture2DRawData reads them: rows from the top, x + y * width.</summary>
public sealed record TexturePixels(int Width, int Height, byte[] Rgba);

public static class TextureDecoder
{
    // colorProfile sent with ImportTexture2DRawData. On Resonite 2026.9.18.82 / ResoniteLink 0.13.1, omitting it, sRGB
    // and Linear all returned the same asset URL, which rendered like ImportTexture2DFile of the same image
    // (docs/TEXTURE-TRANSFER.md). Declare sRGB, the profile image files carry, rather than rely on the server default.
    public const string? RawColorProfile = "sRGB";

    /// <summary>Checks image metadata without unpacking the pixel buffer.</summary>
    public static string? UnsupportedReason(string path)
    {
        using var stream = File.OpenRead(path);
        return Inspect(stream).Reason;
    }

    public static void EnsureDecodable(string path)
    {
        if (UnsupportedReason(path) is { } reason) throw Undecodable(path, reason);
    }

    public static TexturePixels Decode(string path)
    {
        using var stream = File.OpenRead(path);
        var (format, reason) = Inspect(stream);
        if (reason is not null) throw Undecodable(path, reason);
        stream.Position = 0;
        try
        {
            if (format is { } codec)
            {
                using var image = new MagickImage(stream, codec);
                using var pixels = image.GetPixels();
                return new TexturePixels(checked((int)image.Width), checked((int)image.Height),
                    pixels.ToByteArray(PixelMapping.RGBA)!);
            }

            var legacy = StbImageSharp.ImageResult.FromStream(stream, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            return new TexturePixels(legacy.Width, legacy.Height, legacy.Data);
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException))
        {
            throw Undecodable(path, MissingDecoder(ex) ? "decoder-unavailable" : "decode-failed", ex);
        }
    }

    private static (MagickFormat? Format, string? Reason) Inspect(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[24];
        var header = buffer[..stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
        stream.Position = 0;
        if (header.StartsWith("#?RADIANCE\n"u8) || header.StartsWith("#?RGBE\n"u8)) return (null, "hdr");

        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
        {
            // VP8X's animation flag also identifies an animation containing a single frame.
            if (header.Length >= 21 && header[12..16].SequenceEqual("VP8X"u8) && (header[20] & 2) != 0)
                return (MagickFormat.WebP, "animation");
            return InspectNewFormat(stream, MagickFormat.WebP);
        }

        if (header.StartsWith("II*\0"u8) || header.StartsWith("MM\0*"u8))
            return InspectNewFormat(stream, MagickFormat.Tiff);

        if (header.Length >= 16 && header[4..8].SequenceEqual("ftyp"u8))
        {
            var avif = IdentifyAvif(stream, header);
            stream.Position = 0;
            if (avif.Format is { } format)
                return avif.Reason is null ? InspectNewFormat(stream, format) : avif;
        }

        return (null, StbImageSharp.ImageInfo.FromStream(stream) is null ? "unknown-format" : null);
    }

    // The file-type box lists the major brand, a minor version, and zero or more compatible brands.
    // An AVIF sequence can also list the still-image brand and carry a decodable primary image.
    private static (MagickFormat? Format, string? Reason) IdentifyAvif(Stream stream, ReadOnlySpan<byte> header)
    {
        ulong size = BinaryPrimitives.ReadUInt32BigEndian(header);
        var majorOffset = 8;
        if (size == 1)
        {
            size = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
            majorOffset = 16;
        }
        if (size == 0) size = (ulong)stream.Length;
        if (header.Length < majorOffset + 4) return (null, null);

        var major = header.Slice(majorOffset, 4);
        var still = major.SequenceEqual("avif"u8);
        var sequence = major.SequenceEqual("msf1"u8);
        if (major.SequenceEqual("avis"u8)) return (MagickFormat.Avif, "animation");
        var compatibleOffset = majorOffset + 8;
        if (size < (ulong)compatibleOffset || size > (ulong)stream.Length || (size - (ulong)compatibleOffset) % 4 != 0)
            return still ? (MagickFormat.Avif, "invalid-header") : (null, null);

        stream.Position = compatibleOffset;
        Span<byte> brand = stackalloc byte[4];
        while ((ulong)stream.Position < size)
        {
            stream.ReadExactly(brand);
            if (brand.SequenceEqual("avis"u8)) return (MagickFormat.Avif, "animation");
            still |= brand.SequenceEqual("avif"u8);
            sequence |= brand.SequenceEqual("msf1"u8);
        }
        return still ? (MagickFormat.Avif, sequence ? "animation" : null) : (null, null);
    }

    private static (MagickFormat Format, string? Reason) InspectNewFormat(Stream stream, MagickFormat format)
    {
        try
        {
            if (format == MagickFormat.Avif)
            {
                // Sequence brands were checked in IdentifyAvif. A still grid can expose its tiles
                // as separate images, so read the same primary image that Decode will transfer.
                using var primary = new MagickImage();
                primary.Ping(stream, new MagickReadSettings { Format = format, FrameCount = 1 });
                // heic:cicp is primaries/transfer/matrix/full-range. Transfer 16 is PQ, 18 is HLG.
                var hdr = primary.GetAttribute("heic:cicp")?.Split('/') is [_, "16" or "18", ..];
                return (format, hdr ? "hdr" : null);
            }

            using var frames = new MagickImageCollection();
            frames.Ping(stream, new MagickReadSettings { Format = format, FrameCount = 2 });
            if (frames.Count == 0) return (format, "invalid-header");
            if (frames.Count > 1) return (format, format == MagickFormat.Tiff ? "multi-page" : "animation");

            var image = frames[0];
            if (format == MagickFormat.Tiff && (image.Depth != 8 || image.GetAttribute("tiff:photometric") != "RGB"))
                return (format, "unsupported-tiff");
            return (format, null);
        }
        catch (MagickException) { return (format, "invalid-header"); }
        catch (Exception ex) when (MissingDecoder(ex)) { return (format, "decoder-unavailable"); }
    }

    private static bool MissingDecoder(Exception ex) =>
        ex.GetBaseException() is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException;

    private static RLoopException Undecodable(string path, string reason, Exception? inner = null) => new("ASSET_TEXTURE_UNDECODABLE",
        reason switch
        {
            "hdr" => $"'{path}' is an HDR image; textureTransfer data sends 8-bit pixels only.",
            "multi-page" => $"'{path}' contains multiple TIFF pages; a single page is required.",
            "unsupported-tiff" => $"'{path}' is not an 8-bit RGB or RGBA TIFF.",
            "animation" => $"'{path}' is animated; a still image is required.",
            "invalid-header" => $"'{path}' has an unreadable image header.",
            "decoder-unavailable" => $"The native image decoder required for '{path}' could not be loaded.",
            "unknown-format" => $"'{path}' does not contain a supported texture image.",
            _ => $"'{path}' could not be decoded: {inner?.Message}"
        },
        ExitCodes.ValidationFailed, new Dictionary<string, object?> { ["source"] = path, ["reason"] = reason },
        ["Convert or export a single frame as an 8-bit PNG.",
         "Or use --texture-transfer file when Resonite can open this CLI's files (same computer, or a path visible to both)."], inner);
}
