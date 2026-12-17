using MimeKit;
using Olk15.Reader.Internal;

namespace Olk15.Reader;

/// <summary>Describes outer MIME framing only. Attachment integrity requires separate checks.</summary>
public enum Olk15RecoveryStatus
{
    /// <summary>No framing repair was needed.</summary>
    Unchanged,
    /// <summary>The outer multipart delimiter could not be confirmed.</summary>
    MissingBoundary,
    /// <summary>Base64 alignment was restored. Check suspect parts before export.</summary>
    Realigned
}

/// <summary>Outcome of replacing a suspect MIME part.</summary>
public enum ReplacementStatus
{
    /// <summary>The supplied bytes replaced the part content.</summary>
    Replaced,
    /// <summary>The part is no longer in the message or is not awaiting replacement.</summary>
    UnknownPart,
    /// <summary>The supplied bytes disagree with the remaining Base64 data.</summary>
    ContentMismatch,
    /// <summary>Too little reliable data remains for comparison.</summary>
    InsufficientEvidence
}

/// <summary>Owns the recovered message. Dispose after reading or exporting the message.</summary>
public sealed class Olk15Recovery : IDisposable
{
    private readonly Dictionary<MimePart, Range> affected = new();
    private readonly ReadOnlyMemory<byte> input;
    private readonly List<AlignmentChange> transitions;

    internal Olk15Recovery(MimeMessage message, Olk15RecoveryStatus status,
        ReadOnlyMemory<byte> input = default, List<AlignmentChange>? transitions = null)
    {
        Message = message;
        Status = status;
        this.input = input;
        this.transitions = transitions ?? [];
    }

    /// <summary>Mutable message owned by this result.</summary>
    public MimeMessage Message { get; }

    /// <summary>Original recovery outcome, independent of later replacements.</summary>
    public Olk15RecoveryStatus Status { get; }

    /// <summary>Snapshot of realigned Base64 parts still awaiting verified copies.</summary>
    public IReadOnlyList<MimePart> SuspectParts => affected.Keys.ToArray();

    internal void Track(MimePart part, int start, int end) => affected.Add(part, start..end);

    /// <summary>Returns true only when the verified copy was applied.</summary>
    public bool TryReplace(MimePart part, ReadOnlySpan<byte> verifiedCopy, string? fileName = null)
        => Replace(part, verifiedCopy, fileName) == ReplacementStatus.Replaced;

    /// <summary>Checks surviving Base64 data before replacement. Verify the copy and name independently.</summary>
    public ReplacementStatus Replace(MimePart part, ReadOnlySpan<byte> verifiedCopy, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (!affected.TryGetValue(part, out var range) || !ContainsPart(part))
            return ReplacementStatus.UnknownPart;

        var failure = MimeRealignment.CheckCopy(input.Span[range], verifiedCopy, range.Start.Value, transitions);
        if (failure.HasValue) return failure.Value;

        if (fileName != null) part.FileName = fileName;
        part.Content = new MimeContent(new MemoryStream(verifiedCopy.ToArray(), writable: false));
        part.ContentTransferEncoding = ContentEncoding.Base64;
        if (part.ContentDisposition != null) part.ContentDisposition.Size = verifiedCopy.Length;
        affected.Remove(part);
        return ReplacementStatus.Replaced;
    }

    private bool ContainsPart(MimePart part)
    {
        using var iterator = new MimeIterator(Message);
        while (iterator.MoveNext())
            if (ReferenceEquals(iterator.Current, part)) return true;
        return false;
    }

    /// <inheritdoc/>
    public void Dispose() => Message.Dispose();
}
