using Heirloom.Services;
using Xunit;

namespace Heirloom.Tests;

public class ByoAiCoreTests
{
    private const string Secret = "sk_live_desktop_byo_should_not_leak";

    [Fact]
    public void Default_off_and_confirm_gate_keep_the_twin_local()
    {
        Assert.False(ByoAiCore.Plan(false, true, true).MayLeaveLocalTwin);
        Assert.False(ByoAiCore.Plan(true, false, true).MayLeaveLocalTwin);
        Assert.False(ByoAiCore.Plan(true, true, false).MayLeaveLocalTwin);
        Assert.True(ByoAiCore.Plan(true, true, true).MayLeaveLocalTwin);
        Assert.False(ByoAiCore.MayLeaveLocalTwin(true, false, true));
        Assert.Contains("Nothing leaves until you confirm.", ByoAiCore.ConfirmPrompt);
        Assert.Contains("local Twin stays private", ByoAiCore.ConfirmPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Claude (Anthropic)", ByoAiCore.ProviderLabel("claude"));
        Assert.Equal("Grok (xAI)", ByoAiCore.ProviderLabel("grok"));
        Assert.DoesNotContain("401", ByoAiCore.HumanHttpStatus(401));
        Assert.Contains("key", ByoAiCore.HumanHttpStatus(401), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Keys_are_masked_and_never_logged()
    {
        var hint = ByoAiCore.MaskHint(Secret);
        Assert.DoesNotContain(Secret, hint);
        Assert.EndsWith("leak", hint);
        Assert.Equal("[redacted]", ByoAiCore.ForLog(Secret));
        Assert.DoesNotContain(Secret, ByoAiCore.Redact("bad key " + Secret, Secret));
    }

    [Fact]
    public void Provider_payloads_cover_the_supported_hosts()
    {
        var openai = ByoAiCore.FormatRequest("openai", "Hello", Secret);
        Assert.EndsWith("/chat/completions", openai.Url);
        Assert.Equal("Bearer " + Secret, openai.Headers["authorization"]);

        var claude = ByoAiCore.FormatRequest("claude", "Hello", Secret);
        Assert.EndsWith("/v1/messages", claude.Url);
        Assert.Equal(Secret, claude.Headers["x-api-key"]);

        var grok = ByoAiCore.FormatRequest("grok", "Hello", Secret);
        Assert.Contains("api.x.ai", grok.Url);

        var gemini = ByoAiCore.FormatRequest("gemini", "Hello", Secret);
        Assert.Contains("generateContent", gemini.Url);

        var custom = ByoAiCore.FormatRequest("custom", "Hello", Secret, "local-llm", "http://127.0.0.1:1234/v1");
        Assert.Equal("http://127.0.0.1:1234/v1/chat/completions", custom.Url);

        var leaked = ByoAiCore.FormatRequest("openai", "Hello", Secret, baseUrl: "http://evil.example/v1");
        Assert.DoesNotContain("evil.example", leaked.Url);
        Assert.StartsWith("https://api.openai.com/", leaked.Url);

        var switched = ByoAiCore.FormatRequest("anthropic", "Hello", Secret, "gpt-4o-mini");
        Assert.Equal("claude-sonnet-4-5", switched.Model);
        var customNamed = ByoAiCore.FormatRequest("custom", "Hello", Secret, "gpt-4o-mini", "http://127.0.0.1:1234/v1");
        Assert.Equal("gpt-4o-mini", customNamed.Model);
        Assert.False(ByoAiCore.IsBareCue("ask claude whether this letter is kind"));
        Assert.True(ByoAiCore.IsBareCue("ask claude"));

        var multiline = ByoAiCore.FormatRequest("openai", "Hello\nthere", Secret);
        Assert.Contains("\\n", multiline.BodyJson);
        using var parsed = System.Text.Json.JsonDocument.Parse(multiline.BodyJson);
        Assert.Equal("Hello\nthere", parsed.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public void Missing_key_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => ByoAiCore.FormatRequest("openai", "Hello", ""));
    }
}
