namespace Olk15.Reader.Internal;

internal static class BoundedStreamReader
{
    internal const int DefaultLimit = 32 * 1024 * 1024;
    private const int BlockSize = 8192;

    internal static ReadOnlyMemory<byte> Read(Stream source, int maxBytes)
    {
        if (AllocateIfSeekable(source, maxBytes) is { } data)
        {
            source.ReadExactly(data);
            return data;
        }

        using var buffer = new MemoryStream();
        Span<byte> block = stackalloc byte[BlockSize];
        int read;
        while ((read = source.Read(block)) > 0)
            Append(buffer, block[..read], maxBytes);
        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    internal static async Task<ReadOnlyMemory<byte>> ReadAsync(Stream source, int maxBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (AllocateIfSeekable(source, maxBytes) is { } data)
        {
            await source.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            return data;
        }

        using var buffer = new MemoryStream();
        byte[] block = new byte[BlockSize];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await source.ReadAsync(block, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            Append(buffer, block.AsSpan(0, read), maxBytes);
        }
        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    private static byte[]? AllocateIfSeekable(Stream source, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        if (!source.CanSeek) return null;

        long remaining = source.Length - source.Position;
        if (remaining < 0 || remaining > maxBytes)
            throw new InvalidDataException("Invalid input length.");
        return new byte[(int)remaining];
    }

    private static void Append(MemoryStream buffer, ReadOnlySpan<byte> block, int maxBytes)
    {
        if (block.Length > maxBytes - buffer.Length)
            throw new InvalidDataException("Input exceeds the byte limit.");
        buffer.Write(block);
    }
}
