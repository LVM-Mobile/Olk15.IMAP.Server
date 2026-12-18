using System.Buffers.Binary;
using System.Text;

namespace Olk15.Reader.Internal;

internal static class Olk15BinaryParser
{
    internal const int HeaderSize = 40;
    private const int TypeOffset = 8;
    private const int IdOffset = 12;
    private const int ClassOffset = 16;
    private const int TagOffset = 32;
    private const uint Signature = 0x0dd0;
    private const uint Version = 0x7f01;
    private const uint RecordType = 1;
    private const uint BlockType = 2;
    private const uint MailClass = 3;
    private const int DirectoryHeaderSize = 12;
    private const int EntrySize = 8;

    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal delegate void ObserveField(uint tag, ReadOnlySpan<byte> value);

    internal static Olk15Item Parse(ReadOnlyMemory<byte> file, ObserveField? observe = null)
    {
        var bytes = file.Span;
        var kind = ReadKind(bytes) ?? throw new InvalidDataException("Invalid or unsupported OLK15 header.");
        if (kind == Olk15Kind.Message)
            return ReadFields(ReadUInt32(bytes, IdOffset), bytes[HeaderSize..], observe);
        if (bytes.Length == HeaderSize) throw new InvalidDataException("Empty OLK15 block.");

        return new Olk15Item(kind)
        {
            BlockId = BlockId(bytes),
            MimePayload = file[HeaderSize..]
        };
    }

    internal static string BlockId(ReadOnlySpan<byte> header) =>
        Convert.ToHexString(header[IdOffset..TagOffset]);

    internal static Olk15Kind? ReadKind(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize || ReadUInt32(header, 0) != Signature ||
            ReadUInt32(header, 4) != Version) return null;

        uint type = ReadUInt32(header, TypeOffset);
        if (type == RecordType && ReadUInt32(header, ClassOffset) == MailClass) return Olk15Kind.Message;
        if (type != BlockType || ReadUInt32(header, IdOffset) != MailClass) return null;

        var tag = header.Slice(TagOffset, 4);
        if (tag.SequenceEqual("crSM"u8)) return Olk15Kind.MessageSource;
        if (tag.SequenceEqual("cttA"u8)) return Olk15Kind.Attachment;
        return null;
    }

    private static Olk15Item ReadFields(uint recordId, ReadOnlySpan<byte> table, ObserveField? observe)
    {
        if (table.Length < DirectoryHeaderSize) throw new InvalidDataException("Missing field directory.");
        uint count = ReadUInt32(table, 0);
        uint directorySize = ReadUInt32(table, 4);
        if (count > (table.Length - DirectoryHeaderSize) / EntrySize ||
            directorySize != DirectoryHeaderSize + count * EntrySize ||
            ReadUInt32(table, 8) != table.Length - directorySize)
            throw new InvalidDataException("Invalid field directory size.");

        var payload = table[(int)directorySize..];
        string? messageId = null, subject = null, html = null, preview = null;
        ReadOnlyMemory<byte> calendar = default, headers = default;
        int? attachmentCount = null;
        List<AttachmentDescriptor?> descriptors = [];
        var seen = new HashSet<Olk15Field>();
        for (int i = 0; i < count; i++)
        {
            int offset = DirectoryHeaderSize + i * EntrySize;
            var tag = (Olk15Field)ReadUInt32(table, offset);
            uint size = ReadUInt32(table, offset + sizeof(uint));
            if (size > payload.Length) throw new InvalidDataException("Truncated field.");
            var field = payload[..(int)size];
            payload = payload[(int)size..];
            observe?.Invoke((uint)tag, field);
            if (!Enum.IsDefined(tag)) continue;
            if (!seen.Add(tag)) throw new InvalidDataException("Duplicate message field.");
            if (field.IsEmpty) continue;

            switch (tag)
            {
                case Olk15Field.MessageId: messageId = Decode(field, Utf8); break;
                case Olk15Field.TransportHeaders: headers = field.ToArray(); break;
                case Olk15Field.Subject: subject = Decode(field, Utf16); break;
                case Olk15Field.Html: html = HtmlExtractor.Extract(field); break;
                case Olk15Field.Preview: preview = Decode(field, Utf16); break;
                case Olk15Field.Calendar:
                    if (!field.StartsWith("BEGIN:VCALENDAR"u8) ||
                        !field.TrimEnd("\r\n"u8).EndsWith("END:VCALENDAR"u8))
                        throw new InvalidDataException("Invalid calendar envelope.");
                    calendar = field.ToArray();
                    break;
                case Olk15Field.AttachmentList:
                    attachmentCount = VisitAttachments(field, field.Length >= 4 && ReadUInt32(field, 0) <= 4096
                        ? raw => descriptors.Add(AttachmentDescriptor.Parse(raw)) : null);
                    break;
            }
        }
        if (!payload.IsEmpty) throw new InvalidDataException("Unclaimed field data.");

        return new Olk15Item(Olk15Kind.Message)
        {
            RecordId = recordId,
            MessageId = messageId,
            Subject = subject,
            Html = html,
            Preview = preview,
            Calendar = calendar,
            TransportHeaders = headers,
            AttachmentDescriptors = descriptors.AsReadOnly(),
            AttachmentCount = attachmentCount
        };
    }

    internal static int VisitAttachments(ReadOnlySpan<byte> field, Action<ReadOnlySpan<byte>>? visit = null)
    {
        if (field.Length < 4 || ReadUInt32(field, 0) > (field.Length - 4) / 2)
            throw new InvalidDataException("Invalid attachment directory.");
        int count = (int)ReadUInt32(field, 0);
        int remaining = field.Length - 4 - 2 * count;
        for (int i = 0; i < count; i++)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(field[(4 + 2 * i)..]);
            if (length == 0 || length > remaining) throw new InvalidDataException("Invalid attachment size.");
            visit?.Invoke(field.Slice(field.Length - remaining, length));
            remaining -= length;
        }
        if (remaining != 0) throw new InvalidDataException("Unclaimed attachment data.");
        return count;
    }

    private static string Decode(ReadOnlySpan<byte> field, Encoding encoding)
    {
        try { return encoding.GetString(field); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid field encoding.", ex); }
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
}
