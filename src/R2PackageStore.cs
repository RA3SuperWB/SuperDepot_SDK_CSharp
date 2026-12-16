using System.Net;
using System.Net.Http;
using System.Text;

namespace SuperDepot;

/// <summary>
/// Cloudflare R2-backed <see cref="IPackageStore"/> using the S3-compatible API.
/// Object layout matches the local store convention:
/// <c>packages/{key}</c> for zip bytes and <c>index/{key}.sha256</c> for the digest text.
/// Credentials come only from the constructor / <see cref="R2Credentials"/> — never from environment variables.
/// </summary>
public sealed class R2PackageStore : IPackageStore, IDisposable
{
    readonly R2Credentials _credentials;
    readonly HttpMessageHandler _handler;
    readonly bool _ownsHandler;
    readonly HttpClient _client;
    readonly Func<DateTimeOffset> _clock;
    bool _disposed;

    public R2PackageStore(R2Credentials credentials, HttpMessageHandler? handler = null,
        bool disposeHandler = true, Func<DateTimeOffset>? clock = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _handler = handler ?? new HttpClientHandler();
        _ownsHandler = handler is null || disposeHandler;
        _client = new HttpClient(_handler, disposeHandler: false)
        {
            BaseAddress = _credentials.Endpoint,
            Timeout = TimeSpan.FromMinutes(5)
        };
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<byte[]> DownloadAsync(string key, CancellationToken token = default)
    {
        EnsureKey(key);
        using var response = await SendAsync(HttpMethod.Get, PackageObject(key), null, token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new FileNotFoundException("R2 中找不到该包: " + key);
        await EnsureSuccessAsync(response, "下载包", token).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    public async Task UploadAsync(string key, byte[] package, CancellationToken token = default)
    {
        if (package is null) throw new ArgumentNullException(nameof(package));
        EnsureKey(key);
        using var content = new ByteArrayContent(package);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var response = await SendAsync(HttpMethod.Put, PackageObject(key), content, token)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, "上传包", token).ConfigureAwait(false);
    }

    public async Task UpdateIndexAsync(string key, string sha256, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            throw new ArgumentException("摘要不能为空", nameof(sha256));
        EnsureKey(key);
        var body = Encoding.UTF8.GetBytes(sha256.Trim() + "\n");
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        using var response = await SendAsync(HttpMethod.Put, IndexObject(key), content, token)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, "更新索引", token).ConfigureAwait(false);
    }

    public async Task<string?> TryReadDigestAsync(string key, CancellationToken token = default)
    {
        EnsureKey(key);
        using var response = await SendAsync(HttpMethod.Get, IndexObject(key), null, token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, "读取索引", token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        return text.Trim();
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string objectKey,
        HttpContent? content, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var uri = BuildObjectUri(objectKey);
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        var payload = content is null
            ? Array.Empty<byte>()
            : await content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        // Re-attach content after buffering so the request body is available to HttpClient.
        if (content != null)
        {
            var buffered = new ByteArrayContent(payload);
            if (content.Headers.ContentType != null)
                buffered.Headers.ContentType = content.Headers.ContentType;
            request.Content = buffered;
        }

        var payloadHash = payload.Length == 0 ? AwsSigV4.EmptyPayloadHash : AwsSigV4.HashHex(payload);
        Sign(request, payloadHash);
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw Wrap(ex, "请求 R2 失败");
        }
    }

    void Sign(HttpRequestMessage request, string payloadHash)
    {
        var host = _credentials.Endpoint.Authority;
        request.Headers.Host = host;
        var when = _clock();
        var authorization = AwsSigV4.SignRequest(
            request.Method.Method,
            request.RequestUri!.AbsolutePath,
            "",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["host"] = host },
            payloadHash,
            _credentials.AccessKeyId,
            _credentials.SecretAccessKey,
            _credentials.Region,
            "s3",
            when);
        var amzDate = when.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'",
            System.Globalization.CultureInfo.InvariantCulture);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
    }

    Uri BuildObjectUri(string objectKey)
    {
        // Path-style: https://{account}.r2.cloudflarestorage.com/{bucket}/{objectKey}
        var path = "/" + AwsSigV4.UriEncode(_credentials.Bucket, encodeSlash: true) + "/" +
                   AwsSigV4.EncodeObjectKey(objectKey);
        return new Uri(_credentials.Endpoint, path);
    }

    static string PackageObject(string key) => "packages/" + NormalizeKey(key);
    static string IndexObject(string key) => "index/" + NormalizeKey(key) + ".sha256";

    static string NormalizeKey(string key) =>
        string.Join("/", key.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));

    static void EnsureKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("存储键不能为空", nameof(key));
        var parts = key.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".."))
            throw new ArgumentException("存储键含非法路径段", nameof(key));
    }

    async Task EnsureSuccessAsync(HttpResponseMessage response, string action, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        string body;
        try { body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false); }
        catch { body = ""; }
        body = SecretRedaction.Redact(body,
            _credentials.SecretAccessKey, _credentials.AccessKeyId);
        var status = (int)response.StatusCode;
        string detail = status switch
        {
            401 or 403 when response.RequestMessage?.Method == HttpMethod.Put =>
                $"{action}被拒绝（HTTP {status}）：凭证无效或缺少写权限",
            401 or 403 =>
                $"{action}被拒绝（HTTP {status}）：凭证无效或缺少读权限",
            _ => $"{action}失败（HTTP {status}）"
        };
        if (!string.IsNullOrWhiteSpace(body))
        {
            var snippet = body.Length > 200 ? body[..200] + "…" : body;
            detail += ": " + SecretRedaction.Redact(snippet,
                _credentials.SecretAccessKey, _credentials.AccessKeyId);
        }
        throw new InvalidOperationException(detail);
    }

    Exception Wrap(Exception ex, string prefix) =>
        new InvalidOperationException(
            prefix + ": " + SecretRedaction.SafeMessage(ex,
                _credentials.SecretAccessKey, _credentials.AccessKeyId),
            // Do not chain the original exception: its Message / Data may hold secrets from handlers.
            null);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.Dispose();
        if (_ownsHandler) _handler.Dispose();
    }
}
