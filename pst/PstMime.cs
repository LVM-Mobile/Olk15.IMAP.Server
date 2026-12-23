using EmailMessage = Meziantou.Framework.Email.EmailMessage;
using Meziantou.Framework.Email.Mapi;
using MimeKit;
using MimeKit.Utils;
using System.Text;

internal static class PstMime
{
    internal const int Limit = 64 << 20;

    internal static DateTimeOffset Utc(DateTime value) => value.Kind == DateTimeKind.Local
        ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    // Keep PST structural failures fatal. Only known item-level conversion
    // limits and unsupported MIME structures may be explicitly excluded.
    internal sealed class UnsupportedMime : Exception;

    internal static bool Supported(MapiMessage item)
    {
        if (!string.Equals(item.MessageClass, "IPM.Note", StringComparison.OrdinalIgnoreCase) ||
            item.IsAssociated || item.IsEmbedded || item.Size > Limit ||
            (item.HasRtfBody && item.BodyHtml == null && item.Body == null) ||
            item.Attachments.Count > 1024 || (item.HasAttachments && item.Attachments.Count == 0))
            return false;
        long total = 0;
        foreach (var part in item.Attachments)
        {
            if (part.Method != MapiAttachmentMethod.ByValue ||
                ProtectedType(part.MimeType)) return false;
            using var content = part.OpenRead();
            if ((total += content.Length) > Limit) return false;
        }
        return true;
    }

    private static bool ProtectedType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        // Match the media type only, never the subject, file name or other parameters.
        var type = ContentType.TryParse(value, out var parsed)
            ? parsed.MimeType : value.Split(';', 2)[0].Trim();
        return type.ToLowerInvariant() is "multipart/signed" or "multipart/encrypted" or
            "application/pkcs7-mime" or "application/x-pkcs7-mime" or
            "application/pkcs7-signature" or "application/x-pkcs7-signature" or
            "application/pgp-encrypted" or "application/pgp-signature";
    }

    private static HeaderList TransportHeaders(MapiMessage item)
    {
        if (string.IsNullOrWhiteSpace(item.TransportMessageHeaders)) return new HeaderList();
        using var buffer = new MemoryStream(Encoding.UTF8.GetBytes(item.TransportMessageHeaders + "\r\n\r\n"));
        return HeaderList.Load(buffer);
    }

    private static void RestoreEnvelope(MapiMessage item, MimeMessage message, HeaderList headers)
    {
        // Only restore typed fields. The reconstructed body owns its MIME headers.
        void RestoreAddresses(HeaderId id, InternetAddressList target)
        {
            if (target.Count != 0) return;
            foreach (var header in headers.Where(h => h.Id == id))
            {
                if (!InternetAddressList.TryParse(header.Value, out var addresses))
                    throw new UnsupportedMime();
                target.AddRange(addresses);
            }
        }
        RestoreAddresses(HeaderId.From, message.From);
        RestoreAddresses(HeaderId.To, message.To);
        RestoreAddresses(HeaderId.Cc, message.Cc);
        RestoreAddresses(HeaderId.ReplyTo, message.ReplyTo);
        if (string.IsNullOrEmpty(message.Subject) && headers[HeaderId.Subject] is string subject)
            message.Subject = subject;
        if (string.IsNullOrEmpty(message.MessageId) && headers[HeaderId.MessageId] is string id)
            message.MessageId = MimeUtils.ParseMessageId(id) ?? throw new UnsupportedMime();
        if (string.IsNullOrEmpty(message.InReplyTo) && headers[HeaderId.InReplyTo] is string reply)
            message.InReplyTo = MimeUtils.ParseMessageId(reply) ?? throw new UnsupportedMime();
        if (message.References.Count == 0 && headers[HeaderId.References] is string references)
            foreach (var reference in MimeUtils.EnumerateReferences(references)) message.References.Add(reference);

        if (item.ClientSubmitTime is DateTime submitted) message.Date = Utc(submitted);
        else if (headers[HeaderId.Date] is string date)
        {
            if (!DateUtils.TryParse(date, out var parsed)) throw new UnsupportedMime();
            message.Date = parsed;
        }
        else if (item.MessageDeliveryTime is DateTime delivered) message.Date = Utc(delivered);
        else if (message.Date == DateTimeOffset.MinValue) throw new UnsupportedMime();
    }

    internal static byte[] Render(MapiMessage item, out long sent)
    {
        var headers = TransportHeaders(item);
        if (headers.Any(h => h.Id == HeaderId.ContentType && ProtectedType(h.Value)))
            throw new UnsupportedMime();
        using var raw = new LimitedStream();
        EmailMessage.FromMapi(item).ToMime().WriteTo(raw);
        raw.Position = 0;
        using var message = MimeMessage.Load(raw);
        // The converter creates random boundaries on every render. Base64 leaves
        // cannot contain a boundary delimiter, even for hostile text content.
        int sequence = 0;
        void Normalize(MimeEntity entity)
        {
            if (entity is Multipart multi)
            {
                multi.Boundary = $"=_pst_{item.NodeId:X8}_{sequence++:X8}";
                foreach (var child in multi) Normalize(child);
            }
            else if (entity is MimePart part) part.ContentTransferEncoding = ContentEncoding.Base64;
            else throw new UnsupportedMime();
        }
        Normalize(message.Body ?? throw new UnsupportedMime());
        RestoreEnvelope(item, message, headers);
        sent = message.Date.ToUnixTimeSeconds();
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        using var output = new LimitedStream();
        message.WriteTo(options, output);
        return output.ToArray();
    }

    private sealed class LimitedStream : MemoryStream
    {
        private void Check(int count)
        {
            if (Position + count > Limit) throw new UnsupportedMime();
        }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }
}
