using System.Security.Cryptography;
using MimeKit;
using Olk15.Reader;
using Olk15.Reader.Internal;

namespace Olk15.Profile;

public static partial class ProfileRecovery
{
    private static RecoveryResult RecoverNative(Olk15Item source, MimeMessage message,
        ProfileRecord record, RecoveryResult result, bool reconstruct)
    {
        if (message.Date == DateTimeOffset.MinValue || message.Headers.Count(h => h.Id == HeaderId.MessageId) != 1)
            throw new Rejected(RecoveryIssue.IdentityMismatch);
        var original = InspectNative(message.Body!).ToArray();
        ValidateResources(message.Body!);
        int resources = original.Count(p => p.Resource);
        if (!original.Any(p => !p.Resource)) throw new Rejected(RecoveryIssue.UnsupportedStructure);
        if ((record.HasAttachments == true && resources == 0) || result.ExpectedParts > resources)
            throw new Rejected(RecoveryIssue.MissingPart);
        if (result.ExpectedParts is int count && count != resources)
            throw new Rejected(RecoveryIssue.Ambiguous);

        ReadOnlyMemory<byte> wire = source.MimePayload;
        if (wire.Span.IndexOf("\r\r"u8) >= 0 && !wire.Span.Contains((byte)'\n'))
        {
            if (!reconstruct) throw new Rejected(RecoveryIssue.ReconstructionRequired);
            wire = NativeMime.Wire(source);
            result.Reconstructed = true;
        }
        if (result.Reconstructed || wire.Span.IndexOf("\r\r"u8) >= 0)
        {
            using var check = MimePayloadParser.Parse(MimePayloadParser.CreateParser(wire, wire));
            ValidateResources(check.Body!);
            if (check.MessageId != message.MessageId || check.Date != message.Date || check.Subject != message.Subject ||
                !original.SequenceEqual(InspectNative(check.Body!)))
                throw new Rejected(RecoveryIssue.Changed);
        }
        result.EmbeddedParts = resources;
        result.OutputSha256 = Convert.ToHexString(SHA256.HashData(wire.Span));
        result.Mime = wire;
        return result;
    }

    private static IEnumerable<(bool Resource, string Type, string? Name, string? Id, string Hash)>
        InspectNative(MimeEntity entity, bool root = false)
    {
        if (IsProtected(entity)) throw new Rejected(RecoveryIssue.ProtectedContent);
        if (entity is Multipart multi)
        {
            if (multi.Count == 0 || multi.ContentType.MediaSubtype.ToLowerInvariant() is not ("mixed" or "alternative" or "related"))
                throw new Rejected(RecoveryIssue.UnsupportedStructure);
            bool related = multi.ContentType.IsMimeType("multipart", "related");
            string? start = multi.ContentType.Parameters["start"]?.Trim('<', '>');
            if (related && start != null && multi.Count(child => child.ContentId == start) != 1)
                throw new Rejected(RecoveryIssue.Ambiguous);
            foreach (var child in multi)
            {
                bool isRoot = related && (start == null ? child == multi[0] : child.ContentId == start);
                foreach (var leaf in InspectNative(child, isRoot)) yield return leaf;
            }
            yield break;
        }
        if (entity is not MimePart { Content: not null } part)
            throw new Rejected(RecoveryIssue.UnsupportedStructure);
        if (part.ContentTransferEncoding == ContentEncoding.Base64) ValidateEncoding(part);
        bool resource = part is not TextPart || part.IsAttachment || part.FileName != null || (!root && part.ContentId != null);
        string digest;
        if (resource)
        {
            using var input = part.Content.Open();
            digest = HashResource(input, part.ContentDisposition?.Size);
        }
        else
        {
            var text = ((TextPart)part).Text.ReplaceLineEndings("\n");
            if (text.Length == 0) throw new Rejected(RecoveryIssue.InvalidData);
            digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        }
        yield return (resource, part.ContentType.MimeType, part.FileName, part.ContentId, digest);
    }

    private static string HashResource(Stream input, long? expected)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        long length = 0;
        int n;
        while ((n = input.Read(buffer)) != 0)
        {
            length += n;
            hash.AppendData(buffer[..n]);
        }
        if (length == 0) throw new Rejected(RecoveryIssue.InvalidData);
        if (expected.HasValue && expected != length)
            throw new Rejected(RecoveryIssue.MissingPart);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
