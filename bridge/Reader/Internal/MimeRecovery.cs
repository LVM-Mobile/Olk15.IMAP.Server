using MimeKit;
using static Olk15.Reader.Internal.MimePayloadParser;

namespace Olk15.Reader.Internal;

internal static class MimeRecovery
{
    internal static Olk15Recovery Restore(ReadOnlyMemory<byte> payload)
    {
        var input = Normalize(payload);
        var original = Parse(CreateParser(input, payload));
        try
        {
            if (original.Body is not Multipart multipart || HasClosingBoundary(input.Span, multipart.Boundary))
                return new(original, Olk15RecoveryStatus.Unchanged);

            if (!input.Equals(payload) && multipart.Boundary is { Length: > 0 } boundary &&
                MimeRealignment.TryAlign(payload.Span, out var changes) is { } aligned)
            {
                var repaired = TryReparse(aligned, payload, boundary, changes);
                if (repaired != null)
                {
                    original.Dispose();
                    return repaired;
                }
            }
            return new(original, Olk15RecoveryStatus.MissingBoundary);
        }
        catch
        {
            original.Dispose();
            throw;
        }
    }

    private static Olk15Recovery? TryReparse(byte[] aligned, ReadOnlyMemory<byte> original,
        string boundary, List<AlignmentChange> changes)
    {
        NormalizeLineEndings(aligned);
        if (!HasClosingBoundary(aligned, boundary)) return null;

        var parser = CreateParser(aligned, original);
        var parts = new List<(MimePart Part, int Start, int End)>();
        int covered = 0;
        bool hasShiftedNonBase64Part = false;
        parser.MimeEntityEnd += (_, args) =>
        {
            if (args.Entity is not MimePart part || args.EndOffset <= changes[0].Offset) return;
            if (part.ContentTransferEncoding != ContentEncoding.Base64)
            {
                if (covered > 0 && changes[covered - 1].Shift != 0) hasShiftedNonBase64Part = true;
                return;
            }
            int start = (int)args.HeadersEndOffset, end = (int)args.EndOffset;
            int firstChange = covered;
            while (covered < changes.Count && changes[covered].Offset >= start && changes[covered].Offset < end)
                covered++;
            if (firstChange != covered || (firstChange > 0 && changes[firstChange - 1].Shift != 0))
                parts.Add((part, start, end));
        };

        MimeMessage message;
        try { message = Parse(parser); }
        catch (FormatException) { return null; }
        if (hasShiftedNonBase64Part || covered != changes.Count ||
            message.Body is not Multipart outer || outer.Boundary != boundary)
        {
            message.Dispose();
            return null;
        }

        var result = new Olk15Recovery(message, Olk15RecoveryStatus.Realigned, aligned, changes);
        foreach (var (part, start, end) in parts) result.Track(part, start, end);
        return result;
    }
}
