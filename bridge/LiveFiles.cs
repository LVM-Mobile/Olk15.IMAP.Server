using Microsoft.Win32.SafeHandles;
using Olk15.Profile;
using System.Runtime.InteropServices;

// Darwin 64-bit stat. Ignore atime, which our own reads can change.
internal sealed class LiveFiles
{
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Stat
    {
        [FieldOffset(0)] public int Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(48)] public long MTime;
        [FieldOffset(56)] public long MTimeNs;
        [FieldOffset(64)] public long CTime;
        [FieldOffset(72)] public long CTimeNs;
        [FieldOffset(96)] public long Length;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenFile(string path, int flags);
    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int StatIntel(SafeFileHandle fd, out Stat stat);
    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int StatArm(SafeFileHandle fd, out Stat stat);

    private readonly Dictionary<string, Stat> evidence = new();
    private readonly HashSet<(int,ulong)> files = [];

    private static SafeFileHandle Open(string path, out Stat info)
    {
        // O_RDONLY | O_NOFOLLOW_ANY | O_NONBLOCK | O_CLOEXEC. No path component may be a symlink.
        int fd = OpenFile(path, 0x21000004);
        if (fd < 0) throw new IOException("Cannot pin dependency.");
        var handle = new SafeFileHandle((IntPtr)fd, true);
        try
        {
            int rc = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? StatIntel(handle, out info) : StatArm(handle, out info);
            if (rc != 0 || (info.Mode & 0xf000) != 0x8000 || info.Links != 1)
                throw new IOException("Unsafe dependency.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private FileStream Read(string path)
    {
        var handle = Open(path, out var info);
        try
        {
            if (!files.Add((info.Device, info.Inode))) throw new IOException("Duplicate dependency.");
            evidence.Add(path, info);
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static FileStream OpenTestFile(string path)
    {
        var handle = Open(path, out _);
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    internal static RecoveryResult Recover(string root, ProfileRecord record, bool reconstruct,
        string? revision = null)
    {
        var group = new LiveFiles();
        var result = ProfileRecovery.Recover(root, record, reconstruct, revision, default, group.Read, live: true);
        if (result.Issue != RecoveryIssue.None) return result;
        try
        {
            foreach (var (path, original) in group.evidence)
            {
                using var handle = Open(path, out var current);
                if (!current.Equals(original)) return new(RecoveryIssue.Changed);
            }
        }
        catch (IOException) { return new(RecoveryIssue.Changed); }
        return result;
    }
}
