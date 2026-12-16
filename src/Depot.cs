using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace SuperDepot;

public record ValidationError(string Code, string? Path, string Reason);
public record ValidationResult(IReadOnlyList<ValidationError> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

public interface IPackageStore
{
    Task<byte[]> DownloadAsync(string key, CancellationToken token = default);
    Task UploadAsync(string key, byte[] package, CancellationToken token = default);
    Task UpdateIndexAsync(string key, string sha256, CancellationToken token = default);
}

public static class Depot
{
    const string Manifest = "superdepot.json";
    const int MaxBytes = 128 * 1024 * 1024;

    public static ValidationResult Validate(byte[] package, string? sha256 = null) =>
        Inspect(package, sha256, out _);

    public static async Task<ValidationResult> PublishAsync(IPackageStore store, string key,
        byte[] package, CancellationToken token = default)
    {
        var snapshot = package.ToArray();
        var result = Validate(snapshot);
        if (!result.IsValid) return result;
        byte[] stored;
        try
        {
            stored = PackageCodec.ToStoredPackage(snapshot);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            return Fail("INVALID_ARCHIVE", null, "无法用 LZMA 打包");
        }
        var digest = Convert.ToHexString(SHA256.HashData(stored));
        await store.UploadAsync(key, stored, token);
        await store.UpdateIndexAsync(key, digest, token);
        return result;
    }

    public static async Task<ValidationResult> DownloadAndImportAsync(IPackageStore store,
        string key, string destination, string? sha256 = null, CancellationToken token = default)
    {
        var package = await store.DownloadAsync(key, token);
        token.ThrowIfCancellationRequested();
        return Import(package, destination, sha256);
    }

    static ValidationResult Fail(string code, string? path, string reason) =>
        new(new[] { new ValidationError(code, path, reason) });

    static bool Safe(string path) => path.Split('/').All(part =>
        part is not ("" or "." or "..") && part.IndexOfAny(new[] { '\\', ':', '\0' }) < 0);

    static ValidationResult Inspect(byte[] package, string? digest, out Dictionary<string, byte[]> lua)
    {
        lua = new(StringComparer.Ordinal);
        if (digest != null && !string.Equals(digest, Convert.ToHexString(SHA256.HashData(package)),
            StringComparison.OrdinalIgnoreCase))
            return Fail("DIGEST_MISMATCH", null, "包的 SHA-256 与索引不符");

        string? current = null;
        try
        {
            var zipBytes = PackageCodec.OpenZip(package);
            using var zip = new ZipArchive(new MemoryStream(zipBytes, false));
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int remaining = MaxBytes;
            foreach (var entry in zip.Entries)
            {
                current = entry.FullName;
                bool directory = current.EndsWith('/');
                string path = directory ? current[..^1] : current;
                if (!Safe(path)) return Fail("INVALID_PATH", current, "非法包内路径");
                int kind = (entry.ExternalAttributes >> 16) & 0xf000;
                if ((entry.ExternalAttributes & 0x400) != 0 ||
                    (kind != 0 && kind != (directory ? 0x4000 : 0x8000)))
                    return Fail("INVALID_ENTRY", current, "禁止链接、特殊文件或类型不符的条目");
                if (!seen.Add(path) || (!directory && dirs.Contains(path)))
                    return Fail("PATH_CONFLICT", path, "条目重复或文件与目录重名");
                for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                {
                    if (files.ContainsKey(path[..i]))
                        return Fail("PATH_CONFLICT", path, "父路径是文件");
                    dirs.Add(path[..i]);
                }
                if (directory)
                {
                    dirs.Add(path);
                    continue;
                }
                if (entry.Length > remaining)
                    return Fail("PACKAGE_TOO_LARGE", path, "解压总量超过 128 MiB");
                var data = new byte[(int)entry.Length];
                remaining -= data.Length;
                using var stream = entry.Open();
                for (int pos = 0; pos < data.Length;)
                {
                    int n = stream.Read(data, pos, data.Length - pos);
                    if (n == 0) throw new InvalidDataException();
                    pos += n;
                }
                if (stream.ReadByte() != -1) throw new InvalidDataException();
                files.Add(path, data);
            }

            if (!files.TryGetValue(Manifest, out var json))
                return Fail("MANIFEST_MISSING", Manifest, "缺少根清单");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1))
                return Fail("INVALID_MANIFEST", Manifest, "清单须为字段唯一的 JSON 对象");
            if (!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                return Fail("INVALID_TYPE", "type", "需要字符串类型");
            if (type.GetString() != "lua-library")
                return Fail("UNSUPPORTED_TYPE", "type", "暂仅支持 lua-library");
            if (!root.TryGetProperty("luaDir", out var field) || field.ValueKind != JsonValueKind.String ||
                !Safe(field.GetString()!))
                return Fail("INVALID_LUA_DIR", "luaDir", "需要合法的包内相对目录");
            var dir = field.GetString()!;
            if (!dirs.Contains(dir))
                return Fail("LUA_DIR_MISSING", dir, "目录不存在或指向文件");
            foreach (var (path, bytes) in files)
                if (path.StartsWith(dir + "/", StringComparison.Ordinal) && path.EndsWith(".lua", StringComparison.Ordinal))
                    lua.Add(path[(dir.Length + 1)..], bytes);
            return lua.Count == 0 ? Fail("LUA_DIR_EMPTY", dir, "指定目录内没有可导入的 Lua 文件")
                : new(Array.Empty<ValidationError>());
        }
        catch (JsonException e) { return Fail("INVALID_MANIFEST", Manifest, e.Message); }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
        {
            return Fail("INVALID_ARCHIVE", current, e.Message);
        }
    }

    public static ValidationResult Import(byte[] package, string destination, string? sha256 = null)
    {
        var result = Inspect(package.ToArray(), sha256, out var lua);
        if (!result.IsValid) return result;
        string? stage = null;
        string current = destination;
        try
        {
            var target = new DirectoryInfo(destination);
            if (target.Parent is null || !target.Parent.Exists || target.Exists ||
                File.Exists(target.FullName) || target.LinkTarget != null)
                return Fail("INVALID_TARGET", destination, "请在已有目录下选择未占用的新目录");
            for (var parent = target.Parent; parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    return Fail("INVALID_TARGET", destination, "目标路径不能经过链接");

            // Use the destination volume's own case and Unicode comparison rules.
            var temp = Path.Combine(target.Parent.FullName, ".superdepot-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            stage = temp;
            foreach (var (path, bytes) in lua)
            {
                current = path;
                var file = Path.GetFullPath(path, stage);
                if (!file.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return Fail("INVALID_TARGET", path, "路径越界");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                output.Write(bytes);
            }
            current = destination;
            Directory.Move(stage, target.FullName);
            stage = null;
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Fail("TARGET_ERROR", current, e.Message);
        }
        finally
        {
            if (stage != null) Directory.Delete(stage, true);
        }
    }
}
