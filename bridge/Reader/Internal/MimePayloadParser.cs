using System.Runtime.InteropServices;
using System.Text;
using MimeKit;

namespace Olk15.Reader.Internal;

internal static class MimePayloadParser
{
    private const int MaxEntities = 4096;
    private const int MaxDepth = 32;

    internal static MimeMessage OpenMessage(ReadOnlyMemory<byte> payload)
    {
        var input = Normalize(payload);
        var message = Parse(CreateParser(input, payload));
        if (message.Body is not Multipart multipart || HasClosingBoundary(input.Span, multipart.Boundary))
            return message;

        message.Dispose();
        throw new InvalidDataException("Missing or misplaced multipart boundary.");
    }

    internal static MimeMessage Parse(MimeParser parser)
    {
        var message = parser.ParseMessage();
        if (message.Headers.Count > 0 && message.Body != null) return message;
        message.Dispose();
        throw new InvalidDataException("Incomplete message source.");
    }

    internal static MimeEntity OpenAttachment(ReadOnlyMemory<byte> payload)
    {
        var input = Normalize(payload);
        var parser = CreateParser(input, payload, detached: true);
        var entity = parser.ParseEntity();
        if (entity.Headers.Count > 0) return entity;
        entity.Dispose();
        throw new InvalidDataException("Missing attachment headers.");
    }

    private static MemoryStream OpenStream(ReadOnlyMemory<byte> bytes)
    {
        if (!MemoryMarshal.TryGetArray(bytes, out var segment))
            throw new InvalidOperationException("Missing MIME buffer.");
        return new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false);
    }

    internal static ReadOnlyMemory<byte> Normalize(ReadOnlyMemory<byte> payload)
    {
        // Replace CR in place so MimeKit offsets still refer to the original bytes.
        int separator = payload.Span.IndexOf("\r\r"u8);
        if (separator < 0 || payload.Span[..separator].Contains((byte)'\n')) return payload;
        byte[] copy = payload.ToArray();
        NormalizeLineEndings(copy);
        return copy;
    }

    internal static void NormalizeLineEndings(Span<byte> copy)
    {
        int i;
        while ((i = copy.IndexOf((byte)'\r')) >= 0)
        {
            if (i + 1 == copy.Length || copy[i + 1] != '\n') copy[i] = (byte)'\n';
            copy = copy[(i + 1)..];
        }
    }

    internal static MimeParser CreateParser(ReadOnlyMemory<byte> input,
        ReadOnlyMemory<byte> original, bool detached = false)
    {
        // Persistent parts need the backing stream after parsing.
        var parser = new MimeParser(OpenStream(input), persistent: true);
        int count = 0, depth = 0;
        parser.MimeEntityBegin += (_, _) =>
        {
            count++;
            depth++;
            if (count > MaxEntities || depth > MaxDepth)
                throw new InvalidDataException("MIME structure exceeds the reader limits.");
        };
        parser.MimeEntityEnd += (_, _) => depth--;
        if (input.Equals(original)) return parser;

        // MimeKit excludes the framing newline before a boundary from each part's range.
        parser.MimeEntityEnd += (_, args) =>
        {
            if (args.Entity is not MimePart part || part.Content is null) return;
            var encoding = part.ContentTransferEncoding;
            if (encoding is ContentEncoding.Base64 or ContentEncoding.QuotedPrintable) return;
            if (!detached && part is TextPart && encoding != ContentEncoding.Binary &&
                !part.IsAttachment) return;

            int start = (int)args.HeadersEndOffset;
            // In CR-only MIME the LF after CR CR is the first byte of the body.
            if (original.Span[..start].EndsWith("\r\r\n"u8)) start--;
            var body = original[start..(int)args.EndOffset];
            part.Content = new MimeContent(OpenStream(body), encoding);
        };
        return parser;
    }

    internal static bool HasClosingBoundary(ReadOnlySpan<byte> bytes, string? boundary)
    {
        if (string.IsNullOrEmpty(boundary)) return false;
        byte[] delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        bool inBody = false, opened = false;
        foreach (var range in bytes.Split((byte)'\n'))
        {
            var line = bytes[range];
            if (line.EndsWith("\r"u8)) line = line[..^1];
            if (!inBody)
            {
                inBody = line.IsEmpty;
                continue;
            }

            line = line.TrimEnd(" \t"u8);
            if (!line.StartsWith(delimiter)) continue;
            var suffix = line[delimiter.Length..];
            if (suffix.IsEmpty) opened = true;
            else if (suffix.SequenceEqual("--"u8)) return opened;
        }
        return false;
    }
}
