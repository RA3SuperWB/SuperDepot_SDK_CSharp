using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using SuperDepot;

static class R2Tests
{
    public static async Task<int> RunAsync(Action<bool, string> check)
    {
        var auth = AwsSigV4.SignAwsGetObjectExample();
        check(auth.EndsWith("Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41",
            StringComparison.Ordinal), "sigv4 aws get vector");

        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "from-env-access");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "from-env-secret-should-never-be-used");
        Environment.SetEnvironmentVariable("R2_ACCESS_KEY_ID", "from-env-r2");
        Environment.SetEnvironmentVariable("R2_SECRET_ACCESS_KEY", "from-env-r2-secret");
        try
        {
            try
            {
                _ = R2Credentials.FromConfig(new R2Config
                {
                    AccountId = "acct",
                    AccessKeyId = "",
                    SecretAccessKey = "secret",
                    Bucket = "bucket"
                });
                check(false, "missing access key rejected");
            }
            catch (ArgumentException ex)
            {
                check(ex.ParamName is "accessKeyId" or "AccessKeyId", "missing access key rejected");
            }

            try
            {
                _ = new R2Credentials("acct", "key", "secret", "");
                check(false, "missing bucket rejected");
            }
            catch (ArgumentException ex)
            {
                check(ex.ParamName is "bucket" or "Bucket", "missing bucket rejected");
            }

            var wrongSecret = "super-secret-value-WRONG-0001";
            var wrongHandler = new RecordingR2
            {
                DenyAccessKey = "AKIA_WRONG",
                DenyBody = "InvalidAccessKeyId " + wrongSecret
            };
            using (var wrongStore = Store(new R2Credentials("acct", "AKIA_WRONG", wrongSecret, "demo-bucket",
                       endpoint: "https://r2.test.local/"), wrongHandler))
            {
                var denied = await wrongStore.CreateAsync("definitions/demo/score.json",
                    Encoding.UTF8.GetBytes("{}"), "application/json");
                check(denied.Status == ObjectWriteStatus.Rejected &&
                      (denied.Detail ?? "").Contains("403", StringComparison.Ordinal) &&
                      (denied.Detail ?? "").Contains("写权限", StringComparison.Ordinal) &&
                      !(denied.Detail ?? "").Contains(wrongSecret, StringComparison.Ordinal),
                    "wrong credentials 403 redacted");
            }

            var bare = new RecordingR2();
            using (var noCreds = new R2PackageStore(null, bare, disposeHandler: true,
                       publicBaseUrl: "https://files.test.local/"))
            {
                var missing = await noCreds.CreateAsync("definitions/demo/score.json",
                    new byte[] { 1 }, "application/json");
                check(missing.Status == ObjectWriteStatus.Rejected &&
                      missing.Detail == "缺少写入凭证" && bare.PutCount == 0,
                    "missing credentials send no write");
            }

            var readOnlySecret = "readonly-secret-value-aaaa";
            var readHandler = new RecordingR2
            {
                DenyAccessKey = "AKIA_RO",
                DenyBody = "AccessDenied secret=" + readOnlySecret
            };
            readHandler.Objects["packages/demo/score/1.2.0"] = Encoding.UTF8.GetBytes("pkg");
            using (var readStore = Store(new R2Credentials("acct", "AKIA_RO", readOnlySecret, "demo-bucket",
                       endpoint: "https://r2.test.local/"), readHandler))
            {
                var downloaded = await readStore.ReadAsync("packages/demo/score/1.2.0");
                check(downloaded.Status == ObjectReadStatus.Found &&
                      downloaded.Bytes!.SequenceEqual(Encoding.UTF8.GetBytes("pkg")) &&
                      !readHandler.AuthOnGet && !readHandler.GetOnWriteHost,
                    "readonly anonymous download");
                var upload = await readStore.CreateAsync("packages/demo/score/1.2.0",
                    Encoding.UTF8.GetBytes("new"), "application/octet-stream");
                check(upload.Status == ObjectWriteStatus.Rejected &&
                      (upload.Detail ?? "").Contains("403", StringComparison.Ordinal) &&
                      !(upload.Detail ?? "").Contains(readOnlySecret, StringComparison.Ordinal) &&
                      readHandler.Objects["packages/demo/score/1.2.0"].AsSpan()
                          .SequenceEqual(Encoding.UTF8.GetBytes("pkg")),
                    "readonly upload denied and not overwritten");
            }

            var rwSecret = "rw-secret-value-bbbbbbbb";
            var rwHandler = new RecordingR2();
            var package = PackValid();
            var updated = PackValid("1.2.1", "return { version = 2 }");
            using (var store = Store(new R2Credentials("acct", "AKIA_RW", rwSecret, "demo-bucket",
                       endpoint: "https://r2.test.local/", region: "auto"), rwHandler))
            {
                check((await Depot.RegisterAsync(store, "demo/score", "lua-library")).Succeeded,
                    "authorized register");
                var published = await Depot.PublishAsync(store, "demo/score", package);
                check(published.Succeeded, "authorized publish");
                var packageKey = PackageIdentity.PackageObject("demo/score", "1.2.0");
                var indexKey = PackageIdentity.IndexObject("demo/score", "1.2.0");
                check(rwHandler.Objects.ContainsKey(packageKey) && rwHandler.Objects.ContainsKey(indexKey),
                    "versioned objects written");
                var stored = rwHandler.Objects[packageKey];
                check(PackageCodec.IsHighRatio(stored) &&
                      string.Equals(published.Digest, Convert.ToHexString(SHA256.HashData(stored)),
                          StringComparison.OrdinalIgnoreCase),
                    "index digest matches stored lzma");
                var firstPuts = rwHandler.Hits.Where(h => h.Method == "PUT").Select(h => h.Uri.AbsolutePath).ToList();
                check(firstPuts.IndexOf("/demo-bucket/" + packageKey) >= 0 &&
                      firstPuts.IndexOf("/demo-bucket/" + packageKey) < firstPuts.IndexOf("/demo-bucket/" + indexKey),
                    "package put before index put");
                check(rwHandler.Hits.Where(h => h.Method == "PUT" &&
                          !h.Uri.AbsolutePath.Contains("/catalog/", StringComparison.Ordinal)).All(h =>
                        h.IfNoneMatch != null && h.IfNoneMatch.Contains('*') &&
                        h.Authorization != null && h.Authorization.Contains("if-none-match", StringComparison.Ordinal)) &&
                      rwHandler.Hits.Where(h => h.Method == "PUT" &&
                          h.Uri.AbsolutePath.Contains("/catalog/", StringComparison.Ordinal)).All(h =>
                        h.IfNoneMatch == null && h.Authorization != null &&
                        !h.Authorization.Contains("if-none-match", StringComparison.Ordinal)) &&
                      !rwHandler.AuthOnGet && !rwHandler.GetOnWriteHost && !rwHandler.PutOnPublicHost,
                    "anonymous reads and conditional signed writes");

                var again = await Depot.PublishAsync(store, "demo/score", updated.SequenceEqual(package) ? package : PackValid());
                var storedAfter = rwHandler.Objects[packageKey].ToArray();
                check(again.AlreadyExists && storedAfter.SequenceEqual(stored), "repeat publish does not overwrite");

                check((await Depot.PublishAsync(store, "demo/score", updated)).Succeeded, "publish next version");
                check(rwHandler.Objects.ContainsKey(PackageIdentity.PackageObject("demo/score", "1.2.1")) &&
                      rwHandler.Objects[packageKey].SequenceEqual(stored),
                    "old version digest unchanged");

                var root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath("."),
                    "superdepot-r2-" + Guid.NewGuid().ToString("N"))).FullName;
                try
                {
                    var target = Path.Combine(root, "out");
                    var pulled = await Depot.DownloadAsync(store, "demo/score", "1.2.1", target);
                    check(pulled.IsValid &&
                          File.Exists(Path.Combine(target, "superdepot.json")) &&
                          File.Exists(Path.Combine(target, "src/lua/core/main.lua")),
                        "authorized pull download");
                    check(File.ReadAllText(Path.Combine(target, "src/lua/core/main.lua"))
                        .Contains("version = 2", StringComparison.Ordinal), "pulled updated content");
                }
                finally { Directory.Delete(root, true); }

                check(rwHandler.Hits.All(h => h.Authorization == null ||
                      !h.Authorization.Contains("from-env", StringComparison.OrdinalIgnoreCase)),
                    "no env leakage into authorization");
            }

            var leaked = SecretRedaction.Redact(
                "secret=wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY Authorization: AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request,SignedHeaders=host,Signature=abcd",
                "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");
            check(!leaked.Contains("wJalrXUtnFEMI", StringComparison.Ordinal) &&
                  leaked.Contains("[REDACTED]", StringComparison.Ordinal),
                "secret redaction");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", null);
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
            Environment.SetEnvironmentVariable("R2_ACCESS_KEY_ID", null);
            Environment.SetEnvironmentVariable("R2_SECRET_ACCESS_KEY", null);
        }

        return 0;
    }

    static R2PackageStore Store(R2Credentials credentials, RecordingR2 handler) =>
        new(credentials, handler, disposeHandler: false,
            clock: () => new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero),
            publicBaseUrl: "https://files.test.local/");

    static byte[] PackValid(string version = "1.2.0", string lua = "return { version = 1 }")
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("superdepot.json").Open()))
                w.Write("{\"key\":\"demo/score\",\"version\":\"" + version + "\",\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}");
            using (var w = new StreamWriter(zip.CreateEntry("src/lua/core/main.lua").Open()))
                w.Write(lua);
        }
        return buffer.ToArray();
    }
}
