using System.Diagnostics;
using System.Text;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using NotClip.Core;

namespace NotClip.Platform;

/// <summary>
/// Clipboard snapshot/restore through Avalonia (X11 selection targets on Linux). Most formats are kept and put back as
/// they came; text and file lists go back through Avalonia's own Text and File formats, because Avalonia answers the
/// X11 targets for those (UTF8_STRING, text/plain, text/uri-list…) itself and refuses them as raw formats.
/// </summary>
internal sealed class AvaloniaClipboardBackend(IClipboard clipboard, IStorageProvider storage, Func<long?> changeCount, Func<bool>? ownerIgnored = null) : IClipboardBackend
{
    private const string IMAGE_PREFIX = "image/";
    private const string PREFERRED_IMAGE = "image/png";
    private const string WINDOWS_PNG_NAME = "PNG"; // Windows' registered name for a PNG picture.
    private const string BMP_IMAGE = "image/bmp";
    private const uint WINDOWS_CF_DIB = 8;
    private const uint WINDOWS_CF_DIB_V5 = 17;
    private const string URI_LIST = "text/uri-list";
    private const string GNOME_COPIED_FILES = "x-special/gnome-copied-files";
    private const string GNOME_COPY_VERB = "copy";
    private const string FILE_URI_SCHEME = "file";
    private const string URI_LIST_COMMENT = "#";
    private const string LATIN1_TARGET = "STRING";
    private const string URI_LIST_LINE_END = "\r\n"; // RFC 2483
    private static readonly TimeSpan _echoWindow = TimeSpan.FromMilliseconds(1500);

    // Protocol targets, not data.
    private static readonly HashSet<string> _metaTargets = new(StringComparer.Ordinal)
    {
        "TARGETS", "MULTIPLE", "TIMESTAMP", "SAVE_TARGETS", "DELETE", "INSERT_PROPERTY", "INSERT_SELECTION",
    };

    private static readonly string[] _utf8TextTargets = ["UTF8_STRING", "text/plain;charset=utf-8", "text/plain"];

    // Served by Avalonia from its Text and File formats: never put back as raw bytes, which it would refuse to hand out.
    private static readonly HashSet<string> _servedByAvalonia = new(StringComparer.OrdinalIgnoreCase)
    {
        "UTF8_STRING", "text/plain;charset=utf-8", "text/plain", "STRING", "TEXT", "COMPOUND_TEXT", "UTF16_STRING", "OEMTEXT", URI_LIST,
    };
    private static readonly string[] _richTextTargets = ["text/html", "text/rtf", "application/rtf"];

    public long? ChangeCount => changeCount();

    public TimeSpan OwnWriteEchoWindow => _echoWindow;

    public async Task<ClipboardSnapshot?> CaptureAsync()
    {
        // Reading asks the app that copied for its data: never while NotClip keeps out of a game or an ignored app.
        if (IgnoreList.MustStandDown() || ownerIgnored?.Invoke() == true)
        {
            return null;
        }

        var data = await clipboard.TryGetDataAsync();
        if (data is null)
        {
            return null;
        }

        try
        {
            var platformFormats = data.Formats.Where(format => format.Kind == DataFormatKind.Platform && !_metaTargets.Contains(format.Identifier)).ToList();

            // Apps often offer an image in many encodings: keep one (PNG if possible).
            var images = platformFormats.Where(format => format.Identifier.StartsWith(IMAGE_PREFIX, StringComparison.Ordinal)).ToList();
            var keptImage = images.FirstOrDefault(format => format.Identifier == PREFERRED_IMAGE) ?? images.FirstOrDefault();
            platformFormats.RemoveAll(format => images.Contains(format) && format != keptImage);

            var raw = new List<RawClipboardFormat>();
            long total = 0;
            foreach (var format in platformFormats.Take(AppConstants.MAX_FORMATS_PER_SNAPSHOT))
            {
                var bytes = await data.TryGetValueAsync(DataFormat.CreateBytesPlatformFormat(format.Identifier));
                if (bytes is not { Length: > 0 })
                {
                    continue;
                }

                total += bytes.Length;
                if (total > AppConstants.MAX_SNAPSHOT_BYTES)
                {
                    Trace.TraceWarning("Clipboard content is too large to keep in history; skipped.");
                    return null;
                }

                raw.Add(new RawClipboardFormat(0, format.Identifier, bytes));
            }

            // Text and files that only Avalonia's own formats hold (another Avalonia app's copy, TEXT or COMPOUND_TEXT
            // only, a charset written in capitals) are read through them.
            var text = DecodeText(raw) ?? await data.TryGetTextAsync();
            if (raw.Count == 0 && !string.IsNullOrEmpty(text))
            {
                raw.Add(new RawClipboardFormat(0, _utf8TextTargets[0], Encoding.UTF8.GetBytes(text)));
            }

            var files = DecodeFiles(raw);
            if (files.Count == 0 && await data.TryGetFilesAsync() is { Length: > 0 } items)
            {
                files = [.. items.Select(item => item.TryGetLocalPath()).OfType<string>()];
                if (files.Count > 0 && raw.All(format => format.Name != URI_LIST))
                {
                    raw.Add(new RawClipboardFormat(0, URI_LIST, Encoding.UTF8.GetBytes(UriList(files))));
                }
            }

            var image = keptImage is null ? null : raw.FirstOrDefault(format => format.Name == keptImage.Identifier)?.Data;
            var hasRichText = raw.Any(format => _richTextTargets.Contains(format.Name));
            return await Task.Run(() => ClipboardSnapshot.Create(raw, text, files, image, imageIsDib: false, hasRichText));
        }
        finally
        {
            (data as IDisposable)?.Dispose();
        }
    }

    public async Task RestoreAsync(ClipboardSnapshot snapshot)
    {
        var formats = await Task.Run(() => snapshot.Formats.Select(ForThisPlatform).OfType<(string Name, byte[] Data)>().ToList());
        var files = await StorageItemsAsync(snapshot.Files);

        // A file list saved on Windows names paths that aren't here: give the paths as text instead of nothing.
        var text = !string.IsNullOrEmpty(snapshot.Text) ? snapshot.Text
            : files.Count == 0 && snapshot.Files.Count > 0 ? string.Join('\n', snapshot.Files)
            : null;
        var hasText = text is not null;
        var hasFiles = files.Count > 0;
        var item = new DataTransferItem();
        foreach (var (name, data) in formats)
        {
            // Text and file lists go back through Avalonia's own formats below (it serves every X11 name for them).
            // Kept raw only when there's no text or file list to give it, so nothing is lost.
            if (_servedByAvalonia.Contains(name) && (hasText || hasFiles || name == URI_LIST))
            {
                continue;
            }

            item.Set(DataFormat.CreateBytesPlatformFormat(name), data);
        }

        if (hasText)
        {
            item.SetText(text!);
        }

        var transfer = new DataTransfer();
        transfer.Add(item);
        var first = true;
        foreach (var file in files)
        {
            if (first && !hasText)
            {
                item.SetFile(file);
            }
            else
            {
                transfer.Add(DataTransferItem.CreateFile(file));
            }

            first = false;
        }

        await clipboard.SetDataAsync(transfer);
    }

    /// <summary>
    /// A stored format as it goes on this clipboard: Windows formats (a synced bookmarks file) mean nothing to Linux apps,
    /// so pictures are renamed to their MIME type and the rest dropped (text and files come back through Avalonia).
    /// </summary>
    private static (string Name, byte[] Data)? ForThisPlatform(ClipboardFormatData format)
    {
        if (format.NativeId == 0)
        {
            return (format.Name, format.GetBytes());
        }

        return format.NativeId switch
        {
            WINDOWS_CF_DIB or WINDOWS_CF_DIB_V5 => (BMP_IMAGE, ClipboardSnapshot.DibToBmpFile(format.GetBytes())),
            _ when format.Name == WINDOWS_PNG_NAME => (PREFERRED_IMAGE, format.GetBytes()),
            _ => null,
        };
    }

    /// <summary>The files and folders still there, as Avalonia storage items (what its File format holds).</summary>
    private async Task<List<IStorageItem>> StorageItemsAsync(IReadOnlyList<string> paths)
    {
        var items = new List<IStorageItem>();
        foreach (var path in paths)
        {
            var uri = new Uri(path);
            IStorageItem? item = Directory.Exists(path) ? await storage.TryGetFolderFromPathAsync(uri) : await storage.TryGetFileFromPathAsync(uri);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static string UriList(IEnumerable<string> paths) => string.Join(URI_LIST_LINE_END, paths.Select(path => new Uri(path).AbsoluteUri)) + URI_LIST_LINE_END;

    public Task ClearAsync() => clipboard.ClearAsync();

    public Task<ClipboardSnapshot?> CreateFilesSnapshotAsync(IReadOnlyList<string> paths) => Task.Run(() =>
    {
        var uris = paths.Select(path => new Uri(path).AbsoluteUri).ToList();
        List<RawClipboardFormat> formats =
        [
            new(0, URI_LIST, Encoding.UTF8.GetBytes(string.Join("\r\n", uris) + "\r\n")),
            new(0, GNOME_COPIED_FILES, Encoding.UTF8.GetBytes(GNOME_COPY_VERB + "\n" + string.Join("\n", uris))),
        ];
        return ClipboardSnapshot.Create(formats, null, paths, null, false, false);
    });

    public (byte[] Data, string Extension)? ExportImage(ClipboardSnapshot snapshot) =>
        snapshot.Formats.FirstOrDefault(format => format.Name.StartsWith(IMAGE_PREFIX, StringComparison.Ordinal)) is { } image
            ? (image.GetBytes(), image.Name[IMAGE_PREFIX.Length..].Split(';')[0])
            : null;

    public Task<ClipboardSnapshot?> CreateTextSnapshotAsync(string text) => Task.Run(() =>
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        List<RawClipboardFormat> formats = [.. _utf8TextTargets.Select(target => new RawClipboardFormat(0, target, bytes))];
        return ClipboardSnapshot.Create(formats, text, [], null, false, false);
    });

    public void Dispose()
    {
    }

    private static string? DecodeText(List<RawClipboardFormat> raw)
    {
        foreach (var target in _utf8TextTargets)
        {
            if (raw.FirstOrDefault(format => format.Name == target) is { } utf8)
            {
                return Encoding.UTF8.GetString(utf8.Data).TrimEnd('\0');
            }
        }

        return raw.FirstOrDefault(format => format.Name == LATIN1_TARGET) is { } latin1
            ? Encoding.Latin1.GetString(latin1.Data).TrimEnd('\0')
            : null;
    }

    private static IReadOnlyList<string> DecodeFiles(List<RawClipboardFormat> raw)
    {
        var source = raw.FirstOrDefault(format => format.Name == URI_LIST)
            ?? raw.FirstOrDefault(format => format.Name == GNOME_COPIED_FILES);
        if (source is null)
        {
            return [];
        }

        var files = new List<string>();
        foreach (var line in Encoding.UTF8.GetString(source.Data).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // gnome-copied-files starts with "copy"/"cut"; uri-list may contain comments.
            if (!line.StartsWith(URI_LIST_COMMENT, StringComparison.Ordinal)
                && Uri.TryCreate(line, UriKind.Absolute, out var uri)
                && uri.Scheme == FILE_URI_SCHEME)
            {
                files.Add(uri.LocalPath);
            }
        }

        return files;
    }
}
