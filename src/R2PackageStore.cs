using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace SuperDepot;

/// <summary>
/// Cloudflare R2 writer plus anonymous public reader.
/// Reads always use <see cref="PackageIdentity.DefaultPublicBaseUrl"/> or the supplied base URL.
/// Writes use the credential endpoint. Missing credentials never send a write request.
/// </summary>
public sealed class R2PackageStore : IObjectStore, IDisposable
{
    readonly R2Credentials? _credentials;
    readonly Uri _publicBase;
    readonly HttpMessageHandler _handler;
    readonly bool _ownsHandler;
    readonly HttpClient _client;
    readonly Func<DateTimeOffset> _clock;
    readonly TimeSpan _publicReadTimeout;
    bool _disposed;

    public R2PackageStore(R2Credentials? credentials, HttpMessageHandler? handler = null,
        bool disposeHandler = true, Func<DateTimeOffset>? clock = null, string? publicBaseUrl = null,
        TimeSpan? publicReadTimeout = null)
    {
        _credentials = credentials;
        _publicBase = NormalizePublicBase(string.IsNullOrWhiteSpace(publicBaseUrl)
            ? PackageIdentity.DefaultPublicBaseUrl : publicBaseUrl);
        _handler = handler ?? new HttpClientHandler();
        _ownsHandler = handler is null || disposeHandler;
        _client = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _publicReadTimeout = publicReadTimeout ?? TimeSpan.FromSeconds(30);
    }

    public async Task<ObjectRead> ReadAsync(string objectKey, CancellationToken token = default)
    {
        EnsureObjectKey(objectKey);
        // history/* is sealed storage: prefer signed read when credentials exist so public edges
        // can block anonymous access to that prefix without breaking re-register restore.
        var signedHistory = _credentials != null &&
                            objectKey.StartsWith("history/", StringComparison.Ordinal);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            signedHistory ? BuildObjectUri(objectKey) : PublicUri(objectKey));
        if (signedHistory)
            Sign(request, AwsSigV4.EmptyPayloadHash, ifNoneMatch: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_publicReadTimeout);
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new ObjectRead(ObjectReadStatus.Missing, null, null);
            if (!response.IsSuccessStatusCode)
                return new ObjectRead(ObjectReadStatus.Failed, null,
                    await DescribeAsync(response, "读取", write: signedHistory, token).ConfigureAwait(false));
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            return new ObjectRead(ObjectReadStatus.Found, bytes, null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new ObjectRead(ObjectReadStatus.Failed, null, "读取超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new ObjectRead(ObjectReadStatus.Failed, null, Safe(ex));
        }
    }

    public Task<ObjectWrite> CreateAsync(string objectKey, byte[] content, string mediaType,
        CancellationToken token = default) =>
        WriteAsync(objectKey, content, mediaType, createOnly: true, token);

    public Task<ObjectWrite> PutAsync(string objectKey, byte[] content, string mediaType,
        CancellationToken token = default) =>
        WriteAsync(objectKey, content, mediaType, createOnly: false, token);

    public async Task<ObjectDelete> DeleteAsync(string objectKey, CancellationToken token = default)
    {
        if (_credentials is null)
            return new ObjectDelete(ObjectDeleteStatus.Rejected, "缺少写入凭证");
        EnsureObjectKey(objectKey);
        var uri = BuildObjectUri(objectKey);
        using var request = new HttpRequestMessage(HttpMethod.Delete, uri);
        Sign(request, AwsSigV4.EmptyPayloadHash, ifNoneMatch: false);
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NoContent)
                return new ObjectDelete(ObjectDeleteStatus.Deleted, null);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new ObjectDelete(ObjectDeleteStatus.Missing, null);
            var detail = await DescribeAsync(response, "删除", write: true, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new ObjectDelete(ObjectDeleteStatus.Rejected, detail);
            return new ObjectDelete(ObjectDeleteStatus.Failed, detail);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new ObjectDelete(ObjectDeleteStatus.Failed, "删除超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new ObjectDelete(ObjectDeleteStatus.Failed, Safe(ex));
        }
    }

    async Task<ObjectWrite> WriteAsync(string objectKey, byte[] content, string mediaType, bool createOnly,
        CancellationToken token)
    {
        if (content is null) throw new ArgumentNullException(nameof(content));
        if (_credentials is null)
            return new ObjectWrite(ObjectWriteStatus.Rejected, "缺少写入凭证");
        EnsureObjectKey(objectKey);
        var uri = BuildObjectUri(objectKey);
        using var request = new HttpRequestMessage(HttpMethod.Put, uri);
        request.Content = new ByteArrayContent(content);
        if (!string.IsNullOrWhiteSpace(mediaType))
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        if (createOnly)
            request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        var payloadHash = content.Length == 0 ? AwsSigV4.EmptyPayloadHash : AwsSigV4.HashHex(content);
        Sign(request, payloadHash, ifNoneMatch: createOnly);
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return new ObjectWrite(ObjectWriteStatus.Created, null);
            if (createOnly && response.StatusCode == HttpStatusCode.PreconditionFailed)
                return new ObjectWrite(ObjectWriteStatus.Exists, null);
            var detail = await DescribeAsync(response, "写入", write: true, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new ObjectWrite(ObjectWriteStatus.Rejected, detail);
            return new ObjectWrite(ObjectWriteStatus.Failed, detail);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new ObjectWrite(ObjectWriteStatus.Failed, "写入超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new ObjectWrite(ObjectWriteStatus.Failed, Safe(ex));
        }
    }

    void Sign(HttpRequestMessage request, string payloadHash, bool ifNoneMatch)
    {
        var host = _credentials!.Endpoint.Authority;
        request.Headers.Host = host;
        var when = _clock();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = host
        };
        if (ifNoneMatch)
            headers["if-none-match"] = "*";
        var authorization = AwsSigV4.SignRequest(
            request.Method.Method,
            request.RequestUri!.AbsolutePath,
            "",
            headers,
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

    Uri PublicUri(string objectKey)
    {
        var prefix = _publicBase.AbsolutePath;
        if (string.IsNullOrEmpty(prefix) || prefix == "/") prefix = "";
        else prefix = prefix.TrimEnd('/');
        var path = prefix + "/" + AwsSigV4.EncodeObjectKey(objectKey);
        var builder = new UriBuilder(_publicBase) { Path = path, Query = "", Fragment = "" };
        return builder.Uri;
    }

    Uri BuildObjectUri(string objectKey)
    {
        var path = "/" + AwsSigV4.UriEncode(_credentials!.Bucket, encodeSlash: true) + "/" +
                   AwsSigV4.EncodeObjectKey(objectKey);
        return new Uri(_credentials.Endpoint, path);
    }

    static void EnsureObjectKey(string objectKey)
    {
        if (string.IsNullOrEmpty(objectKey) || objectKey.IndexOf('\\') >= 0 ||
            objectKey.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("对象键不合法", nameof(objectKey));
        var parts = objectKey.Split('/');
        if (parts.Length == 0 || parts.Any(p => p.Length == 0 || p is "." or ".."))
            throw new ArgumentException("对象键不合法", nameof(objectKey));
    }

    async Task<string> DescribeAsync(HttpResponseMessage response, string action, bool write,
        CancellationToken token)
    {
        string body;
        try { body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false); }
        catch { body = ""; }
        var secrets = Secrets();
        body = SecretRedaction.Redact(body, secrets);
        var status = (int)response.StatusCode;
        string detail = status switch
        {
            401 or 403 when write =>
                $"{action}被拒绝（HTTP {status}）：凭证无效或缺少写权限",
            401 or 403 =>
                $"{action}被拒绝（HTTP {status}）：凭证无效或缺少读权限",
            _ => $"{action}失败（HTTP {status}）"
        };
        if (!string.IsNullOrWhiteSpace(body))
        {
            var snippet = body.Length > 200 ? body[..200] + "…" : body;
            detail += ": " + SecretRedaction.Redact(snippet, secrets);
        }
        return detail;
    }

    string Safe(Exception ex) =>
        SecretRedaction.SafeMessage(ex, Secrets());

    string?[] Secrets() => _credentials is null
        ? Array.Empty<string?>()
        : new string?[] { _credentials.SecretAccessKey, _credentials.AccessKeyId };

    static Uri NormalizePublicBase(string url)
    {
        var text = url.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("公开读取基址必须是 http(s) URL", nameof(url));
        return new UriBuilder(uri) { Query = "", Fragment = "" }.Uri;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.Dispose();
        if (_ownsHandler) _handler.Dispose();
    }
}
