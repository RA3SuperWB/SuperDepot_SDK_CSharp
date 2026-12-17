using System.IO.Compression;
using System.Security.Cryptography;
using SuperDepot;

const string manifest = "{\"key\":\"demo/score\",\"version\":\"1.2.0\",\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}";
const string code = "src/lua/core/main.lua";
static byte[] Pack(string? json, params string[] paths)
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

Check(PackageIdentity.SupportedTypes.SequenceEqual(new[] { PackageIdentity.LuaLibrary }) &&
      PackageIdentity.IsSupportedType("lua-library") && !PackageIdentity.IsSupportedType("wasm"),
    "supported types list");
var initRoot = Path.Combine(Path.GetTempPath(), "superdepot-init-" + Guid.NewGuid().ToString("N"), "demo-pkg");
var inited = Depot.Init(initRoot, "lua-library");
Check(inited.Succeeded && File.Exists(Path.Combine(initRoot, "superdepot.json")) &&
      inited.ConfirmFields!.SequenceEqual(new[] { "key", "version", "luaDir" }) &&
      File.ReadAllText(Path.Combine(initRoot, "superdepot.json")).Contains("\"type\":\"lua-library\"", StringComparison.Ordinal),
    "init writes lua-library manifest");
var initBytes = File.ReadAllBytes(Path.Combine(initRoot, "superdepot.json"));
var again = Depot.Init(initRoot, "lua-library");
Check(!again.Succeeded && again.Code == "ALREADY_EXISTS" &&
      File.ReadAllBytes(Path.Combine(initRoot, "superdepot.json")).SequenceEqual(initBytes),
    "init does not overwrite");
Check(!Depot.Init(initRoot + "-x", "nope").Succeeded &&
      Depot.Init(initRoot + "-x", "nope").Code == "UNSUPPORTED_TYPE" &&
      !Directory.Exists(initRoot + "-x"),
    "init rejects unknown type without writing");
Directory.Delete(Path.GetDirectoryName(initRoot)!, true);

var valid = Pack(manifest, code, "examples/demo.lua", "src/lua/test.LUA", "README.md");
Check(Depot.Validate(valid).IsValid, "implicit directories");
Reject(new byte[4], "INVALID_ARCHIVE");
Reject(Pack(null, code), "MANIFEST_MISSING");
Reject(Pack("{", code), "INVALID_MANIFEST");
Reject(Pack("{}", code), "INVALID_KEY");
Reject(Pack("{\"key\":\"demo/score\",\"version\":\"1.2.0\",\"type\":\"mod\",\"luaDir\":\"src/lua\"}", code), "UNSUPPORTED_TYPE");
Reject(Pack("{\"key\":\"demo/score\",\"version\":\"1.2.0\",\"type\":\"lua-library\",\"luaDir\":1}", code), "INVALID_LUA_DIR");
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

var store = new MemoryStore();
Check((await Depot.RegisterAsync(store, "demo/score", "lua-library")).Succeeded, "register before publish");
var before = store.Attempts.Count;
Check(!(await Depot.PublishAsync(store, "demo/score", bad)).Succeeded && store.Attempts.Count == before, "no upload");
var published = await Depot.PublishAsync(store, "demo/score", valid);
Check(published.Succeeded && published.Version == "1.2.0" &&
    store.Attempts[^2] == PackageIdentity.PackageObject("demo/score", "1.2.0") &&
    store.Attempts[^1] == PackageIdentity.IndexObject("demo/score", "1.2.0") &&
    PackageCodec.IsHighRatio(store.Objects[PackageIdentity.PackageObject("demo/score", "1.2.0")]) &&
    string.Equals(published.Digest,
        Convert.ToHexString(SHA256.HashData(store.Objects[PackageIdentity.PackageObject("demo/score", "1.2.0")])),
        StringComparison.OrdinalIgnoreCase), "publish lzma package before index");

var root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath("."), Guid.NewGuid().ToString())).FullName;
try
{
    string target = Path.Combine(root, "out");
    Check(!(await Depot.DownloadAsync(store, "demo/score", "1.2.0", target, "wrong")).IsValid &&
        !Directory.Exists(target), "no writes on digest failure");
    Check(!Depot.Import(bad, target).IsValid && !Directory.Exists(target), "no writes on unsafe entry");
    File.WriteAllText(Path.Combine(root, "probe"), "");
    bool sensitive = !File.Exists(Path.Combine(root, "PROBE"));
    var pair = Pack(manifest, code, "src/lua/core/MAIN.lua");
    var result = Depot.Import(pair, target);
    Check(result.IsValid == sensitive && Directory.Exists(target) == sensitive, "filesystem case rules");
    if (sensitive) Directory.Delete(target, true);
    Check((await Depot.DownloadAndImportAsync(store, "demo/score", "1.2.0", target, store.Objects.ContainsKey(PackageIdentity.IndexObject("demo/score", "1.2.0")) ? published.Digest : null)).IsValid &&
        File.ReadAllText(Directory.GetFiles(target, "*", SearchOption.AllDirectories).Single())
            == "error('never execute')" && File.Exists(Path.Combine(target, "core/main.lua")), "selective import");
    Check(!Depot.Import(valid, target).IsValid, "no overwrite");
    var full = Path.Combine(root, "full");
    Check((await Depot.DownloadAsync(store, "demo/score", "1.2.0", full)).IsValid &&
        File.Exists(Path.Combine(full, "superdepot.json")) &&
        File.Exists(Path.Combine(full, "src/lua/core/main.lua")), "full download keeps package root");
}
finally { Directory.Delete(root, true); }

await R2Tests.RunAsync((ok, name) => Check(ok, name));
await PublishingTests.RunAsync((ok, name) => Check(ok, name));
Check(CompressionProbe.SmallerThanDeflate(), "lzma smaller than deflate");
Check(CompressionProbe.RejectsHugeDictionary(), "lzma dictionary capped");
Console.WriteLine($"{passed} passed");
