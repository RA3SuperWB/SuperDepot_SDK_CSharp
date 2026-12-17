using System.Net;
using System.Text;
using SuperDepot;

sealed record R2Hit(string Method, Uri Uri, string? Authorization, string? IfNoneMatch, byte[] Body);

sealed class RecordingR2 : HttpMessageHandler
{
    public string PublicHost = "files.test.local";
    public string PublicPrefix = "";
    public string WriteHost = "r2.test.local";
    public string Bucket = "demo-bucket";
    public readonly Dictionary<string, byte[]> Objects = new(StringComparer.Ordinal);
    public readonly List<R2Hit> Hits = new();
    public string? DenyAccessKey;
    public string DenyBody = "";
    public bool CancelDefinitionRead;
    public bool FailPackageWrite;
    public bool FailIndexWrite;

    public int PutCount => Hits.Count(h => h.Method == "PUT");
    public bool AuthOnGet => Hits.Any(h => h.Method == "GET" && !string.IsNullOrEmpty(h.Authorization));
    public bool GetOnWriteHost => Hits.Any(h => h.Method == "GET" && HostIs(h.Uri, WriteHost));
    public bool PutOnPublicHost => Hits.Any(h => h.Method == "PUT" && HostIs(h.Uri, PublicHost));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content == null
            ? Array.Empty<byte>()
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string? authorization = request.Headers.TryGetValues("Authorization", out var auth)
            ? string.Join(",", auth) : null;
        string? ifNone = request.Headers.TryGetValues("If-None-Match", out var match)
            ? string.Join(",", match) : null;
        var uri = request.RequestUri ?? throw new InvalidOperationException("missing uri");
        Hits.Add(new R2Hit(request.Method.Method, uri, authorization, ifNone, body.ToArray()));

        if (request.Method == HttpMethod.Get &&
            (!string.IsNullOrEmpty(authorization) ||
             request.Headers.Contains("x-amz-date") ||
             request.Headers.Contains("x-amz-content-sha256")))
            return Text(HttpStatusCode.InternalServerError, "unexpected authorization");
        if (request.Method == HttpMethod.Get && HostIs(uri, WriteHost))
            return Text(HttpStatusCode.InternalServerError, "unexpected signed read");
        if (request.Method == HttpMethod.Put && HostIs(uri, PublicHost))
            return Text(HttpStatusCode.InternalServerError, "unexpected public write");

        if (!TryObjectKey(uri, out var key, out var write))
            return Text(HttpStatusCode.NotFound, "unmapped");

        if (request.Method == HttpMethod.Get)
        {
            if (CancelDefinitionRead && key.StartsWith("definitions/", StringComparison.Ordinal))
                throw new TaskCanceledException("timeout");
            if (!Objects.TryGetValue(key, out var data))
                return Text(HttpStatusCode.NotFound, "");
            return Bytes(HttpStatusCode.OK, data);
        }

        if (request.Method == HttpMethod.Delete)
        {
            if (!write)
                return Text(HttpStatusCode.InternalServerError, "write without write host");
            if (string.IsNullOrEmpty(authorization) ||
                !authorization.Contains("SignedHeaders=", StringComparison.Ordinal))
                return Text(HttpStatusCode.BadRequest, "delete was not signed");
            if (DenyAccessKey != null && authorization.Contains(DenyAccessKey, StringComparison.Ordinal))
                return Text(HttpStatusCode.Forbidden, DenyBody);
            if (!Objects.Remove(key))
                return Text(HttpStatusCode.NotFound, "");
            return Text(HttpStatusCode.NoContent, "");
        }

        if (request.Method != HttpMethod.Put)
            return Text(HttpStatusCode.MethodNotAllowed, "");
        if (!write)
            return Text(HttpStatusCode.InternalServerError, "write without write host");
        bool createOnly = ifNone != null && ifNone.Contains('*', StringComparison.Ordinal);
        if (createOnly &&
            (string.IsNullOrEmpty(authorization) ||
             !authorization.Contains("SignedHeaders=", StringComparison.Ordinal) ||
             !authorization.Contains("if-none-match", StringComparison.Ordinal)))
            return Text(HttpStatusCode.BadRequest, "conditional header was not signed");
        if (!createOnly &&
            (string.IsNullOrEmpty(authorization) ||
             !authorization.Contains("SignedHeaders=", StringComparison.Ordinal) ||
             authorization.Contains("if-none-match", StringComparison.Ordinal)))
            return Text(HttpStatusCode.BadRequest, "overwrite put must be signed without If-None-Match");
        if (DenyAccessKey != null && authorization!.Contains(DenyAccessKey, StringComparison.Ordinal))
            return Text(HttpStatusCode.Forbidden, DenyBody);
        if (FailPackageWrite && key.StartsWith("packages/", StringComparison.Ordinal))
            return Text(HttpStatusCode.InternalServerError, "package write failed");
        if (FailIndexWrite && key.StartsWith("index/", StringComparison.Ordinal))
            return Text(HttpStatusCode.InternalServerError, "index write failed");
        if (createOnly && Objects.ContainsKey(key))
            return Text(HttpStatusCode.PreconditionFailed, "exists");
        Objects[key] = body.ToArray();
        return Text(HttpStatusCode.OK, "");
    }

    bool TryObjectKey(Uri uri, out string key, out bool writeHost)
    {
        key = "";
        writeHost = HostIs(uri, WriteHost);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (writeHost)
        {
            var prefix = "/" + Bucket + "/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
            key = path[prefix.Length..];
            return key.Length > 0;
        }
        if (!HostIs(uri, PublicHost)) return false;
        if (PublicPrefix.Length == 0)
        {
            key = path.TrimStart('/');
            return true;
        }
        var pub = "/" + PublicPrefix.Trim('/');
        if (!path.StartsWith(pub + "/", StringComparison.Ordinal)) return false;
        key = path[(pub.Length + 1)..];
        return true;
    }

    static bool HostIs(Uri uri, string host) =>
        uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase);

    static HttpResponseMessage Text(HttpStatusCode status, string text) =>
        Bytes(status, Encoding.UTF8.GetBytes(text));

    static HttpResponseMessage Bytes(HttpStatusCode status, byte[] body) =>
        new(status) { Content = new ByteArrayContent(body) };
}
