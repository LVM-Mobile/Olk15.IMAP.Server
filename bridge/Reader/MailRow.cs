namespace Olk15.Reader;

/// <summary>Values as stored in the Mail table. Address lists and timestamps are unnormalized.</summary>
public sealed record MailRow(string? MessageId, string? Subject, string? Sender,
    string? To, string? Cc, long? Received, string? RelativePath)
{
    /// <summary>Redacts all mail metadata.</summary>
    public override string ToString() => "MailRow [redacted]";
}
