#:property TargetFramework=net10.0
#:property PublishAot=false
#:package MailKit@4.17.0
#:package System.Security.Cryptography.Pkcs@10.0.13
#:project bridge/Bridge.csproj

using System.Security.Cryptography.X509Certificates;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Olk15.Reader;

using var expected = X509Certificate2.CreateFromPem(File.ReadAllText(".local/server/cert.pem"));
using var client = new ImapClient();
client.ServerCertificateValidationCallback = (_, peer, _, _) =>
    peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(expected.RawData);
await client.ConnectAsync("127.0.0.1", 19993, SecureSocketOptions.SslOnConnect);
await client.AuthenticateAsync("archive", File.ReadAllText(".local/password").Trim());
var folders = await client.GetFoldersAsync(client.PersonalNamespaces.Single());
if (args is ["--test-data"])
{
    int fetched = 0, attachments = 0, messagesWithAttachments = 0, missingId = 0;
    var ids = new HashSet<string>();
    foreach (var folder in folders)
    {
        if (await folder.OpenAsync(FolderAccess.ReadOnly) != FolderAccess.ReadOnly)
            throw new InvalidDataException("Writable mailbox");
        var uids = await folder.SearchAsync(SearchQuery.DeliveredAfter(DateTime.UnixEpoch));
        if (uids.Count != folder.Count) throw new InvalidDataException("Search coverage");
        foreach (var id in uids)
        {
            using var mail = await folder.GetMessageAsync(id);
            if (folder.FullName == "INBOX") continue;
            fetched++;
            if (string.IsNullOrWhiteSpace(mail.MessageId)) missingId++;
            else ids.Add(mail.MessageId);
            int count = 0;
            foreach (var part in mail.Attachments)
            {
                if (part is MimeKit.MimePart leaf && leaf.Content != null)
                    await leaf.Content.DecodeToAsync(Stream.Null);
                count++;
            }
            if (count > 0) messagesWithAttachments++;
            attachments += count;
        }
    }
    await client.DisconnectAsync(true);
    if (fetched == 0) throw new InvalidDataException("No test data");
    Console.WriteLine($"Test data fetched={fetched} distinctIds={ids.Count} missingId={missingId} withAttachments={messagesWithAttachments} attachments={attachments}");
    return;
}
var inbox = folders.Single(folder => folder.FullName == "INBOX");
if (await inbox.OpenAsync(FolderAccess.ReadOnly) != FolderAccess.ReadOnly)
    throw new InvalidDataException("Writable mailbox");
var uid = (await inbox.SearchAsync(SearchQuery.DeliveredAfter(DateTime.UnixEpoch))).Single();
var summary = (await inbox.FetchAsync(new[] { uid }, MessageSummaryItems.UniqueId |
    MessageSummaryItems.Size | MessageSummaryItems.InternalDate | MessageSummaryItems.Envelope |
    MessageSummaryItems.BodyStructure)).Single();
using var source = File.OpenRead(".local/source/demo.olk15MsgSource");
var original = Olk15Item.Read(source);
using var raw = await inbox.GetStreamAsync(uid);
using var received = new MemoryStream();
await raw.CopyToAsync(received);
if (summary.Size != original.MimePayload.Length || !original.MimePayload.Span.SequenceEqual(received.ToArray()))
    throw new InvalidDataException("Raw MIME mismatch");
using var message = await inbox.GetMessageAsync(uid);
if (message.Attachments.Count() != 1 || summary.Envelope?.Subject != message.Subject)
    throw new InvalidDataException("Parsed message mismatch");
await client.DisconnectAsync(true);
Console.WriteLine("MailKit discovery, read-only open, search, summary, raw and parsed fetch passed.");
