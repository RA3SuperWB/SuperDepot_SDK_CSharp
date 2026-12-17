using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SuperDepot;

public enum OperationKind
{
    Success,
    AlreadyExists,
    Incomplete,
    Failed
}

public sealed record OperationResult(
    OperationKind Kind,
    string? Code,
    string? Field,
    string Message,
    string? Digest = null,
    string? Version = null)
{
    public bool Succeeded => Kind == OperationKind.Success;
    public bool AlreadyExists => Kind == OperationKind.AlreadyExists;
}

public record ValidationError(string Code, string? Path, string Reason);
public record ValidationResult(IReadOnlyList<ValidationError> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

public enum RegistrationStatus
{
    Registered,
    NotRegistered,
    Failed
}

public sealed record RegistrationResult(
    RegistrationStatus Status,
    string? Type,
    string? Code,
    string Message);

public sealed record PackageListEntry(string Key, string Type);

public enum CatalogQueryStatus
{
    Ok,
    Failed
}

public sealed record PackageListResult(
    CatalogQueryStatus Status,
    IReadOnlyList<PackageListEntry> Packages,
    string? Code,
    string? Message);

public sealed record VersionListResult(
    CatalogQueryStatus Status,
    string Key,
    IReadOnlyList<string> Versions,
    string? Code,
    string? Message);

public sealed record PackageInitResult(
    bool Succeeded,
    string? Code,
    string? Field,
    string Message,
    string? ManifestPath = null,
    IReadOnlyList<string>? ConfirmFields = null);

public static class Depot
{
    public const int MaxPackageBytes = 128 * 1024 * 1024;
    const string ManifestName = "superdepot.json";

    public static ValidationResult Validate(byte[] package, string? sha256 = null) =>
        Inspect(package, sha256, null, null, out _);

    public static ValidationResult ValidatePath(string path)
    {
        var read = PackageInput.Read(path, out var bytes);
        return read.IsValid ? Validate(bytes) : read;
    }

    /// <summary>Creates a package-root superdepot.json from a supported type. Does not overwrite.</summary>
    public static PackageInitResult Init(string directory, string type)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return InitFail("INVALID_TARGET", "directory", "需要包根目录路径");
        if (string.IsNullOrEmpty(type))
            return InitFail("INVALID_TYPE", "type", "需要字符串类型");
        if (!PackageIdentity.IsSupportedType(type))
            return InitFail("UNSUPPORTED_TYPE", "type",
                "不支持的类型: " + type + "。可用: " + string.Join(", ", PackageIdentity.SupportedTypes));

        string root;
        try
        {
            root = Path.GetFullPath(directory);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return InitFail("INVALID_TARGET", "directory", e.Message);
        }

        if (File.Exists(root))
            return InitFail("INVALID_TARGET", "directory", "路径已是文件，不能作为包根目录");

        var manifestPath = Path.Combine(root, ManifestName);
        if (File.Exists(manifestPath) || Directory.Exists(manifestPath))
            return InitFail("ALREADY_EXISTS", ManifestName, "清单已存在，未覆盖");

        if (!TryBuildInitManifest(type, root, out var json, out var confirm, out var buildError))
            return buildError!;

        try
        {
            Directory.CreateDirectory(root);
            using var output = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write);
            var bytes = Encoding.UTF8.GetBytes(json);
            output.Write(bytes);
        }
        catch (IOException e)
        {
            return InitFail("TARGET_ERROR", ManifestName, e.Message);
        }
        catch (UnauthorizedAccessException e)
        {
            return InitFail("TARGET_ERROR", ManifestName, e.Message);
        }

        return new PackageInitResult(true, null, null,
            "已写入 " + manifestPath,
            manifestPath, confirm);
    }

    public static Task<OperationResult> RegisterAsync(IObjectStore store, string key, string type,
        CancellationToken token = default)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (!PackageIdentity.IsKey(key))
            return Task.FromResult(Fail("INVALID_KEY", "key", "包标识不合法"));
        if (string.IsNullOrEmpty(type))
            return Task.FromResult(Fail("INVALID_TYPE", "type", "需要字符串类型"));
        if (!PackageIdentity.IsSupportedType(type))
            return Task.FromResult(Fail("UNSUPPORTED_TYPE", "type", "暂仅支持 lua-library"));
        return RegisterCoreAsync(store, key, type, token);
    }

    static bool TryBuildInitManifest(string type, string root, out string json,
        out IReadOnlyList<string> confirm, out PackageInitResult? error)
    {
        json = "";
        confirm = Array.Empty<string>();
        error = null;
        if (type == PackageIdentity.LuaLibrary)
        {
            var key = DefaultInitKey(root);
            json = "{\"key\":\"" + key + "\",\"version\":\"0.1.0\",\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}\n";
            confirm = new[] { "key", "version", "luaDir" };
            return true;
        }
        error = InitFail("UNSUPPORTED_TYPE", "type", "不支持的类型: " + type);
        return false;
    }

    static string DefaultInitKey(string root)
    {
        var name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = "package";
        var sanitized = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            var ok = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-';
            sanitized.Append(ok ? c : '-');
        }
        var leaf = sanitized.ToString().Trim('-');
        if (leaf.Length == 0) leaf = "package";
        var key = "local/" + leaf;
        return PackageIdentity.IsKey(key) ? key : "example/package";
    }

    static PackageInitResult InitFail(string code, string? field, string message) =>
        new(false, code, field, message);

    public static Task<OperationResult> PublishAsync(IObjectStore store, string key, byte[] package,
        string? version = null, CancellationToken token = default)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (package is null) throw new ArgumentNullException(nameof(package));
        if (!PackageIdentity.IsKey(key))
            return Task.FromResult(Fail("INVALID_KEY", "key", "包标识不合法"));
        if (version != null && !PackageIdentity.IsVersion(version))
            return Task.FromResult(Fail("INVALID_VERSION", "version", "版本号须为三段无前导零的十进制整数"));
        return PublishCoreAsync(store, key, package, version, token);
    }

    public static Task<OperationResult> PublishPathAsync(IObjectStore store, string key, string path,
        string? version = null, CancellationToken token = default)
    {
        var read = PackageInput.Read(path, out var bytes);
        if (!read.IsValid) return Task.FromResult(FromValidation(read));
        return PublishAsync(store, key, bytes, version, token);
    }

    public static Task<RegistrationResult> GetRegistrationAsync(IObjectStore store, string key,
        CancellationToken token = default)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (!PackageIdentity.IsKey(key))
            return Task.FromResult(new RegistrationResult(RegistrationStatus.Failed, null, "INVALID_KEY",
                "包标识不合法"));
        return GetRegistrationCoreAsync(store, key, token);
    }

    public static Task<PackageListResult> ListPackagesAsync(IObjectStore store,
        CancellationToken token = default)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        return ListPackagesCoreAsync(store, token);
    }

    public static Task<VersionListResult> ListVersionsAsync(IObjectStore store, string key,
        CancellationToken token = default)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (!PackageIdentity.IsKey(key))
            return Task.FromResult(new VersionListResult(CatalogQueryStatus.Failed, key ?? "",
                Array.Empty<string>(), "INVALID_KEY", "包标识不合法"));
        return ListVersionsCoreAsync(store, key, token);
    }

    public static Task<OperationResult> UnregisterAsync(IObjectStore store, string key,
        CancellationToken token = default)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (!PackageIdentity.IsKey(key))
            return Task.FromResult(Fail("INVALID_KEY", "key", "包标识不合法"));
        return UnregisterCoreAsync(store, key, token);
    }

    /// <summary>Retracts a published version: remove it from the version catalog and delete its objects.</summary>
    public static Task<OperationResult> RetractAsync(IObjectStore store, string key, string version,
        CancellationToken token = default)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (!PackageIdentity.IsKey(key))
            return Task.FromResult(Fail("INVALID_KEY", "key", "包标识不合法"));
        if (!PackageIdentity.IsVersion(version))
            return Task.FromResult(Fail("INVALID_VERSION", "version", "撤回必须指定具体三段版本号"));
        return RetractCoreAsync(store, key, version, token);
    }

    /// <summary>Downloads a version (or latest) and extracts every package-root file into a new directory.</summary>
    public static Task<ValidationResult> DownloadAsync(IObjectStore store, string key, string? version,
        string destination, string? sha256 = null, CancellationToken token = default) =>
        DownloadThenAsync(store, key, version, destination, sha256, luaOnly: false, token);

    /// <summary>Downloads a version (or latest) and imports only the Lua files under luaDir.</summary>
    public static Task<ValidationResult> DownloadAndImportAsync(IObjectStore store, string key,
        string? version, string destination, string? sha256 = null, CancellationToken token = default) =>
        DownloadThenAsync(store, key, version, destination, sha256, luaOnly: true, token);

    /// <summary>Extracts every package-root file into a new directory.</summary>
    public static ValidationResult Extract(byte[] package, string destination, string? sha256 = null,
        string? key = null, string? version = null) =>
        WritePackage(package, destination, sha256, key, version, luaOnly: false);

    /// <summary>Imports only the Lua files under luaDir into a new directory.</summary>
    public static ValidationResult Import(byte[] package, string destination, string? sha256 = null,
        string? key = null, string? version = null) =>
        WritePackage(package, destination, sha256, key, version, luaOnly: true);

    static async Task<ValidationResult> DownloadThenAsync(IObjectStore store, string key, string? version,
        string destination, string? sha256, bool luaOnly, CancellationToken token)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (!PackageIdentity.IsKey(key))
            return FailValidation("INVALID_KEY", "key", "包标识不合法");

        var registration = await GetRegistrationCoreAsync(store, key, token).ConfigureAwait(false);
        if (registration.Status == RegistrationStatus.Failed)
            return FailValidation(registration.Code ?? "DEFINITION_READ_FAILED", "key", registration.Message);
        if (registration.Status == RegistrationStatus.NotRegistered)
            return FailValidation("NOT_REGISTERED", "key", "包未注册，不能下载");

        var resolved = await ResolveDownloadVersionAsync(store, key, version, token).ConfigureAwait(false);
        if (!resolved.Succeeded)
            return FailValidation(resolved.Code!, resolved.Field, resolved.Message);
        version = resolved.Version!;

        var listed = await ListVersionsCoreAsync(store, key, token).ConfigureAwait(false);
        if (listed.Status != CatalogQueryStatus.Ok)
            return FailValidation(listed.Code ?? "CATALOG_READ_FAILED", "version",
                listed.Message ?? "版本目录读取失败");
        if (!listed.Versions.Contains(version, StringComparer.Ordinal))
            return FailValidation("VERSION_UNAVAILABLE", "version", "该版本已撤回或不在版本目录中");

        var index = await store.ReadAsync(PackageIdentity.IndexObject(key, version), token).ConfigureAwait(false);
        if (index.Status == ObjectReadStatus.Missing)
            return FailValidation("INDEX_MISSING", "version", "没有该版本的索引，不能下载");
        if (index.Status != ObjectReadStatus.Found || !TryParseDigest(index.Bytes, out var digest))
            return FailValidation(index.Status == ObjectReadStatus.Failed ? "INDEX_READ_FAILED" : "INDEX_INVALID",
                "version", index.Status == ObjectReadStatus.Failed
                    ? ReadFailure("版本索引", index.Detail) : "版本索引不是 SHA-256");

        if (sha256 != null && !digest.Equals(sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            return FailValidation("DIGEST_MISMATCH", "version", "指定摘要与索引不符");

        var package = await store.ReadAsync(PackageIdentity.PackageObject(key, version), token).ConfigureAwait(false);
        if (package.Status == ObjectReadStatus.Missing)
            return FailValidation("PACKAGE_MISSING", "version", "索引存在但缺少版本包");
        if (package.Status != ObjectReadStatus.Found || package.Bytes is null)
            return FailValidation("PACKAGE_READ_FAILED", "version", ReadFailure("版本包", package.Detail));

        var actual = Convert.ToHexString(SHA256.HashData(package.Bytes));
        if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
            return FailValidation("DIGEST_MISMATCH", "version", "包的 SHA-256 与索引不符");
        return WritePackage(package.Bytes, destination, digest, key, version, luaOnly);
    }

    static async Task<(bool Succeeded, string? Version, string? Code, string? Field, string Message)>
        ResolveDownloadVersionAsync(IObjectStore store, string key, string? version, CancellationToken token)
    {
        if (string.IsNullOrEmpty(version) || version == "latest")
        {
            var listed = await ListVersionsCoreAsync(store, key, token).ConfigureAwait(false);
            if (listed.Status != CatalogQueryStatus.Ok)
                return (false, null, listed.Code ?? "CATALOG_READ_FAILED", "version",
                    listed.Message ?? "版本目录读取失败");
            if (listed.Versions.Count == 0)
                return (false, null, "NO_VERSION", "version", "没有可用版本");
            return (true, listed.Versions[^1], null, null, "");
        }
        if (!PackageIdentity.IsVersion(version))
            return (false, null, "INVALID_VERSION", "version", "版本号须为三段无前导零的十进制整数或 latest");
        return (true, version, null, null, "");
    }

    static ValidationResult WritePackage(byte[] package, string destination, string? sha256, string? key,
        string? version, bool luaOnly)
    {
        var result = Inspect(package.ToArray(), sha256, key, version, out var info);
        if (!result.IsValid || info is null) return result;
        string? stage = null;
        string current = destination;
        try
        {
            var target = new DirectoryInfo(destination);
            if (target.Parent is null || !target.Parent.Exists || target.Exists ||
                File.Exists(target.FullName) || target.LinkTarget != null)
                return FailValidation("INVALID_TARGET", destination, "请在已有目录下选择未占用的新目录");
            for (var parent = target.Parent; parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    return FailValidation("INVALID_TARGET", destination, "目标路径不能经过链接");

            var temp = Path.Combine(target.Parent.FullName, ".superdepot-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            stage = temp;
            var entries = luaOnly ? info.Lua : info.Files;
            foreach (var (path, bytes) in entries)
            {
                current = path;
                var file = Path.GetFullPath(path, stage);
                if (!file.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return FailValidation("INVALID_TARGET", path, "路径越界");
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
            return FailValidation("TARGET_ERROR", current, e.Message);
        }
        finally
        {
            if (stage != null) Directory.Delete(stage, true);
        }
    }

    static async Task<OperationResult> RegisterCoreAsync(IObjectStore store, string key, string type,
        CancellationToken token)
    {
        var objectKey = PackageIdentity.DefinitionObject(key);
        var current = await store.ReadAsync(objectKey, token).ConfigureAwait(false);
        if (current.Status == ObjectReadStatus.Failed)
            return Fail("DEFINITION_READ_FAILED", "key", ReadFailure("包定义", current.Detail));
        if (current.Status == ObjectReadStatus.Found)
            return Exists("ALREADY_REGISTERED", "key", "定义已存在，保留原定义");

        var write = await store.CreateAsync(objectKey, PackageIdentity.DefinitionBytes(key, type),
            "application/json", token).ConfigureAwait(false);
        if (write.Status == ObjectWriteStatus.Exists)
            return Exists("ALREADY_REGISTERED", "key", "定义已存在，保留原定义");
        if (write.Status == ObjectWriteStatus.Rejected)
            return Fail(CredentialCode(write.Detail), "key", write.Detail ?? "写入被拒绝");
        if (write.Status != ObjectWriteStatus.Created)
            return Fail("DEFINITION_WRITE_FAILED", "key", write.Detail ?? "注册写入失败");

        var restored = await RestoreSealedVersionsAsync(store, key, token).ConfigureAwait(false);
        if (!restored.Succeeded)
            return restored;

        var catalog = await UpsertPackageCatalogAsync(store, key, type, remove: false, token)
            .ConfigureAwait(false);
        if (!catalog.Succeeded)
            return catalog;
        return Ok("已注册");
    }

    static async Task<RegistrationResult> GetRegistrationCoreAsync(IObjectStore store, string key,
        CancellationToken token)
    {
        var current = await store.ReadAsync(PackageIdentity.DefinitionObject(key), token).ConfigureAwait(false);
        if (current.Status == ObjectReadStatus.Failed)
            return new RegistrationResult(RegistrationStatus.Failed, null, "DEFINITION_READ_FAILED",
                ReadFailure("包定义", current.Detail));
        if (current.Status == ObjectReadStatus.Missing)
            return new RegistrationResult(RegistrationStatus.NotRegistered, null, "NOT_REGISTERED",
                "未注册");
        if (!TryReadDefinition(current.Bytes, out var registeredKey, out var registeredType, out var error) ||
            !string.Equals(registeredKey, key, StringComparison.Ordinal))
            return new RegistrationResult(RegistrationStatus.Failed, null, "DEFINITION_INVALID",
                error ?? "包定义无效");
        return new RegistrationResult(RegistrationStatus.Registered, registeredType, null, "已注册");
    }

    static async Task<PackageListResult> ListPackagesCoreAsync(IObjectStore store, CancellationToken token)
    {
        var read = await store.ReadAsync(PackageIdentity.PackagesCatalogObject(), token).ConfigureAwait(false);
        if (read.Status == ObjectReadStatus.Failed)
            return new PackageListResult(CatalogQueryStatus.Failed, Array.Empty<PackageListEntry>(),
                "CATALOG_READ_FAILED", ReadFailure("包目录", read.Detail));
        if (read.Status == ObjectReadStatus.Missing)
            return new PackageListResult(CatalogQueryStatus.Ok, Array.Empty<PackageListEntry>(), null, null);
        if (!TryParsePackageCatalog(read.Bytes, out var packages, out var error))
            return new PackageListResult(CatalogQueryStatus.Failed, Array.Empty<PackageListEntry>(),
                "CATALOG_INVALID", error);
        return new PackageListResult(CatalogQueryStatus.Ok, packages, null, null);
    }

    static async Task<VersionListResult> ListVersionsCoreAsync(IObjectStore store, string key,
        CancellationToken token)
    {
        var read = await store.ReadAsync(PackageIdentity.VersionsCatalogObject(key), token)
            .ConfigureAwait(false);
        if (read.Status == ObjectReadStatus.Failed)
            return new VersionListResult(CatalogQueryStatus.Failed, key, Array.Empty<string>(),
                "CATALOG_READ_FAILED", ReadFailure("版本目录", read.Detail));
        if (read.Status == ObjectReadStatus.Missing)
            return new VersionListResult(CatalogQueryStatus.Ok, key, Array.Empty<string>(), null, null);
        if (!TryParseVersionCatalog(read.Bytes, key, out var versions, out var error))
            return new VersionListResult(CatalogQueryStatus.Failed, key, Array.Empty<string>(),
                "CATALOG_INVALID", error);
        return new VersionListResult(CatalogQueryStatus.Ok, key, versions, null, null);
    }

    static async Task<OperationResult> UnregisterCoreAsync(IObjectStore store, string key,
        CancellationToken token)
    {
        var objectKey = PackageIdentity.DefinitionObject(key);
        var current = await store.ReadAsync(objectKey, token).ConfigureAwait(false);
        if (current.Status == ObjectReadStatus.Failed)
            return Fail("DEFINITION_READ_FAILED", "key", ReadFailure("包定义", current.Detail));
        if (current.Status == ObjectReadStatus.Missing)
            return Exists("NOT_REGISTERED", "key", "定义不存在，无需注销");

        var sealedVersions = await SealPublishedVersionsAsync(store, key, token).ConfigureAwait(false);
        if (!sealedVersions.Succeeded)
            return sealedVersions;

        var deleted = await store.DeleteAsync(objectKey, token).ConfigureAwait(false);
        if (deleted.Status == ObjectDeleteStatus.Missing)
            return Exists("NOT_REGISTERED", "key", "定义不存在，无需注销");
        if (deleted.Status == ObjectDeleteStatus.Rejected)
            return Fail(CredentialCode(deleted.Detail), "key", deleted.Detail ?? "注销被拒绝");
        if (deleted.Status != ObjectDeleteStatus.Deleted)
            return Fail("DEFINITION_DELETE_FAILED", "key", deleted.Detail ?? "注销失败");

        var catalog = await UpsertPackageCatalogAsync(store, key, type: null, remove: true, token)
            .ConfigureAwait(false);
        if (!catalog.Succeeded)
            return catalog;
        return Ok("已注销");
    }

    static async Task<OperationResult> RetractCoreAsync(IObjectStore store, string key, string version,
        CancellationToken token)
    {
        var catalog = await RemoveVersionFromCatalogAsync(store, key, version, token).ConfigureAwait(false);
        if (!catalog.Succeeded && !catalog.AlreadyExists)
            return catalog;
        if (catalog.AlreadyExists)
            return catalog;

        foreach (var objectKey in new[]
                 {
                     PackageIdentity.IndexObject(key, version),
                     PackageIdentity.PackageObject(key, version),
                     PackageIdentity.HistoryIndexObject(key, version),
                     PackageIdentity.HistoryPackageObject(key, version)
                 })
        {
            var deleted = await store.DeleteAsync(objectKey, token).ConfigureAwait(false);
            if (deleted.Status == ObjectDeleteStatus.Rejected)
                return Fail(CredentialCode(deleted.Detail), "version",
                    deleted.Detail ?? "版本对象删除被拒绝");
            if (deleted.Status is not (ObjectDeleteStatus.Deleted or ObjectDeleteStatus.Missing))
                return Fail(objectKey.StartsWith("history/", StringComparison.Ordinal)
                        ? (objectKey.Contains("/index/", StringComparison.Ordinal)
                            ? "HISTORY_INDEX_DELETE_FAILED"
                            : "HISTORY_PACKAGE_DELETE_FAILED")
                        : (objectKey.StartsWith("index/", StringComparison.Ordinal)
                            ? "INDEX_DELETE_FAILED"
                            : "PACKAGE_DELETE_FAILED"),
                    "version", deleted.Detail ?? "版本对象删除失败");
        }

        return Ok("已撤回");
    }

    static async Task<OperationResult> SealPublishedVersionsAsync(IObjectStore store, string key,
        CancellationToken token)
    {
        var listed = await ListVersionsCoreAsync(store, key, token).ConfigureAwait(false);
        if (listed.Status != CatalogQueryStatus.Ok)
            return Incomplete(listed.Code ?? "CATALOG_READ_FAILED", "version",
                listed.Message ?? "版本目录读取失败，无法封存公开对象");

        foreach (var version in listed.Versions)
        {
            var package = await SealObjectAsync(store,
                PackageIdentity.PackageObject(key, version),
                PackageIdentity.HistoryPackageObject(key, version),
                "application/octet-stream",
                "PACKAGE_SEAL_FAILED", "HISTORY_PACKAGE_WRITE_FAILED", token).ConfigureAwait(false);
            if (!package.Succeeded) return package;

            var index = await SealObjectAsync(store,
                PackageIdentity.IndexObject(key, version),
                PackageIdentity.HistoryIndexObject(key, version),
                "text/plain",
                "INDEX_SEAL_FAILED", "HISTORY_INDEX_WRITE_FAILED", token).ConfigureAwait(false);
            if (!index.Succeeded) return index;
        }

        return Ok("已封存");
    }

    static async Task<OperationResult> RestoreSealedVersionsAsync(IObjectStore store, string key,
        CancellationToken token)
    {
        var listed = await ListVersionsCoreAsync(store, key, token).ConfigureAwait(false);
        if (listed.Status != CatalogQueryStatus.Ok)
            return Incomplete(listed.Code ?? "CATALOG_READ_FAILED", "version",
                listed.Message ?? "版本目录读取失败，无法恢复封存对象");

        foreach (var version in listed.Versions)
        {
            var package = await RestoreObjectAsync(store,
                PackageIdentity.HistoryPackageObject(key, version),
                PackageIdentity.PackageObject(key, version),
                "application/octet-stream",
                "HISTORY_PACKAGE_READ_FAILED", "PACKAGE_RESTORE_FAILED", token).ConfigureAwait(false);
            if (!package.Succeeded) return package;

            var index = await RestoreObjectAsync(store,
                PackageIdentity.HistoryIndexObject(key, version),
                PackageIdentity.IndexObject(key, version),
                "text/plain",
                "HISTORY_INDEX_READ_FAILED", "INDEX_RESTORE_FAILED", token).ConfigureAwait(false);
            if (!index.Succeeded) return index;
        }

        return Ok("已恢复");
    }

    static async Task<OperationResult> SealObjectAsync(IObjectStore store, string publicKey,
        string historyKey, string mediaType, string sealCode, string historyCode,
        CancellationToken token)
    {
        var read = await store.ReadAsync(publicKey, token).ConfigureAwait(false);
        if (read.Status == ObjectReadStatus.Failed)
            return Incomplete(sealCode, "version", ReadFailure("公开对象", read.Detail));
        if (read.Status == ObjectReadStatus.Missing)
            return Ok("已封存");

        var put = await store.PutAsync(historyKey, read.Bytes!, mediaType, token).ConfigureAwait(false);
        if (put.Status == ObjectWriteStatus.Rejected)
            return Fail(CredentialCode(put.Detail), "version", put.Detail ?? "历史对象写入被拒绝");
        if (put.Status != ObjectWriteStatus.Created)
            return Incomplete(historyCode, "version", put.Detail ?? "历史对象写入失败");

        var deleted = await store.DeleteAsync(publicKey, token).ConfigureAwait(false);
        if (deleted.Status == ObjectDeleteStatus.Rejected)
            return Fail(CredentialCode(deleted.Detail), "version", deleted.Detail ?? "公开对象删除被拒绝");
        if (deleted.Status is not (ObjectDeleteStatus.Deleted or ObjectDeleteStatus.Missing))
            return Incomplete(sealCode, "version", deleted.Detail ?? "公开对象删除失败");
        return Ok("已封存");
    }

    static async Task<OperationResult> RestoreObjectAsync(IObjectStore store, string historyKey,
        string publicKey, string mediaType, string historyCode, string restoreCode,
        CancellationToken token)
    {
        var history = await store.ReadAsync(historyKey, token).ConfigureAwait(false);
        if (history.Status == ObjectReadStatus.Failed)
            return Incomplete(historyCode, "version", ReadFailure("历史对象", history.Detail));
        if (history.Status == ObjectReadStatus.Missing)
            return Ok("无需恢复");

        var existing = await store.ReadAsync(publicKey, token).ConfigureAwait(false);
        if (existing.Status == ObjectReadStatus.Failed)
            return Incomplete(restoreCode, "version", ReadFailure("公开对象", existing.Detail));
        var historyBytes = history.Bytes ?? Array.Empty<byte>();
        if (existing.Status == ObjectReadStatus.Found)
        {
            if (!BytesEqual(existing.Bytes, historyBytes))
                return Incomplete(restoreCode, "version", "公开对象已存在且与历史副本不一致");
        }
        else
        {
            var created = await store.CreateAsync(publicKey, historyBytes, mediaType, token)
                .ConfigureAwait(false);
            if (created.Status == ObjectWriteStatus.Rejected)
                return Fail(CredentialCode(created.Detail), "version", created.Detail ?? "公开对象恢复被拒绝");
            if (created.Status == ObjectWriteStatus.Exists)
            {
                var again = await store.ReadAsync(publicKey, token).ConfigureAwait(false);
                if (again.Status != ObjectReadStatus.Found || !BytesEqual(again.Bytes, historyBytes))
                    return Incomplete(restoreCode, "version", "公开对象已存在且与历史副本不一致");
            }
            else if (created.Status != ObjectWriteStatus.Created)
                return Incomplete(restoreCode, "version", created.Detail ?? "公开对象恢复失败");
        }

        var deleted = await store.DeleteAsync(historyKey, token).ConfigureAwait(false);
        if (deleted.Status == ObjectDeleteStatus.Rejected)
            return Fail(CredentialCode(deleted.Detail), "version", deleted.Detail ?? "历史对象清理被拒绝");
        if (deleted.Status is not (ObjectDeleteStatus.Deleted or ObjectDeleteStatus.Missing))
            return Incomplete(historyCode, "version", deleted.Detail ?? "历史对象清理失败");
        return Ok("已恢复");
    }

    static async Task<OperationResult> PublishCoreAsync(IObjectStore store, string key, byte[] package,
        string? version, CancellationToken token)
    {
        var preview = Inspect(package, null, key, version, out _);
        if (!preview.IsValid) return FromValidation(preview);

        byte[] stored;
        try { stored = PackageCodec.ToStoredPackage(package); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            return Fail("INVALID_ARCHIVE", null, "无法用 LZMA 打包");
        }

        var final = Inspect(stored, null, key, version, out var info);
        if (!final.IsValid) return FromValidation(final);
        if (info is null) return Fail("INVALID_MANIFEST", ManifestName, "清单无效");

        var definition = await store.ReadAsync(PackageIdentity.DefinitionObject(key), token).ConfigureAwait(false);
        if (definition.Status == ObjectReadStatus.Failed)
            return Fail("DEFINITION_READ_FAILED", "key", ReadFailure("包定义", definition.Detail));
        if (definition.Status == ObjectReadStatus.Missing)
            return Fail("NOT_REGISTERED", "key", "请先注册该包");
        if (!TryReadDefinition(definition.Bytes, out var registeredKey, out var registeredType, out var defError) ||
            !string.Equals(registeredKey, key, StringComparison.Ordinal))
            return Fail("DEFINITION_INVALID", "key", defError ?? "包定义与注册目标不一致");
        if (!string.Equals(registeredType, info.Type, StringComparison.Ordinal))
            return Fail("TYPE_MISMATCH", "type", "清单类型与注册类型不一致");

        var packageKey = PackageIdentity.PackageObject(key, info.Version);
        var indexKey = PackageIdentity.IndexObject(key, info.Version);
        var digest = Convert.ToHexString(SHA256.HashData(stored));

        var index = await store.ReadAsync(indexKey, token).ConfigureAwait(false);
        if (index.Status == ObjectReadStatus.Failed)
            return Fail("INDEX_READ_FAILED", "version", ReadFailure("版本索引", index.Detail));
        if (index.Status == ObjectReadStatus.Found)
            return Exists("ALREADY_PUBLISHED", "version", "版本已发布，未覆盖", digest, info.Version);

        var existing = await store.ReadAsync(packageKey, token).ConfigureAwait(false);
        if (existing.Status == ObjectReadStatus.Failed)
            return Fail("PACKAGE_READ_FAILED", "version", ReadFailure("版本包", existing.Detail));
        if (existing.Status == ObjectReadStatus.Found)
        {
            if (!BytesEqual(existing.Bytes, stored))
                return Fail("PACKAGE_CONFLICT", "version", "已有不同内容的版本包，未覆盖", digest, info.Version);
        }
        else
        {
            var created = await store.CreateAsync(packageKey, stored, "application/octet-stream", token)
                .ConfigureAwait(false);
            if (created.Status == ObjectWriteStatus.Rejected)
                return Fail(CredentialCode(created.Detail), "version", created.Detail ?? "写入被拒绝", digest, info.Version);
            if (created.Status == ObjectWriteStatus.Failed)
                return Fail("PACKAGE_WRITE_FAILED", "version", created.Detail ?? "版本包写入失败", digest, info.Version);
            if (created.Status == ObjectWriteStatus.Exists)
            {
                var again = await store.ReadAsync(packageKey, token).ConfigureAwait(false);
                if (again.Status != ObjectReadStatus.Found || !BytesEqual(again.Bytes, stored))
                    return Fail("PACKAGE_CONFLICT", "version", "已有不同内容的版本包，未覆盖", digest, info.Version);
            }
        }

        var indexBody = Encoding.UTF8.GetBytes(digest + "\n");
        var indexWrite = await store.CreateAsync(indexKey, indexBody, "text/plain", token).ConfigureAwait(false);
        if (indexWrite.Status == ObjectWriteStatus.Exists)
        {
            var idx = await store.ReadAsync(indexKey, token).ConfigureAwait(false);
            if (idx.Status != ObjectReadStatus.Found || !DigestEquals(idx.Bytes, digest))
                return new OperationResult(OperationKind.Incomplete, "INDEX_WRITE_FAILED", "version",
                    "发布未完成：索引写入失败，孤立包不可导入", digest, info.Version);
        }
        else if (indexWrite.Status != ObjectWriteStatus.Created)
        {
            return new OperationResult(OperationKind.Incomplete, "INDEX_WRITE_FAILED", "version",
                "发布未完成：索引写入失败，孤立包不可导入", digest, info.Version);
        }

        var versions = await UpsertVersionCatalogAsync(store, key, info.Version, token).ConfigureAwait(false);
        if (!versions.Succeeded)
            return new OperationResult(OperationKind.Incomplete, versions.Code, versions.Field,
                versions.Message, digest, info.Version);
        return Ok("已发布", digest, info.Version);
    }

    sealed record ManifestInfo(
        string Key,
        string Version,
        string Type,
        Dictionary<string, byte[]> Files,
        Dictionary<string, byte[]> Lua);

    static ValidationResult Inspect(byte[] package, string? digest, string? expectKey, string? expectVersion,
        out ManifestInfo? info)
    {
        info = null;
        if (digest != null && !string.Equals(digest, Convert.ToHexString(SHA256.HashData(package)),
                StringComparison.OrdinalIgnoreCase))
            return FailValidation("DIGEST_MISMATCH", null, "包的 SHA-256 与索引不符");

        string? current = null;
        try
        {
            var zipBytes = PackageCodec.OpenZip(package);
            using var zip = new ZipArchive(new MemoryStream(zipBytes, false));
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int remaining = MaxPackageBytes;
            foreach (var entry in zip.Entries)
            {
                current = entry.FullName;
                bool directory = current.EndsWith('/');
                string path = directory ? current[..^1] : current;
                if (!PackageIdentity.IsPackagePath(path))
                    return FailValidation("INVALID_PATH", current, "非法包内路径");
                int kind = (entry.ExternalAttributes >> 16) & 0xf000;
                if ((entry.ExternalAttributes & 0x400) != 0 ||
                    (kind != 0 && kind != (directory ? 0x4000 : 0x8000)))
                    return FailValidation("INVALID_ENTRY", current, "禁止链接、特殊文件或类型不符的条目");
                if (!seen.Add(path) || (!directory && dirs.Contains(path)))
                    return FailValidation("PATH_CONFLICT", path, "条目重复或文件与目录重名");
                for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                {
                    if (files.ContainsKey(path[..i]))
                        return FailValidation("PATH_CONFLICT", path, "父路径是文件");
                    dirs.Add(path[..i]);
                }
                if (directory)
                {
                    dirs.Add(path);
                    continue;
                }
                if (entry.Length > remaining)
                    return FailValidation("PACKAGE_TOO_LARGE", path, "解压总量超过 128 MiB");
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

            if (!files.TryGetValue(ManifestName, out var json))
                return FailValidation("MANIFEST_MISSING", ManifestName, "缺少根清单");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1))
                return FailValidation("INVALID_MANIFEST", ManifestName, "清单须为字段唯一的 JSON 对象");

            if (!root.TryGetProperty("key", out var keyField))
                return FailValidation("INVALID_KEY", "key", "缺少包标识");
            if (keyField.ValueKind != JsonValueKind.String)
                return FailValidation("INVALID_KEY", "key", "包标识必须是字符串");
            var keyText = keyField.GetString()!;
            if (!PackageIdentity.IsKey(keyText))
                return FailValidation("INVALID_KEY", "key", "包标识不合法");

            if (!root.TryGetProperty("version", out var versionField))
                return FailValidation("INVALID_VERSION", "version", "缺少版本号");
            if (versionField.ValueKind != JsonValueKind.String)
                return FailValidation("INVALID_VERSION", "version", "版本号必须是字符串");
            var versionText = versionField.GetString()!;
            if (!PackageIdentity.IsVersion(versionText))
                return FailValidation("INVALID_VERSION", "version", "版本号须为三段无前导零的十进制整数");

            if (!root.TryGetProperty("type", out var typeField))
                return FailValidation("INVALID_TYPE", "type", "缺少类型");
            if (typeField.ValueKind != JsonValueKind.String)
                return FailValidation("INVALID_TYPE", "type", "需要字符串类型");
            var typeText = typeField.GetString()!;
            if (!PackageIdentity.IsSupportedType(typeText))
                return FailValidation("UNSUPPORTED_TYPE", "type", "暂仅支持 lua-library");

            if (expectKey != null && !string.Equals(expectKey, keyText, StringComparison.Ordinal))
                return FailValidation("KEY_MISMATCH", "key", "清单包标识与目标不一致");
            if (expectVersion != null && !string.Equals(expectVersion, versionText, StringComparison.Ordinal))
                return FailValidation("VERSION_MISMATCH", "version", "清单版本与指定版本不一致");

            if (!root.TryGetProperty("luaDir", out var field) || field.ValueKind != JsonValueKind.String ||
                !PackageIdentity.IsPackagePath(field.GetString()!))
                return FailValidation("INVALID_LUA_DIR", "luaDir", "需要合法的包内相对目录");
            var dir = field.GetString()!;
            if (!dirs.Contains(dir))
                return FailValidation("LUA_DIR_MISSING", dir, "目录不存在或指向文件");
            var lua = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var (path, bytes) in files)
                if (path.StartsWith(dir + "/", StringComparison.Ordinal) &&
                    path.EndsWith(".lua", StringComparison.Ordinal))
                    lua.Add(path[(dir.Length + 1)..], bytes);
            if (lua.Count == 0)
                return FailValidation("LUA_DIR_EMPTY", dir, "指定目录内没有可导入的 Lua 文件");
            info = new ManifestInfo(keyText, versionText, typeText, files, lua);
            return new ValidationResult(Array.Empty<ValidationError>());
        }
        catch (JsonException e) { return FailValidation("INVALID_MANIFEST", ManifestName, e.Message); }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
        {
            return FailValidation("INVALID_ARCHIVE", current, e.Message);
        }
    }

    static bool TryReadDefinition(byte[]? bytes, out string key, out string type, out string error)
    {
        key = "";
        type = "";
        error = "包定义无效";
        if (bytes is null || bytes.Length == 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            var props = root.EnumerateObject().ToList();
            if (props.Count != 2 || props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 2)
            {
                error = "包定义只能包含 key 和 type";
                return false;
            }
            if (!root.TryGetProperty("key", out var keyField) || keyField.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("type", out var typeField) || typeField.ValueKind != JsonValueKind.String)
            {
                error = "包定义的 key 和 type 必须是字符串";
                return false;
            }
            key = keyField.GetString()!;
            type = typeField.GetString()!;
            if (!PackageIdentity.IsKey(key))
            {
                error = "包定义中的包标识不合法";
                return false;
            }
            if (!PackageIdentity.IsSupportedType(type))
            {
                error = "包定义中的类型不受支持";
                return false;
            }
            error = "";
            return true;
        }
        catch (JsonException)
        {
            error = "包定义不是合法 JSON";
            return false;
        }
    }

    static bool TryParseDigest(byte[]? bytes, out string digest)
    {
        digest = "";
        if (bytes is null) return false;
        var text = Encoding.UTF8.GetString(bytes).Trim();
        var line = text.Split('\r', '\n')[0].Trim();
        if (line.Length != 64 || line.Any(c => !Uri.IsHexDigit(c))) return false;
        digest = line;
        return true;
    }

    static bool DigestEquals(byte[]? bytes, string digest) =>
        TryParseDigest(bytes, out var parsed) && parsed.Equals(digest, StringComparison.OrdinalIgnoreCase);

    static bool BytesEqual(byte[]? left, byte[] right) =>
        left != null && left.AsSpan().SequenceEqual(right);

    static string ReadFailure(string what, string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? "读取" + what + "失败" : "读取" + what + "失败：" + detail;

    static string CredentialCode(string? detail) =>
        detail != null && detail.Contains("缺少写入凭证", StringComparison.Ordinal)
            ? "CREDENTIALS_MISSING" : "CREDENTIALS_REJECTED";

    static async Task<OperationResult> UpsertPackageCatalogAsync(IObjectStore store, string key,
        string? type, bool remove, CancellationToken token)
    {
        var objectKey = PackageIdentity.PackagesCatalogObject();
        var read = await store.ReadAsync(objectKey, token).ConfigureAwait(false);
        if (read.Status == ObjectReadStatus.Failed)
            return Incomplete("PACKAGES_CATALOG_FAILED", "key", ReadFailure("包目录", read.Detail));

        var entries = new List<PackageListEntry>();
        if (read.Status == ObjectReadStatus.Found)
        {
            if (!TryParsePackageCatalog(read.Bytes, out var existing, out var error))
                return Incomplete("PACKAGES_CATALOG_FAILED", "key", error);
            entries.AddRange(existing);
        }

        entries.RemoveAll(e => string.Equals(e.Key, key, StringComparison.Ordinal));
        if (!remove)
        {
            if (string.IsNullOrEmpty(type))
                return Fail("INVALID_TYPE", "type", "需要字符串类型");
            entries.Add(new PackageListEntry(key, type));
        }
        entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

        var body = EncodePackageCatalog(entries);
        var write = await store.PutAsync(objectKey, body, "application/json", token).ConfigureAwait(false);
        if (write.Status == ObjectWriteStatus.Rejected)
            return Fail(CredentialCode(write.Detail), "key", write.Detail ?? "包目录写入被拒绝");
        if (write.Status != ObjectWriteStatus.Created)
            return Incomplete("PACKAGES_CATALOG_FAILED", "key", write.Detail ?? "包目录更新失败");
        return Ok("目录已更新");
    }

    static async Task<OperationResult> UpsertVersionCatalogAsync(IObjectStore store, string key,
        string version, CancellationToken token)
    {
        var objectKey = PackageIdentity.VersionsCatalogObject(key);
        var read = await store.ReadAsync(objectKey, token).ConfigureAwait(false);
        if (read.Status == ObjectReadStatus.Failed)
            return Incomplete("VERSIONS_CATALOG_FAILED", "version", ReadFailure("版本目录", read.Detail));

        var versions = new List<string>();
        if (read.Status == ObjectReadStatus.Found)
        {
            if (!TryParseVersionCatalog(read.Bytes, key, out var existing, out var error))
                return Incomplete("VERSIONS_CATALOG_FAILED", "version", error);
            versions.AddRange(existing);
        }
        if (!versions.Contains(version, StringComparer.Ordinal))
            versions.Add(version);
        versions.Sort(CompareVersion);

        var body = EncodeVersionCatalog(key, versions);
        var write = await store.PutAsync(objectKey, body, "application/json", token).ConfigureAwait(false);
        if (write.Status == ObjectWriteStatus.Rejected)
            return Fail(CredentialCode(write.Detail), "version", write.Detail ?? "版本目录写入被拒绝");
        if (write.Status != ObjectWriteStatus.Created)
            return Incomplete("VERSIONS_CATALOG_FAILED", "version", write.Detail ?? "版本目录更新失败");
        return Ok("版本目录已更新");
    }

    static async Task<OperationResult> RemoveVersionFromCatalogAsync(IObjectStore store, string key,
        string version, CancellationToken token)
    {
        var objectKey = PackageIdentity.VersionsCatalogObject(key);
        var read = await store.ReadAsync(objectKey, token).ConfigureAwait(false);
        if (read.Status == ObjectReadStatus.Failed)
            return Fail("VERSIONS_CATALOG_FAILED", "version", ReadFailure("版本目录", read.Detail));
        if (read.Status == ObjectReadStatus.Missing)
            return Exists("VERSION_NOT_PUBLISHED", "version", "版本不存在，无需撤回");

        if (!TryParseVersionCatalog(read.Bytes, key, out var existing, out var error))
            return Fail("VERSIONS_CATALOG_FAILED", "version", error);
        var versions = existing.Where(v => !string.Equals(v, version, StringComparison.Ordinal)).ToList();
        if (versions.Count == existing.Count)
            return Exists("VERSION_NOT_PUBLISHED", "version", "版本不存在，无需撤回");
        versions.Sort(CompareVersion);

        var body = EncodeVersionCatalog(key, versions);
        var write = await store.PutAsync(objectKey, body, "application/json", token).ConfigureAwait(false);
        if (write.Status == ObjectWriteStatus.Rejected)
            return Fail(CredentialCode(write.Detail), "version", write.Detail ?? "版本目录写入被拒绝");
        if (write.Status != ObjectWriteStatus.Created)
            return Fail("VERSIONS_CATALOG_FAILED", "version", write.Detail ?? "版本目录更新失败");
        return Ok("版本目录已更新");
    }

    static bool TryParsePackageCatalog(byte[]? bytes, out IReadOnlyList<PackageListEntry> packages,
        out string error)
    {
        packages = Array.Empty<PackageListEntry>();
        error = "包目录无效";
        if (bytes is null) return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1) ||
                !root.TryGetProperty("packages", out var field) ||
                field.ValueKind != JsonValueKind.Array ||
                root.EnumerateObject().Count() != 1)
            {
                error = "包目录须为仅含 packages 数组的 JSON 对象";
                return false;
            }
            var list = new List<PackageListEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in field.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    item.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1) ||
                    !item.TryGetProperty("key", out var keyField) ||
                    keyField.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("type", out var typeField) ||
                    typeField.ValueKind != JsonValueKind.String ||
                    item.EnumerateObject().Count() != 2)
                {
                    error = "包目录项只能包含 key 和 type";
                    return false;
                }
                var key = keyField.GetString()!;
                var type = typeField.GetString()!;
                if (!PackageIdentity.IsKey(key) || !PackageIdentity.IsSupportedType(type) || !seen.Add(key))
                {
                    error = "包目录含有非法或重复的包标识";
                    return false;
                }
                list.Add(new PackageListEntry(key, type));
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            packages = list;
            error = "";
            return true;
        }
        catch (JsonException)
        {
            error = "包目录不是合法 JSON";
            return false;
        }
    }

    static bool TryParseVersionCatalog(byte[]? bytes, string expectKey, out IReadOnlyList<string> versions,
        out string error)
    {
        versions = Array.Empty<string>();
        error = "版本目录无效";
        if (bytes is null) return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1) ||
                !root.TryGetProperty("key", out var keyField) ||
                keyField.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("versions", out var field) ||
                field.ValueKind != JsonValueKind.Array ||
                root.EnumerateObject().Count() != 2)
            {
                error = "版本目录须含 key 与 versions";
                return false;
            }
            var key = keyField.GetString()!;
            if (!string.Equals(key, expectKey, StringComparison.Ordinal))
            {
                error = "版本目录的包标识与查询目标不一致";
                return false;
            }
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in field.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "版本目录中的版本必须是字符串";
                    return false;
                }
                var version = item.GetString()!;
                if (!PackageIdentity.IsVersion(version) || !seen.Add(version))
                {
                    error = "版本目录含有非法或重复的版本号";
                    return false;
                }
                list.Add(version);
            }
            list.Sort(CompareVersion);
            versions = list;
            error = "";
            return true;
        }
        catch (JsonException)
        {
            error = "版本目录不是合法 JSON";
            return false;
        }
    }

    static byte[] EncodePackageCatalog(IReadOnlyList<PackageListEntry> packages)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("packages");
            writer.WriteStartArray();
            foreach (var entry in packages)
            {
                writer.WriteStartObject();
                writer.WriteString("key", entry.Key);
                writer.WriteString("type", entry.Type);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    static byte[] EncodeVersionCatalog(string key, IReadOnlyList<string> versions)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("key", key);
            writer.WritePropertyName("versions");
            writer.WriteStartArray();
            foreach (var version in versions)
                writer.WriteStringValue(version);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    static int CompareVersion(string left, string right)
    {
        var a = left.Split('.');
        var b = right.Split('.');
        for (int i = 0; i < 3; i++)
        {
            int cmp = int.Parse(a[i]).CompareTo(int.Parse(b[i]));
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    static OperationResult Incomplete(string code, string? field, string message) =>
        new(OperationKind.Incomplete, code, field, message);

    static OperationResult Ok(string message, string? digest = null, string? version = null) =>
        new(OperationKind.Success, null, null, message, digest, version);

    static OperationResult Exists(string code, string field, string message, string? digest = null,
        string? version = null) =>
        new(OperationKind.AlreadyExists, code, field, message, digest, version);

    static OperationResult Fail(string code, string? field, string message, string? digest = null,
        string? version = null) =>
        new(OperationKind.Failed, code, field, message, digest, version);

    static OperationResult FromValidation(ValidationResult result)
    {
        var error = result.Errors[0];
        return Fail(error.Code, error.Path, error.Reason);
    }

    static ValidationResult FailValidation(string code, string? path, string reason) =>
        new(new[] { new ValidationError(code, path, reason) });
}
