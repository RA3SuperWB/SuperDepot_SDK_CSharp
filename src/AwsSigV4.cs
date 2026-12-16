using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SuperDepot;

/// <summary>
/// AWS Signature Version 4 (header auth) for S3-compatible APIs such as Cloudflare R2.
/// Credentials are passed explicitly; no environment lookup.
/// </summary>
static class AwsSigV4
{
    public const string EmptyPayloadHash =
        "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    public static string HashHex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string HashHex(string text) =>
        HashHex(Encoding.UTF8.GetBytes(text));

    public static string UriEncode(string value, bool encodeSlash)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length * 3);
        foreach (byte b in bytes)
        {
            char c = (char)b;
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                c is '_' or '-' or '~' or '.')
                sb.Append(c);
            else if (c == '/' && !encodeSlash)
                sb.Append(c);
            else
                sb.Append('%').Append(((int)b).ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Encodes an object key for a URL path, preserving '/' as path separators.
    /// </summary>
    public static string EncodeObjectKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        var parts = key.Replace('\\', '/').Split('/', StringSplitOptions.None);
        return string.Join("/", parts.Select(p => UriEncode(p, encodeSlash: true)));
    }

    public static string SignRequest(
        string method,
        string canonicalUri,
        string canonicalQueryString,
        IReadOnlyDictionary<string, string> headers,
        string payloadHash,
        string accessKeyId,
        string secretAccessKey,
        string region,
        string service,
        DateTimeOffset when)
    {
        var amzDate = when.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = when.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        var signed = headers.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value.Trim(),
            StringComparer.Ordinal);
        signed["x-amz-date"] = amzDate;
        signed["x-amz-content-sha256"] = payloadHash;

        var signedHeaderNames = signed.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var canonicalHeaders = string.Concat(signedHeaderNames.Select(n => n + ":" + signed[n] + "\n"));
        var signedHeaders = string.Join(";", signedHeaderNames);

        var canonicalRequest = string.Join("\n",
            method.ToUpperInvariant(),
            canonicalUri,
            canonicalQueryString ?? "",
            canonicalHeaders,
            signedHeaders,
            payloadHash);

        var credentialScope = $"{dateStamp}/{region}/{service}/aws4_request";
        var stringToSign = string.Join("\n",
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            HashHex(canonicalRequest));

        var signingKey = GetSigningKey(secretAccessKey, dateStamp, region, service);
        var signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

        // Mutate caller's header bag with computed auth headers via out-style return.
        return $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{credentialScope},SignedHeaders={signedHeaders},Signature={signature}";
    }

    /// <summary>
    /// Returns the Authorization header for the AWS published GET Object example
    /// (used by unit tests as an independent vector).
    /// </summary>
    internal static string SignAwsGetObjectExample()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = "examplebucket.s3.amazonaws.com",
            ["range"] = "bytes=0-9"
        };
        return SignRequest(
            "GET",
            "/test.txt",
            "",
            headers,
            EmptyPayloadHash,
            "AKIAIOSFODNN7EXAMPLE",
            "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            "us-east-1",
            "s3",
            new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero));
    }

    static string CanonicalizeQuery(string query)
    {
        if (string.IsNullOrEmpty(query)) return "";
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            string rawName = idx < 0 ? part : part[..idx];
            string rawValue = idx < 0 ? "" : part[(idx + 1)..];
            pairs.Add(new(Uri.UnescapeDataString(rawName.Replace('+', ' ')),
                Uri.UnescapeDataString(rawValue.Replace('+', ' '))));
        }
        return string.Join("&", pairs
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => UriEncode(p.Key, true) + "=" + UriEncode(p.Value, true)));
    }

    static byte[] GetSigningKey(string secret, string dateStamp, string region, string service)
    {
        var kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secret), dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }
}
