using System.Security.Cryptography;
using System.Text.Json;
using Meziantou.Framework.Email.Mapi;
using Meziantou.Framework.Email.Storage;

// One immutable, memory-resident snapshot per process. The relay serializes access
// to the non-thread-safe PST and never needs to scan a folder during FETCH.
internal sealed class PstMailbox : IMailbox, IDisposable
{
    private const int MaxArchive = 512 << 20;
    private readonly PstFile store;
    private readonly List<Row> rows = [];
    private readonly HashSet<uint> folders = [], messages = [];
    private readonly string snapshot;
    private byte[]? index;
    private uint validity;
    private int visited;
    private sealed record Row(uint Folder, MapiMessage Message, Descriptor Metadata);
    private sealed record Manifest(string Archive, string Renderer, string Mapping, uint Validity, long Arrived);
    public int Accepted => rows.Count;
    public int Unsupported { get; private set; }
    public int ConversionFailures { get; private set; }
    public int SearchFolders { get; private set; }

    internal PstMailbox(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is <= 0 or > MaxArchive) throw new InvalidDataException();
        var bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        var digest = SHA256.HashData(bytes);
        source.Position = 0;
        if (!SHA256.HashData(source).AsSpan().SequenceEqual(digest)) throw new IOException();
        snapshot = Convert.ToHexString(digest);
        store = PstFile.Open(bytes, new PstReadOptions { VerifyChecksums = true, MaxPropertySize = PstMime.Limit });
        try
        {
            if (store.Format != PstFormat.Unicode || store.IsOfflineFile || store.Store.HasPassword)
                throw new NotSupportedException();
            Scan(store.RootFolder, 0);
            rows.Sort((a,b) => a.Folder != b.Folder ? a.Folder.CompareTo(b.Folder) :
                a.Message.NodeId.CompareTo(b.Message.NodeId));
        }
        catch { store.Dispose(); throw; }
    }

    private void Scan(PstFolder folder, int depth)
    {
        if (depth > 64 || !folders.Add(folder.NodeId) || folders.Count > 10000)
            throw new InvalidDataException();
        if (folder.IsSearchFolder) { SearchFolders++; return; }
        int count = 0;
        foreach (var item in folder.EnumerateItems())
        {
            count++;
            if (++visited > 100000 || item.NodeId == 0 || !messages.Add(item.NodeId))
                throw new InvalidDataException();
            if (!PstMime.Supported(item)) { Unsupported++; continue; }
            byte[] wire;
            long seconds;
            try { wire = PstMime.Render(item, out seconds); }
            catch (Exception ex) when (ex is PstMime.UnsupportedMime or FormatException or
                Meziantou.Framework.Email.UnsupportedEmailFeatureException)
            {
                Unsupported++;
                ConversionFailures++;
                continue;
            }
            rows.Add(new(folder.NodeId, item, new(0, 0, seconds, Convert.ToHexString(SHA256.HashData(wire)),
                wire.Length, $"Folder-{folder.NodeId:X8}")));
        }
        if (count != folder.ContentCount) throw new InvalidDataException();
        foreach (var child in folder.Folders) Scan(child, depth + 1);
    }

    // Only explicit provisioning may create identity state. Normal startup
    // refuses a missing manifest, including after a disk loss.
    internal void Bind(string path, bool create, bool allowPartial)
    {
        if (index != null || Accepted == 0 || (Unsupported != 0 && !allowPartial))
            throw new InvalidOperationException();
        var renderer = $"pst-v2/{typeof(PstFile).Assembly.GetName().Version}/{typeof(MimeKit.MimeMessage).Assembly.GetName().Version}/{Environment.Version}";
        var state = create
            ? new Manifest(snapshot, renderer, "", (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            : JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(path));
        if (state == null || state.Archive != snapshot || state.Renderer != renderer ||
            state.Validity == 0 || state.Arrived <= 0 || state.Arrived > 253402300799)
            throw new InvalidDataException();
        var items = rows.Select((r,i) => r.Metadata with { Uid = (uint)i + 1, Arrived = state.Arrived }).ToArray();
        // Bind exactly the descriptors published to IMAP, including assigned
        // UIDs, INTERNALDATE and validity, to their source node identities.
        var mapping = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            state.Validity,
            Rows = rows.Select((r, i) => new { r.Message.NodeId, Metadata = items[i] })
        })));
        if (!create && state.Mapping != mapping) throw new InvalidDataException();
        state = state with { Mapping = mapping };
        var candidate = JsonSerializer.SerializeToUtf8Bytes(new Generation(state.Validity, (uint)items.Length + 1, items));
        if (candidate.Length > 32 << 20) throw new InvalidDataException();
        if (create)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, state);
                    file.Flush(true);
                }
                File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
        validity = state.Validity;
        index = candidate;
    }

    public Task<byte[]> IndexAsync() => Task.FromResult(index ?? throw new InvalidOperationException());

    public ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint requested, uint uid)
    {
        if (index == null || validity != requested || uid == 0 || uid > rows.Count) return default;
        var row = rows[(int)uid - 1];
        byte[] wire;
        try { wire = PstMime.Render(row.Message, out _); }
        catch (Exception ex) when (ex is PstMime.UnsupportedMime or IOException or InvalidDataException or
            FormatException or Meziantou.Framework.Email.EmailException)
        {
            Console.Error.WriteLine($"stage=pst-fetch error={ex.GetType().Name}");
            return default;
        }
        if (wire.Length != row.Metadata.Size || Convert.ToHexString(SHA256.HashData(wire)) != row.Metadata.Digest)
            return default;
        return new(wire);
    }

    public void Dispose() => store.Dispose();
}
