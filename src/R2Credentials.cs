namespace SuperDepot;

/// <summary>
/// Explicit Cloudflare R2 (S3-compatible) credentials. Values must be supplied by the caller;
/// the SDK never reads process environment variables for these fields.
/// </summary>
public sealed class R2Credentials
{
    public R2Credentials(string accountId, string accessKeyId, string secretAccessKey,
        string bucket, string? endpoint = null, string region = "auto")
    {
        AccountId = Require(accountId, nameof(accountId));
        AccessKeyId = Require(accessKeyId, nameof(accessKeyId));
        SecretAccessKey = Require(secretAccessKey, nameof(secretAccessKey));
        Bucket = Require(bucket, nameof(bucket));
        Region = string.IsNullOrWhiteSpace(region) ? "auto" : region.Trim();
        Endpoint = string.IsNullOrWhiteSpace(endpoint)
            ? new Uri($"https://{AccountId}.r2.cloudflarestorage.com/", UriKind.Absolute)
            : NormalizeEndpoint(endpoint);
    }

    public string AccountId { get; }
    public string AccessKeyId { get; }
    public string SecretAccessKey { get; }
    public string Bucket { get; }
    public string Region { get; }
    public Uri Endpoint { get; }

    /// <summary>
    /// Builds credentials from a configuration object. Missing or blank required fields throw
    /// <see cref="ArgumentException"/>. Environment variables are never consulted.
    /// </summary>
    public static R2Credentials FromConfig(R2Config config)
    {
        if (config is null) throw new ArgumentNullException(nameof(config));
        return new R2Credentials(
            config.AccountId!,
            config.AccessKeyId!,
            config.SecretAccessKey!,
            config.Bucket!,
            config.Endpoint,
            config.Region ?? "auto");
    }

    static string Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("R2 凭证缺少必填字段: " + name, name);
        return value.Trim();
    }

    static Uri NormalizeEndpoint(string endpoint)
    {
        var text = endpoint.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("R2 endpoint 必须是 http(s) URL", nameof(endpoint));
        var builder = new UriBuilder(uri) { Path = "/", Query = "", Fragment = "" };
        return builder.Uri;
    }
}

/// <summary>
/// Plain configuration object for R2. Suitable for deserializing a local file in a host/CLI.
/// </summary>
public sealed class R2Config
{
    public string? AccountId { get; set; }
    public string? AccessKeyId { get; set; }
    public string? SecretAccessKey { get; set; }
    public string? Bucket { get; set; }
    public string? Endpoint { get; set; }
    public string? Region { get; set; }
}
