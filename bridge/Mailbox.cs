using MimeKit;
using Olk15.Profile;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record Entry(long RecordId, string Revision, string Digest, int Size, long Sent, string Folder,
    Validation? Validation = null);
internal interface IMailbox
{
    Task<byte[]> IndexAsync();
    ReadOnlyMemory<byte> Fetch(uint validity, uint uid);
}

internal sealed class EmptyMailboxException : Exception;

internal sealed class Mailbox(string catalog, long account, bool rebuild, Ledger ledger, bool verifiedCache) : IMailbox
{
    private readonly string root = Path.GetDirectoryName(catalog)!;
    private readonly string policy = $"verification-v1/native={rebuild}/cache={verifiedCache}";
    private sealed record CatalogRow(ProfileRecord Record, string Hash, LiveFiles.FileStamp[] Files);
    private sealed record FetchRecord(CatalogRow Row, Entry Entry);
    private sealed record View(byte[] Index, Dictionary<uint, FetchRecord?> Records);
    private readonly AttachmentDiscovery discovery = new(Path.GetDirectoryName(catalog)!, ledger.InventoryPath);
    private View? current;
    private sealed record Batch(List<CatalogRow> Rows, List<CatalogRow>? Remaining = null);
    private Task<Batch>? refresh;
    private long expires;
    private bool requested;
    private readonly HashSet<long> changed = [];

    // Catalog capture may overlap requests. Only the RPC loop touches SQLite or publishes a view.
    public async Task<byte[]> IndexAsync()
    {
        if (current == null)
        {
            var saved = ledger.ReadPublished();
            if (saved?.Policy == policy)
            {
                current = new(Encode(saved.Generation), saved.Rows.ToDictionary(x => x.Descriptor.Uid, _ => (FetchRecord?)null));
                Console.Error.WriteLine($"Startup index restored={saved.Rows.Length} reconstructed=0");
            }
            try
            {
                var rows = await ReadCatalogAsync();
                if (current != null && saved != null)
                {
                    // A remote profile may take minutes just to stat the direct paths.
                    // Serve the committed view once its catalog identities are known.
                    // Fetch still checks pending evidence or the exact verified digest.
                    var byId = rows.ToDictionary(row => row.Record.RecordId);
                    int matched = 0;
                    foreach (var old in saved.Rows)
                    {
                        if (!byId.TryGetValue(old.RecordId, out var row) || !Eligible(row.Record) ||
                            old.Validation.Cached != (row.Record.NativeSources == 0) ||
                            !MatchesCatalog(old, row)) continue;
                        current.Records[old.Descriptor.Uid] = new(row, old.AsEntry());
                        matched++;
                    }
                    Console.Error.WriteLine($"Startup catalog matched={matched} restored={saved.Rows.Length}");
                    refresh = Task.Run(() => Prepare(rows, saved, []));
                }
                else
                {
                    current = Publish(PinFiles(rows, [], []), saved);
                    expires = Environment.TickCount64 + 300_000;
                }
            }
            catch (Exception error) when (current != null)
            {
                Console.Error.WriteLine($"stage=restore error={error.GetType().Name}");
                expires = Environment.TickCount64 + 10_000;
            }
        }
        else
        {
            if (refresh is { IsCompleted: true } completed)
            {
                refresh = null;
                try
                {
                    var batch = await completed;
                    current = Publish(batch.Rows, ledger.ReadPublished());
                    expires = requested ? 0 : Environment.TickCount64 + 300_000;
                    if (batch.Remaining is { } remaining && !requested)
                    {
                        // Only the second pass pins older unpublished rows. The
                        // first generation already contains all previously active IDs.
                        refresh = Task.Run(() => new Batch(
                            [..batch.Rows, ..PinFiles(remaining, [], [])]));
                    }
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"stage=refresh error={error.GetType().Name}");
                    expires = Environment.TickCount64 + 10_000;
                }
            }
            if (refresh == null && Environment.TickCount64 >= expires)
            {
                requested = false;
                var saved = ledger.ReadPublished();
                var invalid = changed.ToHashSet();
                refresh = Task.Run(async () => Prepare(await ReadCatalogAsync(), saved, invalid));
            }
        }
        return current.Index;
    }

    private async Task<List<CatalogRow>> ReadCatalogAsync()
    {
        var timer = Stopwatch.StartNew();
        using var snapshot = await MacCatalogCapture.CreateAsync(catalog);
        Console.Error.WriteLine($"Catalog capture completed in {timer.ElapsedMilliseconds}ms");
        timer.Restart();
        var selected = ProfileCatalog.Probe(snapshot.DatabasePath).Accounts.SingleOrDefault(a => a.AccountId == account);
        var source = verifiedCache ? ProfileCatalog.ReadInventory(snapshot.DatabasePath, account, default)
            : ProfileCatalog.Read(snapshot.DatabasePath, account);
        var rows = source.Select(record => new CatalogRow(record, Fingerprint(record), [])).ToList();
        if (rows.Count != (selected?.Messages ?? 0)) throw new InvalidDataException("Incomplete catalog scan.");
        Console.Error.WriteLine($"Catalog query completed in {timer.ElapsedMilliseconds}ms, rows={rows.Count} references={rows.Sum(r => r.Record.Files.Count)}");
        return rows;
    }

    private Batch Prepare(List<CatalogRow> rows, PublishedMailbox? saved, HashSet<long> invalid)
    {
        if (saved == null || saved.Policy != policy || saved.Rows.Length == 0)
            return new(PinFiles(rows, [], invalid));

        var prior = saved.Rows.ToDictionary(item => item.RecordId);
        long highId = prior.Keys.Max();
        long latest = saved.Rows.Max(item => item.Descriptor.Sent);
        List<CatalogRow> first = [], older = [];
        int arrivals = 0;
        foreach (var row in rows)
        {
            var record = row.Record;
            if (prior.ContainsKey(record.RecordId)) first.Add(row);
            else if (Eligible(record))
            {
                if (record.RecordId > highId || record.SentUnixSeconds >= latest)
                {
                    first.Add(row);
                    arrivals++;
                }
                else older.Add(row);
            }
        }
        Console.Error.WriteLine($"stage=reconcile arrivals={arrivals} older={older.Count}");
        if (arrivals == 0 || older.Count == 0) return new(PinFiles(rows, prior, invalid));
        return new(PinFiles(first, prior, invalid), older);
    }

    private List<CatalogRow> PinFiles(List<CatalogRow> rows,
        Dictionary<long, PublishedEntry> prior, HashSet<long> invalid)
    {
        var timer = Stopwatch.StartNew();
        var result = rows.ToArray();
        List<int> pending = [];
        for (int i = 0; i < result.Length; i++)
        {
            var row = result[i];
            if (!Eligible(row.Record)) continue;
            if (!invalid.Contains(row.Record.RecordId) &&
                prior.TryGetValue(row.Record.RecordId, out var old) && MatchesCatalog(old, row))
            {
                // Recheck the pinned stamps or bound digest on every content request.
                result[i] = row with { Files = old.Validation.Files };
            }
            else pending.Add(i);
        }
        int count = 0;
        Parallel.ForEach(pending, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
        {
            var row = result[i];
            result[i] = row with { Files = LiveFiles.Candidates(root, row.Record) };
            int done = Interlocked.Increment(ref count);
            if (done % 250 == 0 || done == pending.Count)
                Console.Error.WriteLine($"stage=metadata rows={done}/{pending.Count} elapsed_ms={timer.ElapsedMilliseconds}");
        });
        return [..result];
    }

    private static bool MatchesCatalog(PublishedEntry old, CatalogRow row) =>
        old.Validation.CatalogHash == row.Hash ||
        !old.Validation.Cached && old.Validation.CatalogHash == Fingerprint(row.Record, true);

    private static string Fingerprint(ProfileRecord record, bool legacy = false) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            record.RecordId, record.AccountId, record.FolderId, record.FolderChain, record.CachePath,
            record.InternetId, MessageSize = legacy || record.NativeSources == 0 ? record.MessageSize : null, record.HasAttachments, record.PartiallyDownloaded,
            record.SentUnixSeconds, record.NativeSources, record.DetachedParts, record.Ambiguous,
            From = legacy || record.NativeSources == 0 ? record.CacheAddresses?.From : null,
            To = legacy || record.NativeSources == 0 ? record.CacheAddresses?.To : null,
            Cc = legacy || record.NativeSources == 0 ? record.CacheAddresses?.Cc : null,
            Files = record.Files.Select(file => new { file.Kind, file.Path, file.BlockId })
        })));

    private bool Eligible(ProfileRecord record) =>
        !record.Ambiguous && record.FolderChain != null && record.CachePath != null &&
        record.Files.Count <= 4096 && record.PartiallyDownloaded != true &&
        (record.NativeSources == 1 || verifiedCache && record.PartiallyDownloaded == false &&
            record.HasAttachments != null && record.SentUnixSeconds != null);

    private View Publish(List<CatalogRow> rows, PublishedMailbox? saved)
    {
        var prior = saved?.Rows.ToDictionary(item => item.RecordId) ?? [];
        List<(Entry Entry, FetchRecord? Fetch)> next = [];
        int reused = 0, deferred = 0;
        foreach (var row in rows)
        {
            var record = row.Record;
            prior.TryGetValue(record.RecordId, out var old);
            bool cached = record.NativeSources == 0;
            if (!Eligible(record))
            {
                if (old != null && saved?.Policy == policy)
                {
                    next.Add((old.AsEntry(), null));
                    deferred++;
                }
                continue;
            }

            string folder = cached ? old?.Validation.Cached == true ? old.Descriptor.Folder : "Recovered/Cache"
                : "Folder-" + record.FolderId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Entry entry;
            if (old != null && old.Validation.Cached == cached && old.Descriptor.Folder == folder &&
                MatchesCatalog(old, row) &&
                !changed.Contains(record.RecordId) &&
                old.Descriptor.State == "verified" &&
                (saved?.Policy == policy || !cached && saved?.Policy == $"verification-v1/native={rebuild}/cache={!verifiedCache}") &&
                (old.Validation.Relocated || row.Files.Length < old.Validation.Files.Length ||
                 row.Files.SequenceEqual(old.Validation.Files)))
            {
                entry = old.AsEntry() with { Validation = old.Validation with { CatalogHash = row.Hash } };
                reused++;
            }
            else
            {
                var validation = new Validation(row.Hash, row.Files, cached, false);
                var revision = "pending/" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(validation)));
                entry = new(record.RecordId, revision, "", 0, record.SentUnixSeconds ?? 0, folder, validation);
            }
            next.Add((entry, new(row, entry)));
        }
        if (next.Count == 0 && saved == null) throw new EmptyMailboxException();
        byte[] index = [];
        var generation = ledger.Publish(next.Select(item => item.Entry), policy, value => index = Encode(value));
        var records = new Dictionary<uint, FetchRecord?>();
        for (int i = 0; i < next.Count; i++)
            records.Add(generation.Items[i].Uid, next[i].Fetch);
        changed.Clear();
        Console.Error.WriteLine($"Metadata rows={rows.Count} eligible={next.Count} reused={reused} deferred={deferred} reconstructed=0");
        return new(index, records);
    }

    private static byte[] Encode(Generation generation)
    {
        var ordered = generation with { Items = generation.Items.OrderBy(item => item.Uid).ToArray() };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ordered);
        if (bytes.Length > 32*1024*1024) throw new InvalidDataException("Index too large.");
        return bytes;
    }

    private ReadOnlyMemory<byte> Stale()
    {
        requested = true;
        expires = 0;
        return default;
    }

    public ReadOnlyMemory<byte> Fetch(uint validity, uint uid)
    {
        var view = current;
        if (view == null || ledger.Validity != validity || !view.Records.TryGetValue(uid, out var item)) return default;
        if (item == null) return Stale();
        var timer = Stopwatch.StartNew();
        var entry = item.Entry;
        var validation = entry.Validation!;
        var record = item.Row.Record;
        bool pending = entry.Digest.Length == 0;
        if (changed.Contains(record.RecordId)) return Stale();
        if (pending && !LiveFiles.Candidates(root, record).SequenceEqual(validation.Files))
        {
            changed.Add(record.RecordId);
            return Stale();
        }

        LiveFiles.FileStamp[]? files;
        RecoveryResult result;
        bool relocated = false;
        AttachmentIndex Lookup()
        {
            var index = discovery.Get();
            relocated = true;
            return index;
        }
        if (validation.Cached)
        {
            result = LiveFiles.RecoverCache(root, record, null, out var stamp, Lookup);
            files = stamp?.RelativeTo(root);
        }
        else result = LiveFiles.Recover(root, record, rebuild, out files, onMissingAttachment: Lookup);

        if (result.Issue != RecoveryIssue.None || files == null || result.Mime.Length is <= 0 or > 64 << 20)
        {
            Console.Error.WriteLine($"stage=fetch elapsed_ms={timer.ElapsedMilliseconds} issue={result.Issue}");
            if (result.Issue == RecoveryIssue.Changed) return Stale();
            return default;
        }
        var digest = Convert.ToHexString(SHA256.HashData(result.Mime.Span));
        if (relocated && !discovery.IsCurrent || digest != result.OutputSha256 || !LiveFiles.FileStamp.Matches(root, files) ||
            pending && !LiveFiles.Candidates(root, record).SequenceEqual(validation.Files)) return Stale();
        if (!pending && (digest != entry.Digest || result.Mime.Length != entry.Size))
        {
            changed.Add(record.RecordId);
            return Stale();
        }
        if (pending || !validation.Files.SequenceEqual(files))
        {
            var date = result.CacheDate;
            if (!validation.Cached)
            {
                using var input = new MemoryStream(result.Mime.ToArray(), writable: false);
                using var message = MimeMessage.Load(input);
                date = message.Date;
            }
            if (date == DateTimeOffset.MinValue) return default;
            var resolved = new Entry(record.RecordId, result.Revision ?? "cache-v1/" + entry.Folder,
                digest, result.Mime.Length, new DateTimeOffset(date.Date, TimeSpan.Zero).ToUnixTimeSeconds(),
                entry.Folder, new(item.Row.Hash, files, validation.Cached, relocated));
            ledger.Bind(uid, entry, resolved);
            view.Records[uid] = new(item.Row, resolved);
        }
        Console.Error.WriteLine($"stage=fetch elapsed_ms={timer.ElapsedMilliseconds} bytes={result.Mime.Length}");
        return result.Mime;
    }
}
