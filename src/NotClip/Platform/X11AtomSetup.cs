using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NotClip.Platform;

/// <summary>
/// Avalonia looks up its X11 atoms once at startup and only takes those that already exist; one missing then stays
/// missing for good. On a fresh X session where no app has used the clipboard yet, CLIPBOARD doesn't exist, so Avalonia
/// never sees a copy. Creating the atoms first (they live as long as the X server) avoids that.
/// </summary>
internal static class X11AtomSetup
{
    private const string LIB_X11 = "libX11.so.6";
    private const string AVALONIA_ATOMS_TYPE = "Avalonia.X11.X11Atoms, Avalonia.X11";

    // X's built-in atoms (XA_ATOM is 4, XA_STRING 31, ...), which Avalonia fills in itself. Creating an atom by one of
    // these names would make Avalonia take it instead: its window properties would then carry a made-up type, and a
    // window manager that can't read them (Openbox) kills the app when its window is closed.
    private const string BUILT_IN_ATOM_PREFIX = "XA_";
    private const string ANY_PROPERTY_TYPE = "AnyPropertyType";

    // The ones the clipboard needs, in case Avalonia's own list can't be read.
    private static readonly string[] _clipboardAtoms =
        ["CLIPBOARD", "CLIPBOARD_MANAGER", "SAVE_TARGETS", "MULTIPLE", "TARGETS", "UTF8_STRING", "UTF16_STRING", "ATOM_PAIR", "INCR", "TEXT"];

    public static void CreateToolkitAtoms()
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return;
        }

        try
        {
            var names = AvaloniaAtomNames().Union(_clipboardAtoms).ToArray();
            var display = XOpenDisplay(0);
            if (display == 0)
            {
                Trace.TraceWarning("Couldn't open the X display to prepare the clipboard atoms; copies may go unseen until another app uses the clipboard.");
                return;
            }

            try
            {
                _ = XInternAtoms(display, names, names.Length, false, new nint[names.Length]);
            }
            finally
            {
                _ = XCloseDisplay(display);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.TraceWarning($"Couldn't prepare the X11 clipboard atoms: {ex.Message}");
        }
    }

    private static IEnumerable<string> AvaloniaAtomNames() =>
        Type.GetType(AVALONIA_ATOMS_TYPE)?.GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(field => field.FieldType == typeof(nint))
            .Select(field => field.Name)
            .Where(name => !name.StartsWith(BUILT_IN_ATOM_PREFIX, StringComparison.Ordinal) && name != ANY_PROPERTY_TYPE) ?? [];

    [DllImport(LIB_X11)]
    private static extern nint XOpenDisplay(nint name);

    [DllImport(LIB_X11)]
    private static extern int XCloseDisplay(nint display);

    [DllImport(LIB_X11)]
    private static extern int XInternAtoms(nint display, string[] names, int count, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists, nint[] atoms);
}
