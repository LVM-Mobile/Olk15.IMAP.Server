using Olk15.Reader;
using Olk15.Reader.Internal;

namespace Olk15.Profile;

/// <summary>Paths only, for one trusted static fixture. Duplicate block identifiers are excluded.</summary>
public sealed class AttachmentIndex
{
    private readonly Dictionary<string, string?> paths = new(StringComparer.Ordinal);
    private readonly string root;
    private AttachmentIndex(string root) => this.root = root;

    public int UniqueBlocks => paths.Count(x => x.Value != null);
    public int AmbiguousBlocks => paths.Count - UniqueBlocks;

    public static AttachmentIndex ReadOffline(string root, CancellationToken token = default)
        => Scan(root, File.OpenRead, token);

    internal static AttachmentIndex Scan(string root, Func<string, FileStream> open, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        root = Path.GetFullPath(root);
        var index = new AttachmentIndex(root);
        string folder = Path.Combine(root, "Message Attachments");
        if (!Directory.Exists(folder)) return index;
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unsafe attachment directory.");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 16
        };
        Span<byte> header = stackalloc byte[Olk15BinaryParser.HeaderSize];
        foreach (var path in Directory.EnumerateFiles(folder, "*.olk15MsgAttachment", options))
        {
            token.ThrowIfCancellationRequested();
            using var stream = open(path);
            if (stream.Length <= header.Length) continue;
            stream.ReadExactly(header);
            if (Olk15BinaryParser.ReadKind(header) != Olk15Kind.Attachment) continue;
            string id = Olk15BinaryParser.BlockId(header);
            string relative = string.Join("/", Path.GetRelativePath(root, path)
                .Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
            if (!index.paths.TryAdd(id, relative)) index.paths[id] = null;
        }
        return index;
    }

    internal bool IsAmbiguous(string id) => paths.TryGetValue(id, out var path) && path == null;

    internal string? Lookup(string tree, string id) =>
        Path.GetFullPath(tree) == root ? paths.GetValueOrDefault(id) : null;
}
