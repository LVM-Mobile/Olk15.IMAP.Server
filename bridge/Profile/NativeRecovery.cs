using System.Security.Cryptography;
using MimeKit;
using Olk15.Reader;
using Olk15.Reader.Internal;

namespace Olk15.Profile;

public static partial class ProfileRecovery
{
    private static RecoveryResult RecoverNative(Olk15Item source, MimeMessage message,
        ProfileRecord record, RecoveryResult result, bool reconstruct, ResourceAudit? audit)
    {
        if (message.Date == DateTimeOffset.MinValue || message.Headers.Count(h => h.Id == HeaderId.MessageId) != 1)
            throw new Rejected(RecoveryIssue.IdentityMismatch);
        NativeLeaf[] original;
        int resources;
        try
        {
            original = InspectNative(message.Body!, audit: audit).ToArray();
            ValidateResources(message.Body!);
            resources = original.Count(p => p.Resource);
            if (!original.Any(p => !p.Resource)) throw Unsupported("Native/NoBody");
            if ((record.HasAttachments == true && resources == 0) || result.ExpectedParts > resources)
                throw new Rejected(RecoveryIssue.MissingPart, "AttachmentCount");
            if (result.ExpectedParts is int count && count != resources)
                throw new Rejected(RecoveryIssue.Ambiguous);
        }
        catch (Exception ex) when (audit?.FirstMismatch != null && Classify(ex) is { } issue)
        {
            // Structure subreasons belong only to final UnsupportedStructure outcomes.
            audit.Finish(issue == RecoveryIssue.UnsupportedStructure ? nameof(RecoveryIssue.UnsupportedStructure)
                : (ex as Rejected)?.Detail ?? issue.ToString());
            throw new Rejected(RecoveryIssue.MissingPart, audit.FirstMismatch);
        }
        // Never allow an inventory-only observation to reach wire construction.
        if (audit?.FirstMismatch is { } mismatch)
        {
            audit.Finish(message.Body is Multipart ? null : "NotMultipart");
            throw new Rejected(RecoveryIssue.MissingPart, mismatch);
        }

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

    private readonly record struct NativeLeaf(bool Resource, string Type, string? Name, string? Id, string Hash);

    private static IEnumerable<NativeLeaf> InspectNative(MimeEntity entity, bool root = false,
        ResourceAudit? audit = null)
    {
        if (IsProtected(entity)) throw new Rejected(RecoveryIssue.ProtectedContent);
        if (entity is Multipart multi)
        {
            if (multi.Count == 0) throw Unsupported("Native/EmptyMultipart");
            if (multi.ContentType.MediaSubtype.ToLowerInvariant() is not ("mixed" or "alternative" or "related"))
                throw Unsupported("Native/MultipartSubtype");
            bool related = multi.ContentType.IsMimeType("multipart", "related");
            string? start = multi.ContentType.Parameters["start"]?.Trim('<', '>');
            if (related && start != null && multi.Count(child => child.ContentId == start) != 1)
                throw new Rejected(RecoveryIssue.Ambiguous);
            foreach (var child in multi)
            {
                bool isRoot = related && (start == null ? child == multi[0] : child.ContentId == start);
                foreach (var leaf in InspectNative(child, isRoot, audit)) yield return leaf;
            }
            yield break;
        }
        if (entity is not MimePart part) throw Unsupported("Native/" + EntityKind(entity));
        if (part.Content == null) throw Unsupported("Native/MissingContent");
        int? validated = part.ContentTransferEncoding == ContentEncoding.Base64 ? ValidateEncoding(part) : null;
        bool resource = part is not TextPart || part.IsAttachment || part.FileName != null || (!root && part.ContentId != null);
        string digest;
        if (resource)
        {
            using var input = part.Content.Open();
            long? declared = part.ContentDisposition?.Size;
            digest = HashResource(input, out long length);
            string? mismatch = declared is long size && size != length ? SizeFailure(size, length) : null;
            if (audit == null && mismatch != null) throw new Rejected(RecoveryIssue.MissingPart, mismatch);
            audit?.Observe(part, declared, length, mismatch, validated);
        }
        else
        {
            var text = ((TextPart)part).Text.ReplaceLineEndings("\n");
            if (text.Length == 0) throw new Rejected(RecoveryIssue.InvalidData);
            digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        }
        yield return new NativeLeaf(resource, part.ContentType.MimeType, part.FileName, part.ContentId, digest);
    }

    private static string HashResource(Stream input, out long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        length = 0;
        int n;
        while ((n = input.Read(buffer)) != 0)
        {
            length += n;
            hash.AppendData(buffer[..n]);
        }
        if (length == 0) throw new Rejected(RecoveryIssue.InvalidData);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
