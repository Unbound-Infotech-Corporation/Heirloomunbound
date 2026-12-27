namespace Heirloom.Services;

public sealed record ByoAiPlan(
    bool OptedIn,
    bool Confirmed,
    bool Configured,
    bool MayLeaveLocalTwin,
    string TwinLead,
    string ConfirmPrompt);

public sealed record ByoAiRequest(
    string Provider,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    string BodyJson,
    string Model);

/// <summary>
/// Opt-in Bring Your Own AI for Heirloom Unbound.
/// Local Twin models stay the default. Nothing leaves until the owner confirms.
/// </summary>
public static class ByoAiCore
{
    public const string ConfirmPrompt = "Nothing leaves this local Twin until you confirm.";

    public static readonly string[] Providers = ["anthropic", "openai", "xai", "gemini", "custom"];

    public static string NormalizeProvider(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        return text switch
        {
            "claude" or "anthropic" => "anthropic",
            "openai" or "gpt" => "openai",
            "grok" or "xai" => "xai",
            "gemini" or "google" => "gemini",
            "custom" or "openai-compatible" => "custom",
            _ => throw new ArgumentOutOfRangeException(nameof(raw), raw, "Unknown Bring Your Own AI provider."),
        };
    }

    public static string DefaultModel(string provider) => NormalizeProvider(provider) switch
    {
        "anthropic" => "claude-sonnet-4-5",
        "openai" => "gpt-4o-mini",
        "xai" => "grok-3",
        "gemini" => "gemini-2.0-flash",
        "custom" => "",
        var other => throw UnknownProvider(other),
    };

    public static string ResolveModel(string provider, string? saved)
    {
        var chosen = NormalizeProvider(provider);
        var model = (saved ?? "").Trim();
        if (model.Length == 0)
        {
            return DefaultModel(chosen);
        }

        if (chosen != "custom")
        {
            foreach (var other in Providers)
            {
                if (other != chosen && string.Equals(model, DefaultModel(other), StringComparison.OrdinalIgnoreCase))
                {
                    return DefaultModel(chosen);
                }
            }
        }

        return model;
    }

    public static string ResolveBaseUrl(string provider, string? saved)
    {
        var chosen = NormalizeProvider(provider);
        if (chosen != "custom")
        {
            return chosen switch
            {
                "anthropic" => "https://api.anthropic.com",
                "openai" => "https://api.openai.com/v1",
                "xai" => "https://api.x.ai/v1",
                "gemini" => "https://generativelanguage.googleapis.com/v1beta",
                _ => "",
            };
        }

        return (saved ?? "").Trim();
    }

    public static ByoAiPlan Plan(bool optedIn, bool confirmed, bool configured)
    {
        if (!optedIn)
        {
            return new ByoAiPlan(false, false, configured, false,
                "Bring Your Own AI stays off until you opt in. Your Twin remains local.",
                ConfirmPrompt);
        }

        if (!configured)
        {
            return new ByoAiPlan(true, false, false, false,
                "Add a provider key in Settings before I can ask another AI. Nothing left this local Twin.",
                ConfirmPrompt);
        }

        if (!confirmed)
        {
            return new ByoAiPlan(true, false, true, false,
                "Bring Your Own AI is opted in, but I will not send any context until you confirm this turn.",
                ConfirmPrompt);
        }

        return new ByoAiPlan(true, true, true, true,
            "You confirmed. I can ask your chosen AI for this one turn. The Twin stays the voice of Heirloom Unbound.",
            "Confirmed for this turn only.");
    }

    public static bool MayLeaveLocalTwin(bool optedIn, bool confirmed, bool configured) =>
        optedIn && confirmed && configured;

    public static bool IsBareCue(string? text)
    {
        var normalized = ChatFirstCore.Normalize(text ?? "");
        return normalized is "ask another ai" or "bring your own ai" or "use my openai key"
            or "ask claude" or "ask grok" or "ask gemini" or "ask another ai byo";
    }

    public static string MaskHint(string? secret)
    {
        var raw = (secret ?? "").Trim();
        if (raw.Length == 0)
        {
            return "";
        }

        if (raw.Length < 10)
        {
            return "…";
        }

        return raw[..6] + "…" + raw[^4..];
    }

    public static string ForLog(string? secret)
    {
        _ = secret;
        return "[redacted]";
    }

    public static ByoAiRequest FormatRequest(
        string provider,
        string prompt,
        string apiKey,
        string? model = null,
        string? baseUrl = null)
    {
        var chosen = NormalizeProvider(provider);
        var text = (prompt ?? "").Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("Ask a question before sending.");
        }

        var key = (apiKey ?? "").Trim();
        if (key.Length == 0)
        {
            throw new ArgumentException("That provider key is missing.");
        }

        var modelName = ResolveModel(chosen, model);
        if (chosen == "custom" && modelName.Length == 0)
        {
            throw new ArgumentException("Name the custom model.");
        }

        var root = ResolveBaseUrl(chosen, baseUrl);
        if (chosen == "custom" && root.Length == 0)
        {
            throw new ArgumentException("Add the custom endpoint URL.");
        }

        if (chosen == "anthropic")
        {
            return new ByoAiRequest(
                chosen,
                root.TrimEnd('/') + "/v1/messages",
                new Dictionary<string, string>
                {
                    ["x-api-key"] = key,
                    ["anthropic-version"] = "2023-06-01",
                    ["content-type"] = "application/json",
                },
                "{\"model\":" + JsonString(modelName) + ",\"max_tokens\":1024,\"messages\":[{\"role\":\"user\",\"content\":" + JsonString(text) + "}]}",
                modelName);
        }

        if (chosen == "gemini")
        {
            return new ByoAiRequest(
                chosen,
                root.TrimEnd('/') + "/models/" + modelName + ":generateContent",
                new Dictionary<string, string>
                {
                    ["x-goog-api-key"] = key,
                    ["content-type"] = "application/json",
                },
                "{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":" + JsonString(text) + "}]}]}",
                modelName);
        }

        return new ByoAiRequest(
            chosen,
            root.TrimEnd('/') + "/chat/completions",
            new Dictionary<string, string>
            {
                ["authorization"] = "Bearer " + key,
                ["content-type"] = "application/json",
            },
            "{\"model\":" + JsonString(modelName) + ",\"messages\":[{\"role\":\"user\",\"content\":" + JsonString(text) + "}]}",
            modelName);
    }

    public static string Redact(string? text, string? secret)
    {
        var raw = text ?? "";
        var key = (secret ?? "").Trim();
        if (key.Length >= 8 && raw.Contains(key, StringComparison.Ordinal))
        {
            return raw.Replace(key, "[redacted]", StringComparison.Ordinal);
        }

        return raw;
    }

    private static string JsonString(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    private static ArgumentOutOfRangeException UnknownProvider(string provider) =>
        new(nameof(provider), provider, "Unknown Bring Your Own AI provider.");
}
