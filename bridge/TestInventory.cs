using MimeKit;
using Olk15.Profile;
using Olk15.Reader;
using System.Security.Cryptography;
using System.Text.Json;

// Offline test fixture only. Never publish or join a part by name or digest.
internal static class TestInventory
{
    internal static void CheckRecovery()
    {
        using (LiveFiles.OpenTestFile(TestMailbox.Catalog)) { }
        long account = ProfileCatalog.Probe(TestMailbox.Catalog).Accounts.Single().AccountId!.Value;
        var results = new Dictionary<string, int>();
        var paths = new HashSet<string>();
        foreach (var record in ProfileCatalog.ReadAvailable(TestMailbox.Catalog, account, paths))
        {
            if (record.NativeSources != 1 || record.Ambiguous || record.FolderChain == null) continue;
            var result = LiveFiles.Recover(TestMailbox.Root, record, true);
            string key = result.Issue == RecoveryIssue.None ? "Eligible" : result.Issue.ToString();
            results[key] = results.GetValueOrDefault(key) + 1;
            if (result.Issue != RecoveryIssue.None)
            {
                if (!result.Mime.IsEmpty || result.OutputSha256 != null)
                    throw new InvalidDataException("Rejected recovery exposed output.");
                continue;
            }
            var again = LiveFiles.Recover(TestMailbox.Root, record, true, result.Revision);
            if (again.Issue != RecoveryIssue.None || again.OutputSha256 != result.OutputSha256)
                throw new InvalidDataException("Unstable revision");
        }
        Console.WriteLine(JsonSerializer.Serialize(results));
    }

    internal static void Run()
    {
        var root = Path.GetDirectoryName(TestMailbox.Catalog)!;
        using (LiveFiles.OpenTestFile(TestMailbox.Catalog)) { }
        long account = ProfileCatalog.Probe(TestMailbox.Catalog).Accounts.Single().AccountId!.Value;
        var owners = new Dictionary<string,(long Id,string BlockId,Olk15Kind Kind)>();
        var cache = new Dictionary<string,long>();
        var ids = new Dictionary<string,int>();
        var counts = new SortedDictionary<string,int>();
        void Add(string key) => counts[key]=counts.GetValueOrDefault(key)+1;
        foreach (var record in ProfileCatalog.Read(TestMailbox.Catalog,account))
        {
            if (record.InternetId is {} value)
            {
                string key=value.Trim().Trim('<','>');
                ids[key]=ids.GetValueOrDefault(key)+1;
            }
            if (record.Ambiguous || record.FolderChain==null) continue;
            if (record.CachePath != null) cache.TryAdd(Uri.UnescapeDataString(record.CachePath),record.RecordId);
            foreach (var file in record.Files)
                owners.Add(Uri.UnescapeDataString(file.Path),(record.RecordId,file.BlockId,file.Kind));
        }
        var options = new EnumerationOptions { RecurseSubdirectories=true, IgnoreInaccessible=false,
            MaxRecursionDepth=4, AttributesToSkip=FileAttributes.ReparsePoint };
        IEnumerable<string> Paths(string folder,string pattern)
        {
            var dir=Path.Combine(root,folder);
            if ((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException();
            return Directory.EnumerateFiles(dir,pattern,options);
        }
        Olk15Item Read(string path)
        {
            using var input=LiveFiles.OpenTestFile(path);
            return Olk15Item.Read(input);
        }
        var embedded = new HashSet<string>();
        var candidates = new List<string>();
        var damaged = new List<string>();
        var sourceOwners = new HashSet<long>();
        var cacheOwners = new HashSet<long>();
        foreach (var path in Paths("Messages","*.olk15Message"))
        {
            Add("caches");
            if (!cache.TryGetValue(Path.GetRelativePath(root,path),out var id)) continue;
            try
            {
                if (Read(path).RecordId==id) cacheOwners.Add(id);
                else Add("cacheIdentityMismatch");
            }
            catch (InvalidDataException) { Add("invalidCache"); }
        }
        counts["linkedCaches"]=cacheOwners.Count;
        foreach (var path in Paths("Message Sources","*.olk15MsgSource"))
        {
            Add("sources");
            var item=Read(path);
            bool linked=owners.TryGetValue(Path.GetRelativePath(root,path),out var row)
                && row.Kind==item.Kind && row.BlockId==item.BlockId;
            if (linked) sourceOwners.Add(row.Id);
            using var result=item.RestoreMessage();
            var mail=result.Message;
            if (!linked && mail.MessageId is {} mid && ids.GetValueOrDefault(mid)==1) Add("idOnly");
            if (result.Status!=Olk15RecoveryStatus.Unchanged || mail.Date==DateTimeOffset.MinValue ||
                string.IsNullOrWhiteSpace(mail.MessageId))
            {
                if (result.SuspectParts.Count>0) damaged.Add(path);
                Add($"excluded_{result.Status}_suspect{result.SuspectParts.Count}_id{mail.MessageId!=null}");
                continue;
            }
            candidates.Add(path);
            foreach (var part in TestMailbox.Resources(mail.Body))
            {
                using var content=part.Content!.Open();
                embedded.Add(Convert.ToHexString(SHA256.HashData(content)));
            }
        }
        counts["sourceOwners"]=sourceOwners.Count;
        counts["sameSourceOwner"]=0;
        counts["blockMismatch"]=0;
        var unique = new HashSet<string>();
        foreach (var path in Paths("Message Attachments","*.olk15MsgAttachment"))
        {
            Add("detached");
            try
            {
                var item=Read(path);
                if (owners.TryGetValue(Path.GetRelativePath(root,path),out var row))
                {
                    if (row.Kind!=item.Kind || row.BlockId!=item.BlockId) Add("blockMismatch");
                    else
                    {
                        Add("detachedOwned");
                        if (sourceOwners.Contains(row.Id)) Add("sameSourceOwner");
                        if (cacheOwners.Contains(row.Id)) Add("sameCacheOwner");
                    }
                }
                using var entity=item.OpenAttachment();
                if (entity is not MimePart {Content: {} content} part)
                {
                    Add("container_"+entity.GetType().Name);
                    if (entity is MessagePart or Multipart) candidates.Add(path);
                    continue;
                }
                if (part.ContentTransferEncoding==ContentEncoding.Base64)
                {
                    using var raw = new MemoryStream();
                    var stream = content.Stream ?? throw new InvalidDataException();
                    stream.Position=0;
                    stream.CopyTo(raw);
                    stream.Position=0;
                    if (!System.Buffers.Text.Base64.IsValid(raw.GetBuffer().AsSpan(0,(int)raw.Length)))
                    { Add("invalidBase64"); continue; }
                }
                using var decoded=content.Open();
                var digest=Convert.ToHexString(SHA256.HashData(decoded));
                Add("decoded_"+part.ContentTransferEncoding);
                if (unique.Add(digest)) candidates.Add(path);
                if (embedded.Contains(digest)) Add("alsoEmbedded");
            }
            catch (Exception e) when (e is FormatException or InvalidDataException or IOException)
            { Add("unreadable_"+e.GetType().Name); }
        }
        counts["uniqueDecoded"]=unique.Count;
        var recoveries = damaged.Select(p=>Read(p).RestoreMessage()).ToArray();
        try
        {
            void Check(MimePart part, string origin)
            {
                if (part.Content==null) return;
                using var bytes=new MemoryStream();
                part.Content.DecodeTo(bytes);
                foreach (var recovery in recoveries)
                    foreach (var suspect in recovery.SuspectParts)
                        if (recovery.TryReplace(suspect,bytes.GetBuffer().AsSpan(0,(int)bytes.Length)))
                            Add("candidate_"+origin);
            }
            foreach (string path in candidates)
            {
                var file=Read(path);
                if (file.Kind==Olk15Kind.Attachment)
                {
                    using var leaf=file.OpenAttachment();
                    if (leaf is MimePart part) Check(part,"detached");
                    else foreach (var nested in TestMailbox.Resources(leaf))
                    {
                        Add("nestedChecked");
                        Check(nested,"nested");
                    }
                }
                else
                {
                    using var mail=file.OpenMessage();
                    foreach (var part in TestMailbox.Resources(mail.Body)) Check(part,"embedded");
                }
            }
            counts["stillSuspect"]=recoveries.Sum(r=>r.SuspectParts.Count);
        }
        finally { foreach(var recovery in recoveries) recovery.Dispose(); }
        Console.WriteLine(JsonSerializer.Serialize(counts));
    }
}
