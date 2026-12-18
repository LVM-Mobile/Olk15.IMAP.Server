using System.Buffers.Binary;
using System.Text;

namespace Olk15.Reader;

/// <summary>Unverified cache metadata. NameOrId may resemble a Content-ID. Never use it to locate files.</summary>
public sealed record AttachmentDescriptor(string? BlockId, string? FileType, string? ContentType,
    string? FileName, string? NameOrId)
{
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    internal static AttachmentDescriptor? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return null;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count > (data.Length - 12) / 8) return null;
        int offset = 12 + (int)count * 8;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != offset ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != data.Length - offset) return null;
        string? block = null, type = null, mime = null, name = null, candidate = null;
        var seen = new HashSet<uint>();
        for (int i = 0; i < count; i++)
        {
            var entry = data[(12 + 8 * i)..];
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            if (size > data.Length - offset) return null;
            var raw = data.Slice(offset, (int)size);
            offset += raw.Length;
            if (tag is not (0x1400012c or 0x1e00013e or 0x1e00013f or 0x1f000134 or 0x1e000140)) continue;
            if (!seen.Add(tag) || size > 4096) return null;
            if (tag == 0x1400012c)
            {
                if (size != 20) return null;
                block = Convert.ToHexString(raw);
                continue;
            }
            if (size == 0) continue;
            if (tag == 0x1f000134)
            {
                try { name = Utf16.GetString(raw).TrimEnd('\0'); }
                catch (DecoderFallbackException) { return null; }
                continue;
            }
            if (!System.Text.Unicode.Utf8.IsValid(raw)) return null;
            string value = Encoding.UTF8.GetString(raw).TrimEnd('\0');
            if (tag == 0x1e00013e) type = value;
            else if (tag == 0x1e00013f) mime = value;
            else candidate = value;
        }
        return offset == data.Length ? new(block, type, mime, name, candidate) : null;
    }
}
