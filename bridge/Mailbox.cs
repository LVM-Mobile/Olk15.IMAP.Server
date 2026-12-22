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
    ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid);
}

internal sealed class EmptyMailboxException : Exception;

internal sealed class Mailbox(string catalog, long account, bool rebuild, Ledger ledger, bool verifiedCache) : IMailbox
{
    private readonly string root = Path.GetDirectoryName(catalog)!;
    private readonly string policy = $"verification-v1/native={rebuild}/cache={verifiedCache}";
    private sealed record CatalogRow(ProfileRecord Record, string Hash, LiveFiles.FileStamp[] Files);
    private sealed record FetchRecord(CatalogRow Row, Entry Entry, bool Deferred = false);
    private sealed record View(byte[] Index, Dictionary<uint, FetchRecord> Records);
    private readonly AttachmentDiscovery discovery = new(Path.GetDirectoryName(catalog)!, ledger.InventoryPath);
    private View? current;
    private sealed record Batch(List<CatalogRow> Rows, Func<Batch>? Continue = null);
    private Task<Batch>? refresh;
    private long expires;
    private bool requested;
    private readonly HashSet<long> changed = [];

    private long validatedAt, generation;
    internal bool Degraded { get; private set; }

    private void Validated()
    {
        validatedAt = Environment.TickCount64;
        generation++;
        Degraded = false;
    }

    internal string Diagnostics() => FormattableString.Invariant(
        $"generation={generation} validation_age_seconds={(Environment.TickCount64 - validatedAt) / 1000} degraded={(Degraded ? 1 : 0)} ") + Status();

    // Catalog capture may overlap requests. Only the RPC loop touches SQLite or publishes a view.
    public async Task<byte[]> IndexAsync()
    {
        if (current == null)
        {
            var saved = ledger.ReadPublished();
            // A persisted index is evidence, never a live view until the catalog matches.
            var rows = await ReadCatalogAsync();
            if (saved?.Policy == policy && saved.Rows.Length > 0)
            {
                var byId = rows.ToDictionary(row => row.Record.RecordId);
                var records = new Dictionary<uint, FetchRecord>();
                foreach (var old in saved.Rows)
                {
                    if (!byId.TryGetValue(old.RecordId, out var row) || !Eligible(row.Record) ||
                        old.Validation.Cached != (row.Record.NativeSources == 0) || !MatchesCatalog(old, row))
                        continue;
                    records.Add(old.Descriptor.Uid, new(row, old.AsEntry()));
                }
                Console.Error.WriteLine($"Startup catalog matched={records.Count} restored={saved.Rows.Length}");
                if (records.Count == saved.Rows.Length)
                {
                    current = new(Encode(saved.Generation), records);
                    var failed = ledger.FailedRecords();
                    refresh = Task.Run(() => Prepare(rows, saved, [], failed));
                }
            }
            if (current == null)
            {
                var batch = Prepare(rows, saved, [], ledger.FailedRecords());
                current = Publish(batch.Rows, saved);
                expires = Environment.TickCount64 + 300_000;
                if (batch.Continue is { } next) refresh = Task.Run(next);
            }
            Validated();
        }
        else
        {
            try
            {
                if (refresh is { IsCompleted: true } completed)
                {
                    refresh = null;
                    var batch = await completed;
                    current = Publish(batch.Rows, ledger.ReadPublished() ?? throw new InvalidDataException("Missing snapshot."));
                    Validated();
                    expires = requested ? 0 : Environment.TickCount64 + 300_000;
                    if (batch.Continue is { } next && !requested) refresh = Task.Run(next);
                }
                if (refresh == null && Environment.TickCount64 >= expires)
                {
                    var saved = ledger.ReadPublished() ?? throw new InvalidDataException("Missing snapshot.");
                    var failed = ledger.FailedRecords();
                    var invalid = changed.ToHashSet();
                    requested = false;
                    refresh = Task.Run(async () => Prepare(await ReadCatalogAsync(), saved, invalid, failed));
                }
            }
            catch (Exception error)
            {
                Degraded = true;
                Console.Error.WriteLine($"stage=refresh error={error.GetType().Name}");
                expires = Environment.TickCount64 + 10_000;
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
        if (selected == null || rows.Count != selected.Messages || rows.Select(r => r.Record.RecordId).Distinct().Count() != rows.Count) throw new InvalidDataException("Incomplete catalog scan.");
        Console.Error.WriteLine($"Catalog query completed in {timer.ElapsedMilliseconds}ms, rows={rows.Count} references={rows.Sum(r => r.Record.Files.Count)}");
        return rows;
    }

    private Batch Prepare(List<CatalogRow> rows, PublishedMailbox? saved, HashSet<long> invalid, HashSet<long> failed)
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
        // Avoid holding new mail behind thousands of remote file checks for old failures.
        // Keep all earlier UIDs in the first view. Re-pin failed records in the next pass.
        if (arrivals > 0 && (older.Count > 0 || failed.Count > 0))
        {
            var pinned = PinFiles(first, prior, invalid);
            return new(pinned, () =>
            {
                var recheck = PinFiles(pinned.Where(r => failed.Contains(r.Record.RecordId)).ToList(), [], [])
                    .ToDictionary(r => r.Record.RecordId);
                var updated = pinned.Select(r => recheck.GetValueOrDefault(r.Record.RecordId, r));
                return new([..updated, ..PinFiles(older, [], [])]);
            });
        }
        invalid.UnionWith(failed);
        return new(PinFiles(rows, prior, invalid));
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
        List<FetchRecord> next = [];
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
                    // Keep the UID visible across temporary source loss. Never
                    // allow a deferred mapping to enter the content reader.
                    next.Add(new(row, old.AsEntry(), Deferred: true));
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
            next.Add(new(row, entry));
        }
        if (next.Count == deferred) throw new EmptyMailboxException();
        // Validate and build the view inside the rollback boundary, publish only after commit.
        View? candidate = null;
        ledger.Publish(next.Select(item => item.Entry), policy, value =>
        {
            var records = new Dictionary<uint, FetchRecord>();
            for (int i = 0; i < next.Count; i++)
                records.Add(value.Items[i].Uid, next[i]);
            candidate = new(Encode(value), records);
        });
        changed.Clear();
        Console.Error.WriteLine($"Metadata rows={rows.Count} eligible={next.Count} reused={reused} deferred={deferred} reconstructed=0");
        return candidate!;
    }

    private static byte[] Encode(Generation generation)
    {
        var ordered = generation with { FailureDetails = true, HealthV1 = true, Items = generation.Items.OrderBy(item => item.Uid).ToArray() };
        if (ordered.Validity == 0 || ordered.Next == 0 || ordered.Items.Length == 0)
            throw new InvalidDataException("Invalid mailbox generation.");
        uint last = 0;
        foreach (var item in ordered.Items)
        {
            if (item.Uid <= last || item.Uid >= ordered.Next || string.IsNullOrEmpty(item.Folder) ||
                (item.State == "verified" && (item.Digest.Length != 64 || !item.Digest.All(Uri.IsHexDigit))))
                throw new InvalidDataException("Invalid mailbox descriptor.");
            last = item.Uid;
        }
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

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private long cacheHits, retries, recovered, failures;
    internal ReadOnlyMemory<byte> FailureFrame { get; private set; }
    internal ReadOnlyMemory<byte> FailureDetails { get; private set; }

    private static string Timestamp(long? seconds) => seconds is >= -62135596800 and <= 253402289999
        ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).ToOffset(TimeSpan.FromHours(3))
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)
        : "unknown";

    private void Report(uint uid, FetchRecord item, string issue, RetryFailure? failure = null,
        bool cached = false, long? elapsed = null)
    {
        bool blocked = failure is { NextAt: null };
        var bytes = System.Text.Encoding.ASCII.GetBytes(" " + issue);
        if (bytes.Length > 32) throw new InvalidDataException();
        bytes[0] = (byte)((blocked ? 0xC1 : 0xC2) + (cached ? 2 : 0));
        FailureFrame = bytes;

        var record = item.Row.Record;
        var id = record.InternetId?.Trim();
        if (id is not { Length: > 0 and <= 320 } || !id.Contains('@') ||
            id.Any(c => c < '!' || c > '~' || c is '"' or '\\')) id = "unknown";
        long now = Now;
        string next = blocked ? "none" : Timestamp(failure?.NextAt);
        Console.Error.WriteLine($"stage=fetch uid={uid} issue={issue} failed_at={Timestamp(now)} " +
            $"message_date={Timestamp(record.SentUnixSeconds)} folder={item.Entry.Folder} message_id={id} " +
            $"attempts={failure?.Attempts ?? 0} next_retry={next} cached={(cached ? "true" : "false")}" +
            (elapsed.HasValue ? $" elapsed_ms={elapsed}" : ""));
        FailureDetails = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Issue = issue, Blocked = blocked, Cached = cached, FailedAt = now,
            Sent = record.SentUnixSeconds, MessageId = id, Attempts = failure?.Attempts ?? 0, NextAt = failure?.NextAt
        });
    }
    internal string Status() => ledger.RetryStats(Now) +
        $" recovering={(worker == null ? 0 : 1)} draining={draining.Count} retries={retries} recovered={recovered} cache_hits={cacheHits} failures={failures}";

    // A rebuild can change the parser even when catalog and file evidence are identical.
    private string Key(FetchRecord item, string issue)
    {
        var key = $"{ledger.RetryPrefix(policy)}{item.Row.Hash}/{item.Entry.Revision}";
        // Never start more filesystem calls after a timed-out read.
        if (issue == "Timeout" || item.Entry.Validation is not { Relocated: true } validation) return key;
        var evidence = validation.Files.Select(stamp => stamp.Current(root));
        return key + "/" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));
    }

    private sealed record Attempt(RecoveryResult Result, LiveFiles.FileStamp[]? Files, bool Relocated,
        bool DiscoveryPending, long Elapsed, bool Timeout = false);
    private sealed record Job(long Generation, uint Uid, FetchRecord Item, Task<Attempt> Work);
    private Job? worker;
    // Filesystem calls can outlive a deadline. Keep them single-flight and discard late results.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Task<Attempt>> draining = new();
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(60);

    private async Task<Attempt> TimedRead(uint uid, FetchRecord item)
    {
        var task = Task.Run(() => Read(item));
        try { return await task.WaitAsync(ReadBudget); }
        catch (TimeoutException)
        {
            draining[uid] = task;
            return new(new(RecoveryIssue.Inaccessible), null, false, false, (long)ReadBudget.TotalMilliseconds, true);
        }
    }

    // Only the RPC loop commits results. At most one retry may overlap foreground work.
    internal void Schedule(uint? foregroundUid)
    {
        if (!draining.IsEmpty)
        {
            foreach (var (uidKey, task) in draining)
                if (task.IsCompleted && draining.TryRemove(uidKey, out _)) _ = task.Exception;
        }
        if (worker is { } job)
        {
            if (!job.Work.IsCompleted || (job.Uid == foregroundUid && job.Generation == generation)) return;
            worker = null;
            var attempt = job.Work.GetAwaiter().GetResult();
            if (generation == job.Generation && current?.Records.GetValueOrDefault(job.Uid) == job.Item)
                Finish(job.Uid, job.Item, attempt, true);
        }
        // At every RPC boundary, even under sustained load. The foreground
        // request owns its own UID and will apply the same persisted deadline.
        if (!draining.IsEmpty || ledger.DueRetry(Now) is not uint uid || uid == foregroundUid) return;
        var item = current?.Records.GetValueOrDefault(uid);
        if (item == null || item.Deferred || changed.Contains(item.Row.Record.RecordId))
        {
            // A stale row must not monopolize the head of the queue.
            ledger.PostponeRetry(uid, Now + 30);
            Stale();
            return;
        }
        retries++;
        worker = new(generation, uid, item, TimedRead(uid, item));
    }

    public async ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid)
    {
        FailureFrame = FailureDetails = default;
        if (current == null || ledger.Validity != validity || !current.Records.TryGetValue(uid, out var item)) return default;
        if (item.Deferred || changed.Contains(item.Row.Record.RecordId)) return Stale();
        // Join an existing retry instead of racing it or returning a spurious failure.
        if (worker is { } job && job.Uid == uid && job.Generation == generation && job.Item == item)
        {
            worker = null;
            var joined = Finish(uid, item, await job.Work, true);
            if (joined.IsEmpty && FailureFrame.IsEmpty) Report(uid, item, "Changed");
            return joined;
        }
        if (worker?.Uid == uid || draining.ContainsKey(uid))
        {
            Report(uid, item, "Recovering");
            return default;
        }
        var failure = ledger.Failure(uid);
        if (failure != null)
        {
            bool inventoryUpdated = discovery.Completed && (failure.Issue == "Discovery" ||
                !discovery.IsCurrent && (item.Entry.Validation!.Relocated || failure.Issue is "MissingFile" or "AmbiguousBlock"));
            if (!inventoryUpdated && failure.Fingerprint == Key(item, failure.Issue) && (failure.NextAt == null || failure.NextAt > Now))
            {
                cacheHits++;
                Report(uid, item, failure.Issue, failure, cached: true);
                return default;
            }
            retries++;
        }
        if (draining.Count >= 2)
        {
            Report(uid, item, "Busy");
            return default;
        }
        var data = Finish(uid, item, await TimedRead(uid, item), failure != null);
        if (data.IsEmpty && FailureFrame.IsEmpty) Report(uid, item, "Changed");
        return data;
    }

    private Attempt Read(FetchRecord item)
    {
        var timer = Stopwatch.StartNew();
        var record = item.Row.Record;
        var validation = item.Entry.Validation!;
        bool relocated = false, waiting = false;
        AttachmentIndex Lookup()
        {
            waiting = true;
            var index = discovery.Get();
            waiting = false;
            relocated = true;
            return index;
        }
        try
        {
            if (item.Entry.Digest.Length == 0 && !LiveFiles.Candidates(root, record).SequenceEqual(validation.Files))
                return new(new(RecoveryIssue.Changed), null, false, false, timer.ElapsedMilliseconds);
            LiveFiles.FileStamp[]? files;
            RecoveryResult result;
            if (validation.Cached)
            {
                result = LiveFiles.RecoverCache(root, record, null, out var stamp, Lookup);
                files = stamp?.RelativeTo(root);
            }
            else result = LiveFiles.Recover(root, record, rebuild, out files, onMissingAttachment: Lookup);
            return new(result, files, relocated, waiting, timer.ElapsedMilliseconds);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or TimeoutException)
        {
            if (e is TimeoutException) return new(new(RecoveryIssue.Inaccessible), null, false, false, timer.ElapsedMilliseconds, true);
            var issue = e is FormatException or InvalidDataException ? RecoveryIssue.InvalidData : RecoveryIssue.Inaccessible;
            return new(new(issue), null, false, waiting, timer.ElapsedMilliseconds);
        }
    }

    private ReadOnlyMemory<byte> Finish(uint uid, FetchRecord item, Attempt attempt, bool retry)
    {
        var view = current!;
        var entry = item.Entry;
        var validation = entry.Validation!;
        var record = item.Row.Record;
        bool pending = entry.Digest.Length == 0;
        var (result, files, relocated, waiting, elapsed, timeout) = attempt;
        ReadOnlyMemory<byte> Failed(string issue)
        {
            failures++;
            var failure = ledger.Fail(uid, Key(item, issue), issue, Now);
            Report(uid, item, issue, failure, elapsed: elapsed);
            return default;
        }

        if (result.Issue == RecoveryIssue.Changed)
        {
            changed.Add(record.RecordId);
            return Stale();
        }
        if (timeout) return Failed("Timeout");
        if (waiting) return Failed("Discovery");
        if (result.Issue != RecoveryIssue.None)
        {
            // Relocated blocks can appear or change without a direct-path stamp changing.
            return Failed(relocated && result.Issue == RecoveryIssue.Ambiguous ? "AmbiguousBlock" : result.Issue.ToString());
        }
        if (files == null || result.Mime.IsEmpty) return Failed("InvalidData");
        if (result.Mime.Length > 64 << 20) return Failed("LimitExceeded");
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
            if (date == DateTimeOffset.MinValue) return Failed("InvalidData");
            var resolved = new Entry(record.RecordId, result.Revision ?? "cache-v1/" + entry.Folder,
                digest, result.Mime.Length, new DateTimeOffset(date.Date, TimeSpan.Zero).ToUnixTimeSeconds(),
                entry.Folder, new(item.Row.Hash, files, validation.Cached, relocated));
            ledger.Bind(uid, entry, resolved);
            view.Records[uid] = new(item.Row, resolved);
        }
        if (retry)
        {
            ledger.ClearFailure(uid);
            recovered++;
        }
        Console.Error.WriteLine($"stage=fetch elapsed_ms={elapsed} bytes={result.Mime.Length}");
        return result.Mime;
    }
}
