using Olk15.Reader;
using Olk15.Reader.Internal;

namespace Olk15.Profile;

/// <summary>Paths only, for one trusted static fixture. Duplicate block identifiers are excluded.</summary>
public sealed class AttachmentIndex
{
    private readonly Dictionary<string, string?> paths = new(StringComparer.Ordinal);
    private readonly string root;
    internal AttachmentIndex(string root) => this.root = root;

    public int UniqueBlocks => paths.Count(x => x.Value != null);
    public int AmbiguousBlocks => paths.Count - UniqueBlocks;

    public static AttachmentIndex ReadOffline(string root, CancellationToken token = default)
        => Scan(root, File.OpenRead, token);

    internal static AttachmentIndex Scan(string root, Func<string, FileStream> open, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        root = Path.GetFullPath(root);
        var index = new AttachmentIndex(root);
        foreach (var path in Paths(root))
        {
            token.ThrowIfCancellationRequested();
            using var stream = open(path);
            if (ReadId(stream) is string id) index.Add(path, id);
        }
        return index;
    }

    internal static IEnumerable<string> Paths(string root)
    {
        string folder = Path.Combine(root, "Message Attachments");
        if (!Directory.Exists(folder)) return [];
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unsafe attachment directory.");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        return Directory.EnumerateFiles(folder, "*.olk15MsgAttachment", options);
    }

    internal static string? ReadId(FileStream stream)
    {
        Span<byte> header = stackalloc byte[Olk15BinaryParser.HeaderSize];
        if (stream.Length <= header.Length) return null;
        stream.ReadExactly(header);
        return Olk15BinaryParser.ReadKind(header) == Olk15Kind.Attachment ? Olk15BinaryParser.BlockId(header) : null;
    }

    internal void Add(string path, string id)
    {
        string relative = string.Join("/", Path.GetRelativePath(root, path)
            .Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
        if (!paths.TryAdd(id, relative)) paths[id] = null;
    }

    internal bool IsAmbiguous(string id) => paths.TryGetValue(id, out var path) && path == null;

    internal string? Lookup(string tree, string id) =>
        Path.GetFullPath(tree) == root ? paths.GetValueOrDefault(id) : null;
}
