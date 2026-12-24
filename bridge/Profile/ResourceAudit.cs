using MimeKit;

namespace Olk15.Profile;

// Inventory only. A single record can contribute many resource observations,
// but only one first failure and at most one shadow outcome.
internal sealed class ResourceAudit(RecoveryInventory report)
{
    internal string? FirstMismatch { get; private set; }
    private bool inScope = true;

    // MimeKit may normalize duplicate parameters or treat an unreadable size
    // as absent. Cross-check a narrow decimal syntax for statistics only.
    private static bool ClearDeclaration(MimePart part, long? declared)
    {
        bool seen = false, disposition = false;
        foreach (var header in part.Headers)
        {
            if (header.Id != HeaderId.ContentDisposition) continue;
            if (disposition || header.RawValue.Length > 16384) return false;
            disposition = true;
            var raw = System.Text.Encoding.ASCII.GetString(header.RawValue).AsSpan();
            while (!raw.IsEmpty)
            {
                int end = ParameterEnd(raw);
                if (end < 0) return false;
                var field = raw[..end].Trim();
                raw = end == raw.Length ? default : raw[(end + 1)..];
                int equals = field.IndexOf('=');
                var name = equals < 0 ? field : field[..equals].Trim();
                if (name.StartsWith("size*", StringComparison.OrdinalIgnoreCase)) return false;
                if (!name.Equals("size", StringComparison.OrdinalIgnoreCase)) continue;
                if (seen || equals < 0) return false;
                seen = true;
                var value = field[(equals + 1)..].Trim();
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
                if (!long.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long size) || declared != size)
                    return false;
            }
        }
        return seen == declared.HasValue;
    }

    // A quoted filename may contain semicolons and escaped quotes.
    private static int ParameterEnd(ReadOnlySpan<char> text)
    {
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (quoted && text[i] == '\\') i++;
            else if (text[i] == '"') quoted = !quoted;
            else if (!quoted && text[i] == ';') return i;
        }
        return quoted ? -1 : text.Length;
    }

    internal void ObserveDetachedBody(MimeEntity body)
    {
        string shape = body switch
        {
            Multipart m when m.ContentType.IsMimeType("multipart", "alternative") => "Alternative",
            Multipart m when m.ContentType.IsMimeType("multipart", "related") => "Related",
            Multipart m when m.ContentType.IsMimeType("multipart", "mixed") => "Mixed",
            Multipart => "OtherMultipart",
            TextPart => "Text",
            _ => "Other"
        };
        report.DetachedBodyShapes.Increment(shape);
    }

    internal void Observe(MimePart part, long? declared, long length, string? mismatch, int? validated)
    {
        bool clear = ClearDeclaration(part, declared);
        inScope &= clear;
        report.NativeResourceSizes.Increment(ResourceBuckets.Key(
            part.ContentType.MediaType, validated.HasValue, clear ? declared : -1, length));
        if (mismatch == null) return;
        FirstMismatch ??= mismatch;
        inScope &= mismatch == "DeclaredLarger" && validated == length;
    }

    internal void Finish(string? blocker)
    {
        report.NativeSizeShadow.Increment(blocker != null ? "Blocked/" + blocker :
            inScope ? "NeedsIndependentEvidence" : "OutsideScope");
    }
}
