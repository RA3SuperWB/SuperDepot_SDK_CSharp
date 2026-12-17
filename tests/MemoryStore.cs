using SuperDepot;

sealed class MemoryStore : IObjectStore
{
    public readonly Dictionary<string, byte[]> Objects = new(StringComparer.Ordinal);
    public readonly List<string> Reads = new();
    public readonly List<string> Attempts = new();
    public readonly List<string> Puts = new();
    public readonly List<string> Deletes = new();
    public Func<string, ObjectWrite?>? Intercept;
    public bool FailDefinitionRead;
    public bool FailCatalogRead;

    public Task<ObjectRead> ReadAsync(string objectKey, CancellationToken token = default)
    {
        Reads.Add(objectKey);
        if (FailDefinitionRead && objectKey.StartsWith("definitions/", StringComparison.Ordinal))
            return Task.FromResult(new ObjectRead(ObjectReadStatus.Failed, null, "读取超时"));
        if (FailCatalogRead && objectKey.StartsWith("catalog/", StringComparison.Ordinal))
            return Task.FromResult(new ObjectRead(ObjectReadStatus.Failed, null, "读取超时"));
        if (!Objects.TryGetValue(objectKey, out var bytes))
            return Task.FromResult(new ObjectRead(ObjectReadStatus.Missing, null, null));
        return Task.FromResult(new ObjectRead(ObjectReadStatus.Found, bytes.ToArray(), null));
    }

    public Task<ObjectWrite> CreateAsync(string objectKey, byte[] content, string mediaType,
        CancellationToken token = default)
    {
        Attempts.Add(objectKey);
        var special = Intercept?.Invoke(objectKey);
        if (special != null) return Task.FromResult(special);
        if (Objects.ContainsKey(objectKey))
            return Task.FromResult(new ObjectWrite(ObjectWriteStatus.Exists, null));
        Objects[objectKey] = content.ToArray();
        return Task.FromResult(new ObjectWrite(ObjectWriteStatus.Created, null));
    }

    public Task<ObjectWrite> PutAsync(string objectKey, byte[] content, string mediaType,
        CancellationToken token = default)
    {
        Puts.Add(objectKey);
        Objects[objectKey] = content.ToArray();
        return Task.FromResult(new ObjectWrite(ObjectWriteStatus.Created, null));
    }

    public Task<ObjectDelete> DeleteAsync(string objectKey, CancellationToken token = default)
    {
        Deletes.Add(objectKey);
        if (!Objects.Remove(objectKey))
            return Task.FromResult(new ObjectDelete(ObjectDeleteStatus.Missing, null));
        return Task.FromResult(new ObjectDelete(ObjectDeleteStatus.Deleted, null));
    }
}
