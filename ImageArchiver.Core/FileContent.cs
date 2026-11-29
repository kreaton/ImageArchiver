namespace ImageArchiver.Core;

/// <summary>What a file holds, judged by its first bytes rather than its name.</summary>
public enum ContentKind
{
    Unknown,
    Empty,
    Jpeg,
    Heif,
    Png,
    Gif,
    WebP,
    Mp4,
    QuickTime,
}

/// <summary>Recognizes file contents by their signatures, and checks that a JPEG is complete.</summary>
public static class FileContent
{
    /// <summary>Enough for every signature below.</summary>
    public const int HeaderLength = 16;

    private static readonly string[] HeifBrands = ["heic", "heix", "hevc", "hevx", "heim", "heis", "mif1", "msf1"];

    public static ContentKind Detect(ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty)
            return ContentKind.Empty;
        if (header is [0xFF, 0xD8, 0xFF, ..])
            return ContentKind.Jpeg;
        if (header.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return ContentKind.Png;
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8))
            return ContentKind.Gif;
        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
            return ContentKind.WebP;
        if (header.Length >= 12 && header[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(header[8..12]);
            if (HeifBrands.Contains(brand))
                return ContentKind.Heif;
            return brand == "qt  " ? ContentKind.QuickTime : ContentKind.Mp4;
        }
        return ContentKind.Unknown;
    }

    public static ContentKind Detect(string path)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        using var stream = File.OpenRead(path);
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return Detect(header[..read]);
    }

    /// <summary>The extension a file of this kind should have, or null when there is none.</summary>
    public static string? Extension(ContentKind kind) => kind switch
    {
        ContentKind.Jpeg => ".jpg",
        ContentKind.Heif => ".heic",
        ContentKind.Png => ".png",
        ContentKind.Gif => ".gif",
        ContentKind.WebP => ".webp",
        ContentKind.Mp4 => ".mp4",
        ContentKind.QuickTime => ".mov",
        _ => null,
    };

    /// <summary>Whether the file's extension already fits its contents (.jpeg and .heif count too).</summary>
    public static bool ExtensionFits(string path, ContentKind kind)
    {
        var extension = Path.GetExtension(path);
        bool Is(string e) => extension.Equals(e, StringComparison.OrdinalIgnoreCase);
        return kind switch
        {
            ContentKind.Jpeg => Is(".jpg") || Is(".jpeg"),
            ContentKind.Heif => Is(".heic") || Is(".heif"),
            _ => Extension(kind) is { } e && Is(e),
        };
    }

    /// <summary>
    /// Walks the JPEG's segments and returns why it can't be a complete photo, or null when it
    /// can. Data after the end marker is allowed: cameras and editors often leave some.
    /// </summary>
    public static string? JpegProblem(ReadOnlySpan<byte> data)
    {
        if (data is not [0xFF, 0xD8, ..])
            return "not a JPEG";

        var pos = 2;
        var sawScan = false;
        while (true)
        {
            if (pos >= data.Length)
                return sawScan ? "truncated: the image data has no end" : "truncated: no image data";
            if (data[pos] != 0xFF)
                return $"damaged: no segment marker at byte {pos}";
            while (pos < data.Length && data[pos] == 0xFF) // Fill bytes may precede a marker.
                pos++;
            if (pos >= data.Length)
                return "truncated: no image data";

            var marker = data[pos++];
            if (marker == 0xD9)
                return sawScan ? null : "no image data";
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) // These markers have no length.
                continue;

            if (pos + 2 > data.Length)
                return "truncated in a segment header";
            var length = (data[pos] << 8) | data[pos + 1];
            if (length < 2)
                return $"damaged: segment length {length} at byte {pos}";
            if (pos + length > data.Length)
                return "truncated in a segment";
            pos += length;

            if (marker != 0xDA)
                continue;

            // The entropy-coded data after a scan header: 0xFF is escaped as FF 00 there, and
            // FF D0-D7 are restart markers, so the next other marker ends the scan.
            sawScan = true;
            while (true)
            {
                var next = data[pos..].IndexOf((byte)0xFF);
                if (next < 0 || pos + next + 1 >= data.Length)
                    return "truncated: the image data has no end";
                pos += next;
                var following = data[pos + 1];
                if (following == 0x00 || following is >= 0xD0 and <= 0xD7 || following == 0xFF)
                {
                    pos += following == 0xFF ? 1 : 2;
                    continue;
                }
                break;
            }
        }
    }
}
