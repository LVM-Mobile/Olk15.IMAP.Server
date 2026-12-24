namespace Olk15.Profile;

internal static class ResourceBuckets
{
    private static readonly string[] Families = ["Image", "Audio", "Video", "Application", "Text"];

    internal static string Key(string mediaType, bool base64, long? declared, long actual)
    {
        string family = "Other";
        foreach (var known in Families)
        {
            if (!known.Equals(mediaType, StringComparison.OrdinalIgnoreCase)) continue;
            family = known;
            break;
        }

        string comparison = declared switch
        {
            null => "Absent/None",
            < 0 => "Invalid/None",
            long size when size > actual => "DeclaredLarger/" + Range(size - actual),
            long size when size < actual => "DeclaredSmaller/" + Range(actual - size),
            _ => "Equal/None"
        };
        return $"{family}/{(base64 ? "Base64" : "Other")}/{comparison}";
    }

    private static string Range(long difference) => difference switch
    {
        <= 64 => "1-64",
        <= 256 => "65-256",
        <= 512 => "257-512",
        <= 1024 => "513-1024",
        <= 2048 => "1025-2048",
        <= 4096 => "2049-4096",
        <= 8192 => "4097-8192",
        <= 65536 => "8193-65536",
        _ => "65537+"
    };
}
