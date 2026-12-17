#:property TargetFramework=net10.0
#:property PublishAot=false
#:package MailKit@4.17.0
#:package System.Security.Cryptography.Pkcs@10.0.13
#:project bridge/Bridge.csproj

using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

// Match the code pages enabled by Mail-Archiver before MimeKit decodes text.
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
static IEnumerable<string> Resources(MimeEntity? entity)
{
    switch (entity)
    {
        case Multipart multi:
            foreach (var child in multi)
                foreach (var digest in Resources(child)) yield return digest;
            break;
        case MessagePart nested:
            foreach (var digest in Resources(nested.Message?.Body)) yield return digest;
            break;
        case MimePart part:
            if (part.IsAttachment || !string.IsNullOrEmpty(part.ContentId) ||
                string.Equals(part.ContentDisposition?.Disposition,"inline",StringComparison.OrdinalIgnoreCase) ||
                part is not TextPart || part.FileName != null)
            {
                using var content = part.Content?.Open() ?? throw new InvalidDataException();
                yield return Convert.ToHexString(SHA256.HashData(content));
            }
            break;
        default: throw new InvalidDataException("Missing MIME body");
    }
}
// Mail-Archiver also saves the first floating meeting invitation as an ICS attachment.
static MimePart? FloatingCalendar(MimeEntity? entity)
{
    switch (entity)
    {
        case Multipart group:
            foreach (var child in group)
                if (FloatingCalendar(child) is { } calendar) return calendar;
            break;
        case MessagePart nested:
            return FloatingCalendar(nested.Message?.Body);
        case MimePart part when !part.IsAttachment:
            var mime = part.ContentType.MimeType;
            if (mime.StartsWith("text/calendar",StringComparison.OrdinalIgnoreCase) ||
                mime.StartsWith("application/ics",StringComparison.OrdinalIgnoreCase) ||
                part.FileName?.EndsWith(".ics",StringComparison.OrdinalIgnoreCase)==true)
                return part;
            break;
    }
    return null;
}

static Signature Read(Stream stream, bool database = false)
{
    using var message = MimeMessage.Load(stream);
    if (string.IsNullOrWhiteSpace(message.MessageId)) throw new InvalidDataException("Missing Message-ID");
    var resources = Resources(message.Body).ToList();
    if (FloatingCalendar(message.Body) is { } calendar)
    {
        using var decoded = calendar.Content?.Open() ?? throw new InvalidDataException();
        resources.Add(Convert.ToHexString(SHA256.HashData(decoded)));
    }
    var parts = resources.Order(StringComparer.Ordinal).ToArray();
    string body = Hash((message.TextBody ?? "").ReplaceLineEndings("\n")) +
                  Hash((message.HtmlBody ?? "").ReplaceLineEndings("\n"));
    if (database)
    {
        // Mail-Archiver uses HTML as the fallback text for HTML-only messages.
        var text = string.IsNullOrEmpty(message.TextBody) ? message.HtmlBody : message.TextBody;
#if MAILARCHIVER_AUDIT
        if (string.IsNullOrEmpty(text) &&
            MailArchiver.Services.Shared.CalendarContentHelper.TryExtractCalendar(message) is {} ics)
            text = MailArchiver.Services.Shared.CalendarContentHelper.ParseICalSummary(ics.Content);
#endif
        body = Hash(text ?? "") + Hash(message.HtmlBody ?? "");
    }
    return new(Hash(message.MessageId), string.Concat(parts), body, parts.Length);
}

static Stream ReadPipe()
{
    using var stdin = Console.OpenStandardInput();
    var buffer = new byte[81920];
    var data = new MemoryStream();
    int n;
    while ((n = stdin.Read(buffer)) > 0)
    {
        if (data.Length + n > 512L*1024*1024) throw new InvalidDataException("Test ZIP too large");
        data.Write(buffer,0,n);
    }
    data.Position = 0;
    return data;
}

static int Compare(List<Signature> source, List<Signature> export)
{
    var expected = source.ToLookup(x=>x.Id);
    var actual = export.ToLookup(x=>x.Id);
    int missing = expected.Count(g=>!actual.Contains(g.Key));
    int extra = actual.Count(g=>!expected.Contains(g.Key));
    int repeated = export.Count - actual.Count;
    int resources = 0, bodies = 0, conflicts = 0;
    foreach (var group in expected)
    {
        if (group.Select(x=>(x.Resources,x.Body)).Distinct().Count()>1) conflicts++;
        foreach (var item in actual[group.Key])
        {
            if (!group.Any(x=>x.Resources == item.Resources)) resources++;
            if (!group.Contains(item)) bodies++;
        }
    }
    Console.WriteLine($"Export rows={export.Count} parts={export.Sum(x=>x.Count)} missingIDs={missing} unexpectedIDs={extra} repeatedIDs={repeated} resourceMismatches={resources} bodyOrResourceMismatches={bodies} conflictingSourceIDs={conflicts}");
    return missing + extra + repeated + resources + bodies + conflicts;
}

if (args is ["--self-test"])
{
    Signature a = new("id","aa","body",2);
    if (Compare([a,a],[a]) != 0 || Compare([a],[a with { Resources="a" }]) == 0 ||
        Compare([a],[a with { Body="changed" }]) == 0 || Compare([a],[]) == 0 ||
        Compare([a],[a,a]) == 0 || Compare([a,a with { Body="other" }],[a]) == 0)
        throw new InvalidDataException();
    return 0;
}
if (args is not (["--reference"] or ["--roundtrip"] or ["--inventory"] or ["--stdin"] or ["--export"])) return 2;
var source = new List<Signature>();
using var buffer = new MemoryStream();
using var simulated = args is ["--roundtrip"] ? new ZipArchive(buffer, ZipArchiveMode.Create, true) : null;
var seen = new HashSet<string>();
using var pin = X509Certificate2.CreateFromPem(File.ReadAllText(".local/server/cert.pem"));
using var client = new ImapClient();
client.ServerCertificateValidationCallback = (_, peer, _, _) =>
    peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(pin.RawData);
await client.ConnectAsync("127.0.0.1",19993,SecureSocketOptions.SslOnConnect);
await client.AuthenticateAsync("archive",File.ReadAllText(".local/password").Trim());
foreach (var folder in await client.GetFoldersAsync(client.PersonalNamespaces.Single()))
{
    if (!System.Text.RegularExpressions.Regex.IsMatch(folder.FullName, @"\A(INBOX|Folder-[0-9]+|Unmapped|Recovered-Cache)\z"))
        throw new InvalidDataException("Unexpected folder");
    if (await folder.OpenAsync(FolderAccess.ReadOnly) != FolderAccess.ReadOnly)
        throw new InvalidDataException();
    for (int i=0;i<folder.Count;i++)
    {
        using var stream = await folder.GetStreamAsync(i);
        var signature = Read(stream, args is ["--reference"]);
        source.Add(signature);
        if (simulated != null && seen.Add(signature.Id))
        {
            stream.Position = 0;
            using var entry = simulated.CreateEntry($"{seen.Count}.eml", CompressionLevel.Fastest).Open();
            stream.CopyTo(entry);
        }
    }
}
await client.DisconnectAsync(true);
if (source.Count<2) throw new InvalidDataException("Test dataset missing");
var groups = source.GroupBy(x=>x.Id).ToArray();
Console.WriteLine($"IMAP including demo rows={source.Count} IDs={groups.Length} resources={source.Sum(x=>x.Count)} firstPerIdResources={groups.Sum(g=>g.First().Count)} conflictingIDs={groups.Count(g=>g.Distinct().Count()>1)}");
if (args is ["--inventory"]) return 0;
if (args is ["--reference"])
{
    if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
    // Keep distinct payloads with the same Message-ID for the loss report.
    var variants = source.Distinct().OrderBy(x=>x.Id, StringComparer.Ordinal).ToList();
    Console.WriteLine($"Distinct variants={variants.Count} bodyConflicts={groups.Count(g=>g.Select(v=>v.Body).Distinct().Count()>1)} partConflicts={groups.Count(g=>g.Select(v=>v.Resources).Distinct().Count()>1)}");
    var rows = variants
        .Select(x=>$"('{x.Id}','{x.Body}','{Hash(x.Resources.ToLowerInvariant())}')".ToLowerInvariant());
    var sql = string.Join(",\n",rows);
#if MAILARCHIVER_AUDIT
    string target = ".local/test-archive-v3.values";
#else
    string target = ".local/test-archive-v2.values";
#endif
    string temp = target + "." + Guid.NewGuid().ToString("N");
    using (var file = new FileStream(temp, new FileStreamOptions {
        Mode=FileMode.CreateNew, Access=FileAccess.Write,
        UnixCreateMode=UnixFileMode.UserRead | UnixFileMode.UserWrite }))
    using (var writer = new StreamWriter(file))
        writer.Write(sql);
    File.Move(temp,target,true);
    return 0;
}
simulated?.Dispose();
buffer.Position = 0;
using Stream input = args switch
{
    ["--stdin"] => ReadPipe(),
    ["--roundtrip"] => buffer,
    _ => TestExport.Open()
};
using var zip = new ZipArchive(input,ZipArchiveMode.Read);
var archive = new List<Signature>();
long remaining = 512L*1024*1024;
foreach (var file in zip.Entries)
{
    if (file.Name.Length==0) continue;
    if (!file.Name.EndsWith(".eml",StringComparison.OrdinalIgnoreCase) ||
        file.Length>128L*1024*1024 || (remaining-=file.Length)<0 || archive.Count>=10000)
        throw new InvalidDataException("Unexpected test archive");
    using var entry = file.Open();
    archive.Add(Read(entry));
}
return Compare(source,archive)==0 ? 0 : 1;

record Signature(string Id,string Resources,string Body,int Count);

