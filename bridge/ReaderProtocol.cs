internal interface IMailbox
{
    Task<byte[]> IndexAsync();
    ValueTask<ReadOnlyMemory<byte>> FetchAsync(uint validity, uint uid);
}

internal interface ILiveMailbox : IMailbox
{
    uint Validity { get; }
    bool Degraded { get; }
    string Diagnostics();
    string Status();
    void Schedule(uint? foregroundUid);
    ReadOnlyMemory<byte> FailureFrame { get; }
    ReadOnlyMemory<byte> FailureDetails { get; }
}

internal sealed record Descriptor(uint Uid, long Arrived, long Sent, string Digest, int Size, string Folder)
{
    public string State => Digest.Length == 0 ? "unresolved" : "verified";
}
internal sealed record Generation(uint Validity, uint Next, Descriptor[] Items)
{
    public int Version => 2;
    public bool Conditional => true;
    public bool FailureDetails { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HealthV1 { get; init; }
}
