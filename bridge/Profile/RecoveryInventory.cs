using System.Buffers.Binary;
using Olk15.Reader;
using Olk15.Reader.Internal;

namespace Olk15.Profile;

internal sealed class RecoveryInventory
{
    public int Version => 5;
    public long Records { get; private init; }
    public long CatalogUnownedBlocks { get; private init; }
    public long CatalogUnownedSources { get; private init; }
    public int UniqueAttachmentBlocks { get; private init; }
    public int AmbiguousAttachmentBlocks { get; private init; }
    public Counts SourceUnsupported { get; } = new();
    public Counts NoSourceUnsupported { get; } = new();
    public Counts CalendarFallbackUnsupported { get; } = new();
    public bool StructureReasonsComplete => !SourceUnsupported.ContainsKey("Unclassified") &&
        !NoSourceUnsupported.ContainsKey("Unclassified") && !CalendarFallbackUnsupported.ContainsKey("Unclassified");
    public Counts RecoveryAttempts { get; } = new();
    public Counts DetachedBodyShapes { get; } = new();
    public Counts NativePartFailures { get; } = new();
    public Counts CachePartFailures { get; } = new();
    public Counts NativeResourceSizes { get; } = new();
    public Counts NativeSizeShadow { get; } = new();
    public Counts NativeOutcomes { get; } = new();
    public Counts NoSourceOutcomes { get; } = new();
    public Counts NoSourceCacheByDownload { get; } = new();
    public Counts NoSourceBodyByAttachment { get; } = new();
    public Counts MissingFileCalendarOutcomes { get; } = new();
    public MissingAttachmentAudit NoSourceMissingFiles { get; } = new();
    public Counts Evidence { get; } = new();
    public Counts CandidateFields { get; } = new();

    internal sealed class Counts() : SortedDictionary<string, long>(StringComparer.Ordinal)
    {
        internal void RequireTotal(long expected)
        {
            if (Values.Sum() != expected) throw new InvalidDataException();
        }

        internal void Increment(string key, long n = 1)
        {
            if (n > 0) this[key] = this.GetValueOrDefault(key) + n;
        }
    }

    private static void RecordStructure(Counts counts, RecoveryResult result)
    {
        if (result.Issue == RecoveryIssue.UnsupportedStructure)
            counts.Increment(result.StructureReason ?? "Unclassified");
    }

    internal static RecoveryInventory Scan(string root, string catalog, long? account, CancellationToken token, bool progress)
    {
        var summary = ProfileCatalog.Probe(catalog, token);
        var selected = account.HasValue ? summary.Accounts.Single(a => a.AccountId == account) : summary.Accounts.Single();
        long id = selected.AccountId ?? throw new InvalidDataException();
        var index = AttachmentIndex.Scan(root, LiveFiles.OpenTestFile, token);
        var (duplicates, unowned) = ProfileCatalog.InventoryCounts(catalog, id, token);
        var report = new RecoveryInventory
        {
            Records = selected.Messages,
            CatalogUnownedBlocks = summary.UnlinkedToMail,
            CatalogUnownedSources = unowned,
            UniqueAttachmentBlocks = index.UniqueBlocks,
            AmbiguousAttachmentBlocks = index.AmbiguousBlocks
        };
        report.NativeOutcomes.Increment("Ambiguous", duplicates);
        report.Evidence.Increment("DuplicateRecordRows", duplicates);
        long scanned = 0;
        foreach (var record in ProfileCatalog.ReadInventory(catalog, id, token))
        {
            token.ThrowIfCancellationRequested();
            if (progress && ++scanned % 1000 == 0)
                Console.Error.WriteLine($"Scanned {scanned} of {selected.Messages} rows");
            if (record.DuplicateRecord) report.Evidence.Increment("DuplicateRecordRows");
            if (record.FolderChain == null) report.Evidence.Increment("InvalidFolderChain");
            if (record.Ambiguous || record.FolderChain == null)
                report.NativeOutcomes.Increment("Ambiguous");
            else if (record.NativeSources == 0)
            {
                report.NativeOutcomes.Increment("NoSource");
                report.NoSourceOutcomes.Increment(report.CheckCache(root, record, index, token));
            }
            else
                report.CheckSource(root, record, index, token);
        }
        report.Reconcile();
        return report;
    }

    private void Reconcile()
    {
        long missing = NativeOutcomes.GetValueOrDefault("NoSource");
        SourceUnsupported.RequireTotal(NativeOutcomes.GetValueOrDefault("UnsupportedStructure"));
        NoSourceUnsupported.RequireTotal(NoSourceOutcomes.GetValueOrDefault("UnsupportedStructure"));
        CalendarFallbackUnsupported.RequireTotal(MissingFileCalendarOutcomes.GetValueOrDefault("UnsupportedStructure"));
        NativeOutcomes.RequireTotal(Records);
        NoSourceOutcomes.RequireTotal(missing);
        NoSourceCacheByDownload.RequireTotal(missing);
        NoSourceBodyByAttachment.RequireTotal(missing);
        NoSourceMissingFiles.Reconcile(NoSourceOutcomes.GetValueOrDefault("MissingFile"));
    }

    private void CheckSource(string root, ProfileRecord record, AttachmentIndex index, CancellationToken token)
    {
        RecoveryAttempts.Increment("Source");
        var result = LiveFiles.Recover(root, record, true, out _, audit: new ResourceAudit(this));
        RecordStructure(SourceUnsupported, result);
        if (result.FailureDetail is { } detail) NativePartFailures.Increment(detail);
        string outcome = result.Issue == RecoveryIssue.None ? "Eligible" : result.Issue.ToString();
        if (result.Issue == RecoveryIssue.None)
        {
            if (result.Reconstructed) Evidence.Increment("NativeReconstructed");
            Evidence.Increment("NativeEmbeddedParts", result.EmbeddedParts);
            Evidence.Increment("NativeDetachedParts", result.DetachedParts);
        }
        NativeOutcomes.Increment(outcome);
        if (result.Issue == RecoveryIssue.MissingFile && record.CacheAddresses.HasValue)
        {
            var (cache, _) = ProfileRecovery.InventoryCache(root, record);
            if (cache != null && !cache.Calendar.IsEmpty)
                MissingFileCalendarOutcomes.Increment(VerifyCache(root, record, cache, index, token));
        }
    }

    private string CheckCache(string root, ProfileRecord record, AttachmentIndex index, CancellationToken token)
    {
        var download = record.PartiallyDownloaded switch { true => "Partial", false => "NotPartial", null => "Unknown" };
        var attachment = record.HasAttachments switch { true => "Flagged", false => "Unflagged", null => "Unknown" };
        var fields = new FieldEvidence();
        var (cache, status) = ProfileRecovery.InventoryCache(root, record, fields.Observe);
        NoSourceCacheByDownload.Increment($"{status}/{download}");
        var body = cache == null ? "Unavailable" : !string.IsNullOrWhiteSpace(cache.Html) ? "Html" :
            !cache.Calendar.IsEmpty ? "Calendar" : !string.IsNullOrWhiteSpace(cache.Preview) ? "PreviewOnly" : "NoSupportedBody";
        NoSourceBodyByAttachment.Increment($"{body}/{attachment}");
        if (record.DetachedParts > 0) Evidence.Increment("NoSourceWithLinkedParts");
        if (cache == null) return status;
        fields.Report(CandidateFields);
        if (!cache.Calendar.IsEmpty) Evidence.Increment("Calendar");
        if (!cache.TransportHeaders.IsEmpty) Evidence.Increment("TransportHeaders");
        if (record.CacheAddresses.HasValue) Evidence.Increment("CatalogAddresses");
        if (cache.AttachmentCount != null) Evidence.Increment("AttachmentList");
        if (record.PartiallyDownloaded != false) return download == "Partial" ? "Partial" : "UnknownDownload";
        if (body != "Html") return body;

        string outcome = VerifyCache(root, record, cache, index, token);
        if (outcome == "MissingFile")
            NoSourceMissingFiles.Inspect(root, record, cache.Html!, cache.AttachmentDescriptors, index, token);
        return outcome;
    }

    private string VerifyCache(string root, ProfileRecord record, Olk15Item cache, AttachmentIndex index, CancellationToken token)
    {
        bool relocated = false;
        var linked = record.Files.Select(f => Path.Combine(root, Uri.UnescapeDataString(f.Path)))
            .ToHashSet(StringComparer.Ordinal);
        FileStream Open(string path)
        {
            if (path.EndsWith(".olk15MsgAttachment", StringComparison.OrdinalIgnoreCase) &&
                !linked.Contains(path))
                relocated = true;
            return LiveFiles.OpenTestFile(path);
        }
        // The second verification read only confirms success or yields Changed.
        bool fallback = record.NativeSources != 0;
        RecoveryAttempts.Increment(fallback ? "CalendarFallback" : "NoSource");
        var result = ProfileRecovery.RecoverCachedHtml(root, record, Open, token, index);
        RecordStructure(fallback ? CalendarFallbackUnsupported : NoSourceUnsupported, result);
        if (result.FailureDetail is { } detail) CachePartFailures.Increment(detail);
        if (result.Issue != RecoveryIssue.None) return result.Issue.ToString();
        var check = ProfileRecovery.RecoverCachedHtml(root, record, Open, token, index);
        if (check.Issue != RecoveryIssue.None || check.OutputSha256 != result.OutputSha256)
            return "Changed";
        if (relocated) Evidence.Increment("VerifiedWithRelocatedParts");
        Evidence.Increment("VerifiedCacheParts", result.ExpectedParts ?? 0);
        return cache.TransportHeaders.IsEmpty ? "VerifiedCatalogEnvelope" : "VerifiedTransportHeaders";
    }

    private sealed class FieldEvidence
    {
        private Dictionary<uint, string>? observed;

        private static string Bucket(uint value) => value < 16 ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "Other";

        internal void Observe(uint tag, ReadOnlySpan<byte> value)
        {
            string? label = tag switch
            {
                0x02000001 => value.Length == 2 ? "SourceFlag/" + Bucket(BinaryPrimitives.ReadUInt16LittleEndian(value)) : "SourceFlag/OtherLength",
                0x03000007 => value.Length == 20 ? "SourceReference/20Bytes" : "SourceReference/OtherLength",
                0x0300001a => value.Length == 4 ? "DownloadState/" + Bucket(BinaryPrimitives.ReadUInt32LittleEndian(value)) : "DownloadState/OtherLength",
                0x0d000005 => value.IsEmpty ? "Multipart/Empty" : "Multipart/Present",
                _ => null
            };
            if (label == null) return;
            observed ??= new();
            if (!observed.TryAdd(tag, label)) observed[tag] = $"Duplicate/{tag:X8}";
        }

        internal void Report(Counts counts)
        {
            if (observed == null) return;
            foreach (string label in observed.Values) counts.Increment(label);
        }
    }
}

public static partial class ProfileRecovery
{
    internal static (Olk15Item? Item, string Status) InventoryCache(string root, ProfileRecord record,
        Olk15BinaryParser.ObserveField? observe = null)
    {
        if (record.CachePath == null) return (null, "NoCacheLink");
        try
        {
            using var stream = LiveFiles.OpenTestFile(Resolve(root, record.CachePath, Olk15Kind.Message));
            if (stream.Length > Olk15Message.DefaultLimit) return (null, "LimitExceeded");
            var item = Olk15BinaryParser.Parse(BoundedStreamReader.Read(stream, Olk15Message.DefaultLimit), observe);
            if (item.Kind != Olk15Kind.Message || item.RecordId != record.RecordId) return (null, "IdentityMismatch");
            return (item, "Parsed");
        }
        catch (Exception ex) when (Classify(ex) is { } issue)
        {
            return (null, issue == RecoveryIssue.MissingFile ? "MissingCache" : issue.ToString());
        }
    }
}
