using System.Text;
using System.Text.RegularExpressions;

namespace SuperDepot;

/// <summary>
/// Strips credential material from messages before they leave the SDK (exceptions, logs).
/// </summary>
public static class SecretRedaction
{
    static readonly Regex HexSecret = new(
        @"(?i)(?<![A-Za-z0-9])(?:[A-Fa-f0-9]{40}|[A-Fa-f0-9]{64})(?![A-Za-z0-9])",
        RegexOptions.Compiled);

    static readonly Regex AuthorizationHeader = new(
        @"(?i)AWS4-HMAC-SHA256\s+Credential=[^\s,]+,[^\n]*",
        RegexOptions.Compiled);

    static readonly Regex KeyValueSecret = new(
        @"(?i)\b(secret(?:_?access_?key)?|access[_-]?key(?:_?id)?|password|token|authorization)\b(\s*[=:]\s*)([^\s,;]+)",
        RegexOptions.Compiled);

    public static string Redact(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var result = text;
        foreach (var secret in secrets)
        {
            if (string.IsNullOrEmpty(secret) || secret.Length < 4) continue;
            result = ReplaceOrdinal(result, secret, "[REDACTED]");
        }
        result = AuthorizationHeader.Replace(result, "AWS4-HMAC-SHA256 [REDACTED]");
        result = KeyValueSecret.Replace(result, m => m.Groups[1].Value + m.Groups[2].Value + "[REDACTED]");
        result = HexSecret.Replace(result, "[REDACTED]");
        return result;
    }

    public static string SafeMessage(Exception ex, params string?[] secrets)
    {
        var sb = new StringBuilder();
        sb.Append(Redact(ex.GetType().Name + ": " + ex.Message, secrets));
        for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
            sb.Append(" -> ").Append(Redact(inner.GetType().Name + ": " + inner.Message, secrets));
        return sb.ToString();
    }

    static string ReplaceOrdinal(string input, string find, string replacement)
    {
        var sb = new StringBuilder(input.Length);
        int start = 0;
        while (true)
        {
            int idx = input.IndexOf(find, start, StringComparison.Ordinal);
            if (idx < 0)
            {
                sb.Append(input, start, input.Length - start);
                break;
            }
            sb.Append(input, start, idx - start);
            sb.Append(replacement);
            start = idx + find.Length;
        }
        return sb.ToString();
    }
}
