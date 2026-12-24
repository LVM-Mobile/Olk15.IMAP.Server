using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using Olk15.Reader;

namespace Olk15.Profile;

public static partial class ProfileRecovery
{
    /// <summary>
    /// Recover a labelled HTML representation from a trusted static cache tree.
    /// Call separately from ReadOffline. Never treat this as the original wire message.
    /// </summary>
    public static RecoveryResult ReadCachedHtml(string root, ProfileRecord record, CancellationToken token = default)
        => RecoverCachedHtml(root, record, File.OpenRead, token);

    /// <summary>Allow a relocated attachment only when a unique classic block ID matches in the same tree.</summary>
    public static RecoveryResult ReadCachedHtmlWithIndex(string root, ProfileRecord record,
        AttachmentIndex index, CancellationToken token = default)
        => RecoverCachedHtml(root, record, File.OpenRead, token, index);

    private static RecoveryResult UnsupportedCache(string reason) =>
        new(RecoveryIssue.UnsupportedStructure, "Cache/" + reason);

    internal static RecoveryResult RecoverCachedHtml(string root, ProfileRecord record,
        Func<string, FileStream> open, CancellationToken token = default, AttachmentIndex? index = null,
        Func<AttachmentIndex>? onMissingAttachment = null)
    {
        token.ThrowIfCancellationRequested();
        if (record.Ambiguous || record.FolderChain == null || record.NativeSources > 1 ||
            (record.NativeSources == 1 && record.CacheAddresses == null))
            return new(RecoveryIssue.Ambiguous);
        if (record.CachePath == null) return new(RecoveryIssue.MissingFile);
        if (record.PartiallyDownloaded != false || record.SentUnixSeconds == null ||
            record.HasAttachments == null) return new(RecoveryIssue.UnknownExpectation);
        if (record.Files.Count > 4096) return new(RecoveryIssue.LimitExceeded);
        int budget = AggregateLimit;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Olk15Item Load(string path, Olk15Kind kind)
        {
            token.ThrowIfCancellationRequested();
            string full = Resolve(root, path, kind);
            if (!seen.Add(full)) throw new Rejected(RecoveryIssue.Ambiguous);
            using var input = open(full);
            if (input.Length > Math.Min(budget, Olk15Message.DefaultLimit))
                throw new Rejected(RecoveryIssue.LimitExceeded);
            budget -= (int)input.Length;
            var item = Olk15Item.Read(input);
            if (item.Kind != kind) throw new Rejected(RecoveryIssue.IdentityMismatch);
            return item;
        }
        try
        {
            var cache = Load(record.CachePath, Olk15Kind.Message);
            if (cache.RecordId != record.RecordId) return new(RecoveryIssue.IdentityMismatch);
            if (cache.Html == null) return UnsupportedCache("MissingHtml");
            if (record.NativeSources == 1)
            {
                if (cache.Calendar.IsEmpty) return new(RecoveryIssue.Ambiguous);
                var source = record.Files.Single(x => x.Kind == Olk15Kind.MessageSource);
                try
                {
                    Resolve(root, source.Path, source.Kind);
                    return new(RecoveryIssue.Ambiguous);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Only a missing native file permits the calendar fallback.
                }
            }
            if ((cache.AttachmentCount ?? 0) != record.DetachedParts ||
                record.HasAttachments == true && record.DetachedParts == 0)
                return new(RecoveryIssue.MissingPart, "AttachmentCount");

            using var mail = cache.TransportHeaders.IsEmpty
                ? CatalogEnvelope(cache, record) : CacheEnvelope(cache, record);
            if (cache.TransportHeaders.IsEmpty)
            {
                mail.Headers.Add("X-Olk15-Envelope", "catalog");
                mail.Headers.Add("X-Olk15-Folder-Id", record.FolderId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            var expected = new List<string>();
            var relatedHashes = new List<string>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var references = HtmlResources.Parse(cache.Html);
            if (references.Invalid) return UnsupportedCache("Html/" + references.InvalidReason);
            var body = new TextPart("html") { Text = cache.Html, ContentTransferEncoding = ContentEncoding.Base64 };
            mail.Body = body;
            string seed = Convert.ToHexString(SHA256.HashData(cache.TransportHeaders.IsEmpty
                ? Encoding.UTF8.GetBytes(mail.MessageId!) : cache.TransportHeaders.Span));
            if (record.DetachedParts > 0 || !cache.Calendar.IsEmpty)
            {
                var mixed = new Multipart("mixed") { Boundary = "=_olk15_cache_" + seed[..40] };
                mail.Body = mixed;
                mixed.Add(body);
                Multipart? related = null;
                foreach (var file in record.Files)
                {
                    if (file.Kind == Olk15Kind.MessageSource) continue;
                    if (file.Kind != Olk15Kind.Attachment) return new(RecoveryIssue.Ambiguous);
                    Olk15Item item;
                    try { item = Load(file.Path, file.Kind); }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        index ??= onMissingAttachment?.Invoke();
                        var alternate = index?.Lookup(root, file.BlockId);
                        if (alternate == null) throw;
                        item = Load(alternate, file.Kind);
                    }
                    if (file.BlockId != item.BlockId) return new(RecoveryIssue.IdentityMismatch);
                    var entity = item.OpenAttachment();
                    mixed.Add(entity);
                    if (entity is not MimePart part) return UnsupportedCache(EntityKind(entity));
                    if (part.Content == null) return UnsupportedCache("MissingContent");
                    if (IsProtected(part)) return UnsupportedCache("ProtectedAttachment");
                    if (part.ContentTransferEncoding != ContentEncoding.Base64)
                        return UnsupportedCache("Encoding/" + EncodingKind(part.ContentTransferEncoding));
                    if (part.IsAttachment && string.IsNullOrWhiteSpace(part.FileName))
                        return UnsupportedCache("MissingFilename");
                    if (part.ContentId is { } id && !ids.Add(id)) return new(RecoveryIssue.Ambiguous);
                    if (!part.IsAttachment && part.ContentId == null) return UnsupportedCache("InlineWithoutCid");
                    if (!part.IsAttachment && !references.Ids.Contains(part.ContentId!))
                        return UnsupportedCache("UnreferencedInline");
                    int size = ValidateEncoding(part);
                    if (part.ContentDisposition?.Size is long declared && declared != size)
                        return new(RecoveryIssue.InvalidData, SizeFailure(declared, size));
                    using var bytes = part.Content.Open();
                    string hash = Convert.ToHexString(SHA256.HashData(bytes));
                    if (!part.IsAttachment)
                    {
                        if (related == null)
                        {
                            related = new Multipart("related") { Boundary = "=_olk15_related_" + seed[..40] };
                            related.ContentType.Parameters["type"] = "text/html";
                            related.Add(body);
                            mixed[0] = related;
                        }
                        mixed.Remove(part);
                        related.Add(part);
                        relatedHashes.Add(hash);
                    }
                    else expected.Add(hash);
                }
                if (!cache.Calendar.IsEmpty)
                {
                    AddCalendar(mixed, cache.Calendar);
                    expected.Add(Convert.ToHexString(SHA256.HashData(cache.Calendar.Span)));
                }
                if (related != null && mixed.Count == 1)
                {
                    mixed.Remove(related);
                    mail.Body = related;
                    mixed.Dispose();
                }
            }
            expected.InsertRange(0, relatedHashes);
            if (!references.Ids.IsSubsetOf(ids)) return new(RecoveryIssue.MissingPart, "InlineReference");
            using var output = new LimitedOutput();
            var format = FormatOptions.Default.Clone();
            format.NewLineFormat = NewLineFormat.Dos;
            mail.WriteTo(format, output, token);
            output.Position = 0;
            using var check = MimeMessage.Load(output, token);
            if (check.MessageId != mail.MessageId || check.Date != mail.Date || check.Subject != mail.Subject ||
                check.From.ToString() != mail.From.ToString() || check.To.ToString() != mail.To.ToString() ||
                check.Cc.ToString() != mail.Cc.ToString() ||
                check.HtmlBody?.ReplaceLineEndings() != cache.Html.ReplaceLineEndings() ||
                check.Headers["X-Olk15-Recovery"] != "cached-html")
                return new(RecoveryIssue.InvalidData);
            ValidateResources(check.Body!);
            var parts = check.BodyParts.OfType<MimePart>().Skip(1).ToArray();
            if (parts.Length != expected.Count) return new(RecoveryIssue.InvalidData);
            for (int i = 0; i < parts.Length; i++)
            {
                using var bytes = parts[i].Content!.Open();
                if (Convert.ToHexString(SHA256.HashData(bytes)) != expected[i])
                    return new(RecoveryIssue.InvalidData);
            }
            var wire = output.ToArray();
            return new(RecoveryIssue.None)
            {
                CatalogEnvelope = cache.TransportHeaders.IsEmpty,
                CacheDate = check.Date,
                Reconstructed = true,
                Mime = wire,
                ExpectedParts = expected.Count,
                DetachedParts = record.DetachedParts,
                EmbeddedParts = parts.Length - record.DetachedParts,
                OutputSha256 = Convert.ToHexString(SHA256.HashData(wire))
            };
        }
        catch (Exception ex) when (Classify(ex) is { } issue)
        {
            return new(issue, (ex as Rejected)?.Detail);
        }
    }

    private static MimeMessage CatalogEnvelope(Olk15Item cache, ProfileRecord record)
    {
        if (record.CacheAddresses is not { } addresses || string.IsNullOrWhiteSpace(cache.Subject) ||
            string.IsNullOrWhiteSpace(cache.MessageId) || string.IsNullOrWhiteSpace(record.InternetId) ||
            cache.Subject.Any(char.IsControl) || cache.MessageId.Any(char.IsControl))
            throw new Rejected(RecoveryIssue.UnknownExpectation);
        string mid = cache.MessageId.Trim().Trim('<', '>');
        if (!Matches(record.InternetId, mid) || !mid.Contains('@') || mid.Any(char.IsWhiteSpace))
            throw new Rejected(RecoveryIssue.IdentityMismatch);
        static MailboxAddress[] Parse(string list)
        {
            if (list.Length > 65536 || list.Any(char.IsControl))
                throw new Rejected(RecoveryIssue.InvalidData);
            return list.Split(';', StringSplitOptions.TrimEntries).Select(value =>
            {
                if (!MailboxAddress.TryParse(value, out var address) || !value.Contains('@') ||
                    address.Address != value) throw new Rejected(RecoveryIssue.InvalidData);
                return address;
            }).ToArray();
        }
        var from = Parse(addresses.From);
        if (from.Length != 1) throw new Rejected(RecoveryIssue.Ambiguous);
        var mail = new MimeMessage
        {
            Subject = cache.Subject,
            Date = DateTimeOffset.FromUnixTimeSeconds(record.SentUnixSeconds!.Value),
            MessageId = mid
        };
        mail.From.AddRange(from);
        mail.To.AddRange(Parse(addresses.To));
        if (addresses.Cc.Length > 0) mail.Cc.AddRange(Parse(addresses.Cc));
        mail.Headers.Add("X-Olk15-Recovery", "cached-html");
        return mail;
    }

    private static void AddCalendar(Multipart mixed, ReadOnlyMemory<byte> calendar)
    {
        string text = new UTF8Encoding(false, true).GetString(calendar.Span);
        using var lines = new StringReader(Regex.Replace(text.ReplaceLineEndings("\n"), "\n[ \t]", ""));
        if (text.Contains('\0') || lines.ReadLine() != "BEGIN:VCALENDAR")
            throw new Rejected(RecoveryIssue.InvalidData);

        var components = new Stack<string>();
        components.Push("VCALENDAR");
        bool hasEvent = false, hasUid = false;
        while (lines.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            if (components.Count == 0) throw new Rejected(RecoveryIssue.InvalidData);
            if (line.StartsWith("ATTACH:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("ATTACH;", StringComparison.OrdinalIgnoreCase))
                throw new Rejected(RecoveryIssue.MissingPart, "CalendarAttachment");
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
            {
                string name = line[6..].ToUpperInvariant();
                if (name is "" or "VCALENDAR" || components.Count >= 16)
                    throw new Rejected(RecoveryIssue.InvalidData);
                if (name == "VEVENT")
                {
                    if (hasEvent || components.Count != 1) throw new Rejected(RecoveryIssue.InvalidData);
                    hasEvent = true;
                }
                components.Push(name);
            }
            else if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                if (!line.AsSpan(4).Equals(components.Pop(), StringComparison.OrdinalIgnoreCase))
                    throw new Rejected(RecoveryIssue.InvalidData);
            }
            else if (line.StartsWith("UID:", StringComparison.OrdinalIgnoreCase))
            {
                if (components.Peek() != "VEVENT" || hasUid || line.AsSpan(4).IsWhiteSpace())
                    throw new Rejected(RecoveryIssue.InvalidData);
                hasUid = true;
            }
        }
        if (components.Count != 0 || !hasUid) throw new Rejected(RecoveryIssue.InvalidData);

        mixed.Add(new MimePart("application", "octet-stream")
        {
            Content = new MimeContent(new MemoryStream(calendar.ToArray(), false)),
            ContentTransferEncoding = ContentEncoding.Base64,
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            FileName = "event.ics"
        });
    }

    private static MimeMessage CacheEnvelope(Olk15Item cache, ProfileRecord record)
    {
        if (cache.TransportHeaders.Length > 256 * 1024) throw new Rejected(RecoveryIssue.LimitExceeded);
        var headers = Encoding.Latin1.GetString(cache.TransportHeaders.Span).Replace("\r\n", "\n").Replace('\r', '\n');
        if (headers.Contains('\0') || headers.Contains("\n\n", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(headers[(headers.IndexOf("\n\n", StringComparison.Ordinal) + 2)..]))
            throw new Rejected(RecoveryIssue.InvalidData);
        using var input = new MemoryStream(Encoding.Latin1.GetBytes(headers.TrimEnd('\n') + "\n\n"));
        var list = HeaderList.Load(input);
        foreach (var name in new[] { "From", "To", "Date", "Message-ID", "Content-Type", "Subject" })
            if (list.Count(h => h.Field.Equals(name, StringComparison.OrdinalIgnoreCase)) != 1)
                throw new Rejected(RecoveryIssue.Ambiguous);
        foreach (var id in new[] { HeaderId.Cc, HeaderId.ReplyTo, HeaderId.InReplyTo, HeaderId.References })
            if (list.Count(h => h.Id == id) > 1) throw new Rejected(RecoveryIssue.Ambiguous);
        if (list.Contains("DKIM-Signature") || list.Contains("ARC-Message-Signature") ||
            !ContentType.TryParse(list["Content-Type"], out var type) ||
            type.MimeType.ToLowerInvariant() is not ("text/html" or "multipart/alternative" or
                "multipart/mixed" or "multipart/related" or "application/vnd.ms-tnef" or "application/ms-tnef"))
            throw new Rejected(RecoveryIssue.ProtectedContent);
        var mail = new MimeMessage();
        mail.Headers.Clear();
        foreach (var h in list)
            if (h.Id is HeaderId.From or HeaderId.To or HeaderId.Cc or HeaderId.Date or HeaderId.MessageId
                or HeaderId.Subject or HeaderId.ReplyTo or HeaderId.InReplyTo or HeaderId.References)
                mail.Headers.Add(h);
        mail.Headers.Add("X-Olk15-Recovery", "cached-html");
        if (string.IsNullOrWhiteSpace(mail.MessageId) || string.IsNullOrWhiteSpace(record.InternetId) ||
            string.IsNullOrWhiteSpace(cache.MessageId) || !Matches(record.InternetId, mail.MessageId) ||
            !Matches(cache.MessageId, mail.MessageId) || mail.Date == DateTimeOffset.MinValue ||
            mail.Date.ToUnixTimeSeconds() != record.SentUnixSeconds || mail.From.Count == 0 || mail.To.Count == 0)
        {
            mail.Dispose();
            throw new Rejected(RecoveryIssue.IdentityMismatch);
        }
        return mail;
    }
}
