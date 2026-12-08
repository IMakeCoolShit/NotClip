using System.Buffers.Binary;
using System.Globalization;
using SkiaSharp;

namespace IconGen;

/// <summary>Draws the application icon set with SkiaSharp into the directory given as args[0].</summary>
/// <remarks>
/// <para>
/// <b>This exists so that no binary asset has to be hand-authored.</b> An installer cannot
/// reference an icon that does not exist, and an agent cannot type out a PNG. So the icon is
/// drawn procedurally here and written as sized PNGs plus a hand-assembled ICO container, which
/// makes it reproducible from source and reviewable as code.
/// </para>
/// <para>
/// <b>The glyph is drawn entirely from paths, with no text.</b> Using a font would make the icon
/// depend on what is installed on the build machine, so the same commit would produce a different
/// icon on a developer box and on a Linux build host. Paths render identically everywhere.
/// </para>
/// <para>
/// The ICO is written by hand rather than through an imaging library because no cross-platform
/// .NET library writes multi-size ICO containers. The format is small and fully specified: a
/// 6-byte directory, one 16-byte entry per image, then the payloads. PNG payloads inside an ICO
/// are legal from Windows Vista onwards, which is well below this application's floor.
/// </para>
/// </remarks>
internal static class Program
{
    private const int EXIT_SUCCESS = 0;
    private const int EXIT_FAILURE = 1;

    /// <summary>The size everything is drawn at before being resampled down.</summary>
    private const int MASTER_SIZE = 256;

    /// <summary>The size the Linux hicolor theme and the Avalonia window icon both use.</summary>
    private const int HICOLOR_SIZE = 256;

    private const string BASE_NAME = "notclip";
    private const string ICO_NAME = BASE_NAME + ".ico";
    private const string HICOLOR_NAME = BASE_NAME + ".png";

    private const int ICONDIR_LENGTH = 6;
    private const int ICONDIRENTRY_LENGTH = 16;
    private const int ICO_TYPE_ICON = 1;
    private const int ICO_COLOR_PLANES = 1;
    private const int ICO_BITS_PER_PIXEL = 32;

    /// <summary>A 256-pixel image is recorded as 0 in the one-byte width and height fields.</summary>
    private const byte ICO_SIZE_256 = 0;

    /// <summary>Sizes written both as standalone PNGs and as entries in the ICO.</summary>
    private static readonly int[] _iconSizes = [16, 32, 48, 64, 128, 256];

    public static int Main(string[] args)
    {
        if (args.Length == 0 || string.IsNullOrWhiteSpace(args[0]))
        {
            Console.Error.WriteLine("Usage: IconGen <output-directory>");
            return EXIT_FAILURE;
        }

        var outputDirectory = args[0];

        try
        {
            Directory.CreateDirectory(outputDirectory);

            using var master = DrawMaster();

            List<byte[]> icoPayloads = [];

            foreach (var size in _iconSizes)
            {
                var png = EncodePng(master, size);
                icoPayloads.Add(png);

                var pngPath = Path.Combine(
                    outputDirectory,
                    string.Create(CultureInfo.InvariantCulture, $"{BASE_NAME}-{size}.png"));

                File.WriteAllBytes(pngPath, png);
                Console.WriteLine($"wrote {pngPath} ({png.Length} bytes)");
            }

            var hicolorPath = Path.Combine(outputDirectory, HICOLOR_NAME);
            File.WriteAllBytes(hicolorPath, EncodePng(master, HICOLOR_SIZE));
            Console.WriteLine($"wrote {hicolorPath}");

            var icoPath = Path.Combine(outputDirectory, ICO_NAME);
            File.WriteAllBytes(icoPath, BuildIco(_iconSizes, icoPayloads));
            Console.WriteLine($"wrote {icoPath}");

            return EXIT_SUCCESS;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The build scripts check for the files afterwards and fail loudly, so the only job
            // here is to say which step could not be completed and why.
            Console.Error.WriteLine($"IconGen failed: {exception.Message}");
            return EXIT_FAILURE;
        }
    }

    /// <summary>Draws the icon once at full size. Everything else is a resample of this.</summary>
    /// <remarks>
    /// Drawing once and resampling keeps the small sizes consistent with the large ones. Redrawing
    /// at each size would let hairlines round differently and produce a 16-pixel icon that is
    /// recognisably a different picture from the 256-pixel one.
    /// </remarks>
    private static SKBitmap DrawMaster()
    {
        SKImageInfo info = new(MASTER_SIZE, MASTER_SIZE, SKColorType.Bgra8888, SKAlphaType.Premul);
        SKBitmap bitmap = new(info);

        using SKCanvas canvas = new(bitmap);
        canvas.Clear(SKColors.Transparent);

        DrawBackground(canvas);
        DrawLetterN(canvas);

        return bitmap;
    }

    /// <summary>
    /// The rounded square with the amber-to-pink diagonal gradient. The same colours as the tray
    /// icon the application draws at run time (UI/TrayIconFactory.cs), so the installer, the
    /// window and the tray all show one picture.
    /// </summary>
    private static void DrawBackground(SKCanvas canvas)
    {
        SKRect bounds = new(6, 6, MASTER_SIZE - 6, MASTER_SIZE - 6);
        SKRoundRect rounded = new(bounds, 56, 56);

        using SKPaint fill = new()
        {
            IsAntialias = true,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(MASTER_SIZE, MASTER_SIZE),
                [new SKColor(0xFF, 0xB5, 0x47), new SKColor(0xFF, 0x6A, 0x3D), new SKColor(0xFF, 0x3D, 0x7F)],
                [0f, 0.5f, 1f],
                SKShaderTileMode.Clamp)
        };

        canvas.DrawRoundRect(rounded, fill);
    }

    /// <summary>The white letter N, stroked from a path so no font has to be installed.</summary>
    private static void DrawLetterN(SKCanvas canvas)
    {
        using SKPath letter = new();
        letter.MoveTo(80, 180);
        letter.LineTo(80, 76);
        letter.LineTo(176, 180);
        letter.LineTo(176, 76);

        using SKPaint stroke = new()
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 30,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            Color = SKColors.White
        };

        canvas.DrawPath(letter, stroke);
    }

    private static byte[] EncodePng(SKBitmap master, int size)
    {
        using var scaled = ResizeOrThrow(master, size);
        using var image = SKImage.FromBitmap(scaled)
            ?? throw new InvalidOperationException($"Skia could not wrap the {size}px bitmap for encoding.");

        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException($"Skia could not encode the {size}px bitmap as PNG.");

        return data.ToArray();
    }

    private static SKBitmap ResizeOrThrow(SKBitmap master, int size)
    {
        if (size == master.Width && size == master.Height)
        {
            return master.Copy()
                ?? throw new InvalidOperationException("Skia could not copy the master bitmap.");
        }

        SKImageInfo info = new(size, size, master.ColorType, master.AlphaType);

        // Mitchell cubic: the small sizes are heavy downscales of fine strokes, and the cheaper
        // filters turn the letter into a smear at sixteen pixels.
        return master.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell))
            ?? throw new InvalidOperationException($"Skia could not resize the icon to {size}px.");
    }

    /// <summary>Assembles a multi-size ICO from PNG payloads, by hand and to the spec.</summary>
    private static byte[] BuildIco(IReadOnlyList<int> sizes, IReadOnlyList<byte[]> payloads)
    {
        if (sizes.Count != payloads.Count)
        {
            throw new ArgumentException(
                $"Got {sizes.Count} sizes and {payloads.Count} payloads; they must correspond.",
                nameof(payloads));
        }

        var headerLength = ICONDIR_LENGTH + (ICONDIRENTRY_LENGTH * payloads.Count);
        var total = headerLength;

        foreach (var payload in payloads)
        {
            total += payload.Length;
        }

        var ico = new byte[total];
        var header = ico.AsSpan();

        // ICONDIR: reserved, type, count.
        BinaryPrimitives.WriteUInt16LittleEndian(header[0..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], ICO_TYPE_ICON);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)payloads.Count);

        var entryOffset = ICONDIR_LENGTH;
        var payloadOffset = headerLength;

        for (var i = 0; i < payloads.Count; i++)
        {
            var size = sizes[i];
            var payload = payloads[i];
            var entry = header[entryOffset..];

            // A 256-pixel image does not fit in a byte and is written as zero, which the format
            // defines to mean 256. Writing 255 here is the classic way to produce an ICO that
            // Explorer renders and the shell's large-icon view does not.
            entry[0] = size >= 256 ? ICO_SIZE_256 : (byte)size;
            entry[1] = size >= 256 ? ICO_SIZE_256 : (byte)size;
            entry[2] = 0;
            entry[3] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], ICO_COLOR_PLANES);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], ICO_BITS_PER_PIXEL);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], payloadOffset);

            payload.CopyTo(ico.AsSpan(payloadOffset));

            entryOffset += ICONDIRENTRY_LENGTH;
            payloadOffset += payload.Length;
        }

        return ico;
    }
}
