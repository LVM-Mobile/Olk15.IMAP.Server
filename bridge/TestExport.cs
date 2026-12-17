public static class TestExport
{
    public static Stream Open()
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        var input = LiveFiles.OpenTestFile(Path.Combine(TestMailbox.Root, "archive.zip"));
        if (input.Length <= 512L * 1024 * 1024) return input;
        input.Dispose();
        throw new InvalidDataException("Test ZIP too large");
    }
}
