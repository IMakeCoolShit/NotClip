using System.Diagnostics;

namespace NotClip.Platform;

/// <summary>
/// Linux: which paths are on network file systems (NFS, SMB, sshfs, GNOME's gvfs…), from /proc/self/mounts. Looking
/// at a file on a dropped one blocks until the network times out, so those are never touched on the UI thread.
/// </summary>
internal static class LinuxMounts
{
    private const string MOUNTS_FILE = "/proc/self/mounts";
    private const string OCTAL_SPACE = @"\040";
    private static readonly TimeSpan _lifetime = TimeSpan.FromSeconds(30);
    private static readonly HashSet<string> _networkTypes = new(StringComparer.Ordinal)
    {
        "nfs", "nfs4", "cifs", "smb3", "smbfs", "sshfs", "fuse.sshfs", "fuse.gvfsd-fuse", "fuse.rclone", "9p", "ceph",
        "glusterfs", "fuse.glusterfs", "davfs", "fuse.davfs2", "afs", "fuse.s3fs", "lustre",
    };

    private static readonly Lock _lock = new();
    private static List<string> _networkMounts = [];
    private static DateTime _readAt = DateTime.MinValue;

    public static bool IsNetwork(string path)
    {
        var mounts = NetworkMounts();
        return mounts.Any(mount => path == mount || path.StartsWith(mount.EndsWith('/') ? mount : mount + "/", StringComparison.Ordinal));
    }

    private static List<string> NetworkMounts()
    {
        lock (_lock)
        {
            if (DateTime.UtcNow - _readAt < _lifetime)
            {
                return _networkMounts;
            }

            var mounts = new List<string>();
            try
            {
                // Each line: device, mount point (spaces written as \040), type, options…
                foreach (var line in File.ReadLines(MOUNTS_FILE))
                {
                    var fields = line.Split(' ');
                    if (fields.Length > 2 && _networkTypes.Contains(fields[2]))
                    {
                        mounts.Add(fields[1].Replace(OCTAL_SPACE, " ", StringComparison.Ordinal));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Could not read the mounted file systems: {ex.Message}");
            }

            _networkMounts = mounts;
            _readAt = DateTime.UtcNow;
            return mounts;
        }
    }
}
