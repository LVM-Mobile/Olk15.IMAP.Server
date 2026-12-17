using System.Buffers.Text;

namespace Olk15.Reader.Internal;

internal readonly record struct AlignmentChange(int Offset, int Shift);

internal static class MimeRealignment
{
    private const int EncodedLineLength = 76;
    private const int DecodedLineLength = EncodedLineLength / 4 * 3;
    private const int RequiredLineBreaks = 2;
    private const int RunLength = RequiredLineBreaks * (EncodedLineLength + 2);
    private const int TransitionWidth = 8;
    private const int MaxTransitionLines = 16;
    private const int MinMatchingLines = 4;
    private const byte Erasure = 0x7f;

    internal static byte[]? TryAlign(ReadOnlySpan<byte> raw, out List<AlignmentChange> transitions)
    {
        transitions = [];
        byte[]? copy = null;
        int shift = 0, run = 0;
        for (int i = 1; i < raw.Length; i++)
        {
            byte value = ReadAlignedByte(raw, i, shift);
            bool encoded = IsEncoded(value);
            if (!encoded && run >= RunLength && raw.Length - i >= RunLength + TransitionWidth)
            {
                int next = DetectShift(raw, i + TransitionWidth, shift);
                if (next != shift)
                {
                    copy ??= raw.ToArray();
                    transitions.Add(new(i, next));
                    shift = next;
                    value = ReadAlignedByte(raw, i, shift);
                }
            }

            run = encoded ? run + 1 : 0;
            if (copy != null) copy[i] = value;
        }
        return copy;
    }

    private static byte ReadAlignedByte(ReadOnlySpan<byte> raw, int i, int shift) =>
        (byte)(((raw[i - 1] << 8) | raw[i]) >> shift);

    private static bool IsEncoded(byte b) => char.IsAsciiLetterOrDigit((char)b) ||
        b is (byte)'+' or (byte)'/' or (byte)'\r' or (byte)'\n';

    private static int DetectShift(ReadOnlySpan<byte> raw, int offset, int current)
    {
        int found = -1;
        for (int shift = 0; shift < 8; shift += 2)
        {
            if (!IsWrappedBase64(raw, offset, shift)) continue;
            if (found >= 0) return current;
            found = shift;
        }
        return found < 0 ? current : found;
    }

    private static bool IsWrappedBase64(ReadOnlySpan<byte> raw, int offset, int shift)
    {
        int breaks = 0;
        for (int i = offset; i < offset + RunLength; i++)
        {
            byte value = ReadAlignedByte(raw, i, shift);
            if (!IsEncoded(value)) return false;
            if (value == '\r') breaks++;
        }
        return breaks == RequiredLineBreaks;
    }

    internal static ReplacementStatus? CheckCopy(ReadOnlySpan<byte> encoded, ReadOnlySpan<byte> candidate,
        int offset, List<AlignmentChange> transitions)
    {
        Span<byte> expected = stackalloc byte[EncodedLineLength];
        int matchingLines = 0, transitionLines = 0, index = 0;
        bool sawErasure = false;
        foreach (var range in encoded.Split((byte)'\n'))
        {
            var line = encoded[range].TrimEnd("\r"u8);
            if (line.IsEmpty) continue;
            if (candidate.IsEmpty) return ReplacementStatus.ContentMismatch;

            int count = Math.Min(DecodedLineLength, candidate.Length);
            Base64.EncodeToUtf8(candidate[..count], expected, out _, out int written);
            candidate = candidate[count..];

            int start = offset + range.Start.Value;
            while (index < transitions.Count && transitions[index].Offset < start) index++;
            int shift = index == 0 ? 0 : transitions[index - 1].Shift;
            if (index < transitions.Count && transitions[index].Offset < start + line.Length)
            {
                transitionLines++;
                var change = transitions[index];
                if (transitionLines > MaxTransitionLines) return ReplacementStatus.InsufficientEvidence;
                if (!MatchesTransition(line, expected[..written], change.Offset - start, shift, change.Shift))
                    return ReplacementStatus.ContentMismatch;
                continue;
            }

            int erasure = line.IndexOf(Erasure);
            if (erasure >= 0)
            {
                if (sawErasure || shift == 0 || written != line.Length || expected[erasure] == '=')
                    return ReplacementStatus.ContentMismatch;
                sawErasure = true;
                expected[erasure] = Erasure;
            }
            if (!MatchesLine(line, expected[..written], shift)) return ReplacementStatus.ContentMismatch;
            matchingLines++;
        }

        if (!candidate.IsEmpty) return ReplacementStatus.ContentMismatch;
        if (matchingLines < MinMatchingLines * Math.Max(1, transitionLines))
            return ReplacementStatus.InsufficientEvidence;
        return null;
    }

    private static bool MatchesTransition(ReadOnlySpan<byte> line, ReadOnlySpan<byte> expected,
        int column, int previousShift, int nextShift)
    {
        // Only the bytes immediately around a shift are uncertain.
        int prefix = Math.Max(0, column - TransitionWidth);
        int suffix = Math.Max(0, line.Length - column - TransitionWidth);
        return prefix + suffix <= expected.Length &&
            MatchesLine(line[..prefix], expected[..prefix], previousShift) &&
            MatchesLine(line[^suffix..], expected[^suffix..], nextShift);
    }

    private static bool MatchesLine(ReadOnlySpan<byte> line, ReadOnlySpan<byte> expected, int shift)
    {
        if (shift == 0) return line.SequenceEqual(expected);
        foreach (byte value in line)
        {
            if (expected.IsEmpty) return false;
            // CR/LF conversion in a six-bit shift can turn either + or 4+ into 7.
            if (shift == 6 && value == '7' && expected.StartsWith("4+"u8)) expected = expected[2..];
            else if (value == expected[0] || (shift == 6 && value == '7' && expected[0] == '+'))
                expected = expected[1..];
            else return false;
        }
        return expected.IsEmpty;
    }
}
