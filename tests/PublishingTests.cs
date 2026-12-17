using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SuperDepot;

static class PublishingTests
{
    const string Key = "demo/score";
    const string Version = "1.2.0";

    public static async Task RunAsync(Action<bool, string> check)
    {
        check(!PackageIdentity.IsKey("demo//score") && !PackageIdentity.IsKey("demo/../x") &&
              !PackageIdentity.IsKey("demo/./x") && !PackageIdentity.IsKey("a..b") &&
              !PackageIdentity.IsKey("/demo") && PackageIdentity.IsKey("Demo_1.x-y/score"),
            "key grammar");
        check(PackageIdentity.IsVersion("0.0.0") && PackageIdentity.IsVersion("1.2.0") &&
              !PackageIdentity.IsVersion("01.2.0") && !PackageIdentity.IsVersion("1.02.0") &&
              !PackageIdentity.IsVersion("1.2") && !PackageIdentity.IsVersion("v1.2.0"),
            "version grammar");

        await RejectBeforeWrite(check);
        await RegistrationAndVersions(check);
        await FullPackageAndFailures(check);
        await InputsAndSymlink(check);
        await PublicReadAndCredentials(check);
        await OldLayoutIgnored(check);
        await CatalogAndUnregister(check);
    }

    static async Task RejectBeforeWrite(Action<bool, string> check)
    {
        var store = new MemoryStore();
        check((await Depot.RegisterAsync(store, Key, "lua-library")).Succeeded, "row2 register");
        var baseline = Snapshot(store);

        async Task Reject(byte[] package, string? version, string code, string name)
        {
            var result = await Depot.PublishAsync(store, Key, package, version);
            check(result.Kind == OperationKind.Failed && result.Code == code && Same(store, baseline), name);
        }

        await Reject(SampleZip("{\"key\":\"demo/score\",\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}"),
            null, "INVALID_VERSION", "row2 delete version");
        await Reject(SampleZip("{\"key\":\"demo/score\",\"version\":1.2,\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}"),
            null, "INVALID_VERSION", "row2 numeric version");
        await Reject(SampleZip(Manifest("01.2.0")), null, "INVALID_VERSION", "row2 leading zero");
        await Reject(SampleZip(Manifest(Version, "other/score")), null, "KEY_MISMATCH", "row2 changed key");
        await Reject(SampleZip("{\"key\":\"demo/score\",\"version\":\"1.2.0\",\"type\":\"lua-library\",\"luaDir\":\"missing\"}"),
            null, "LUA_DIR_MISSING", "row2 broken luaDir");
        await Reject(SampleZip("{\"version\":\"1.2.0\",\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}"),
            null, "INVALID_KEY", "row2 do not fill key from argument");
        await Reject(SampleZip(Manifest(Version)), "9.9.9", "VERSION_MISMATCH", "row2 explicit version mismatch");

        var ok = await Depot.PublishAsync(store, Key, SampleZip(Manifest(Version)));
        check(ok.Succeeded && ok.Version == Version, "row2 legal manifest publishes");
    }

    static async Task RegistrationAndVersions(Action<bool, string> check)
    {
        var store = new MemoryStore();
        var unregistered = await Depot.PublishAsync(store, Key, SampleZip(Manifest(Version)));
        check(unregistered.Code == "NOT_REGISTERED" && store.Attempts.Count == 0, "row3 publish before register writes nothing");

        var registered = await Depot.RegisterAsync(store, Key, "lua-library");
        var definition = store.Objects[PackageIdentity.DefinitionObject(Key)].ToArray();
        check(registered.Succeeded &&
              Encoding.UTF8.GetString(definition) == "{\"key\":\"demo/score\",\"type\":\"lua-library\"}",
            "row3 register writes identity only");
        var duplicate = await Depot.RegisterAsync(store, Key, "lua-library");
        check(duplicate.AlreadyExists && store.Objects[PackageIdentity.DefinitionObject(Key)].SequenceEqual(definition) &&
              store.Attempts.Count(a => a.StartsWith("definitions/", StringComparison.Ordinal)) == 1,
            "row3 duplicate register keeps definition");

        var first = await Depot.PublishAsync(store, Key, SampleZip(Manifest(Version)));
        var packageKey = PackageIdentity.PackageObject(Key, Version);
        var indexKey = PackageIdentity.IndexObject(Key, Version);
        var packageBytes = store.Objects[packageKey].ToArray();
        var indexBytes = store.Objects[indexKey].ToArray();
        check(first.Succeeded && store.Attempts.IndexOf(packageKey) < store.Attempts.IndexOf(indexKey),
            "row3 publish 1.2.0 package then index");

        var repeat = await Depot.PublishAsync(store, Key, SampleZip(Manifest(Version), "return 9\n"));
        check(repeat.AlreadyExists && store.Objects[packageKey].SequenceEqual(packageBytes) &&
              store.Objects[indexKey].SequenceEqual(indexBytes),
            "row3 repeat publish does not overwrite");

        var next = await Depot.PublishAsync(store, Key, SampleZip(Manifest("1.2.1"), "return 9\n"));
        check(next.Succeeded && store.Objects[packageKey].SequenceEqual(packageBytes),
            "row3 version 1.2.1 leaves 1.2.0 bytes");

        var root = TempRoot();
        try
        {
            var oldOut = Path.Combine(root, "old");
            var newOut = Path.Combine(root, "new");
            check((await Depot.DownloadAsync(store, Key, Version, oldOut)).IsValid &&
                  File.ReadAllText(Path.Combine(oldOut, "src/lua/score/init.lua")) == "return 1\n" &&
                  File.Exists(Path.Combine(oldOut, "superdepot.json")),
                "row3 download 1.2.0");
            check((await Depot.DownloadAsync(store, Key, "1.2.1", newOut)).IsValid &&
                  File.ReadAllText(Path.Combine(newOut, "src/lua/score/init.lua")) == "return 9\n",
                "row3 download 1.2.1 independently");
        }
        finally { Directory.Delete(root, true); }

        store.FailDefinitionRead = true;
        var before = store.Attempts.Count;
        var timedOut = await Depot.PublishAsync(store, Key, SampleZip(Manifest("1.2.2")));
        check(timedOut.Code == "DEFINITION_READ_FAILED" && store.Attempts.Count == before &&
              !store.Objects.ContainsKey(PackageIdentity.PackageObject(Key, "1.2.2")),
            "row3 definition timeout writes nothing");

        var packageHttp = new RecordingR2 { FailPackageWrite = true };
        using (var remotePackage = Remote(packageHttp))
        {
            check((await Depot.RegisterAsync(remotePackage, Key, "lua-library")).Succeeded, "row4 http register before package failure");
            var failed = await Depot.PublishAsync(remotePackage, Key, SampleZip(Manifest(Version)));
            check(failed.Code == "PACKAGE_WRITE_FAILED" &&
                  !packageHttp.Objects.ContainsKey(PackageIdentity.IndexObject(Key, Version)),
                "row4 http package failure does not write index");
        }
        var indexHttp = new RecordingR2 { FailIndexWrite = true };
        using (var remoteIndex = Remote(indexHttp))
        {
            await Depot.RegisterAsync(remoteIndex, Key, "lua-library");
            var failed = await Depot.PublishAsync(remoteIndex, Key, SampleZip(Manifest(Version)));
            check(failed.Kind == OperationKind.Incomplete &&
                  !indexHttp.Objects.ContainsKey(PackageIdentity.IndexObject(Key, Version)) &&
                  indexHttp.Objects.ContainsKey(PackageIdentity.PackageObject(Key, Version)),
                "row4 http index failure leaves an incomplete publish");
        }

        var http = new RecordingR2 { CancelDefinitionRead = true };
        using var remote = Remote(http);
        var remoteTimeout = await Depot.PublishAsync(remote, Key, SampleZip(Manifest(Version)));
        check(remoteTimeout.Code == "DEFINITION_READ_FAILED" && http.PutCount == 0, "row3 http timeout writes nothing");
    }

    static async Task FullPackageAndFailures(Action<bool, string> check)
    {
        var files = SampleFiles();
        var root = TempRoot();
        var source = Path.Combine(root, "score");
        try
        {
            WriteTree(source, files);
            var store = new MemoryStore();
            check((await Depot.RegisterAsync(store, Key, "lua-library")).Succeeded, "row4 register sample");
            var published = await Depot.PublishPathAsync(store, Key, source);
            check(published.Succeeded, "row4 publish sample");
            var stored = store.Objects[PackageIdentity.PackageObject(Key, Version)];
            var entries = Entries(stored);
            check(entries.Count == 7 && files.All(f =>
                    entries.TryGetValue(f.Path, out var bytes) && bytes.SequenceEqual(f.Bytes)),
                "row4 keeps all seven files and original bytes");
            check(entries.ContainsKey("superdepot.json") && !entries.Keys.Any(k => k.StartsWith("score/", StringComparison.Ordinal)),
                "row4 manifest stays at package root");

            var downloaded = Path.Combine(root, "downloaded");
            check((await Depot.DownloadAsync(store, Key, Version, downloaded)).IsValid, "row4 download full package");
            var extracted = Directory.GetFiles(downloaded, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(downloaded, p).Replace('\\', '/'))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            check(extracted.SequenceEqual(files.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal)) &&
                  files.All(f => File.ReadAllBytes(Path.Combine(downloaded, f.Path.Replace('/', Path.DirectorySeparatorChar)))
                      .SequenceEqual(f.Bytes)),
                "row4 download matches every published path and byte");

            var destination = Path.Combine(root, "imported");
            check((await Depot.DownloadAndImportAsync(store, Key, Version, destination)).IsValid, "row4 lua import");
            var imported = Directory.GetFiles(destination, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(destination, p).Replace('\\', '/'))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            check(imported.SequenceEqual(new[] { "score/init.lua", "score/rank.lua" }), "row4 imports only two lua files");

            var packageFail = new MemoryStore();
            await Depot.RegisterAsync(packageFail, Key, "lua-library");
            packageFail.Intercept = key => key.StartsWith("packages/", StringComparison.Ordinal)
                ? new ObjectWrite(ObjectWriteStatus.Failed, "模拟包写失败") : null;
            var failedPackage = await Depot.PublishPathAsync(packageFail, Key, source);
            check(failedPackage.Code == "PACKAGE_WRITE_FAILED" &&
                  !packageFail.Attempts.Any(a => a.StartsWith("index/", StringComparison.Ordinal)) &&
                  !packageFail.Objects.Keys.Any(k => k.StartsWith("packages/", StringComparison.Ordinal) ||
                                                     k.StartsWith("index/", StringComparison.Ordinal)),
                "row4 package write failure skips index");

            var indexFail = new MemoryStore();
            await Depot.RegisterAsync(indexFail, Key, "lua-library");
            indexFail.Intercept = key => key.StartsWith("index/", StringComparison.Ordinal)
                ? new ObjectWrite(ObjectWriteStatus.Failed, "模拟索引写失败") : null;
            var failedIndex = await Depot.PublishPathAsync(indexFail, Key, source);
            check(failedIndex.Kind == OperationKind.Incomplete && failedIndex.Code == "INDEX_WRITE_FAILED" &&
                  indexFail.Objects.ContainsKey(PackageIdentity.PackageObject(Key, Version)) &&
                  !indexFail.Objects.ContainsKey(PackageIdentity.IndexObject(Key, Version)),
                "row4 index failure is incomplete");
            var orphan = Path.Combine(root, "orphan");
            check(!(await Depot.DownloadAsync(indexFail, Key, Version, orphan)).IsValid &&
                  !Directory.Exists(orphan), "row4 orphan package is not downloaded");

            var tamper = new MemoryStore();
            await Depot.RegisterAsync(tamper, Key, "lua-library");
            check((await Depot.PublishPathAsync(tamper, Key, source)).Succeeded, "row4 publish before tamper");
            var key = PackageIdentity.PackageObject(Key, Version);
            var mutated = tamper.Objects[key].ToArray();
            mutated[mutated.Length / 2] ^= 0x5a;
            tamper.Objects[key] = mutated;
            var tainted = Path.Combine(root, "tainted");
            var tampered = await Depot.DownloadAsync(tamper, Key, Version, tainted);
            check(!tampered.IsValid && tampered.Errors.Single().Code == "DIGEST_MISMATCH" && !Directory.Exists(tainted),
                "row4 tampered package writes nothing");

            indexFail.Intercept = null;
            var healed = await Depot.PublishPathAsync(indexFail, Key, source);
            check(healed.Succeeded && indexFail.Objects.ContainsKey(PackageIdentity.IndexObject(Key, Version)) &&
                  indexFail.Attempts.Count(a => a == PackageIdentity.PackageObject(Key, Version)) == 1,
                "row4 retry writes only the missing index when bytes match");
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task InputsAndSymlink(Action<bool, string> check)
    {
        var files = SampleFiles();
        var root = TempRoot();
        try
        {
            var source = Path.Combine(root, "score");
            WriteTree(source, files);
            var zip = ZipOf(files);
            var sdpk = PackageCodec.ToStoredPackage(zip);
            var unpacked = new List<Dictionary<string, byte[]>>();
            foreach (var (name, publish) in new (string, Func<MemoryStore, Task<OperationResult>>)[]
            {
                ("directory", store => Depot.PublishPathAsync(store, Key, source)),
                ("zip", store => Depot.PublishAsync(store, Key, zip)),
                ("sdpk", store => Depot.PublishAsync(store, Key, sdpk))
            })
            {
                var store = new MemoryStore();
                check((await Depot.RegisterAsync(store, Key, "lua-library")).Succeeded, "row5 register " + name);
                check((await publish(store)).Succeeded, "row5 publish " + name);
                var entries = Entries(store.Objects[PackageIdentity.PackageObject(Key, Version)]);
                check(entries.ContainsKey("superdepot.json"), "row5 manifest root " + name);
                unpacked.Add(entries);
            }
            check(SameEntries(unpacked[0], unpacked[1]) && SameEntries(unpacked[1], unpacked[2]) &&
                  files.All(f => unpacked[0][f.Path].SequenceEqual(f.Bytes)),
                "row5 directory zip and sdpk unpack to the same bytes");

            var hiddenRoot = Path.Combine(root, "hidden");
            var hiddenFiles = files.Append((".note", Encoding.UTF8.GetBytes("kept"))).ToArray();
            WriteTree(hiddenRoot, hiddenFiles);
            var hiddenStore = new MemoryStore();
            await Depot.RegisterAsync(hiddenStore, Key, "lua-library");
            check((await Depot.PublishPathAsync(hiddenStore, Key, hiddenRoot)).Succeeded &&
                  Entries(hiddenStore.Objects[PackageIdentity.PackageObject(Key, Version)]).ContainsKey(".note"),
                "row5 hidden file is kept");

            var danger = Path.Combine(root, "danger");
            WriteTree(danger, files);
            File.CreateSymbolicLink(Path.Combine(danger, "escape"), "/etc/hosts");
            var dangerStore = new MemoryStore();
            await Depot.RegisterAsync(dangerStore, Key, "lua-library");
            var attempts = dangerStore.Attempts.Count;
            var rejected = await Depot.PublishPathAsync(dangerStore, Key, danger);
            check(rejected.Code == "INVALID_ENTRY" && dangerStore.Attempts.Count == attempts &&
                  !dangerStore.Objects.Keys.Any(k => k.StartsWith("packages/", StringComparison.Ordinal)),
                "row5 symlink directory writes nothing");
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task PublicReadAndCredentials(Action<bool, string> check)
    {
        var prefixed = new RecordingR2 { PublicHost = "files.test.local", PublicPrefix = "cdn" };
        using (var store = new R2PackageStore(
                   new R2Credentials("acct", "AKIA_OK", "rw-secret-value-bbbbbbbb", "demo-bucket",
                       endpoint: "https://r2.test.local/"),
                   prefixed, disposeHandler: false,
                   publicBaseUrl: "https://files.test.local/cdn"))
        {
            check((await Depot.RegisterAsync(store, Key, "lua-library")).Succeeded, "row6 prefixed register");
            check((await Depot.PublishAsync(store, Key, SampleZip(Manifest(Version)))).Succeeded, "row6 prefixed publish");
            check(prefixed.Hits.Where(h => h.Method == "GET").All(h =>
                      h.Uri.Host == "files.test.local" && h.Uri.AbsolutePath.StartsWith("/cdn/", StringComparison.Ordinal) &&
                      !h.Uri.AbsolutePath.Contains("demo-bucket", StringComparison.Ordinal) &&
                      string.IsNullOrEmpty(h.Authorization)) &&
                  prefixed.Hits.Where(h => h.Method == "PUT").All(h =>
                      h.Uri.Host == "r2.test.local" && h.Uri.AbsolutePath.Contains("/demo-bucket/", StringComparison.Ordinal)) &&
                  prefixed.Hits.Where(h => h.Method == "PUT" && !h.Uri.AbsolutePath.Contains("/catalog/", StringComparison.Ordinal))
                      .All(h => h.IfNoneMatch != null && h.IfNoneMatch.Contains('*')) &&
                  prefixed.Hits.Where(h => h.Method == "PUT" && h.Uri.AbsolutePath.Contains("/catalog/", StringComparison.Ordinal))
                      .All(h => h.IfNoneMatch == null),
                "row6 anonymous prefixed reads and signed writes");
            var readRoot = TempRoot();
            try
            {
                var imported = await Depot.DownloadAsync(store, Key, Version, Path.Combine(readRoot, "out"));
                check(imported.IsValid &&
                      File.ReadAllText(Path.Combine(readRoot, "out", "src/lua/score/init.lua")) == "return 1\n" &&
                      File.Exists(Path.Combine(readRoot, "out", "superdepot.json")),
                    "row6 prefixed anonymous download");
            }
            finally { Directory.Delete(readRoot, true); }
        }

        var idle = new RecordingR2();
        using (var store = new R2PackageStore(null, idle, disposeHandler: false,
                   publicBaseUrl: "https://superdepot-files.ra3superwb.com"))
        {
            var read = await store.ReadAsync(PackageIdentity.IndexObject(Key, Version));
            check(read.Status == ObjectReadStatus.Missing && idle.Hits.Count == 1 &&
                  idle.Hits[0].Uri.Host == "superdepot-files.ra3superwb.com" &&
                  string.IsNullOrEmpty(idle.Hits[0].Authorization) && idle.PutCount == 0,
                "row6 default public base is anonymous");
            var denied = await Depot.RegisterAsync(store, Key, "lua-library");
            check(denied.Code == "CREDENTIALS_MISSING" && idle.PutCount == 0, "row6 no credentials do not write");
        }

        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "from-env-access");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "from-env-secret-should-never-be-used");
        try
        {
            var envHandler = new RecordingR2();
            envHandler.Objects[PackageIdentity.DefinitionObject(Key)] =
                PackageIdentity.DefinitionBytes(Key, "lua-library");
            using var envStore = new R2PackageStore(null, envHandler, disposeHandler: false,
                publicBaseUrl: "https://files.test.local/");
            var envWrite = await Depot.PublishAsync(envStore, Key, SampleZip(Manifest(Version)));
            check(envWrite.Code == "CREDENTIALS_MISSING" && envHandler.PutCount == 0 &&
                  envHandler.Hits.All(h => h.Authorization == null ||
                      !h.Authorization.Contains("from-env", StringComparison.OrdinalIgnoreCase)),
                "row6 environment credentials are ignored");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", null);
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
        }
    }

    static async Task OldLayoutIgnored(Action<bool, string> check)
    {
        var store = new MemoryStore();
        check((await Depot.RegisterAsync(store, Key, "lua-library")).Succeeded, "old layout register");
        var legacy = SampleZip(Manifest(Version));
        store.Objects["packages/" + Key] = legacy;
        store.Objects["index/" + Key + ".sha256"] = Encoding.UTF8.GetBytes(
            Convert.ToHexString(SHA256.HashData(legacy)) + "\n");
        var root = TempRoot();
        try
        {
            var target = Path.Combine(root, "legacy");
            var imported = await Depot.DownloadAsync(store, Key, Version, target);
            check(imported.Errors.Single().Code is "INDEX_MISSING" or "VERSION_UNAVAILABLE" &&
                  !Directory.Exists(target) &&
                  store.Objects["packages/" + Key].SequenceEqual(legacy),
                "old versionless objects are not a version index");
        }
        finally { Directory.Delete(root, true); }

        var mismatch = new MemoryStore();
        mismatch.Objects[PackageIdentity.DefinitionObject(Key)] =
            Encoding.UTF8.GetBytes("{\"key\":\"other/score\",\"type\":\"lua-library\"}");
        var bad = await Depot.PublishAsync(mismatch, Key, SampleZip(Manifest(Version)));
        check(bad.Code == "DEFINITION_INVALID" &&
              !mismatch.Attempts.Any(a => a.StartsWith("packages/", StringComparison.Ordinal)),
            "definition key mismatch stops before package write");
    }

    static async Task CatalogAndUnregister(Action<bool, string> check)
    {
        const string other = "demo/alpha";
        var store = new MemoryStore();
        var empty = await Depot.ListPackagesAsync(store);
        check(empty.Status == CatalogQueryStatus.Ok && empty.Packages.Count == 0, "row7 empty package list");

        store.FailCatalogRead = true;
        var failedList = await Depot.ListPackagesAsync(store);
        check(failedList.Status == CatalogQueryStatus.Failed && failedList.Code == "CATALOG_READ_FAILED",
            "row7 package list read failure");
        store.FailCatalogRead = false;

        check((await Depot.RegisterAsync(store, Key, "lua-library")).Succeeded, "row7 register A");
        check((await Depot.RegisterAsync(store, other, "lua-library")).Succeeded, "row7 register B");
        var listed = await Depot.ListPackagesAsync(store);
        check(listed.Status == CatalogQueryStatus.Ok &&
              listed.Packages.Select(p => p.Key).SequenceEqual(new[] { other, Key }),
            "row7 package list after register");

        var registration = await Depot.GetRegistrationAsync(store, Key);
        check(registration.Status == RegistrationStatus.Registered && registration.Type == "lua-library",
            "row7 registration lookup");
        store.FailDefinitionRead = true;
        var lookupFail = await Depot.GetRegistrationAsync(store, Key);
        check(lookupFail.Status == RegistrationStatus.Failed && lookupFail.Code == "DEFINITION_READ_FAILED",
            "row7 registration query failure is not unregistered");
        store.FailDefinitionRead = false;

        check((await Depot.PublishAsync(store, Key, SampleZip(Manifest("1.0.0")))).Succeeded, "row7 publish 1.0.0");
        check((await Depot.PublishAsync(store, Key, SampleZip(Manifest("1.0.1"), "return 2\n"))).Succeeded,
            "row7 publish 1.0.1");
        var versions = await Depot.ListVersionsAsync(store, Key);
        check(versions.Status == CatalogQueryStatus.Ok &&
              versions.Versions.SequenceEqual(new[] { "1.0.0", "1.0.1" }),
            "row7 version list");

        var packageKey = PackageIdentity.PackageObject(Key, "1.0.0");
        var indexKey = PackageIdentity.IndexObject(Key, "1.0.0");
        var historyPackageKey = PackageIdentity.HistoryPackageObject(Key, "1.0.0");
        var historyIndexKey = PackageIdentity.HistoryIndexObject(Key, "1.0.0");
        var packageBytes = store.Objects[packageKey].ToArray();
        var indexBytes = store.Objects[indexKey].ToArray();
        var package101 = store.Objects[PackageIdentity.PackageObject(Key, "1.0.1")].ToArray();
        var index101 = store.Objects[PackageIdentity.IndexObject(Key, "1.0.1")].ToArray();
        var versionCatalog = store.Objects[PackageIdentity.VersionsCatalogObject(Key)].ToArray();

        check((await Depot.UnregisterAsync(store, Key)).Succeeded, "row7 unregister");
        check(!store.Objects.ContainsKey(PackageIdentity.DefinitionObject(Key)), "row7 definition removed");
        var after = await Depot.ListPackagesAsync(store);
        check(after.Status == CatalogQueryStatus.Ok &&
              after.Packages.Select(p => p.Key).SequenceEqual(new[] { other }),
            "row7 package list drops unregistered key");
        var versionsAfter = await Depot.ListVersionsAsync(store, Key);
        check(versionsAfter.Status == CatalogQueryStatus.Ok &&
              versionsAfter.Versions.SequenceEqual(new[] { "1.0.0", "1.0.1" }) &&
              store.Objects[PackageIdentity.VersionsCatalogObject(Key)].SequenceEqual(versionCatalog) &&
              !store.Objects.ContainsKey(packageKey) &&
              !store.Objects.ContainsKey(indexKey) &&
              !store.Objects.ContainsKey(PackageIdentity.PackageObject(Key, "1.0.1")) &&
              !store.Objects.ContainsKey(PackageIdentity.IndexObject(Key, "1.0.1")) &&
              store.Objects[historyPackageKey].SequenceEqual(packageBytes) &&
              store.Objects[historyIndexKey].SequenceEqual(indexBytes) &&
              store.Objects[PackageIdentity.HistoryPackageObject(Key, "1.0.1")].SequenceEqual(package101) &&
              store.Objects[PackageIdentity.HistoryIndexObject(Key, "1.0.1")].SequenceEqual(index101),
            "row7 public objects sealed to history after unregister");
        var missing = await Depot.GetRegistrationAsync(store, Key);
        check(missing.Status == RegistrationStatus.NotRegistered && missing.Code == "NOT_REGISTERED",
            "row7 unregistered lookup");

        var root = TempRoot();
        try
        {
            var blocked = Path.Combine(root, "blocked");
            var blockedGet = await Depot.DownloadAsync(store, Key, "1.0.0", blocked);
            check(!blockedGet.IsValid && blockedGet.Errors.Single().Code == "NOT_REGISTERED" &&
                  !Directory.Exists(blocked),
                "row7 download blocked after unregister");
        }
        finally { Directory.Delete(root, true); }

        check((await Depot.PublishAsync(store, Key, SampleZip(Manifest("1.0.2")))).Code == "NOT_REGISTERED",
            "row7 publish after unregister requires register");
        check((await Depot.RegisterAsync(store, Key, "lua-library")).Succeeded, "row7 re-register");
        check(store.Objects[packageKey].SequenceEqual(packageBytes) &&
              store.Objects[indexKey].SequenceEqual(indexBytes) &&
              !store.Objects.ContainsKey(historyPackageKey) &&
              !store.Objects.ContainsKey(historyIndexKey),
            "row7 re-register restores sealed public objects");
        check((await Depot.PublishAsync(store, Key, SampleZip(Manifest("1.0.2"), "return 3\n"))).Succeeded,
            "row7 publish after re-register");
        check(store.Objects[packageKey].SequenceEqual(packageBytes), "row7 old version unchanged after re-register");

        root = TempRoot();
        try
        {
            var latestOut = Path.Combine(root, "latest");
            check((await Depot.DownloadAsync(store, Key, null, latestOut)).IsValid &&
                  File.ReadAllText(Path.Combine(latestOut, "src/lua/score/init.lua")) == "return 3\n",
                "row7 latest defaults to highest version");
            var latestWord = Path.Combine(root, "latest-word");
            check((await Depot.DownloadAsync(store, Key, "latest", latestWord)).IsValid &&
                  File.ReadAllText(Path.Combine(latestWord, "src/lua/score/init.lua")) == "return 3\n",
                "row7 latest keyword");

            check((await Depot.RetractAsync(store, Key, "1.0.2")).Succeeded, "row7 retract highest");
            var afterRetract = await Depot.ListVersionsAsync(store, Key);
            check(afterRetract.Versions.SequenceEqual(new[] { "1.0.0", "1.0.1" }) &&
                  !store.Objects.ContainsKey(PackageIdentity.PackageObject(Key, "1.0.2")) &&
                  !store.Objects.ContainsKey(PackageIdentity.IndexObject(Key, "1.0.2")),
                "row7 retract removes catalog entry and objects");
            var fallback = Path.Combine(root, "fallback");
            check((await Depot.DownloadAsync(store, Key, "latest", fallback)).IsValid &&
                  File.ReadAllText(Path.Combine(fallback, "src/lua/score/init.lua")) == "return 2\n",
                "row7 latest falls back after retract");
            var gone = Path.Combine(root, "gone");
            check(!(await Depot.DownloadAsync(store, Key, "1.0.2", gone)).IsValid && !Directory.Exists(gone),
                "row7 retracted version not downloadable");

            check((await Depot.RetractAsync(store, Key, "1.0.1")).Succeeded, "row7 retract 1.0.1");
            check((await Depot.RetractAsync(store, Key, "1.0.0")).Succeeded, "row7 retract 1.0.0");
            var emptyVersions = await Depot.ListVersionsAsync(store, Key);
            check(emptyVersions.Versions.Count == 0, "row7 all versions retracted");
            var noVer = Path.Combine(root, "no-ver");
            var noVerResult = await Depot.DownloadAsync(store, Key, "latest", noVer);
            check(!noVerResult.IsValid && noVerResult.Errors.Single().Code == "NO_VERSION" &&
                  !Directory.Exists(noVer),
                "row7 latest fails with no versions");
            var dupRetract = await Depot.RetractAsync(store, Key, "1.0.0");
            check(dupRetract.AlreadyExists && dupRetract.Code == "VERSION_NOT_PUBLISHED",
                "row7 duplicate retract");
        }
        finally { Directory.Delete(root, true); }

        var again = await Depot.UnregisterAsync(store, Key);
        check(again.Succeeded, "row7 second unregister path cleaned");
        var duplicate = await Depot.UnregisterAsync(store, Key);
        check(duplicate.AlreadyExists && duplicate.Code == "NOT_REGISTERED", "row7 duplicate unregister");

        var denied = new RecordingR2();
        denied.Objects[PackageIdentity.DefinitionObject(Key)] = PackageIdentity.DefinitionBytes(Key, "lua-library");
        denied.Objects[PackageIdentity.VersionsCatalogObject(Key)] =
            Encoding.UTF8.GetBytes("{\"key\":\"demo/score\",\"versions\":[\"1.0.0\"]}");
        using (var remote = new R2PackageStore(null, denied, disposeHandler: false,
                   publicBaseUrl: "https://files.test.local/"))
        {
            var noCred = await Depot.UnregisterAsync(remote, Key);
            check(noCred.Code == "CREDENTIALS_MISSING" && denied.Hits.All(h => h.Method != "DELETE") &&
                  denied.Objects.ContainsKey(PackageIdentity.DefinitionObject(Key)),
                "row7 unregister without credentials");
            var noCredRetract = await Depot.RetractAsync(remote, Key, "1.0.0");
            check(noCredRetract.Code == "CREDENTIALS_MISSING" &&
                  denied.Hits.All(h => h.Method != "DELETE" && h.Method != "PUT"),
                "row7 retract without credentials is rejected");
        }
    }

    static (string Path, byte[] Bytes)[] SampleFiles(string version = Version, string lua = "return 1\n") => new[]
    {
        ("superdepot.json", Encoding.UTF8.GetBytes(Manifest(version, title: true))),
        ("README.md", Encoding.UTF8.GetBytes("readme\n")),
        ("LICENSE", Encoding.UTF8.GetBytes("mit\n")),
        ("docs/api.md", Encoding.UTF8.GetBytes("api\n")),
        ("examples/demo.lua", Encoding.UTF8.GetBytes("print('ex')\n")),
        ("src/lua/score/init.lua", Encoding.UTF8.GetBytes(lua)),
        ("src/lua/score/rank.lua", Encoding.UTF8.GetBytes("return 2\n"))
    };

    static string Manifest(string version, string key = Key, string luaDir = "src/lua", bool title = false)
    {
        var tail = title ? ",\"title\":\"Score\"" : "";
        return "{\"key\":\"" + key + "\",\"version\":\"" + version + "\",\"type\":\"lua-library\",\"luaDir\":\"" +
               luaDir + "\"" + tail + "}";
    }

    static byte[] SampleZip(string json, string lua = "return 1\n")
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            WriteEntry(zip, "superdepot.json", Encoding.UTF8.GetBytes(json));
            WriteEntry(zip, "src/lua/score/init.lua", Encoding.UTF8.GetBytes(lua));
            WriteEntry(zip, "src/lua/score/rank.lua", Encoding.UTF8.GetBytes("return 2\n"));
        }
        return buffer.ToArray();
    }

    static byte[] ZipOf(IEnumerable<(string Path, byte[] Bytes)> files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            foreach (var file in files)
                WriteEntry(zip, file.Path, file.Bytes);
        }
        return buffer.ToArray();
    }

    static void WriteEntry(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.NoCompression);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    static void WriteTree(string root, IEnumerable<(string Path, byte[] Bytes)> files)
    {
        foreach (var file in files)
        {
            var full = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, file.Bytes);
        }
    }

    static Dictionary<string, byte[]> Entries(byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(PackageCodec.OpenZip(package)), ZipArchiveMode.Read);
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            map[entry.FullName] = buffer.ToArray();
        }
        return map;
    }

    static bool SameEntries(Dictionary<string, byte[]> left, Dictionary<string, byte[]> right) =>
        left.Count == right.Count && left.All(pair =>
            right.TryGetValue(pair.Key, out var bytes) && bytes.SequenceEqual(pair.Value));

    static Dictionary<string, byte[]> Snapshot(MemoryStore store) =>
        store.Objects.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);

    static bool Same(MemoryStore store, Dictionary<string, byte[]> snapshot) =>
        store.Objects.Count == snapshot.Count && snapshot.All(pair =>
            store.Objects.TryGetValue(pair.Key, out var bytes) && bytes.SequenceEqual(pair.Value));

    static R2PackageStore Remote(RecordingR2 handler) =>
        new(new R2Credentials("acct", "AKIA_OK", "rw-secret-value-bbbbbbbb", "demo-bucket",
                endpoint: "https://r2.test.local/"),
            handler, disposeHandler: false, publicBaseUrl: "https://files.test.local/");

    static string TempRoot() =>
        Directory.CreateDirectory(Path.Combine(Path.GetFullPath("."), "superdepot-pub-" + Guid.NewGuid().ToString("N"))).FullName;
}
