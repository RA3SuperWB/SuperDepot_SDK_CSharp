using System.Text;

namespace SuperDepot;

public static class PackageIdentity
{
    public const string DefaultPublicBaseUrl = "https://superdepot-files.ra3superwb.com";
    public const string LuaLibrary = "lua-library";

    /// <summary>Supported package types. CLI list-types and init share this list with SDK validation.</summary>
    public static IReadOnlyList<string> SupportedTypes { get; } = new[] { LuaLibrary };

    public static bool IsKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key[0] == '/' || key[^1] == '/') return false;
        var parts = key.Split('/');
        if (parts.Length == 0) return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || part == "." || part.Contains("..", StringComparison.Ordinal))
                return false;
            foreach (var c in part)
            {
                var ok = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-';
                if (!ok) return false;
            }
        }
        return true;
    }

    public static bool IsVersion(string? version)
    {
        if (string.IsNullOrEmpty(version)) return false;
        var parts = version.Split('.');
        if (parts.Length != 3) return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || (part.Length > 1 && part[0] == '0')) return false;
            foreach (var c in part)
                if (c is < '0' or > '9') return false;
        }
        return true;
    }

    public static bool IsSupportedType(string? type)
    {
        if (string.IsNullOrEmpty(type)) return false;
        foreach (var supported in SupportedTypes)
            if (string.Equals(supported, type, StringComparison.Ordinal))
                return true;
        return false;
    }

    public static bool IsPackagePath(string path)
    {
        if (path.Length == 0) return false;
        foreach (var part in path.Split('/'))
        {
            if (part is "" or "." or "..") return false;
            if (part.IndexOf('\\') >= 0 || part.IndexOf(':') >= 0 || part.IndexOf('\0') >= 0)
                return false;
        }
        return true;
    }

    public static string DefinitionObject(string key) => "definitions/" + key + ".json";
    public static string PackageObject(string key, string version) => "packages/" + key + "/" + version;
    public static string IndexObject(string key, string version) => "index/" + key + "/" + version + ".sha256";
    public static string PackagesCatalogObject() => "catalog/packages.json";
    public static string VersionsCatalogObject(string key) => "catalog/versions/" + key + ".json";

    /// <summary>Sealed package bytes after unregister. Not part of the public download layout.</summary>
    public static string HistoryPackageObject(string key, string version) =>
        "history/packages/" + key + "/" + version;

    /// <summary>Sealed index bytes after unregister. Not part of the public download layout.</summary>
    public static string HistoryIndexObject(string key, string version) =>
        "history/index/" + key + "/" + version + ".sha256";

    public static byte[] DefinitionBytes(string key, string type) =>
        Encoding.UTF8.GetBytes("{\"key\":\"" + key + "\",\"type\":\"" + type + "\"}");
}
