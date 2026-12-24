using System.Buffers.Binary;
using System.Security.Cryptography;
using MimeKit;
using Olk15.Reader;
using Olk15.Reader.Internal;

namespace Olk15.Profile;

public enum RecoveryIssue
{
    None, Ambiguous, MissingFile, UnsafePath, NoSource, UnknownExpectation, MissingPart,
    UnsupportedStructure, ProtectedContent, IdentityMismatch, InvalidData, Inaccessible,
    LimitExceeded, Changed, ReconstructionRequired
}

public sealed record FileEvidence(Olk15Kind Kind, RecoveryIssue Issue, string? Sha256);

public sealed class RecoveryResult
{
    internal RecoveryResult(RecoveryIssue issue, string? detail = null) => SetIssue(issue, detail);

    internal void SetIssue(RecoveryIssue issue, string? detail)
    {
        Issue = issue;
        StructureReason = issue == RecoveryIssue.UnsupportedStructure ? detail : null;
        FailureDetail = issue == RecoveryIssue.UnsupportedStructure ? null : detail;
    }

    /// <summary>Optional fixed diagnostic label for the first failed part check.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FailureDetail { get; private set; }
    /// <summary>Fixed first-rejection label for unsupported message structures only.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? StructureReason { get; private set; }
    public RecoveryIssue Issue { get; private set; }
    public int? ExpectedParts { get; internal set; }
    public int EmbeddedParts { get; internal set; }
    public int DetachedParts { get; internal set; }
    internal bool CatalogEnvelope { get; init; }
    internal DateTimeOffset CacheDate { get; init; }
    public bool Reconstructed { get; internal set; }
    public string? Revision { get; internal set; }
    public string? OutputSha256 { get; internal set; }
    public ReadOnlyMemory<byte> Mime { get; internal set; }
}

/// <summary>Reads only trusted, static offline trees. Never use against a changing directory.</summary>
public static partial class ProfileRecovery
{
    private sealed class Rejected(RecoveryIssue issue, string? detail = null) : Exception
    {
        public RecoveryIssue Issue => issue;
        public string? Detail => detail;
    }

    private static Rejected Unsupported(string reason) =>
        new(RecoveryIssue.UnsupportedStructure, reason);

    private static string EntityKind(MimeEntity? entity) => entity switch
    {
        MessagePart => "NestedMessage",
        Multipart => "Multipart",
        _ => "OtherEntity"
    };

    private static string EncodingKind(ContentEncoding encoding) =>
        encoding == ContentEncoding.QuotedPrintable ? "QuotedPrintable" : "Other";

    private const int AggregateLimit = 64 * 1024 * 1024;

    /// <summary>Inspect every linked file independently, even when other required files are absent.
    /// A successful parse does not establish logical completeness.</summary>
    public static IEnumerable<FileEvidence> InspectFiles(string dataRoot, ProfileRecord record,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (record.Ambiguous) throw new InvalidDataException("Ambiguous ownership.");
        if (record.CachePath != null) yield return InspectFile(dataRoot, record.CachePath, Olk15Kind.Message, record, token);
        foreach (var file in record.Files)
        {
            token.ThrowIfCancellationRequested();
            yield return InspectFile(dataRoot, file.Path, file.Kind, record, token, file.BlockId);
        }
    }

    private static FileEvidence InspectFile(string root, string relative, Olk15Kind kind,
        ProfileRecord record, CancellationToken token, string? blockId = null)
    {
        try
        {
            using var input = File.OpenRead(Resolve(root, relative, kind));
            if (input.Length > Olk15Message.DefaultLimit) return new(kind, RecoveryIssue.LimitExceeded, null);
            var item = Olk15Item.Read(input);
            if (item.Kind != kind || (blockId is { Length: 40 } && item.BlockId != blockId))
                return new(kind, RecoveryIssue.IdentityMismatch, null);
            if (kind == Olk15Kind.Message)
                return new(kind, item.RecordId == record.RecordId ? RecoveryIssue.None : RecoveryIssue.IdentityMismatch, null);
            if (kind == Olk15Kind.MessageSource)
            {
                using var mail = item.OpenMessage();
                if (record.InternetId != null && !Matches(record.InternetId, mail.MessageId ?? ""))
                    return new(kind, RecoveryIssue.IdentityMismatch, null);
                return new(kind, RecoveryIssue.None, Convert.ToHexString(SHA256.HashData(item.MimePayload.Span)));
            }
            using var entity = item.OpenAttachment();
            if (entity is not MimePart part || part.Content == null) return new(kind, RecoveryIssue.UnsupportedStructure, null);
            if (part.ContentTransferEncoding == ContentEncoding.Base64) ValidateEncoding(part);
            token.ThrowIfCancellationRequested();
            using var decoded = part.Content.Open();
            return new(kind, RecoveryIssue.None, Convert.ToHexString(SHA256.HashData(decoded)));
        }
        catch (Exception e) when (Classify(e) is { } issue) { return new(kind, issue, null); }
    }

    private static RecoveryIssue? Classify(Exception error) => error switch
    {
        Rejected e => e.Issue,
        FileNotFoundException or DirectoryNotFoundException => RecoveryIssue.MissingFile,
        UnauthorizedAccessException or IOException => RecoveryIssue.Inaccessible,
        InvalidDataException or FormatException or ArgumentException => RecoveryIssue.InvalidData,
        _ => null
    };

    public static RecoveryResult ReadOffline(string dataRoot, ProfileRecord record,
        bool allowReconstruction = false, string? expectedRevision = null, CancellationToken token = default)
        => Recover(dataRoot, record, allowReconstruction, expectedRevision, token, File.OpenRead);

    internal static RecoveryResult Recover(string dataRoot, ProfileRecord record, bool allowReconstruction,
        string? expectedRevision, CancellationToken token, Func<string,FileStream> open, bool live = false,
        Func<AttachmentIndex>? onMissingAttachment = null, ResourceAudit? audit = null)
    {
        token.ThrowIfCancellationRequested();
        var result = new RecoveryResult(RecoveryIssue.None);
        if (record.Ambiguous) return new(RecoveryIssue.Ambiguous);
        if (record.CachePath == null) return new(RecoveryIssue.MissingFile);
        if (record.Files.Count > 4096) return new(RecoveryIssue.LimitExceeded);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remaining = AggregateLimit;
        void Append(ReadOnlySpan<byte> bytes)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }

        Olk15Item Load(string relative, Olk15Kind kind, string? blockId = null)
        {
            token.ThrowIfCancellationRequested();
            string path = Resolve(dataRoot, relative, kind);
            if (!visited.Add(path)) throw new Rejected(RecoveryIssue.Ambiguous);
            using var stream = open(path);
            if (stream.Length > Math.Min(remaining, Olk15Message.DefaultLimit))
                throw new Rejected(RecoveryIssue.LimitExceeded);
            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            remaining -= bytes.Length;
            Append(System.Text.Encoding.UTF8.GetBytes(relative));
            Append(bytes);
            var item = Olk15BinaryParser.Parse(bytes);
            if (item.Kind != kind) throw new Rejected(RecoveryIssue.IdentityMismatch);
            return item;
        }

        var detached = new List<MimePart>();
        try
        {
            Append(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{record.AccountId}/{record.FolderId}/{record.RecordId}/{record.HasAttachments}/{record.InternetId}")));
            if (live && record.PartiallyDownloaded == true) throw new Rejected(RecoveryIssue.UnknownExpectation);
            bool native = live && record.NativeSources == 1 && record.Files.Count == 1 &&
                record.Files[0].BlockId.Length == 40 && record.PartiallyDownloaded == false &&
                record.HasAttachments.HasValue && !string.IsNullOrWhiteSpace(record.InternetId);
            Olk15Item? cache = null;
            try { cache = Load(record.CachePath, Olk15Kind.Message); }
            catch (Exception e) when (native && e is FileNotFoundException or DirectoryNotFoundException)
            {
                Append("no-cache"u8);
            }
            if (cache != null && cache.RecordId != record.RecordId) throw new Rejected(RecoveryIssue.IdentityMismatch);
            result.ExpectedParts = cache?.AttachmentCount;
            Olk15Item? source = null;
            foreach (var file in record.Files)
            {
                Append(System.Text.Encoding.ASCII.GetBytes(file.BlockId));
                var item = Load(file.Path, file.Kind, file.BlockId);
                if (file.BlockId.Length == 40 && item.BlockId != file.BlockId)
                    throw new Rejected(RecoveryIssue.IdentityMismatch);
                if (file.Kind == Olk15Kind.MessageSource) source = item;
                else
                {
                    var entity = item.OpenAttachment();
                    if (entity is not MimePart part)
                    {
                        entity.Dispose();
                        throw Unsupported("Detached/" + EntityKind(entity));
                    }
                    detached.Add(part);
                    ValidateAttachment(part, "Detached/");
                    result.DetachedParts++;
                }
            }
            result.Revision = Convert.ToHexString(hash.GetHashAndReset());
            if (expectedRevision != null && result.Revision != expectedRevision)
                throw new Rejected(RecoveryIssue.Changed);
            if (source == null) throw new Rejected(RecoveryIssue.NoSource);
            using var message = source.OpenMessage();
            if (string.IsNullOrWhiteSpace(message.MessageId) ||
                !Matches(record.InternetId, message.MessageId) || !Matches(cache?.MessageId, message.MessageId) ||
                (string.IsNullOrWhiteSpace(record.InternetId) && string.IsNullOrWhiteSpace(cache?.MessageId)))
                throw new Rejected(RecoveryIssue.IdentityMismatch);
            if (message.Headers.Contains("DKIM-Signature") || IsProtected(message.Body!))
                throw new Rejected(RecoveryIssue.ProtectedContent);

            if (native)
                return RecoverNative(source, message, record, result, allowReconstruction, audit);

            if (detached.Count > 0) audit?.ObserveDetachedBody(message.Body!);
            var embedded = Inspect(message);
            ValidateResources(message.Body!);
            result.EmbeddedParts = embedded.Count;
            if (cache?.AttachmentCount is not int count) throw new Rejected(RecoveryIssue.UnknownExpectation);
            if (record.HasAttachments is bool flag && flag != (count > 0))
                throw new Rejected(RecoveryIssue.Ambiguous);
            if (embedded.Count + detached.Count < count) throw new Rejected(RecoveryIssue.MissingPart, "AttachmentCount");
            // Without a proven logical part key we cannot pair copies or infer positions.
            if (embedded.Count + detached.Count != count || (embedded.Count > 0 && detached.Count > 0))
                throw new Rejected(RecoveryIssue.Ambiguous);

            ReadOnlyMemory<byte> output = source.MimePayload;
            if (detached.Count > 0)
            {
                if (message.Body is not TextPart) throw Unsupported("Strict/DetachedWithNonTextBody");
                if (!allowReconstruction) throw new Rejected(RecoveryIssue.ReconstructionRequired);
                output = Rebuild(message, detached, result.Revision, token);
                result.Reconstructed = true;
            }
            token.ThrowIfCancellationRequested();
            result.OutputSha256 = Convert.ToHexString(SHA256.HashData(output.Span));
            result.Mime = output;
        }
        catch (Exception e) when (Classify(e) is { } issue)
        {
            result.SetIssue(issue, (e as Rejected)?.Detail);
        }
        finally
        {
            foreach (var part in detached) part.Dispose();
        }
        return result;
    }

    private static bool Matches(string? stored, string actual) =>
        string.IsNullOrWhiteSpace(stored) || stored.Trim().Trim('<', '>') == actual;

    private static bool IsProtected(MimeEntity entity) =>
        entity.ContentType.MimeType.ToLowerInvariant() is "multipart/signed" or "multipart/encrypted"
            or "application/pkcs7-mime" or "application/x-pkcs7-mime" or "application/pgp-encrypted"
            or "application/pgp-signature" or "application/pkcs7-signature";

    private static List<MimePart> Inspect(MimeMessage message)
    {
        List<MimePart> parts = [];
        MimeEntity? body = message.Body;
        if (body is Multipart mixed && mixed.ContentType.IsMimeType("multipart", "mixed") && mixed.Count > 0)
        {
            body = mixed[0];
            foreach (var entity in mixed.Skip(1))
            {
                if (entity is not MimePart part) throw Unsupported("Embedded/" + EntityKind(entity));
                ValidateAttachment(part, "Embedded/");
                parts.Add(part);
            }
        }
        if (body is not TextPart text) throw Unsupported("Strict/Body" + EntityKind(body));
        if (text.IsAttachment) throw Unsupported("Strict/BodyIsAttachment");
        if (!text.IsPlain && !text.IsHtml) throw Unsupported("Strict/BodyMediaType");
        if (text.Content?.Stream is not { Length: > 0 }) throw Unsupported("Strict/EmptyBody");
        if (text.ContentTransferEncoding == ContentEncoding.Base64) ValidateEncoding(text);
        else if (text.ContentTransferEncoding is not (ContentEncoding.Default or ContentEncoding.SevenBit
            or ContentEncoding.EightBit))
            throw Unsupported("Strict/BodyEncoding/" + EncodingKind(text.ContentTransferEncoding));
        return parts;
    }

    private static void ValidateAttachment(MimePart part, string path)
    {
        if (IsProtected(part)) throw new Rejected(RecoveryIssue.ProtectedContent);
        if (!part.IsAttachment) throw Unsupported(path + "MissingDisposition");
        if (part.ContentId != null) throw Unsupported(path + "AttachmentCid");
        if (string.IsNullOrEmpty(part.FileName)) throw Unsupported(path + "MissingFilename");
        if (part.Content == null) throw Unsupported(path + "MissingContent");
        if (part.ContentTransferEncoding != ContentEncoding.Base64)
            throw Unsupported(path + "Encoding/" + EncodingKind(part.ContentTransferEncoding));
        int length = ValidateEncoding(part);
        if (part.ContentDisposition?.Size is long expected && expected != length)
            throw new Rejected(RecoveryIssue.InvalidData, SizeFailure(expected, length));
    }

    private static string SizeFailure(long declared, long actual) =>
        declared < 0 ? "InvalidSize" : declared > actual ? "DeclaredLarger" : "DeclaredSmaller";

    // MimeKit intentionally tolerates malformed transfer data. Reject it before export.
    private static int ValidateEncoding(MimePart part)
    {
        var stream = part.Content?.Stream ?? throw new Rejected(RecoveryIssue.InvalidData);
        stream.Position = 0;
        var raw = new byte[checked((int)stream.Length)];
        stream.ReadExactly(raw);
        stream.Position = 0;
        int length = 0;
        foreach (byte value in raw)
            if (value is not (9 or 10 or 13 or 32)) raw[length++] = value;
        if (length == 0 || !System.Buffers.Text.Base64.IsValid(raw.AsSpan(0, length), out int decoded))
            throw new Rejected(RecoveryIssue.InvalidData, "InvalidBase64");
        return decoded;
    }

    private static byte[] Rebuild(MimeMessage message, List<MimePart> detached, string revision,
        CancellationToken token)
    {
        var text = (TextPart)message.Body!;
        string original = text.Text;
        var mixed = new Multipart("mixed") { Boundary = "=_olk15_" + revision[..40] };
        mixed.Add(text);
        foreach (var part in detached) mixed.Add(part);
        message.Body = mixed;
        using var output = new LimitedOutput();
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(options, output, token);
        output.Position = 0;
        using var check = MimeMessage.Load(output, token);
        var parts = Inspect(check);
        ValidateResources(check.Body!);
        if (check.MessageId != message.MessageId || parts.Count != detached.Count ||
            ((TextPart)((Multipart)check.Body!)[0]).Text.ReplaceLineEndings() != original.ReplaceLineEndings())
            throw new Rejected(RecoveryIssue.InvalidData);
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].FileName != detached[i].FileName ||
                parts[i].ContentType.MimeType != detached[i].ContentType.MimeType ||
                !Digest(parts[i]).SequenceEqual(Digest(detached[i])))
                throw new Rejected(RecoveryIssue.InvalidData);
        }
        return output.ToArray();

        byte[] Digest(MimePart part)
        {
            using var digest = SHA256.Create();
            using var input = part.Content!.Open();
            return digest.ComputeHash(input);
        }
    }

    private sealed class LimitedOutput : MemoryStream
    {
        private void Check(int count)
        {
            if (Position + count > AggregateLimit) throw new Rejected(RecoveryIssue.LimitExceeded);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }
    }

    internal static string? CandidatePath(string root, string relative, Olk15Kind kind)
    {
        try { return Resolve(root, relative, kind); }
        catch (Exception e) when (Classify(e) != null) { return null; }
    }

    private static string Resolve(string root, string relative, Olk15Kind kind)
    {
        string[] segments = relative.Split('/');
        var (directory, extension) = kind switch
        {
            Olk15Kind.Message => ("Messages", ".olk15Message"),
            Olk15Kind.MessageSource => ("Message Sources", ".olk15MsgSource"),
            _ => ("Message Attachments", ".olk15MsgAttachment")
        };
        if (segments.Length < 2 || Uri.UnescapeDataString(segments[0]) != directory ||
            !relative.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new Rejected(RecoveryIssue.UnsafePath);
        string path = Path.GetFullPath(root);
        foreach (string segment in segments)
        {
            string name = Uri.UnescapeDataString(segment);
            if (name is "" or "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
                name.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
                throw new Rejected(RecoveryIssue.UnsafePath);
            path = Path.Combine(path, name);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new Rejected(RecoveryIssue.UnsafePath);
        }
        return path;
    }
}
