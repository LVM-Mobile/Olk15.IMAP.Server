using Olk15.Reader;
using Olk15.Reader.Internal;
using Counts = Olk15.Profile.RecoveryInventory.Counts;

namespace Olk15.Profile;

internal sealed class MissingAttachmentAudit
{
    public Counts Messages { get; } = new();
    public Counts CatalogParts { get; } = new();
    public Counts CacheAgreement { get; } = new();
    public Counts References { get; } = new();
    public Counts AttachmentFlag { get; } = new();
    public Counts AbsentPartsByHtmlReference { get; } = new();
    public Counts MessagesByHtmlReference { get; } = new();
    public Counts MissingPartKinds { get; } = new();
    public Counts MissingMessageKinds { get; } = new();
    public long LinkedParts { get; private set; }

    internal void Inspect(string root, ProfileRecord record, string html, IReadOnlyList<AttachmentDescriptor?> descriptors,
        AttachmentIndex index, CancellationToken token)
    {
        string flag = record.HasAttachments == true ? "Flagged" : "Unflagged";
        AttachmentFlag.Increment(flag);
        var htmlParts = HtmlResources.Parse(html);
        var byBlock = new Dictionary<string, AttachmentDescriptor?>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var duplicate = new HashSet<string>(StringComparer.Ordinal);
        int invalid = 0, repeated = 0;
        foreach (var descriptor in descriptors)
        {
            if (descriptor?.BlockId is not string block) { invalid++; continue; }
            if (!byBlock.TryAdd(block, descriptor)) { repeated++; byBlock[block] = null; }
            if (descriptor.NameOrId?.Trim('<', '>') is { Length: > 0 } key && !unique.Add(key))
                duplicate.Add(key);
        }
        var kinds = new HashSet<MissingResource>();
        bool uncertain = htmlParts.Invalid || !htmlParts.Ids.IsSubsetOf(unique) || duplicate.Count > 0;
        int absent = 0, referenced = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in record.Files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Kind != Olk15Kind.Attachment) continue;
            ids.Add(file.BlockId);
            string status = ProfileRecovery.CheckAttachmentHeader(root, file.Path, file.BlockId, index);
            CatalogParts.Increment(status);
            if (status is "DirectHeaderMatch" or "RelocatedHeaderMatch") continue;
            if (status != "AbsentFromIndex") { uncertain = true; continue; }
            absent++;
            var descriptor = byBlock.GetValueOrDefault(file.BlockId);
            string? cid = descriptor?.NameOrId?.Trim('<', '>');
            bool ambiguous = descriptor == null || cid != null && duplicate.Contains(cid);
            bool match = !ambiguous && cid != null && htmlParts.Ids.Contains(cid);
            var kind = ambiguous ? MissingResource.Ambiguous : htmlParts.Classify(descriptor!, cid);
            kinds.Add(kind);
            MissingPartKinds.Increment(kind.ToString());
            if (match) referenced++;
            AbsentPartsByHtmlReference.Increment(match ? "Referenced" : "Unconfirmed");
        }
        string coverage = referenced == 0 ? "None" : referenced == absent ? "All" : "Some";
        MessagesByHtmlReference.Increment($"{flag}/{coverage}");
        LinkedParts += record.DetachedParts;
        Messages.Increment(absent == 0 ? "OtherFailure" :
            absent == record.DetachedParts ? "AllAbsentFromIndex" : "SomeAbsentFromIndex");
        bool exact = ids.SetEquals(byBlock.Keys) && invalid == 0 && repeated == 0;
        MissingMessageKinds.Increment(!exact || uncertain || kinds.Count != 1 ? "Ambiguous" : kinds.Single().ToString());
        References.Increment("InvalidDescriptor", invalid);
        References.Increment("RepeatedId", repeated);
        References.Increment("RepeatedCandidate", duplicate.Count);
        foreach (string id in byBlock.Keys)
        {
            string key = ids.Contains(id) ? "MatchesOwner" : index.IsAmbiguous(id) ? "UnmatchedAmbiguous" :
                index.Lookup(root, id) == null ? "UnmatchedAbsent" : "UnmatchedPresent";
            References.Increment(key);
        }
        CacheAgreement.Increment(invalid > 0 || repeated > 0 ? "Inconclusive" :
            exact ? "ExactSet" : "DifferentSet");
    }

    internal void Reconcile(long expected)
    {
        if (MissingMessageKinds.Values.Sum() != expected ||
            MissingPartKinds.Values.Sum() != CatalogParts.GetValueOrDefault("AbsentFromIndex") ||
            Messages.Values.Sum() != expected || CacheAgreement.Values.Sum() != expected ||
            AttachmentFlag.Values.Sum() != expected || CatalogParts.Values.Sum() != LinkedParts ||
            MessagesByHtmlReference.Values.Sum() != expected ||
            AbsentPartsByHtmlReference.Values.Sum() != CatalogParts.GetValueOrDefault("AbsentFromIndex"))
            throw new InvalidDataException();
    }
}

public static partial class ProfileRecovery
{
    internal static string CheckAttachmentHeader(string root, string relative, string id, AttachmentIndex index)
    {
        try
        {
            string path;
            bool relocated = false;
            try { path = Resolve(root, relative, Olk15Kind.Attachment); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (id.Length != 40) return "UnsupportedId";
                if (index.IsAmbiguous(id)) return "AmbiguousBlock";
                var alternate = index.Lookup(root, id);
                if (alternate == null) return "AbsentFromIndex";
                path = Resolve(root, alternate, Olk15Kind.Attachment);
                relocated = true;
            }
            using var input = LiveFiles.OpenTestFile(path);
            Span<byte> header = stackalloc byte[Olk15BinaryParser.HeaderSize];
            if (input.Length <= header.Length) return "Truncated";
            input.ReadExactly(header);
            if (Olk15BinaryParser.ReadKind(header) != Olk15Kind.Attachment ||
                Olk15BinaryParser.BlockId(header) != id) return "IdentityMismatch";
            return relocated ? "RelocatedHeaderMatch" : "DirectHeaderMatch";
        }
        catch (Exception ex) when (Classify(ex) is { } issue) { return issue.ToString(); }
    }
}
