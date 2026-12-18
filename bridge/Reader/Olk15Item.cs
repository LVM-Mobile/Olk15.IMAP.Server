using MimeKit;
using Olk15.Reader.Internal;

namespace Olk15.Reader;

/// <summary>One classic OLK15 file. No other files are opened and no links are followed.</summary>
public sealed class Olk15Item
{
    internal Olk15Item(Olk15Kind kind) => Kind = kind;

    /// <summary>Determines which fields and MIME operations are available.</summary>
    public Olk15Kind Kind { get; }

    /// <summary>Classic 20-byte block identifier as uppercase hex. Null for message records.</summary>
    public string? BlockId { get; internal init; }

    /// <summary>Local Outlook record identifier.</summary>
    public uint? RecordId { get; internal init; }

    /// <summary>Internet Message-ID, when present.</summary>
    public string? MessageId { get; internal init; }

    /// <summary>Cached transport header bytes. May be absent or incomplete.</summary>
    public ReadOnlyMemory<byte> TransportHeaders { get; internal init; }

    /// <summary>Cached subject.</summary>
    public string? Subject { get; internal init; }

    /// <summary>Complete cached HTML region, if found.</summary>
    public string? Html { get; internal init; }

    /// <summary>Outlook may truncate the preview.</summary>
    public string? Preview { get; internal init; }

    /// <summary>Null when the attachment list is absent.</summary>
    public int? AttachmentCount { get; internal init; }

    /// <summary>Nested cache entries in list order. Null entries are unreadable. Empty when absent or over 4096 entries.</summary>
    public IReadOnlyList<AttachmentDescriptor?> AttachmentDescriptors { get; internal init; } = [];

    /// <summary>iCalendar bytes with the original encoding and line breaks.</summary>
    public ReadOnlyMemory<byte> Calendar { get; internal init; }

    /// <summary>Unmodified bytes after a recognized source or attachment header.</summary>
    public ReadOnlyMemory<byte> MimePayload { get; internal init; }

    /// <summary>Reads one bounded file from the current position. Leaves the input open.</summary>
    public static Olk15Item Read(Stream source, int maxBytes = Olk15Message.DefaultLimit)
        => Olk15BinaryParser.Parse(BoundedStreamReader.Read(source, maxBytes));

    /// <summary>Reads one file asynchronously and leaves the stream open. Cancellation applies to reading.</summary>
    public static async Task<Olk15Item> ReadAsync(Stream source, int maxBytes = Olk15Message.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        var file = await BoundedStreamReader.ReadAsync(source, maxBytes, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Olk15BinaryParser.Parse(file);
    }

    /// <summary>Parses a message source. Pass false to attempt recovery. Dispose the returned message.</summary>
    public MimeMessage OpenMessage(bool requireClosingBoundary = true)
        => requireClosingBoundary
            ? MimePayloadParser.OpenMessage(PayloadFor(Olk15Kind.MessageSource))
            : RestoreMessage().Message;

    /// <summary>Reports suspect parts. Dispose the result after use.</summary>
    public Olk15Recovery RestoreMessage() => MimeRecovery.Restore(PayloadFor(Olk15Kind.MessageSource));

    /// <summary>The caller must dispose the returned MIME entity.</summary>
    public MimeEntity OpenAttachment() => MimePayloadParser.OpenAttachment(PayloadFor(Olk15Kind.Attachment));

    private ReadOnlyMemory<byte> PayloadFor(Olk15Kind expected) => Kind == expected
        ? MimePayload
        : throw new InvalidOperationException("Incorrect OLK15 block type.");
}
