using System.IO.Compression;
using System.Security.Cryptography;
using SuperDepot;

const string manifest = "{\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}";
const string code = "src/lua/core/main.lua";
static byte[] Pack(string json, params string[] paths)
{
    using var buffer = new MemoryStream();
    using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
    {
        if (json != null)
        {
            using var writer = new StreamWriter(zip.CreateEntry("superdepot.json").Open());
            writer.Write(json);
        }
        foreach (string path in paths)
        {
            var entry = zip.CreateEntry(path);
            if (path == "link") entry.ExternalAttributes = unchecked((int)0xa1ff0000);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("error('never execute')");
        }
    }
    return buffer.ToArray();
}

int passed = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name);
    passed++;
}
void Reject(byte[] bytes, string error) =>
    Check(Depot.Validate(bytes).Errors.Single().Code == error, error);

var valid = Pack(manifest, code, "examples/demo.lua", "src/lua/test.LUA", "README.md");
Check(Depot.Validate(valid).IsValid, "implicit directories");
Reject(new byte[4], "INVALID_ARCHIVE");
Reject(Pack(null, code), "MANIFEST_MISSING");
Reject(Pack("{", code), "INVALID_MANIFEST");
Reject(Pack("{}", code), "INVALID_TYPE");
Reject(Pack("{\"type\":\"mod\"}", code), "UNSUPPORTED_TYPE");
Reject(Pack("{\"type\":\"lua-library\",\"luaDir\":1}", code), "INVALID_LUA_DIR");
foreach (var path in new[] { "", "/lua", ".", "../lua", "C:/lua", "src//lua", "lua/", "src\\\\lua" })
    Reject(Pack(manifest.Replace("src/lua", path), code), "INVALID_LUA_DIR");
Reject(Pack(manifest, "src/Lua/main.lua"), "LUA_DIR_MISSING");
Reject(Pack(manifest, "src/lua"), "LUA_DIR_MISSING");
Reject(Pack(manifest, "src/lua/readme", "examples/demo.lua"), "LUA_DIR_EMPTY");
Reject(Pack(manifest, code, "link"), "INVALID_ENTRY");
Reject(Pack(manifest, code, code), "PATH_CONFLICT");
Reject(Pack(manifest, code, "src"), "PATH_CONFLICT");
var bad = Pack(manifest, code, "../escape");
Reject(bad, "INVALID_PATH");
Check(Depot.Validate(bad, "wrong").Errors.Single().Code == "DIGEST_MISMATCH", "digest first");
var store = new Store();
Check(!(await Depot.PublishAsync(store, "key", bad)).IsValid && store.Events == "", "no upload");
Check((await Depot.PublishAsync(store, "key", valid)).IsValid && store.Events == "UI" &&
    PackageCodec.IsHighRatio(store.Package) &&
    string.Equals(store.Digest, Convert.ToHexString(SHA256.HashData(store.Package)),
        StringComparison.OrdinalIgnoreCase), "publish lzma package before index");
var root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath("."), Guid.NewGuid().ToString())).FullName;
try
{
    string target = Path.Combine(root, "out");
    Check(!(await Depot.DownloadAndImportAsync(store, "key", target, "wrong")).IsValid &&
        !Directory.Exists(target), "no writes on digest failure");
    Check(!Depot.Import(bad, target).IsValid && !Directory.Exists(target), "no writes on unsafe entry");
    File.WriteAllText(Path.Combine(root, "probe"), "");
    bool sensitive = !File.Exists(Path.Combine(root, "PROBE"));
    var pair = Pack(manifest, code, "src/lua/core/MAIN.lua");
    var result = Depot.Import(pair, target);
    Check(result.IsValid == sensitive && Directory.Exists(target) == sensitive, "filesystem case rules");
    if (sensitive) Directory.Delete(target, true);
    Check((await Depot.DownloadAndImportAsync(store, "key", target, store.Digest)).IsValid &&
        File.ReadAllText(Directory.GetFiles(target, "*", SearchOption.AllDirectories).Single())
            == "error('never execute')" && File.Exists(Path.Combine(target, "core/main.lua")), "selective import");
    Check(!Depot.Import(valid, target).IsValid, "no overwrite");
}
finally { Directory.Delete(root, true); }

await R2Tests.RunAsync((ok, name) => Check(ok, name));
Check(CompressionProbe.SmallerThanDeflate(), "lzma smaller than deflate");
Check(CompressionProbe.RejectsHugeDictionary(), "lzma dictionary capped");
Console.WriteLine($"{passed} passed");

class Store : IPackageStore
{
    public string Events = "";
    public byte[] Package;
    public string Digest;
    public Task<byte[]> DownloadAsync(string key, CancellationToken token) => Task.FromResult(Package);
    public Task UploadAsync(string key, byte[] bytes, CancellationToken token)
    {
        Events += "U";
        Package = bytes;
        return Task.CompletedTask;
    }
    public Task UpdateIndexAsync(string key, string digest, CancellationToken token)
    {
        Events += "I";
        Digest = digest;
        return Task.CompletedTask;
    }
}
