namespace NotClip.Core;

/// <summary>
/// NotClip's own files (bookmarks, settings, the log) hold what the user copied: on Linux they're created readable by
/// the user only (0600), not by everyone on the machine. Windows keeps them in the user's profile, which already is.
/// </summary>
internal static class PrivateFile
{
    private const UnixFileMode OWNER_ONLY = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static FileStream Create(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OWNER_ONLY;
        }

        return new FileStream(path, options);
    }

    /// <summary>Opens a file to add to (the log), owner-only: created so, or made so if an older NotClip made it.</summary>
    public static FileStream Append(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OWNER_ONLY;
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, OWNER_ONLY);
            }
        }

        return new FileStream(path, options);
    }
}
