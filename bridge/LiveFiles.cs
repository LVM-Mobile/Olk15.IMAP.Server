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
        string? revision = null) => Recover(root, record, reconstruct, out _, revision);

    internal static RecoveryResult Recover(string root, ProfileRecord record, bool reconstruct,
        out FileStamp[]? stamps, string? revision = null, Func<AttachmentIndex>? onMissingAttachment = null,
        ResourceAudit? audit = null)
    {
        stamps = null;
        var group = new LiveFiles();
        var result = ProfileRecovery.Recover(root, record, reconstruct, revision, default, group.Read, live: true,
            onMissingAttachment: onMissingAttachment, audit: audit);
        if (result.Issue != RecoveryIssue.None) return result;
        var stamp = new CacheStamp(group);
        if (!stamp.Unchanged()) return new(RecoveryIssue.Changed);
        stamps = stamp.RelativeTo(root);
        return result;
    }

    internal static FileStamp Stamp(string root, string path)
    {
        return ToStamp(root, path, ReadStat(path));
    }

    private static FileStamp ToStamp(string root, string path, Stat stat) =>
        new(Path.GetRelativePath(root, path), stat.Device, stat.Inode, stat.Length,
            stat.MTime, stat.MTimeNs, stat.CTime, stat.CTimeNs);

    internal static FileStream OpenBlock(string root, string path, out FileStamp stamp)
    {
        var handle = Open(path, out var stat);
        try
        {
            stamp = ToStamp(root, path, stat);
            return new FileStream(handle, FileAccess.Read, bufferSize: 1);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static FileStamp[] Candidates(string root, ProfileRecord record)
    {
        List<FileStamp> stamps = [];
        void Add(string relative, Olk15.Reader.Olk15Kind kind)
        {
            var path = ProfileRecovery.CandidatePath(root, relative, kind);
            if (path == null) return;
            try { stamps.Add(Stamp(root, path)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (record.CachePath != null) Add(record.CachePath, Olk15.Reader.Olk15Kind.Message);
        foreach (var file in record.Files) Add(file.Path, file.Kind);
        return stamps.ToArray();
    }

    private static Stat ReadStat(string path)
    {
        using var handle = Open(path, out var current);
        return current;
    }

    internal sealed record FileStamp(string Path, int Device, ulong Inode, long Length,
        long MTime, long MTimeNs, long CTime, long CTimeNs)
    {
        // Relocated attachments are absent from the direct catalog paths. Compare the
        // actual last-known paths, including missing files, before reusing a failure.
        internal FileStamp? Current(string root)
        {
            if (string.IsNullOrEmpty(Path) || System.IO.Path.IsPathRooted(Path)) return null;
            string prefix = System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar;
            try
            {
                string full = System.IO.Path.GetFullPath(Path, root);
                return full.StartsWith(prefix, StringComparison.Ordinal) ? Stamp(root, full) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        internal static bool Matches(string root, FileStamp[]? stamps)
        {
            if (stamps is not { Length: > 0 and <= 4098 }) return false;
            string prefix = System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar;
            try
            {
                foreach (var stamp in stamps)
                {
                    if (stamp == null || string.IsNullOrEmpty(stamp.Path) || System.IO.Path.IsPathRooted(stamp.Path))
                        return false;
                    string path = System.IO.Path.GetFullPath(stamp.Path, root);
                    if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
                    var stat = ReadStat(path);
                    if (stat.Device != stamp.Device || stat.Inode != stamp.Inode || stat.Length != stamp.Length ||
                        stat.MTime != stamp.MTime || stat.MTimeNs != stamp.MTimeNs ||
                        stat.CTime != stamp.CTime || stat.CTimeNs != stamp.CTimeNs) return false;
                }
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
    }

    internal sealed class CacheStamp
    {
        private readonly KeyValuePair<string, Stat>[] evidence;
        internal CacheStamp(LiveFiles group) => evidence = group.evidence.ToArray();
        internal FileStamp[] RelativeTo(string root) => evidence.Select(pair => new FileStamp(
            Path.GetRelativePath(root, pair.Key), pair.Value.Device, pair.Value.Inode, pair.Value.Length,
            pair.Value.MTime, pair.Value.MTimeNs, pair.Value.CTime, pair.Value.CTimeNs)).ToArray();
        internal bool Unchanged() => new DependencyStamp<Stat>(evidence).Matches(ReadStat);
    }

    internal static RecoveryResult RecoverCache(string root, ProfileRecord record, AttachmentIndex? index,
        out CacheStamp? stamp, Func<AttachmentIndex>? onMissingAttachment = null)
    {
        stamp = null;
        if (record.NativeSources != 0 || record.PartiallyDownloaded != false)
            return new(RecoveryIssue.UnknownExpectation);
        var group = new LiveFiles();
        var result = ProfileRecovery.RecoverCachedHtml(root, record, group.Read, default, index, onMissingAttachment);
        if (result.Issue != RecoveryIssue.None) return result;
        stamp = new CacheStamp(group);
        return stamp.Unchanged() ? result : new(RecoveryIssue.Changed);
    }
}
