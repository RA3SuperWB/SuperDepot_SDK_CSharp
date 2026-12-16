using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SuperDepot;

static class R2Tests
{
    public static async Task<int> RunAsync(Action<bool, string> check)
    {
        int before = 0; // caller tracks via check side effects; we just run assertions

        // Official AWS SigV4 GET Object vector (docs.aws.amazon.com).
        var auth = AwsSigV4.SignAwsGetObjectExample();
        check(auth.EndsWith("Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41",
            StringComparison.Ordinal), "sigv4 aws get vector");

        // Missing credentials: FromConfig / constructor reject blanks; never touch env.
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

            // Wrong credentials → 403, message redacts secrets.
            var wrongSecret = "super-secret-value-WRONG-0001";
            var wrong = await RunAgainstFakeAsync(
                new R2Credentials("acct", "AKIA_WRONG", wrongSecret, "demo-bucket",
                    endpoint: "https://r2.test.local/"),
                async (store, _) =>
                {
                    try
                    {
                        await store.UploadAsync("demo/score", new byte[] { 1, 2, 3 });
                        return "no-throw";
                    }
                    catch (InvalidOperationException ex)
                    {
                        return ex.Message;
                    }
                },
                (req, body) =>
                {
                    // Always deny writes when Authorization credential is AKIA_WRONG.
                    if (req.Headers.Authorization?.Parameter?.Contains("AKIA_WRONG", StringComparison.Ordinal) == true ||
                        (req.Headers.TryGetValues("Authorization", out var vals) &&
                         vals.Any(v => v.Contains("AKIA_WRONG", StringComparison.Ordinal))))
                        return new FakeResponse(HttpStatusCode.Forbidden, "InvalidAccessKeyId " + wrongSecret);
                    return new FakeResponse(HttpStatusCode.OK, "");
                });
            check(wrong.Contains("403", StringComparison.Ordinal) &&
                  wrong.Contains("写权限", StringComparison.Ordinal) &&
                  !wrong.Contains(wrongSecret, StringComparison.Ordinal),
                "wrong credentials 403 redacted");

            // Read-only: GET ok, PUT denied.
            var readOnlySecret = "readonly-secret-value-aaaa";
            var objects = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            objects["/demo-bucket/packages/demo/score"] = Encoding.UTF8.GetBytes("pkg");
            objects["/demo-bucket/index/demo/score.sha256"] = Encoding.UTF8.GetBytes("ABC\n");
            var readCreds = new R2Credentials("acct", "AKIA_RO", readOnlySecret, "demo-bucket",
                endpoint: "https://r2.test.local/");
            await RunAgainstFakeAsync(readCreds, async (store, _) =>
            {
                var downloaded = await store.DownloadAsync("demo/score");
                check(downloaded.SequenceEqual(Encoding.UTF8.GetBytes("pkg")), "readonly download ok");
                try
                {
                    await store.UploadAsync("demo/score", Encoding.UTF8.GetBytes("new"));
                    check(false, "readonly upload denied");
                }
                catch (InvalidOperationException ex)
                {
                    check(ex.Message.Contains("403", StringComparison.Ordinal) &&
                          !ex.Message.Contains(readOnlySecret, StringComparison.Ordinal),
                        "readonly upload denied");
                }
                return "";
            }, (req, body) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (req.Method == HttpMethod.Get)
                {
                    if (objects.TryGetValue(path, out var data))
                        return new FakeResponse(HttpStatusCode.OK, data);
                    return new FakeResponse(HttpStatusCode.NotFound, "");
                }
                if (req.Method == HttpMethod.Put)
                    return new FakeResponse(HttpStatusCode.Forbidden, "AccessDenied secret=" + readOnlySecret);
                return new FakeResponse(HttpStatusCode.MethodNotAllowed, "");
            });

            // Authorized read/write + publish/update/pull through Depot.
            var rwSecret = "rw-secret-value-bbbbbbbb";
            var rwObjects = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            var rwCreds = new R2Credentials("acct", "AKIA_RW", rwSecret, "demo-bucket",
                endpoint: "https://r2.test.local/", region: "auto");
            var package = PackValid();
            await RunAgainstFakeAsync(rwCreds, async (store, _) =>
            {
                var published = await Depot.PublishAsync(store, "demo/score", package);
                check(published.IsValid, "authorized publish");
                check(rwObjects.ContainsKey("/demo-bucket/packages/demo/score"), "package object written");
                check(rwObjects.ContainsKey("/demo-bucket/index/demo/score.sha256"), "index object written");

                var digest = await store.TryReadDigestAsync("demo/score");
                var stored = rwObjects["/demo-bucket/packages/demo/score"];
                var expected = Convert.ToHexString(SHA256.HashData(stored));
                check(PackageCodec.IsHighRatio(stored) &&
                    string.Equals(digest, expected, StringComparison.OrdinalIgnoreCase), "index digest matches stored lzma");

                var updated = PackValid("return { version = 2 }");
                check((await Depot.PublishAsync(store, "demo/score", updated)).IsValid, "authorized update");
                var storedV2 = rwObjects["/demo-bucket/packages/demo/score"];
                check(PackageCodec.IsHighRatio(storedV2) && !storedV2.SequenceEqual(stored), "update overwrote package");

                // Avoid Path.GetTempPath(): on macOS /tmp is a symlink and Import rejects reparse points.
                var root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath("."),
                    "superdepot-r2-" + Guid.NewGuid().ToString("N"))).FullName;
                try
                {
                    var target = Path.Combine(root, "out");
                    var newDigest = await store.TryReadDigestAsync("demo/score");
                    var pulled = await Depot.DownloadAndImportAsync(store, "demo/score", target, newDigest);
                    check(pulled.IsValid && File.Exists(Path.Combine(target, "core/main.lua")),
                        "authorized pull import");
                    check(File.ReadAllText(Path.Combine(target, "core/main.lua"))
                        .Contains("version = 2", StringComparison.Ordinal), "pulled updated content");
                }
                finally { Directory.Delete(root, true); }

                // Env vars present must not appear in Authorization.
                check(!rwObjects.Keys.Any(k => k.Contains("from-env", StringComparison.Ordinal)),
                    "no env leakage into object keys");
                return "";
            }, (req, body) =>
            {
                // Reject if Authorization somehow used env material.
                if (req.Headers.TryGetValues("Authorization", out var vals) &&
                    vals.Any(v => v.Contains("from-env", StringComparison.OrdinalIgnoreCase)))
                    return new FakeResponse(HttpStatusCode.Forbidden, "used-env-credentials");

                var path = req.RequestUri!.AbsolutePath;
                if (req.Method == HttpMethod.Put)
                {
                    rwObjects[path] = body;
                    return new FakeResponse(HttpStatusCode.OK, "");
                }
                if (req.Method == HttpMethod.Get)
                {
                    if (rwObjects.TryGetValue(path, out var data))
                        return new FakeResponse(HttpStatusCode.OK, data);
                    return new FakeResponse(HttpStatusCode.NotFound, "");
                }
                return new FakeResponse(HttpStatusCode.MethodNotAllowed, "");
            });

            // Redaction helper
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

        return before;
    }

    static byte[] PackValid(string lua = "return { version = 1 }")
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("superdepot.json").Open()))
                w.Write("{\"type\":\"lua-library\",\"luaDir\":\"src/lua\"}");
            using (var w = new StreamWriter(zip.CreateEntry("src/lua/core/main.lua").Open()))
                w.Write(lua);
        }
        return buffer.ToArray();
    }

    static async Task<string> RunAgainstFakeAsync(
        R2Credentials credentials,
        Func<R2PackageStore, ConcurrentDictionary<string, byte[]>, Task<string>> body,
        Func<HttpRequestMessage, byte[], FakeResponse> responder)
    {
        var handler = new FakeR2Handler(responder);
        using var store = new R2PackageStore(credentials, handler, disposeHandler: true,
            clock: () => new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero));
        return await body(store, new ConcurrentDictionary<string, byte[]>());
    }

    sealed record FakeResponse(HttpStatusCode Status, byte[] Body)
    {
        public FakeResponse(HttpStatusCode status, string text)
            : this(status, Encoding.UTF8.GetBytes(text)) { }
    }

    sealed class FakeR2Handler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, byte[], FakeResponse> _responder;

        public FakeR2Handler(Func<HttpRequestMessage, byte[], FakeResponse> responder) =>
            _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = Array.Empty<byte>();
            if (request.Content != null)
                body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var fake = _responder(request, body);
            var response = new HttpResponseMessage(fake.Status)
            {
                Content = new ByteArrayContent(fake.Body),
                RequestMessage = request
            };
            return response;
        }
    }
}
