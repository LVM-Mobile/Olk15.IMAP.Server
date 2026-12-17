namespace Olk15.Reader.Internal;

internal enum Olk15Field : uint
{
    MessageId = 0x1e000002,
    TransportHeaders = 0x1e000004,
    Subject = 0x1f000001,
    Html = 0x1f00001e,
    Preview = 0x1f000027,
    Calendar = 0x1e000023,
    AttachmentList = 0x0d000021
}
