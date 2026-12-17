using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Glider.Protocol;

namespace Glider.Core;

public sealed record DisclosureReport(
    IReadOnlyList<string> ScreenRecipients,
    IReadOnlyList<string> AudioRecipients,
    string CaptureScopeDescription,
    string Fingerprint)
{
    public bool SendsExternally => ScreenRecipients.Count > 0 || AudioRecipients.Count > 0;
}

/// <summary>
/// Port of upstream clients/core/src/disclosure.rs: computes hosted data recipients
/// from session.created + capture scope and persists disclosure consent per fingerprint.
/// </summary>
public sealed class DisclosureService
{
    private static readonly HashSet<string> OfflineSpecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "local", "heuristic", "none", "fake", "off", "whisper-local", "parakeet", "canary", "whisper"
    };

    private readonly string _consentFilePath;

    public DisclosureService(string? consentFilePath = null)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Glider");
        _consentFilePath = consentFilePath ?? Path.Combine(dir, "disclosure.json");
    }

    public static string? ResolveRecipient(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var trimmed = spec.Trim();
        var colon = trimmed.IndexOf(':');
        var vendor = (colon >= 0 ? trimmed[..colon] : trimmed).Trim().ToLowerInvariant();
        var model = colon >= 0 ? trimmed[(colon + 1)..].Trim() : "";

        if (OfflineSpecs.Contains(vendor) || OfflineSpecs.Contains(trimmed))
        {
            return null;
        }

        if (vendor is "ollama" or "lmstudio" or "vllm" or "nemotron" or "openai-compatible")
        {
            // Local loopback model servers stay on this PC.
            return null;
        }

        var vendorCompany = vendor switch
        {
            "openrouter" => "OpenRouter",
            "openai" or "openai-responses" or "openai-realtime" or "realtime"
                or "openai-decisions" or "decisions" or "chatgpt" or "codex" => "OpenAI",
            "anthropic" or "claude" => "Anthropic",
            "gemini" or "google" or "gemini-live" or "gemini-computer-use" => "Google",
            "deepseek" => "DeepSeek",
            "dashscope" or "qwen" or "qwen-omni" => "Alibaba Cloud",
            "vercel" => "Vercel",
            "groq" => "Groq",
            "jev" or "typesafe" => "TypeSafe",
            _ => vendor
        };

        var slash = model.IndexOf('/');
        if (slash > 0)
        {
            var modelPrefix = model[..slash].ToLowerInvariant();
            var upstream = modelPrefix switch
            {
                "google" => "Google",
                "openai" => "OpenAI",
                "anthropic" => "Anthropic",
                "meta-llama" or "meta" => "Meta",
                "mistralai" or "mistral" => "Mistral",
                "qwen" => "Alibaba Cloud",
                "x-ai" or "xai" => "xAI",
                "deepseek" => "DeepSeek",
                _ => null
            };
            if (upstream is not null && !string.Equals(upstream, vendorCompany, StringComparison.Ordinal))
            {
                return $"{vendorCompany} ({upstream})";
            }
        }

        return vendorCompany;
    }

    public static DisclosureReport BuildReport(SessionCreated created, string captureMode, string? targetApp)
    {
        var screen = new List<string>();
        foreach (var candidate in new[] { ResolveRecipient(created.Provider), ResolveRecipient(created.Decider) })
        {
            if (candidate is not null && !screen.Contains(candidate, StringComparer.Ordinal))
            {
                screen.Add(candidate);
            }
        }

        var audio = new List<string>();
        if (created.VoiceLocal != true)
        {
            var sttRec = ResolveRecipient(created.Stt);
            if (sttRec is not null)
            {
                audio.Add(sttRec);
            }
        }

        var scope = captureMode == "app" && !string.IsNullOrWhiteSpace(targetApp)
            ? $"Private target app: {targetApp}"
            : "Full primary display";

        var raw = $"{string.Join("|", screen)}::{string.Join("|", audio)}::{scope}";
        var fp = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return new DisclosureReport(screen, audio, scope, fp);
    }

    public bool HasConsented(DisclosureReport report)
    {
        try
        {
            if (!File.Exists(_consentFilePath))
            {
                return false;
            }

            var json = File.ReadAllText(_consentFilePath);
            var stored = JsonSerializer.Deserialize<StoredConsent>(json);
            return stored is not null && string.Equals(stored.Fingerprint, report.Fingerprint, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public void RecordConsent(DisclosureReport report)
    {
        var dir = Path.GetDirectoryName(_consentFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var payload = JsonSerializer.Serialize(new StoredConsent(report.Fingerprint, DateTimeOffset.UtcNow));
        File.WriteAllText(_consentFilePath, payload);
    }

    private sealed record StoredConsent(string Fingerprint, DateTimeOffset ConsentedAt);
}
