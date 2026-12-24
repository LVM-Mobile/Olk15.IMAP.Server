using AngleSharp.Html.Parser;
using MimeKit;
using Olk15.Reader;
using System.Text.RegularExpressions;

namespace Olk15.Profile;

internal enum MissingResource { InlineImageCandidate, RegularAttachmentCandidate, Ambiguous }

internal sealed class HtmlResources
{
    private readonly HashSet<string> images = new(StringComparer.Ordinal);
    private readonly HashSet<string> other = new(StringComparer.Ordinal);
    private static readonly Regex CssUrl = new("""url\(\s*["']?([^"'\s)]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
    internal string? InvalidReason { get; private set; }
    internal bool Invalid => InvalidReason != null;

    internal static HtmlResources Parse(string html)
    {
        var result = new HtmlResources();
        if (html.Length > 4 * 1024 * 1024)
        {
            result.InvalidReason = "HtmlLengthLimit";
            return result;
        }
        if (html.AsSpan().Count('<') > 100_000)
        {
            result.InvalidReason = "HtmlMarkupLimit";
            return result;
        }
        using var document = new HtmlParser().ParseDocument(html);
        foreach (var element in document.All)
        {
            if (element.LocalName == "style") result.Css(element.TextContent);
            foreach (var attr in element.Attributes)
            {
                switch (attr.LocalName)
                {
                    case "style": result.Css(attr.Value); break;
                    case "srcset":
                        foreach (var entry in attr.Value.Split(',', StringSplitOptions.TrimEntries))
                            result.Add(entry.Split((char[]?)null, 2)[0], element.LocalName == "img");
                        break;
                    case "src": result.Add(attr.Value, element.LocalName is "img" or "image"); break;
                    case "background": case "poster": result.Add(attr.Value, true); break;
                    case "href": case "data": case "longdesc": result.Add(attr.Value, false); break;
                }
            }
        }
        return result;
    }

    private void Css(string css)
    {
        foreach (Match match in CssUrl.Matches(css)) Add(match.Groups[1].Value, false);
    }

    private void Add(string value, bool image)
    {
        value = value.Trim().Replace("\r", "").Replace("\n", "").Replace("\t", "");
        if (!value.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)) return;
        string id = Uri.UnescapeDataString(value[4..]);
        string? reason = id.Length switch
        {
            0 => "EmptyCid",
            > 1024 => "CidLengthLimit",
            _ when id.Any(char.IsControl) => "CidControl",
            _ when Ids.Count >= 4096 => "CidCountLimit",
            _ => null
        };
        if (reason != null)
        {
            InvalidReason ??= reason;
            return;
        }
        Ids.Add(id);
        (image ? images : other).Add(id);
    }

    internal bool IsImage(string id) => images.Contains(id);

    internal MissingResource Classify(AttachmentDescriptor descriptor, string? id)
    {
        if (Invalid || !ContentType.TryParse(descriptor.ContentType ?? "", out var type))
            return MissingResource.Ambiguous;
        if (id != null && images.Contains(id) && !other.Contains(id) &&
            type.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase))
            return MissingResource.InlineImageCandidate;
        if (string.IsNullOrWhiteSpace(descriptor.FileName) || type.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase)
            || id != null && Ids.Contains(id)) return MissingResource.Ambiguous;
        return MissingResource.RegularAttachmentCandidate;
    }
}

public static partial class ProfileRecovery
{
    private static void ValidateResources(MimeEntity body)
    {
        var parts = new Dictionary<string, MimePart?>(StringComparer.Ordinal);
        var bodies = new List<TextPart>();
        void Visit(MimeEntity entity)
        {
            if (entity is Multipart multi)
            {
                if (multi != body && multi.ContentType.IsMimeType("multipart", "related"))
                {
                    ValidateResources(multi);
                    return;
                }
                foreach (var child in multi) Visit(child);
            }
            else if (entity is MimePart part)
            {
                if (part.ContentId is { } id && !parts.TryAdd(id, part)) parts[id] = null;
                if (part is TextPart { IsHtml: true, IsAttachment: false } text) bodies.Add(text);
            }
        }
        Visit(body);
        foreach (var text in bodies)
        {
            var references = HtmlResources.Parse(text.Text);
            if (references.Invalid) throw Unsupported("Html/" + references.InvalidReason);
            foreach (string id in references.Ids)
            {
                if (!parts.TryGetValue(id, out var part)) throw new Rejected(RecoveryIssue.MissingPart, "InlineReference");
                if (part == null || part == text || references.IsImage(id) &&
                    !part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase))
                    throw new Rejected(RecoveryIssue.Ambiguous);
            }
        }
    }
}
