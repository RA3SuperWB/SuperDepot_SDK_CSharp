using System.IO.Compression;

namespace SuperDepot;

public static class PackageInput
{
    public static ValidationResult Read(string path, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(path))
            return Error("INVALID_INPUT", "path", "需要包目录或文件");
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Error("INVALID_INPUT", path, "路径无效");
        }

        if (IsLink(full))
            return Error("INVALID_ENTRY", path, "禁止链接");
        if (Directory.Exists(full))
            return TryZipDirectory(full, out bytes);
        if (!File.Exists(full))
            return Error("INVALID_INPUT", path, "找不到包文件或目录");

        try
        {
            var length = new FileInfo(full).Length;
            if (length > Depot.MaxPackageBytes)
                return Error("PACKAGE_TOO_LARGE", path, "输入超过 128 MiB");
            bytes = File.ReadAllBytes(full);
            return Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Error("UNREADABLE_ENTRY", path, "无法读取包文件");
        }
    }

    public static ValidationResult TryZipDirectory(string directory, out byte[] zip)
    {
        zip = Array.Empty<byte>();
        var root = Path.GetFullPath(directory);
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists)
            return Error("INVALID_INPUT", directory, "找不到包目录");
        if (IsLink(rootInfo))
            return Error("INVALID_ENTRY", directory, "禁止链接");

        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var files = new List<(string Rel, string Full, long Length)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(rootInfo);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            FileSystemInfo[] children;
            try { children = dir.GetFileSystemInfos(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Error("UNREADABLE_ENTRY", dir.FullName, "无法读取目录");
            }

            foreach (var child in children)
            {
                if (IsLink(child))
                    return Error("INVALID_ENTRY", child.Name, "禁止链接");
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                    return Error("INVALID_ENTRY", child.Name, "禁止链接");
                if (child is DirectoryInfo sub)
                {
                    pending.Push(sub);
                    continue;
                }
                if (child is not FileInfo file)
                    return Error("INVALID_ENTRY", child.Name, "只接受普通文件");

                var full = Path.GetFullPath(file.FullName);
                if (!full.StartsWith(prefix, StringComparison.Ordinal))
                    return Error("INVALID_PATH", file.Name, "路径越界");
                var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (!PackageIdentity.IsPackagePath(rel))
                    return Error("INVALID_PATH", rel, "非法包内路径");
                if (!seen.Add(rel))
                    return Error("PATH_CONFLICT", rel, "条目重复");

                long length;
                try { length = file.Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Error("UNREADABLE_ENTRY", rel, "无法读取文件");
                }
                if (length > Depot.MaxPackageBytes)
                    return Error("PACKAGE_TOO_LARGE", rel, "解压总量超过 128 MiB");
                files.Add((rel, full, length));
            }
        }

        long total = 0;
        foreach (var file in files)
        {
            total += file.Length;
            if (total > Depot.MaxPackageBytes)
                return Error("PACKAGE_TOO_LARGE", file.Rel, "解压总量超过 128 MiB");
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                byte[] data;
                try { data = File.ReadAllBytes(file.Full); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Error("UNREADABLE_ENTRY", file.Rel, "无法读取文件");
                }
                var entry = archive.CreateEntry(file.Rel, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var target = entry.Open();
                target.Write(data, 0, data.Length);
            }
        }

        zip = buffer.ToArray();
        return Ok();
    }

    static bool IsLink(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            return IsLink(new FileInfo(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    static bool IsLink(FileSystemInfo info)
    {
        try
        {
            if (info.LinkTarget != null) return true;
            return (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    static ValidationResult Ok() => new(Array.Empty<ValidationError>());

    static ValidationResult Error(string code, string? path, string reason) =>
        new(new[] { new ValidationError(code, path, reason) });
}
