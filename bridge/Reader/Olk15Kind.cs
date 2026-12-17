namespace Olk15.Reader;

/// <summary>Supported classic Outlook for Mac file types.</summary>
public enum Olk15Kind
{
    /// <summary>Cached message fields.</summary>
    Message,
    /// <summary>Original MIME message.</summary>
    MessageSource,
    /// <summary>Detached MIME entity.</summary>
    Attachment
}
