using MimeKit;
using Olk15.Profile;
using System.Text.Json;

internal sealed record Entry(long RecordId, string Revision, string Digest, int Size, long Sent, string Folder);
internal interface IMailbox
{
    Task<byte[]> IndexAsync();
    ReadOnlyMemory<byte> Fetch(uint validity, uint uid);
}

internal sealed class EmptyMailboxException : Exception;

internal sealed record Candidate(ProfileRecord Record, string Revision, string Digest, int Size, long Sent, string Folder);

internal sealed class Mailbox(string catalog, long account, bool rebuild, Ledger ledger) : IMailbox
{
    private readonly string root = Path.GetDirectoryName(catalog)!;
    private sealed record View(byte[] Index, Dictionary<uint, Candidate> Records);
    private View? current;
    private Task<View>? refresh;
    private long expires;

    // One RPC loop owns publication. Scans build an isolated generation, so slow
    // profile I/O cannot block LIST or SELECT once the first view is ready.
    public async Task<byte[]> IndexAsync()
    {
        if (current == null)
        {
            current = await ScanAsync();
            expires = Environment.TickCount64 + 300_000;
        }
        else if (refresh is { IsCompleted: true })
        {
            try
            {
                current = await refresh;
                expires = Environment.TickCount64 + 300_000;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Refresh failed ({error.GetType().Name}). Retry in one minute.");
                expires = Environment.TickCount64 + 60_000;
            }
            finally { refresh = null; }
        }
        if (refresh == null && Environment.TickCount64 >= expires)
            refresh = Task.Run(ScanAsync);
        return current.Index;
    }

    private async Task<View> ScanAsync()
    {
        using var snapshot = await MacCatalogCapture.CreateAsync(catalog);
        var selected = ProfileCatalog.Probe(snapshot.DatabasePath).Accounts.Single(a => a.AccountId == account);
        var candidates = new List<Candidate>();
        var reasons = new Dictionary<RecoveryIssue, int>();
        long total = 0;
        foreach (var record in ProfileCatalog.Read(snapshot.DatabasePath, account))
        {
            total++;
            if (total % 5000 == 0) Console.Error.WriteLine($"Scan progress {total}/{selected.Messages}, eligible={candidates.Count}");
            if (record.Ambiguous || record.FolderChain == null) { Skip(RecoveryIssue.Ambiguous); continue; }
            if (record.NativeSources == 0) { Skip(RecoveryIssue.NoSource); continue; }
            var result = LiveFiles.Recover(root, record, rebuild);
            if (result.Issue != RecoveryIssue.None) { Skip(result.Issue); continue; }
            using var input = new MemoryStream(result.Mime.ToArray(), writable: false);
            using var message = MimeMessage.Load(input);
            if (message.Date == DateTimeOffset.MinValue) { Skip(RecoveryIssue.InvalidData); continue; }
            // Preserve the calendar day in the original Date header for SENTSINCE.
            long sent = new DateTimeOffset(message.Date.Date, TimeSpan.Zero).ToUnixTimeSeconds();
            candidates.Add(new(record, result.Revision!, result.OutputSha256!, result.Mime.Length, sent,
                "Folder-" + record.FolderId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        Console.Error.WriteLine($"Scan rows={total} eligible={candidates.Count} withheld={JsonSerializer.Serialize(reasons)}");
        if (total != selected.Messages) throw new InvalidDataException("Incomplete catalog scan.");
        if (candidates.Count == 0) throw new EmptyMailboxException();
        var generation = ledger.Publish(candidates.Select(c => new Entry(c.Record.RecordId, c.Revision, c.Digest, c.Size, c.Sent, c.Folder)));
        var published = new Dictionary<uint, Candidate>();
        for (int i = 0; i < candidates.Count; i++) published.Add(generation.Items[i].Uid, candidates[i]);
        Array.Sort(generation.Items, (left,right) => left.Uid.CompareTo(right.Uid));
        var index = JsonSerializer.SerializeToUtf8Bytes(generation);
        if (index.Length > 32*1024*1024) throw new InvalidDataException("Index too large.");
        return new(index, published);

        void Skip(RecoveryIssue reason) => reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
    }

    public ReadOnlyMemory<byte> Fetch(uint validity, uint uid)
    {
        if (current == null || ledger.Validity != validity || !current.Records.TryGetValue(uid, out var item)) return default;
        var result = LiveFiles.Recover(root, item.Record, rebuild, item.Revision);
        if (result.Issue != RecoveryIssue.None || result.OutputSha256 != item.Digest)
        {
            expires = 0;
            return default;
        }
        return result.Mime;
    }
}
