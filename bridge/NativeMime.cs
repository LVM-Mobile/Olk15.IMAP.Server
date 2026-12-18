using Olk15.Reader;

internal static class NativeMime
{
    internal static byte[] Wire(Olk15Item item)
    {
        var input = item.MimePayload.Span;
        if (input.Contains((byte)'\n') || input.IndexOf("\r\r"u8) < 0) return input.ToArray();
        var wire = new byte[input.Length + input.Count((byte)'\r')];
        var remaining = wire.AsSpan();
        int eol;
        while ((eol = input.IndexOf((byte)'\r')) >= 0)
        {
            input[..(eol+1)].CopyTo(remaining);
            remaining[eol+1]=(byte)'\n';
            remaining=remaining[(eol+2)..];
            input=input[(eol+1)..];
        }
        input.CopyTo(remaining);
        return wire;
    }
}
