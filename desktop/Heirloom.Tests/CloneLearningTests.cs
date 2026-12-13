using Heirloom.BoxCore;
using Xunit;

namespace Heirloom.Tests;

public class CloneLearningTests
{
    private const string Private = "Canterbury password is bluebird-north";

    [Fact]
    public void Gap_detection_catches_uncertainty_grounding_and_a_correction()
    {
        var unsure = CloneLearning.Detect("What is the capital of France?", "I don't know.", grounding: 0.1);
        Assert.Contains("uncertain_reply", unsure);
        Assert.Contains("low_grounding", unsure);
        var rated = CloneLearning.Detect("Where is the library?", "It is on Oak Street. [confidence: 0.2]", grounding: 0.9);
        Assert.Equal(["self_rating"], rated);
        Assert.Empty(CloneLearning.Detect("hello", "The weather is local.", grounding: 0.8));
        Assert.Contains("thumbs_down", CloneLearning.Detect("Where is the library?", "On Oak Street.", signal: "down"));
        Assert.Contains("correction", CloneLearning.Detect("No, that's wrong", "On Oak Street."));
    }

    [Fact]
    public void Outside_providers_are_off_by_default()
    {
        var local = Assert.Single(CloneLearning.Catalog, item => item.Id == "ollama");
        Assert.True(local.EnabledByDefault);
        Assert.Equal("local", local.Kind);
        Assert.All(
            CloneLearning.Catalog.Where(item => item.Kind != "local"),
            item => Assert.False(item.EnabledByDefault));
        Assert.Contains(CloneLearning.Catalog, item => item.Id == "openrouter_free" && item.Kind == "free");
        Assert.Contains(CloneLearning.Catalog, item => item.Id == "groq_free");
    }

    [Fact]
    public void Redaction_blocks_private_memories()
    {
        var outbound = CloneLearning.PrepareOutbound(
            "What is the population of Paris?",
            [Private],
            ["Paris is in France. Write ada@example.com.", Private]);
        Assert.False(outbound.Blocked);
        Assert.DoesNotContain(Private, outbound.Text);
        Assert.DoesNotContain("ada@example.com", outbound.Text);
        Assert.Contains("[email]", outbound.Text);
        Assert.Contains("Paris is in France.", outbound.Text);

        var personal = CloneLearning.PrepareOutbound("What is my heir's phone number?", [Private]);
        Assert.True(personal.Blocked);
        Assert.Equal("personal", personal.Reason);
        Assert.Equal("", personal.Text);
    }

    [Fact]
    public void Budget_cap_blocks_a_paid_estimate()
    {
        var estimate = CloneLearning.EstimateCents("openai", "What is the capital of France?");
        Assert.True(estimate >= 1);
        Assert.Equal("provider_daily", CloneLearning.BudgetBlock(spentCents: 0, capCents: 0, estimate));
        Assert.Equal("", CloneLearning.BudgetBlock(0, 500, estimate));
        Assert.Equal(0, CloneLearning.EstimateCents("ollama", "hello"));
    }

    [Fact]
    public void Nightly_research_cross_checks_and_stays_quiet_when_providers_are_off()
    {
        var calls = new List<(string Id, string Prompt)>();
        string? Ask(string id, string prompt)
        {
            calls.Add((id, prompt));
            if (id != "ollama")
            {
                Assert.DoesNotContain(Private, prompt);
            }

            return id switch
            {
                "ollama" => "I'm not sure.",
                "web" or "openai" => "Paris is the capital of France.",
                _ => "",
            };
        }

        var enabled = new Dictionary<string, bool> { ["openai"] = true };
        var caps = new Dictionary<string, int> { ["openai"] = 500 };
        var answered = CloneLearning.Research(
            "What is the capital of France?",
            [Private],
            autonomous: true,
            enabled,
            caps,
            Ask,
            vaultHits: [Private]);
        Assert.Equal("answered", answered.Status);
        Assert.Contains("Paris", answered.Answer);
        Assert.True(answered.Confidence >= 0.7);
        Assert.Contains(answered.Sent, text => !text.Contains(Private, StringComparison.Ordinal));
        Assert.All(answered.Sent, text => Assert.DoesNotContain(Private, text));
        Assert.Contains(calls, call => call.Id == "openai");
        Assert.DoesNotContain(calls, call => call.Id != "ollama" && call.Prompt.Contains(Private, StringComparison.Ordinal));

        calls.Clear();
        var defaults = CloneLearning.Catalog.ToDictionary(item => item.Id, item => item.EnabledByDefault);
        var quiet = CloneLearning.Research(
            "What is the capital of France?",
            [Private],
            autonomous: false,
            defaults,
            new Dictionary<string, int>(),
            Ask);
        Assert.DoesNotContain("openai", quiet.Called);
        Assert.Contains("ask_first", quiet.Blocked);
        Assert.Contains("ollama", quiet.Called);
    }

    [Fact]
    public void Personal_questions_and_a_zero_cap_do_not_call_out()
    {
        var calls = new List<string>();
        string? Ask(string id, string prompt)
        {
            calls.Add(id);
            Assert.DoesNotContain(Private, prompt);
            return "I don't know.";
        }

        var personal = CloneLearning.Research(
            "What is my heir's phone number?",
            [Private],
            autonomous: true,
            new Dictionary<string, bool> { ["openai"] = true },
            new Dictionary<string, int> { ["openai"] = 500 },
            Ask);
        Assert.Equal("needs_user", personal.Status);
        Assert.DoesNotContain("openai", personal.Called);
        Assert.DoesNotContain("web", personal.Called);
        Assert.Contains("personal", personal.Blocked);

        calls.Clear();
        var capped = CloneLearning.Research(
            "What is the capital of France?",
            [Private],
            autonomous: true,
            new Dictionary<string, bool> { ["openai"] = true },
            new Dictionary<string, int> { ["openai"] = 0 },
            Ask);
        Assert.DoesNotContain("openai", capped.Called);
        Assert.Contains(capped.Blocked, reason => reason.Contains("provider_daily", StringComparison.Ordinal));
        Assert.Equal("needs_user", capped.Status);
    }

    [Fact]
    public void Digest_text_comes_from_the_summary()
    {
        const string json = """{"title":"What I learned","summary":"What I learned\nTwin answered: Paris"}""";
        Assert.Contains("Paris", CloneLearning.FormatDigest(json));
        Assert.Contains("Nothing new overnight.", CloneLearning.FormatDigest(""));
    }

    [Fact]
    public void Quiet_hour_runs_once_after_three()
    {
        var early = new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.Zero);
        var later = new DateTimeOffset(2026, 12, 13, 4, 0, 0, TimeSpan.Zero);
        Assert.False(CloneLearning.LearningDue("", 3, early));
        Assert.True(CloneLearning.LearningDue("", 3, later));
        Assert.False(CloneLearning.LearningDue("2026-12-13T04:10:00Z", 3, later.AddHours(10)));
        Assert.True(CloneLearning.LearningDue("2026-12-12T04:10:00Z", 3, later));
    }
}
