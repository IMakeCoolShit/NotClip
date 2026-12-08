using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;

namespace NotClip.Core;

internal enum ClipboardContentKind
{
    Text,
    RichText,
    Image,
    Files,
    Other,
}

/// <summary>One clipboard format as read from the OS, before it is stored.</summary>
/// <param name="NativeId">Windows clipboard format id; 0 on other platforms.</param>
internal sealed record RawClipboardFormat(uint NativeId, string Name, byte[] Data);

/// <summary>One stored clipboard format; large payloads are kept compressed.</summary>
internal sealed class ClipboardFormatData
{
    private readonly byte[] _stored;
    private readonly bool _compressed;

    public ClipboardFormatData(RawClipboardFormat raw)
    {
        NativeId = raw.NativeId;
        Name = raw.Name;
        Length = raw.Data.Length;
        _compressed = raw.Data.Length >= AppConstants.COMPRESSION_THRESHOLD_BYTES;
        _stored = _compressed ? Compress(raw.Data) : raw.Data;
    }

    /// <summary>Recreates stored data (e.g. a bookmark loaded from disk).</summary>
    public ClipboardFormatData(uint nativeId, string name, int length, bool compressed, byte[] stored)
    {
        NativeId = nativeId;
        Name = name;
        Length = length;
        _compressed = compressed;
        _stored = stored;
    }

    public uint NativeId { get; }

    public bool IsCompressed => _compressed;

    /// <summary>The bytes as kept in memory (compressed when <see cref="IsCompressed"/>).</summary>
    public byte[] StoredData => _stored;

    public string Name { get; }

    public int Length { get; }

    public long StoredBytes => _stored.Length;

    public byte[] GetBytes()
    {
        if (!_compressed)
        {
            return _stored;
        }

        var result = new byte[Length];
        using var input = new DeflateStream(new MemoryStream(_stored), CompressionMode.Decompress);
        input.ReadExactly(result);
        return result;
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(data);
        }

        return output.ToArray();
    }
}

/// <summary>
/// Everything that was on the clipboard at one moment: every format byte for byte, plus what we
/// could understand of it (text, files, image) for previews. Immutable.
/// </summary>
internal sealed class ClipboardSnapshot
{
    private const int MAX_PREVIEW_FILES = 2;
    private const int BYTES_PER_PIXEL = 4;
    private const long MAX_PREVIEW_PIXELS = 40_000_000; // About 160 MB decoded: past that, no thumbnail.

    private ClipboardSnapshot(
        IReadOnlyList<ClipboardFormatData> formats,
        ClipboardContentKind kind,
        string? text,
        IReadOnlyList<string> files,
        PixelSize? imageSize,
        Bitmap? thumbnail,
        string signature)
    {
        Formats = formats;
        Kind = kind;
        Text = text;
        Files = files;
        ImageSize = imageSize;
        Thumbnail = thumbnail;
        Signature = signature;
        // The text and thumbnail live in memory beside the raw formats: count them too, or a huge copy slips past the budget.
        StoredBytes = formats.Sum(format => format.StoredBytes)
            + ((long)(text?.Length ?? 0) * sizeof(char))
            + (thumbnail is null ? 0 : (long)thumbnail.PixelSize.Width * thumbnail.PixelSize.Height * BYTES_PER_PIXEL);
    }

    public IReadOnlyList<ClipboardFormatData> Formats { get; }

    public ClipboardContentKind Kind { get; }

    /// <summary>Plain text, if the copy had any.</summary>
    public string? Text { get; }

    public IReadOnlyList<string> Files { get; }

    public PixelSize? ImageSize { get; }

    public Bitmap? Thumbnail { get; }

    /// <summary>Content hash used to spot the same thing copied twice.</summary>
    public string Signature { get; }

    public long StoredBytes { get; }

    public string Preview => Kind switch
    {
        ClipboardContentKind.Text or ClipboardContentKind.RichText => ClipboardHistory.Preview(Text ?? string.Empty),
        ClipboardContentKind.Image => ImageSize is { } size ? $"Image {size.Width} × {size.Height}" : "Image",
        ClipboardContentKind.Files => Files.Count == 1
            ? Path.GetFileName(Files[0].TrimEnd('/', '\\'))
            : $"{Files.Count} files: {string.Join(", ", Files.Take(MAX_PREVIEW_FILES).Select(file => Path.GetFileName(file.TrimEnd('/', '\\'))))}{(Files.Count > MAX_PREVIEW_FILES ? "…" : string.Empty)}",
        _ => $"Data ({string.Join(", ", Formats.Take(MAX_PREVIEW_FILES).Select(format => format.Name))})",
    };

    /// <summary>Short type label for non-plain-text items, or null for plain text.</summary>
    public string? KindLabel => Kind switch
    {
        ClipboardContentKind.RichText => "Formatted text",
        ClipboardContentKind.Image => "Image",
        ClipboardContentKind.Files => Files.Count == 1 ? "File" : "Files",
        ClipboardContentKind.Other => "Data",
        _ => null,
    };

    /// <summary>Text the history search matches against.</summary>
    public string SearchText => Kind switch
    {
        ClipboardContentKind.Files => string.Join('\n', Files),
        ClipboardContentKind.Text or ClipboardContentKind.RichText => Text ?? string.Empty,
        _ => Preview,
    };

    /// <summary>Recreates a snapshot from stored parts (bookmarks loaded from disk).</summary>
    public static ClipboardSnapshot FromStored(
        IReadOnlyList<ClipboardFormatData> formats,
        ClipboardContentKind kind,
        string? text,
        IReadOnlyList<string> files,
        PixelSize? imageSize,
        Bitmap? thumbnail,
        string signature) =>
        new(formats, kind, text, files, imageSize, thumbnail, signature);

    /// <summary>Builds a snapshot. CPU-heavy for big images (compression, hashing, thumbnail): call off the UI thread.</summary>
    public static ClipboardSnapshot? Create(
        IReadOnlyList<RawClipboardFormat> rawFormats,
        string? text,
        IReadOnlyList<string> files,
        byte[]? imageForPreview,
        bool imageIsDib,
        bool hasRichText)
    {
        if (rawFormats.Count == 0)
        {
            return null;
        }

        var hasText = !string.IsNullOrWhiteSpace(text);
        var kind = files.Count > 0 ? ClipboardContentKind.Files
            : hasText ? (hasRichText ? ClipboardContentKind.RichText : ClipboardContentKind.Text)
            : imageForPreview is not null ? ClipboardContentKind.Image
            : ClipboardContentKind.Other;

        byte[]? imageFile = null;
        PixelSize? imageSize = null;
        Bitmap? thumbnail = null;
        if (imageForPreview is not null && kind == ClipboardContentKind.Image)
        {
            imageFile = imageIsDib ? DibToBmpFile(imageForPreview) : imageForPreview;
            (imageSize, thumbnail) = DecodePreview(imageFile);
        }

        var signature = ComputeSignature(kind, text, files, imageFile, rawFormats);
        var formats = rawFormats.Select(raw => new ClipboardFormatData(raw)).ToList();
        return new ClipboardSnapshot(formats, kind, hasText ? text : null, files, imageSize, thumbnail, signature);
    }

    private static string ComputeSignature(
        ClipboardContentKind kind, string? text, IReadOnlyList<string> files, byte[]? image, IReadOnlyList<RawClipboardFormat> formats)
    {
        // Hash what the user sees, not volatile extras (source URLs, timestamps) some apps add.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes((int)kind));
        switch (kind)
        {
            case ClipboardContentKind.Files:
                hash.AppendData(Encoding.UTF8.GetBytes(string.Join('\n', files)));
                break;
            case ClipboardContentKind.Text or ClipboardContentKind.RichText:
                hash.AppendData(Encoding.UTF8.GetBytes(text ?? string.Empty));
                break;
            case ClipboardContentKind.Image when image is not null:
                hash.AppendData(image);
                break;
            default:
                foreach (var format in formats)
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(format.Name));
                    hash.AppendData(format.Data);
                }

                break;
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static (PixelSize?, Bitmap?) DecodePreview(byte[] imageFile)
    {
        try
        {
            // The size from the file's header where it has one (PNG, BMP): decoding a whole 8000×8000 picture just to
            // learn its size took over half a gigabyte, on every copy.
            var size = HeaderSize(imageFile);
            if (size is null)
            {
                using var sizeStream = new MemoryStream(imageFile);
                using var full = new Bitmap(sizeStream);
                size = full.PixelSize;
            }

            if ((long)size.Value.Width * size.Value.Height > MAX_PREVIEW_PIXELS)
            {
                return (size, null); // Too big to shrink without decoding all of it: no thumbnail, but it still pastes.
            }

            using var thumbStream = new MemoryStream(imageFile);
            var thumbnail = Bitmap.DecodeToWidth(thumbStream, Math.Max(1, Math.Min(AppConstants.THUMBNAIL_WIDTH, size.Value.Width)));
            return (size, thumbnail);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not decode clipboard image preview: {ex.Message}");
            return (null, null);
        }
    }

    /// <summary>Width and height from a PNG's or BMP's header, without decoding the picture; null for other formats.</summary>
    private static PixelSize? HeaderSize(byte[] file)
    {
        const int pngSizeOffset = 16;
        const int bmpSizeOffset = 18;
        const int bmpHeaderEnd = 26;
        ReadOnlySpan<byte> pngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G'];
        if (file.Length >= pngSizeOffset + 8 && file.AsSpan(0, pngSignature.Length).SequenceEqual(pngSignature))
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(pngSizeOffset));
            var height = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(pngSizeOffset + 4));
            return width > 0 && height > 0 ? new PixelSize(width, height) : null;
        }

        if (file.Length >= bmpHeaderEnd && file[0] == (byte)'B' && file[1] == (byte)'M')
        {
            var width = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(bmpSizeOffset));
            var height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(bmpSizeOffset + 4))); // Negative = top-down.
            return width > 0 && height > 0 ? new PixelSize(width, height) : null;
        }

        return null;
    }

    /// <summary>Windows CF_DIB/CF_DIBV5 data has no file header; add one so it decodes as a .bmp.</summary>
    internal static byte[] DibToBmpFile(byte[] dib)
    {
        const int fileHeaderSize = 14;
        const int bitFieldsCompression = 3;
        const int infoHeaderSize = 40;
        const int bitFieldsMaskBytes = 12;
        const int maxPalettedBitCount = 8;

        if (dib.Length < infoHeaderSize)
        {
            return dib; // Too short to be a DIB: kept as is, and the preview decode just fails.
        }

        var headerSize = BitConverter.ToInt32(dib, 0);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToUInt32(dib, 16);
        var colorsUsed = BitConverter.ToUInt32(dib, 32);
        var paletteBytes = colorsUsed != 0 ? (int)colorsUsed * 4 : bitCount <= maxPalettedBitCount ? (1 << bitCount) * 4 : 0;
        var maskBytes = compression == bitFieldsCompression && headerSize == infoHeaderSize ? bitFieldsMaskBytes : 0;

        var file = new byte[fileHeaderSize + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BitConverter.GetBytes(file.Length).CopyTo(file, 2);
        BitConverter.GetBytes(fileHeaderSize + headerSize + maskBytes + paletteBytes).CopyTo(file, 10);
        dib.CopyTo(file, fileHeaderSize);
        return file;
    }
}
