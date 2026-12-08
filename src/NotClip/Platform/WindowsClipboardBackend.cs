using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using NotClip.Core;

namespace NotClip.Platform;

/// <summary>Native Win32 clipboard snapshot/restore: every memory-based format is copied byte for byte.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsClipboardBackend : IClipboardBackend
{
    private const uint CF_TEXT = 1;
    private const uint CF_BITMAP = 2;
    private const uint CF_METAFILE_PICT = 3;
    private const uint CF_DIB = 8;
    private const uint CF_PALETTE = 9;
    private const uint CF_UNICODE_TEXT = 13;
    private const uint CF_ENH_METAFILE = 14;
    private const uint CF_H_DROP = 15;
    private const uint CF_DIB_V5 = 17;
    private const uint CF_OWNER_DISPLAY = 0x0080;
    private const uint CF_DSP_BITMAP = 0x0082;
    private const uint CF_DSP_METAFILE_PICT = 0x0083;
    private const uint CF_DSP_ENH_METAFILE = 0x008E;
    private const uint CF_PRIVATE_FIRST = 0x0200;
    private const uint CF_GDI_OBJ_LAST = 0x03FF;
    private const uint FIRST_REGISTERED_FORMAT = 0xC000;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const nint HWND_MESSAGE = -3;
    private const int OPEN_ATTEMPTS = 10;
    private const int OPEN_RETRY_DELAY_MS = 25;
    private const int FORMAT_NAME_BUFFER_LENGTH = 256;
    private const string PNG_FORMAT_NAME = "PNG";
    private const string LINUX_PNG_FORMAT_NAME = "image/png";
    private const string PREFERRED_DROP_EFFECT_NAME = "Preferred DropEffect";
    private const string FILE_LIST_FORMAT_NAME = "File list";
    private const int DROP_EFFECT_COPY = 1;
    private const int DROP_FILES_HEADER_SIZE = 20;
    private const string PNG_EXTENSION = "png";
    private const string BMP_EXTENSION = "bmp";
    private const string HTML_FORMAT_NAME = "HTML Format";
    private const string RTF_FORMAT_NAME = "Rich Text Format";
    private const int DROP_FILES_OFFSET_FIELD = 0;
    private const int DROP_FILES_WIDE_FIELD = 16;

    // Formats whose clipboard handle is a GDI object, not memory: can't be copied as bytes.
    // Bitmaps are still captured, because Windows synthesizes CF_DIB from CF_BITMAP.
    private static readonly HashSet<uint> _handleFormats =
        [CF_BITMAP, CF_METAFILE_PICT, CF_PALETTE, CF_ENH_METAFILE, CF_OWNER_DISPLAY, CF_DSP_BITMAP, CF_DSP_METAFILE_PICT, CF_DSP_ENH_METAFILE];

    /// <summary>
    /// OLE's own formats point back at the copying process's live data object. Restored byte for byte later, they make
    /// OLE-aware apps (Office) reach for an object that's gone or now holds something else, instead of the real data.
    /// </summary>
    private static readonly HashSet<string> _oleProcessFormats =
        new(StringComparer.OrdinalIgnoreCase) { "DataObject", "Ole Private Data", "OleClipboardPersistOnFlush" };

    private static readonly Dictionary<uint, string> _standardFormatNames = new()
    {
        [CF_TEXT] = "Text",
        [CF_DIB] = "Bitmap (DIB)",
        [CF_UNICODE_TEXT] = "Unicode text",
        [CF_H_DROP] = "Files",
        [CF_DIB_V5] = "Bitmap (DIBv5)",
    };

    private readonly nint _window;

    public WindowsClipboardBackend()
    {
        // A message-only window to own the clipboard while we write it (SetClipboardData needs an owner).
        _window = CreateWindowEx(0, "STATIC", "NotClip.Clipboard", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, GetModuleHandle(null), 0);
        if (_window == 0)
        {
            Trace.TraceError($"Could not create clipboard window (error {Marshal.GetLastWin32Error()}).");
        }
    }

    public long? ChangeCount => GetClipboardSequenceNumber();

    public TimeSpan OwnWriteEchoWindow => TimeSpan.Zero;

    public async Task<ClipboardSnapshot?> CaptureAsync()
    {
        // What an ignored app (a game) put on the clipboard isn't read: reading can make the app hand its data over
        // (delayed rendering), which would be NotClip asking it something.
        var owner = GetClipboardOwner();
        if (IgnoreList.IsIgnoredWindow(owner))
        {
            return null;
        }

        // Off the UI thread: an app that renders its data late (or hangs doing it) can hold up each read for seconds.
        var raw = await Task.Run(() => WithClipboardAsync(() =>
            GetClipboardOwner() is var now && now != owner && IgnoreList.IsIgnoredWindow(now) // Changed since the check above.
                ? []
                : ReadAllFormats()));
        return raw.Count == 0 ? null : await Task.Run(() => BuildSnapshot(raw));
    }

    public async Task RestoreAsync(ClipboardSnapshot snapshot)
    {
        if (_window == 0)
        {
            // Without an owner window, EmptyClipboard leaves the clipboard ownerless and every SetClipboardData fails:
            // say so (the paste is reported as failed) instead of quietly emptying the user's clipboard.
            throw new InvalidOperationException("The clipboard window could not be created, so NotClip cannot write the clipboard.");
        }

        if (snapshot.Formats.All(format => format.NativeId == 0))
        {
            // Saved on Linux (a synced bookmarks file): no format has a Windows id, so rebuild what Windows understands.
            snapshot = await ForeignSnapshotAsync(snapshot) ?? snapshot;
        }

        var formats = await Task.Run(() => snapshot.Formats.Select(format => (format.NativeId, format.Name, Data: format.GetBytes())).ToList());
        await WithClipboardAsync(() =>
        {
            EmptyClipboard();
            foreach (var (nativeId, name, data) in formats)
            {
                // Registered format ids are stable for the session, but re-registering by name is always safe.
                var formatId = nativeId >= FIRST_REGISTERED_FORMAT ? RegisterClipboardFormat(name) : nativeId;
                if (formatId == 0 || !SetFormat(formatId, data))
                {
                    Trace.TraceWarning($"Could not restore clipboard format '{name}'.");
                }
            }

            return true;
        });
    }

    public Task ClearAsync() => WithClipboardAsync(EmptyClipboard);

    private async Task<ClipboardSnapshot?> ForeignSnapshotAsync(ClipboardSnapshot snapshot)
    {
        if (snapshot.Files.Count > 0 && snapshot.Files.All(path => File.Exists(path) || Directory.Exists(path)))
        {
            return await CreateFilesSnapshotAsync(snapshot.Files);
        }

        if (snapshot.Formats.FirstOrDefault(format => format.Name == LINUX_PNG_FORMAT_NAME) is { } png
            && RegisterClipboardFormat(PNG_FORMAT_NAME) is var pngId and not 0)
        {
            var bytes = await Task.Run(png.GetBytes);
            return ClipboardSnapshot.Create([new RawClipboardFormat(pngId, PNG_FORMAT_NAME, bytes)], null, [], null, false, false); // Only restored: no preview needed.
        }

        // Linux paths mean nothing here: paste them as text rather than as a file list that can't be found.
        var text = snapshot.Text ?? (snapshot.Files.Count > 0 ? string.Join(Environment.NewLine, snapshot.Files) : null);
        return text is null ? null : await CreateTextSnapshotAsync(text);
    }

    public Task<ClipboardSnapshot?> CreateFilesSnapshotAsync(IReadOnlyList<string> paths) => Task.Run(() =>
    {
        // CF_HDROP: a DROPFILES header (offset to the list, point, fNC, fWide) then double-null-terminated UTF-16 paths.
        var list = Encoding.Unicode.GetBytes(string.Concat(paths.Select(path => path + '\0')) + '\0');
        var drop = new byte[DROP_FILES_HEADER_SIZE + list.Length];
        BitConverter.GetBytes(DROP_FILES_HEADER_SIZE).CopyTo(drop, DROP_FILES_OFFSET_FIELD);
        BitConverter.GetBytes(1).CopyTo(drop, DROP_FILES_WIDE_FIELD);
        list.CopyTo(drop, DROP_FILES_HEADER_SIZE);

        var effectId = RegisterClipboardFormat(PREFERRED_DROP_EFFECT_NAME);
        List<RawClipboardFormat> formats = [new RawClipboardFormat(CF_H_DROP, _standardFormatNames.GetValueOrDefault(CF_H_DROP, FILE_LIST_FORMAT_NAME), drop)];
        if (effectId != 0)
        {
            formats.Add(new RawClipboardFormat(effectId, PREFERRED_DROP_EFFECT_NAME, BitConverter.GetBytes(DROP_EFFECT_COPY)));
        }

        return ClipboardSnapshot.Create(formats, null, paths, null, false, false);
    });

    public (byte[] Data, string Extension)? ExportImage(ClipboardSnapshot snapshot)
    {
        if (snapshot.Formats.FirstOrDefault(format => format.Name == PNG_FORMAT_NAME) is { } png)
        {
            return (png.GetBytes(), PNG_EXTENSION);
        }

        if (snapshot.Formats.FirstOrDefault(format => format.NativeId is CF_DIB or CF_DIB_V5) is { } dib)
        {
            return (ClipboardSnapshot.DibToBmpFile(dib.GetBytes()), BMP_EXTENSION);
        }

        return null;
    }

    public Task<ClipboardSnapshot?> CreateTextSnapshotAsync(string text) => Task.Run(() =>
    {
        var bytes = Encoding.Unicode.GetBytes(text + '\0'); // CF_UNICODETEXT is null-terminated UTF-16.
        return ClipboardSnapshot.Create([new RawClipboardFormat(CF_UNICODE_TEXT, _standardFormatNames[CF_UNICODE_TEXT], bytes)], text, [], null, false, false);
    });

    public void Dispose()
    {
        if (_window != 0)
        {
            DestroyWindow(_window);
        }
    }

    private static ClipboardSnapshot? BuildSnapshot(List<RawClipboardFormat> raw)
    {
        string? text = null;
        IReadOnlyList<string> files = [];
        byte[]? image = null;
        var imageIsDib = false;
        var hasRichText = false;

        foreach (var format in raw)
        {
            switch (format.NativeId)
            {
                case CF_UNICODE_TEXT:
                    text = DecodeUnicodeText(format.Data);
                    break;
                case CF_H_DROP:
                    files = ParseDropFiles(format.Data);
                    break;
                case CF_DIB when image is null || imageIsDib:
                    image = format.Data;
                    imageIsDib = true;
                    break;
                case CF_DIB_V5 when image is null:
                    image = format.Data;
                    imageIsDib = true;
                    break;
            }

            if (format.Name == PNG_FORMAT_NAME)
            {
                image = format.Data; // PNG keeps transparency and decodes directly: prefer it.
                imageIsDib = false;
            }

            hasRichText |= format.Name is HTML_FORMAT_NAME or RTF_FORMAT_NAME;
        }

        return ClipboardSnapshot.Create(raw, text, files, image, imageIsDib, hasRichText);
    }

    private static List<RawClipboardFormat> ReadAllFormats()
    {
        var formats = new List<RawClipboardFormat>();
        long total = 0;
        uint format = 0;
        while ((format = EnumClipboardFormats(format)) != 0 && formats.Count < AppConstants.MAX_FORMATS_PER_SNAPSHOT)
        {
            if (_handleFormats.Contains(format) || format is >= CF_PRIVATE_FIRST and <= CF_GDI_OBJ_LAST
                || _oleProcessFormats.Contains(FormatName(format)))
            {
                continue;
            }

            var handle = GetClipboardData(format);
            if (handle == 0)
            {
                continue;
            }

            var size = (long)GlobalSize(handle);
            if (size <= 0)
            {
                continue;
            }

            total += size;
            if (total > AppConstants.MAX_SNAPSHOT_BYTES)
            {
                Trace.TraceWarning("Clipboard content is too large to keep in history; skipped.");
                return [];
            }

            var pointer = GlobalLock(handle);
            if (pointer == 0)
            {
                continue;
            }

            try
            {
                var data = new byte[size];
                Marshal.Copy(pointer, data, 0, (int)size);
                formats.Add(new RawClipboardFormat(format, FormatName(format), data));
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }

        return formats;
    }

    private static bool SetFormat(uint formatId, byte[] data)
    {
        var handle = GlobalAlloc(GMEM_MOVEABLE, (nuint)Math.Max(1, data.Length));
        if (handle == 0)
        {
            return false;
        }

        var pointer = GlobalLock(handle);
        if (pointer == 0)
        {
            GlobalFree(handle);
            return false;
        }

        try
        {
            Marshal.Copy(data, 0, pointer, data.Length);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        if (SetClipboardData(formatId, handle) != 0)
        {
            return true; // The clipboard owns the memory now.
        }

        GlobalFree(handle);
        return false;
    }

    private static string FormatName(uint format)
    {
        if (_standardFormatNames.TryGetValue(format, out var known))
        {
            return known;
        }

        var buffer = new StringBuilder(FORMAT_NAME_BUFFER_LENGTH);
        return GetClipboardFormatName(format, buffer, buffer.Capacity) > 0 ? buffer.ToString() : $"Format {format}";
    }

    private static string DecodeUnicodeText(byte[] data)
    {
        var text = Encoding.Unicode.GetString(data);
        var end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    /// <summary>Parses CF_HDROP (a DROPFILES header followed by a double-null-terminated path list).</summary>
    private static IReadOnlyList<string> ParseDropFiles(byte[] data)
    {
        if (data.Length < DROP_FILES_WIDE_FIELD + sizeof(int))
        {
            return [];
        }

        var offset = BitConverter.ToInt32(data, DROP_FILES_OFFSET_FIELD);
        var wide = BitConverter.ToInt32(data, DROP_FILES_WIDE_FIELD) != 0;
        if (offset < 0 || offset >= data.Length)
        {
            return [];
        }

        // Narrow DROPFILES are in the ANSI code page (Encoding.Default is UTF-8 on .NET, which garbles accents).
        var encoding = wide ? Encoding.Unicode : AnsiEncoding;
        var list = encoding.GetString(data, offset, data.Length - offset);

        // The list ends at the double null; GlobalSize can round the block up, and bytes past it aren't paths.
        var end = list.IndexOf("\0\0", StringComparison.Ordinal);
        return (end >= 0 ? list[..end] : list).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static Encoding AnsiEncoding
    {
        get
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(0); // Code page 0: the system's ANSI code page, once code pages are registered.
        }
    }

    private static async Task<T> WithClipboardAsync<T>(Func<T> action, nint owner)
    {
        for (var attempt = 0; attempt < OPEN_ATTEMPTS; attempt++)
        {
            if (OpenClipboard(owner))
            {
                try
                {
                    return action();
                }
                finally
                {
                    CloseClipboard();
                }
            }

            await Task.Delay(OPEN_RETRY_DELAY_MS);
        }

        throw new IOException("The clipboard is in use by another app.");
    }

    private Task<T> WithClipboardAsync<T>(Func<T> action) => WithClipboardAsync(action, _window);

    private Task WithClipboardAsync(Func<bool> action) => WithClipboardAsync<bool>(action, _window);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardOwner();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClipboardFormatName(uint format, StringBuilder lpszFormatName, int cchMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint hMem);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);
}
