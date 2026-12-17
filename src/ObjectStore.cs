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

public enum ObjectDeleteStatus
{
    Deleted,
    Missing,
    Rejected,
    Failed
}

public sealed record ObjectDelete(ObjectDeleteStatus Status, string? Detail);

/// <summary>
/// Versioned object storage. Reads and writes share one key layout:
/// <c>definitions/{key}.json</c>, <c>packages/{key}/{version}</c>,
/// <c>index/{key}/{version}.sha256</c>, <c>catalog/packages.json</c>,
/// <c>catalog/versions/{key}.json</c>, plus sealed
/// <c>history/packages/{key}/{version}</c> and
/// <c>history/index/{key}/{version}.sha256</c> after unregister.
/// </summary>
public interface IObjectStore
{
    Task<ObjectRead> ReadAsync(string objectKey, CancellationToken token = default);

    /// <summary>Creates the object only when it is absent. Must not replace existing bytes.</summary>
    Task<ObjectWrite> CreateAsync(string objectKey, byte[] content, string mediaType, CancellationToken token = default);

    /// <summary>Creates or replaces the object. Used for catalog documents.</summary>
    Task<ObjectWrite> PutAsync(string objectKey, byte[] content, string mediaType, CancellationToken token = default);

    /// <summary>Deletes the object when present.</summary>
    Task<ObjectDelete> DeleteAsync(string objectKey, CancellationToken token = default);
}
