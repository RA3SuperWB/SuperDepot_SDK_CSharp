namespace SuperDepot;

public enum ObjectReadStatus
{
    Found,
    Missing,
    Failed
}

public sealed record ObjectRead(ObjectReadStatus Status, byte[]? Bytes, string? Detail);

public enum ObjectWriteStatus
{
    Created,
    Exists,
    Rejected,
    Failed
}

public sealed record ObjectWrite(ObjectWriteStatus Status, string? Detail);

/// <summary>
/// Versioned object storage. Reads and create-only writes share one key layout:
/// <c>definitions/{key}.json</c>, <c>packages/{key}/{version}</c>, <c>index/{key}/{version}.sha256</c>.
/// </summary>
public interface IObjectStore
{
    Task<ObjectRead> ReadAsync(string objectKey, CancellationToken token = default);

    /// <summary>Creates the object only when it is absent. Must not replace existing bytes.</summary>
    Task<ObjectWrite> CreateAsync(string objectKey, byte[] content, string mediaType, CancellationToken token = default);
}
