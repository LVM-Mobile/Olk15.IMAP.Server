using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MimeKit;
using Olk15.Profile;
using Olk15.Reader;

// Explicitly limited to the partial test tree. Separate cache projections from native MIME. No
// association inferred from cache file names, subject, or Message-ID alone.
internal sealed class TestMailbox(Ledger ledger) : IMailbox
{
    private static readonly string DefaultRoot = Path.GetFullPath("../Olk15-TestData");
    internal static readonly string Root = Path.TrimEndingDirectorySeparator(
        Path.GetFullPath(Environment.GetEnvironmentVariable("OLK15_TEST_ROOT") ?? DefaultRoot));
    internal static string LedgerPath => Root == DefaultRoot ? ".local/uids.sqlite" :
        $".local/uids-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Root)))}.sqlite";
    internal static string Catalog => Path.Combine(Root, "Outlook.copy.sqlite");
    private sealed record Source(string Path, string Digest, bool Reencode = false, ProfileRecord? Cache = null);
    private readonly Dictionary<uint, Source> files = [];
    private readonly uint uidValidity=ledger.TestValidity();
    private byte[]? index;
    private AttachmentIndex? attachmentsById;

    public Task<byte[]> IndexAsync() => Task.FromResult(index ??= Scan());

    private static Olk15Item Open(string path)
    {
        using var stream = LiveFiles.OpenTestFile(path);
        var item = Olk15Item.Read(stream);
        if (item.Kind != Olk15Kind.MessageSource) throw new InvalidDataException();
        return item;
    }

    private static byte[] Wire(Olk15Item item)
    {
        var input = item.MimePayload.Span;
        if (input.Contains((byte)'\n') || input.IndexOf("\r\r"u8) < 0) return input.ToArray();
        var wire = new byte[input.Length + input.Count((byte)'\r')];
        var remaining = wire.AsSpan();
        int eol;
        while ((eol = input.IndexOf((byte)'\r')) >= 0)
        {
            input[..(eol+1)].CopyTo(remaining);
            remaining[eol+1]=(byte)'\n';
            remaining=remaining[(eol+2)..];
            input=input[(eol+1)..];
        }
        input.CopyTo(remaining);
        return wire;
    }

    private static bool Protected(MimeMessage message) =>
        message.Headers.Contains("DKIM-Signature") || Signed(message.Body);

    private static bool Signed(MimeEntity? entity) => entity switch
    {
        Multipart multi => multi.ContentType.IsMimeType("multipart", "signed") || multi.Any(Signed),
        MessagePart nested => nested.Message == null || Protected(nested.Message),
        _ => false
    };

    private static byte[] EncodeResources(MimeMessage message)
    {
        foreach (var part in Resources(message.Body))
            part.ContentTransferEncoding = ContentEncoding.Base64;
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        using var output = new MemoryStream();
        message.WriteTo(format,output);
        return output.ToArray();
    }

    private static bool IsResource(MimePart part) =>
        part is not TextPart || part.IsAttachment || part.ContentId != null || part.FileName != null;

    // Include inline resources and nested messages in the round trip check.
    internal static IEnumerable<MimePart> Resources(MimeEntity? entity)
    {
        switch (entity)
        {
            case Multipart multi:
                foreach (var child in multi)
                    foreach (var resource in Resources(child)) yield return resource;
                break;
            case MessagePart nested:
                foreach (var resource in Resources(nested.Message?.Body)) yield return resource;
                break;
            case MimePart { Content: not null } part:
                if (IsResource(part)) yield return part;
                break;
            default: throw new InvalidDataException();
        }
    }

    private static IEnumerable<string> Parts(MimeEntity? entity)
    {
        foreach (var part in Resources(entity))
        {
            using var decoded = part.Content!.Open();
            yield return Convert.ToHexString(SHA256.HashData(decoded));
        }
    }

    private byte[] Scan()
    {
        var timer=System.Diagnostics.Stopwatch.StartNew();
        using (LiveFiles.OpenTestFile(Catalog)) { }
        var summary = ProfileCatalog.Probe(Catalog);
        long account = summary.Accounts.Single().AccountId ?? throw new InvalidDataException();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var nativeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new Dictionary<string,ProfileRecord?>(StringComparer.Ordinal);
        var links = new Dictionary<string, ProfileRecord>(StringComparer.Ordinal);
        var cacheRoot=Path.Combine(Root,"Messages");
        var selected=new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(cacheRoot))
        {
            if ((File.GetAttributes(cacheRoot)&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException();
            var enumeration=new EnumerationOptions { AttributesToSkip=FileAttributes.ReparsePoint,
                RecurseSubdirectories=true, IgnoreInaccessible=false, MaxRecursionDepth=4 };
            foreach (var file in Directory.EnumerateFiles(cacheRoot,"*.olk15Message",enumeration))
                selected.Add(Path.GetRelativePath(Root,file));
        }
        var byIdentity = new Dictionary<string,ProfileRecord?>(StringComparer.Ordinal);
        foreach (var record in ProfileCatalog.ReadAvailable(Catalog, account, selected))
        {
            if (record.InternetId is {} value)
            {
                string key=value.Trim().Trim('<','>');
                if (!byIdentity.TryAdd(key,record)) byIdentity[key]=null;
            }
            if (record.CachePath is {} cachePath && selected.Contains(Uri.UnescapeDataString(cachePath)))
            {
                string key=Uri.UnescapeDataString(cachePath);
                if (!candidates.TryAdd(key,record)) candidates[key]=null;
            }
            if (record.Ambiguous || record.NativeSources != 1 || record.FolderChain == null) continue;
            var block = record.Files.Single(f => f.Kind == Olk15Kind.MessageSource);
            links.Add(Uri.UnescapeDataString(block.Path), record);
        }

        Console.Error.WriteLine($"Catalog phase {timer.ElapsedMilliseconds}ms");
        timer.Restart();
        string demo = Path.GetFullPath(".local/source/demo.olk15MsgSource");
        var fixture = Open(demo);
        using (var mail = fixture.OpenMessage()) nativeIds.Add(mail.MessageId!);
        var pin = File.ReadAllBytes(".local/server/fixture.sha256");
        using (var stream = LiveFiles.OpenTestFile(demo))
            if (!SHA256.HashData(stream).SequenceEqual(pin)) throw new InvalidDataException();
        string fixtureHash = Convert.ToHexString(SHA256.HashData(fixture.MimePayload.Span));
        files.Add(1, new(demo, fixtureHash));
        var entries = new List<Entry>();
        var sources = new List<Source>();
        var reasons = new Dictionary<string,int>();
        int possibleFolders=0;
        int mapped = 0, attachments = 0, withParts = 0;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = true, IgnoreInaccessible = false, MaxRecursionDepth = 4 };
        var inputs = Directory.EnumerateFiles(Path.Combine(Root, "Message Sources"), "*.olk15MsgSource", options);
        foreach (string path in inputs.Order(StringComparer.Ordinal))
        {
            try
            {
                var item = Open(path);
                using var original = item.OpenMessage();
                if (!string.IsNullOrEmpty(original.MessageId)) nativeIds.Add(original.MessageId);
                var bytes = Wire(item);
                using var stream = new MemoryStream(bytes, false);
                using var mail = MimeMessage.Load(stream);
                if (original.Date == DateTimeOffset.MinValue || mail.Date != original.Date || mail.MessageId != original.MessageId)
                { Skip(original.Date == DateTimeOffset.MinValue ? "missingDate" : "headers"); continue; }
                var parts = Parts(original.Body).ToArray();
                bool reencode = !parts.SequenceEqual(Parts(mail.Body));
                if (reencode)
                {
                    if (Protected(original))
                    { Skip("protected"); continue; }
                    bytes = EncodeResources(original);
                    using var check = MimeMessage.Load(new MemoryStream(bytes, false));
                    if (!parts.SequenceEqual(Parts(check.Body)) || check.MessageId != mail.MessageId ||
                        check.Date != mail.Date || check.Subject != mail.Subject)
                    {
                        Skip("changedParts");
                        continue;
                    }
                }
                string relative = Path.GetRelativePath(Root, path);
                string folder = "Unmapped";
                if (links.TryGetValue(relative, out var record))
                {
                    if (record.Files.Single(f=>f.Kind==Olk15Kind.MessageSource).BlockId != item.BlockId)
                    { Skip("blockIdentity"); continue; }
                    if (string.IsNullOrEmpty(mail.MessageId) ||
                        record.InternetId?.Trim().Trim('<','>') != mail.MessageId)
                    { Skip("identity"); continue; }
                    if (record.HasAttachments == true && parts.Length == 0)
                    { Skip("missingParts"); continue; }
                    folder = "Folder-" + record.FolderId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    mapped++;
                }
                else if (mail.MessageId is {} mid && byIdentity.TryGetValue(mid,out var hint) &&
                    hint is { Ambiguous:false, FolderChain:not null } &&
                    hint.MessageSize==item.MimePayload.Length && hint.SentUnixSeconds==mail.Date.ToUnixTimeSeconds())
                {
                    // Evidence for inventory only. Block ownership is still unproven.
                    possibleFolders++;
                }
                var id = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(
                    SHA256.HashData(Encoding.UTF8.GetBytes(relative)));
                var digest = Convert.ToHexString(SHA256.HashData(bytes));
                long sent = new DateTimeOffset(mail.Date.Date,TimeSpan.Zero).ToUnixTimeSeconds();
                entries.Add(new(id, folder, digest, bytes.Length, sent, folder));
                sources.Add(new(path, digest, reencode));
                attachments += parts.Length;
                if (parts.Length != 0) withParts++;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or FormatException or UnauthorizedAccessException)
            {
                Skip(e.Message switch
                {
                    "Missing or misplaced multipart boundary." => "boundary",
                    "Incomplete message source." => "incomplete",
                    _ => e.GetType().Name
                });
            }
        }
        Console.Error.WriteLine($"Test sources eligible={entries.Count} mapped={mapped} folderHints={possibleFolders} unmapped={entries.Count-mapped} reencoded={sources.Count(x=>x.Reencode)} withParts={withParts} parts={attachments} withheld={JsonSerializer.Serialize(reasons)}");
        if (entries.Count == 0) throw new InvalidDataException();
        Console.Error.WriteLine($"Native MIME phase {timer.ElapsedMilliseconds}ms");
        timer.Restart();
        PublishCache(candidates,nativeIds,options,entries,sources);
        Console.Error.WriteLine($"Cache phase {timer.ElapsedMilliseconds}ms");
        timer.Restart();
        var generation = ledger.Publish(entries);
        Console.Error.WriteLine($"UID phase {timer.ElapsedMilliseconds}ms");
        List<Descriptor> rows = [new(1,1735689600,1735689600,fixtureHash,fixture.MimePayload.Length,"INBOX")];
        for (int i=0;i<sources.Count;i++)
        {
            var row = generation.Items[i] with { Uid = checked(generation.Items[i].Uid + 1) };
            files.Add(row.Uid, sources[i]);
            rows.Add(row);
        }
        return JsonSerializer.SerializeToUtf8Bytes(new Generation(uidValidity,checked(generation.Next+1),rows.OrderBy(r=>r.Uid).ToArray()));

        void Skip(string reason) => reasons[reason] = reasons.GetValueOrDefault(reason)+1;
    }

    private void PublishCache(Dictionary<string,ProfileRecord?> candidates, HashSet<string> nativeIds,
        EnumerationOptions options, List<Entry> entries, List<Source> sources)
    {
        const string folder = "Recovered-Cache";
        var reasons = new SortedDictionary<string,int>();
        void Skip(string key) => reasons[key]=reasons.GetValueOrDefault(key)+1;
        string directory=Path.Combine(Root,"Messages");
        if (!Directory.Exists(directory)) return;
        if ((File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException();
        attachmentsById=AttachmentIndex.Scan(Root,LiveFiles.OpenTestFile);
        Console.Error.WriteLine($"Attachment lookup unique={attachmentsById.UniqueBlocks} ambiguous={attachmentsById.AmbiguousBlocks}");
        var pending = new List<(string Mid,Entry Entry,Source Source,int Parts,int Calendars)>();
        foreach (var path in Directory.EnumerateFiles(directory,"*.olk15Message",options).Order(StringComparer.Ordinal))
        {
            var relative=Path.GetRelativePath(Root,path);
            if (!candidates.TryGetValue(relative,out var record) || record == null)
            { Skip("Unlinked"); continue; }
            var result=ProfileRecovery.RecoverCachedHtml(Root,record,LiveFiles.OpenTestFile,default,attachmentsById);
            if (result.Issue!=RecoveryIssue.None) { Skip(result.Issue.ToString()); continue; }
            var mid=record.InternetId!.Trim().Trim('<','>');
            if (nativeIds.Contains(mid)) { Skip("NativeDuplicate"); continue; }
            long id=System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(
                SHA256.HashData(Encoding.UTF8.GetBytes(relative)));
            var sent=DateTimeOffset.FromUnixTimeSeconds(record.SentUnixSeconds!.Value);
            var entry=new Entry(id,folder,result.OutputSha256!,result.Mime.Length,
                new DateTimeOffset(sent.Date,TimeSpan.Zero).ToUnixTimeSeconds(),folder);
            pending.Add((mid,entry,new(path,result.OutputSha256!,Cache:record),result.DetachedParts,result.EmbeddedParts));
        }
        int count=0, parts=0, calendars=0;
        foreach (var group in pending.GroupBy(x=>x.Mid,StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count()!=1) { foreach (var _ in group) Skip("Duplicate"); continue; }
            var candidate=group.Single();
            var again=ProfileRecovery.RecoverCachedHtml(Root,candidate.Source.Cache!,LiveFiles.OpenTestFile,default,attachmentsById);
            if (again.Issue!=RecoveryIssue.None || again.OutputSha256!=candidate.Source.Digest)
                throw new InvalidDataException("Cache projection changed during test scan.");
            entries.Add(candidate.Entry);
            sources.Add(candidate.Source);
            count++;
            parts+=candidate.Parts;
            calendars+=candidate.Calendars;
        }
        Console.Error.WriteLine($"Cache eligible={count} parts={parts} calendars={calendars} withheld={JsonSerializer.Serialize(reasons)}");
    }

    public ReadOnlyMemory<byte> Fetch(uint validity, uint uid)
    {
        if (validity != uidValidity || !files.TryGetValue(uid,out var source)) return default;
        try
        {
            if (source.Cache is {} record)
            {
                var rebuilt=ProfileRecovery.RecoverCachedHtml(Root,record,LiveFiles.OpenTestFile,default,attachmentsById);
                return rebuilt.Issue==RecoveryIssue.None && rebuilt.OutputSha256==source.Digest ? rebuilt.Mime : default;
            }
            var item = Open(source.Path);
            using var message = source.Reencode ? item.OpenMessage() : null;
            var bytes = message == null ? Wire(item) : EncodeResources(message);
            if (Convert.ToHexString(SHA256.HashData(bytes)) == source.Digest) return bytes;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException) { }
        return default;
    }
}
