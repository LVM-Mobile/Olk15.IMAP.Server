using System.Text;

namespace Olk15.Reader.Internal;

internal static class HtmlExtractor
{
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    internal static string? Extract(ReadOnlySpan<byte> data)
    {
        int start = -1;
        int end = -1;
        for (int i = 0; i <= data.Length - 12; i++)
        {
            if (data[i] != '<' || data[i + 1] != 0) continue;
            var tail = data[i..];
            if (Matches(tail, "<html") && tail[11] == 0 &&
                (char)tail[10] is '>' or ' ' or '\t' or '\n' or '\r')
            {
                if (start >= 0 || end >= 0) return null;
                start = i;
            }
            else if (Matches(tail, "</html>"))
            {
                if (start < 0 || end >= 0 || (i - start) % 2 != 0) return null;
                end = i + 14;
            }
        }
        if (start < 0 || end < 0) return null;
        try
        {
            string html = Utf16.GetString(data[start..end]);
            int openEnd = html.IndexOf('>');
            return html.Contains('\0') || openEnd >= html.Length - 7 ? null : html;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool Matches(ReadOnlySpan<byte> bytes, string marker)
    {
        if (bytes.Length < marker.Length * 2) return false;
        for (int i = 0; i < marker.Length; i++)
        {
            if (bytes[2 * i + 1] != 0 ||
                char.ToLowerInvariant((char)bytes[2 * i]) != marker[i]) return false;
        }
        return true;
    }
}
