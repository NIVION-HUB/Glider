using System.Collections;
using System.Text.RegularExpressions;

namespace Glider.Core;

public static partial class DiagnosticRedactor
{
    public const string Mark = "[redacted]";

    private static readonly string[] SecretSuffixes = ["_API_KEY", "_KEY", "_TOKEN", "_SECRET"];

    public static string Redact(string? text, IEnumerable<string>? extraSecrets = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? "";
        }

        var result = text.Length > 65536 ? text[..65536] : text;

        var secrets = new List<string>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v && v.Length >= 8)
            {
                if (SecretSuffixes.Any(s => k.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                {
                    secrets.Add(v);
                }
            }
        }

        if (extraSecrets is not null)
        {
            foreach (var s in extraSecrets)
            {
                if (!string.IsNullOrEmpty(s) && s.Length >= 8)
                {
                    secrets.Add(s);
                }
            }
        }

        foreach (var secret in secrets.Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length))
        {
            if (result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, Mark, StringComparison.Ordinal);
            }
        }

        result = BearerOrBasicRegex().Replace(result, "$1 " + Mark);
        result = QuerySecretRegex().Replace(result, "$1" + Mark);
        result = GoogleAizaRegex().Replace(result, Mark);
        result = GoogleAqRegex().Replace(result, Mark);
        result = SkTokenRegex().Replace(result, Mark);
        result = VckTokenRegex().Replace(result, Mark);
        result = XoxTokenRegex().Replace(result, Mark);
        return result;
    }

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=\-]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex BearerOrBasicRegex();

    [GeneratedRegex(@"([?&;](?:key|api[_-]?key|apikey|access[_-]?token|token|secret|sig|signature)=)[^&\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z_\-]{30,}")]
    private static partial Regex GoogleAizaRegex();

    [GeneratedRegex(@"\bAQ\.[0-9A-Za-z_\-]{24,}")]
    private static partial Regex GoogleAqRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{8,}")]
    private static partial Regex SkTokenRegex();

    [GeneratedRegex(@"\bvck_[A-Za-z0-9_\-]{16,}")]
    private static partial Regex VckTokenRegex();

    [GeneratedRegex(@"\bxox[abposr]-[A-Za-z0-9\-]{8,}")]
    private static partial Regex XoxTokenRegex();
}
