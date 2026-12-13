using System.Text.Json;
using System.Text.RegularExpressions;

namespace Heirloom.BoxCore;

/// <summary>
/// Rules the Companion shows for nightly learning. The box runs the job.
/// Outside models stay off until the owner turns one on, and a private
/// memory never rides along with a question.
/// </summary>
public static class CloneLearning
{
    public const double AnswerConfidence = 0.70;

    private static readonly Regex Uncertain = new(
        @"\b(?:i don'?t know|i do not know|i'?m not sure|i am not sure|not sure|i don'?t have (?:it|that|a memory|an answer|enough|anything)|i do not have (?:it|that|a memory|an answer|enough|anything)|can(?:not|'t) answer|no idea|isn'?t answering)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Rating = new(
        @"\[confidence:\s*(0(?:\.\d+)?|1(?:\.0+)?)\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Personal = new(
        @"\b(?:my|our)\s+(?:mom|mother|dad|father|wife|husband|son|daughter|child|family|birthday|address|password|heir|will|doctor|bank|account)\b|\b(?:heirs?|vault|social security|ssn)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Email = new(@"\b[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled);
    private static readonly Regex Correction = new(
        @"^(?:no[,!]|no\s+(?:that|it|you)|that(?:'s| is) wrong\b|incorrect\b|actually\b|you(?:'re| are) wrong\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "of", "to", "for", "and", "or", "is", "are", "was", "were",
        "what", "when", "where", "who", "why", "how", "my", "our", "your", "their",
        "in", "on", "at", "it", "that", "this", "with", "from", "about", "into",
    };

    public sealed record ProviderSpec(string Id, string Label, string Kind, bool EnabledByDefault, int CentsPer1K);

    public static readonly IReadOnlyList<ProviderSpec> Catalog =
    [
        new("ollama", "Local Ollama", "local", true, 0),
        new("openai", "OpenAI", "paid", false, 2),
        new("anthropic", "Anthropic", "paid", false, 3),
        new("gemini", "Google Gemini", "paid", false, 1),
        new("xai", "xAI Grok", "paid", false, 2),
        new("groq", "Groq", "paid", false, 1),
        new("openrouter", "OpenRouter", "paid", false, 2),
        new("mistral", "Mistral", "paid", false, 2),
        new("perplexity", "Perplexity", "paid", false, 3),
        new("openrouter_free", "OpenRouter free models", "free", false, 0),
        new("groq_free", "Groq free tier", "free", false, 0),
    ];

    public sealed record Outbound(bool Blocked, string Reason, string Text, IReadOnlyList<string> Redactions);

    public sealed record ResearchOutcome(
        string Status,
        string Answer,
        double Confidence,
        IReadOnlyList<string> Called,
        IReadOnlyList<string> Sent,
        IReadOnlyList<string> Blocked);

    public static IReadOnlyList<string> Detect(string question, string reply, double? selfRating = null, double? grounding = null, string signal = "")
    {
        var reasons = new List<string>();
        var rating = selfRating ?? ParseRating(reply);
        if (rating is not null && rating < 0.45)
        {
            reasons.Add("self_rating");
        }

        if (grounding is not null && grounding < 0.35 && LooksLikeQuestion(question))
        {
            reasons.Add("low_grounding");
        }

        if (string.IsNullOrWhiteSpace(reply) || Uncertain.IsMatch(reply))
        {
            reasons.Add("uncertain_reply");
        }

        if (signal is "down" or "thumbs_down")
        {
            reasons.Add("thumbs_down");
        }

        if (signal == "correction" || IsCorrection(question))
        {
            reasons.Add("correction");
        }

        return reasons;
    }

    public static bool IsPersonal(string question) =>
        Personal.IsMatch(question ?? "") || Email.IsMatch(question ?? "");

    public static Outbound PrepareOutbound(string question, IEnumerable<string>? privateTexts, IEnumerable<string>? publicNotes = null)
    {
        var secrets = (privateTexts ?? [])
            .Select(item => string.Join(' ', (item ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(item => item.Length >= 8)
            .ToList();
        if (IsPersonal(question))
        {
            return new Outbound(true, "personal", "", ["personal"]);
        }

        var redacted = question ?? "";
        var kinds = new List<string>();
        if (Email.IsMatch(redacted))
        {
            kinds.Add("email");
            redacted = Email.Replace(redacted, "[email]");
        }

        foreach (var secret in secrets)
        {
            if (redacted.Contains(secret, StringComparison.OrdinalIgnoreCase))
            {
                redacted = ReplaceCi(redacted, secret, "[private]");
                kinds.Add("private_memory");
            }
        }

        if (redacted.Contains("[private]", StringComparison.Ordinal) && Tokens(redacted).Count == 0)
        {
            return new Outbound(true, "private_memory", "", kinds.Distinct().ToList());
        }

        var notes = new List<string>();
        foreach (var note in publicNotes ?? [])
        {
            var cleaned = Email.Replace(note ?? "", "[email]");
            if (Email.IsMatch(note ?? ""))
            {
                kinds.Add("email");
            }

            if (secrets.Any(secret => cleaned.Contains(secret, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (cleaned.Trim().Length > 0)
            {
                notes.Add(cleaned.Trim());
            }
        }

        if (secrets.Any(secret => redacted.Contains(secret, StringComparison.OrdinalIgnoreCase)))
        {
            return new Outbound(true, "private_memory", "", ["private_memory"]);
        }

        var text = string.Join(' ', redacted.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (notes.Count > 0)
        {
            text += "\nPublic context:\n" + string.Join('\n', notes);
        }

        return new Outbound(false, "", text, kinds.Distinct().ToList());
    }

    public static int EstimateCents(string providerId, string text)
    {
        var spec = Catalog.FirstOrDefault(item => item.Id == providerId);
        if (spec is null || spec.CentsPer1K <= 0)
        {
            return 0;
        }

        var count = Math.Max(1, ((text ?? "").Length + 3) / 4);
        return Math.Max(1, (int)Math.Ceiling(count / 1000d * spec.CentsPer1K));
    }

    public static string BudgetBlock(int spentCents, int capCents, int estimateCents)
    {
        if (estimateCents <= 0)
        {
            return "";
        }

        return spentCents + estimateCents > capCents ? "provider_daily" : "";
    }

    public static bool LearningDue(string? lastRun, int quietHour, DateTimeOffset now)
    {
        if (now.Hour < quietHour)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(lastRun))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(lastRun, out var last))
        {
            return true;
        }

        var quietToday = new DateTimeOffset(now.Year, now.Month, now.Day, quietHour, 0, 0, now.Offset);
        return last < quietToday;
    }

    public static ResearchOutcome Research(
        string question,
        IReadOnlyList<string> privateTexts,
        bool autonomous,
        IReadOnlyDictionary<string, bool> enabled,
        IReadOnlyDictionary<string, int> dailyCap,
        Func<string, string, string?> ask,
        IReadOnlyList<string>? vaultHits = null)
    {
        var called = new List<string>();
        var sent = new List<string>();
        var blocked = new List<string>();
        var answers = new List<(string Source, string Text, string Citation)>();
        foreach (var hit in vaultHits ?? [])
        {
            if (Relevant(question, hit))
            {
                answers.Add(("vault", hit, "vault"));
            }
        }

        var local = ask("ollama", question) ?? "";
        called.Add("ollama");
        if (!string.IsNullOrWhiteSpace(local) && !Uncertain.IsMatch(local))
        {
            answers.Add(("ollama", local, "ollama"));
        }

        var outbound = PrepareOutbound(question, privateTexts);
        if (IsPersonal(question) || outbound.Blocked)
        {
            blocked.Add(outbound.Reason.Length == 0 ? "personal" : outbound.Reason);
            return Finish(answers, "needs_user", called, sent, blocked, forceNeedsUser: true);
        }

        var web = ask("web", outbound.Text) ?? "";
        called.Add("web");
        sent.Add(outbound.Text);
        if (!string.IsNullOrWhiteSpace(web) && !Uncertain.IsMatch(web) && !ContainsSecret(web, privateTexts))
        {
            answers.Add(("web", web, "odysseus"));
        }

        if (!autonomous)
        {
            blocked.Add("ask_first");
            return Finish(answers, "", called, sent, blocked, forceNeedsUser: false);
        }

        foreach (var spec in Catalog.Where(item => item.Kind != "local"))
        {
            if (!enabled.TryGetValue(spec.Id, out var on) || !on)
            {
                continue;
            }

            var estimate = EstimateCents(spec.Id, outbound.Text);
            var cap = dailyCap.TryGetValue(spec.Id, out var value) ? value : spec.Kind == "free" ? 0 : 50;
            if (BudgetBlock(0, cap, estimate).Length > 0)
            {
                blocked.Add(spec.Id + ":provider_daily");
                continue;
            }

            var reply = ask(spec.Id, outbound.Text) ?? "";
            called.Add(spec.Id);
            sent.Add(outbound.Text);
            if (!string.IsNullOrWhiteSpace(reply) && !Uncertain.IsMatch(reply) && !ContainsSecret(reply, privateTexts))
            {
                answers.Add((spec.Id, reply, spec.Id));
            }
        }

        return Finish(answers, "", called, sent, blocked, forceNeedsUser: false);
    }

    public static string FormatDigest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "What I learned\nNothing new overnight.";
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("summary", out var summary))
            {
                var text = summary.GetString() ?? "";
                if (text.Length > 0)
                {
                    return text;
                }
            }
        }
        catch (JsonException)
        {
            return "What I learned\nNothing new overnight.";
        }

        return "What I learned\nNothing new overnight.";
    }

    private static ResearchOutcome Finish(
        List<(string Source, string Text, string Citation)> answers,
        string forced,
        List<string> called,
        List<string> sent,
        List<string> blocked,
        bool forceNeedsUser)
    {
        var usable = answers.Where(row => !string.IsNullOrWhiteSpace(row.Text) && !Uncertain.IsMatch(row.Text)).ToList();
        if (usable.Count == 0)
        {
            return new ResearchOutcome(forceNeedsUser ? "needs_user" : "needs_user", "", 0, called, sent, blocked);
        }

        var clusters = new List<List<(string Source, string Text, string Citation)>>();
        foreach (var row in usable)
        {
            var cluster = clusters.FirstOrDefault(group => Similar(group[0].Text, row.Text));
            if (cluster is null)
            {
                clusters.Add([row]);
            }
            else
            {
                cluster.Add(row);
            }
        }

        var best = clusters.OrderByDescending(group => group.Count).First();
        double confidence;
        if (best.Count >= 2)
        {
            confidence = Math.Min(0.93, 0.62 + 0.12 * best.Count);
        }
        else if (best[0].Source == "vault")
        {
            confidence = 0.78;
        }
        else if (best[0].Source == "ollama")
        {
            confidence = 0.60;
        }
        else
        {
            confidence = 0.50;
        }

        var status = !forceNeedsUser && confidence >= AnswerConfidence ? "answered" : "needs_user";
        if (forced.Length > 0)
        {
            status = forced;
        }

        return new ResearchOutcome(status, best[0].Text, Math.Round(confidence, 2), called, sent, blocked);
    }

    private static bool ContainsSecret(string text, IReadOnlyList<string> privateTexts) =>
        privateTexts.Any(secret => secret.Length >= 8 && text.Contains(secret, StringComparison.OrdinalIgnoreCase));

    private static bool IsCorrection(string text) =>
        Correction.IsMatch(string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

    private static bool LooksLikeQuestion(string text)
    {
        var body = (text ?? "").Trim();
        if (body.Length == 0)
        {
            return false;
        }

        if (body.Contains('?'))
        {
            return true;
        }

        return Regex.IsMatch(body, @"^(who|what|when|where|why|how|which|did|does|is|are|can|could)\b", RegexOptions.IgnoreCase);
    }

    private static double? ParseRating(string reply)
    {
        var match = Rating.Match(reply ?? "");
        if (!match.Success)
        {
            return null;
        }

        return double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static HashSet<string> Tokens(string text) =>
        Regex.Matches((text ?? "").ToLowerInvariant(), @"[a-z0-9']+")
            .Select(match => match.Value)
            .Where(word => word.Length > 2 && !Stop.Contains(word))
            .ToHashSet(StringComparer.Ordinal);

    private static bool Relevant(string question, string text)
    {
        var wanted = Tokens(question);
        if (wanted.Count == 0)
        {
            return false;
        }

        var overlap = wanted.Intersect(Tokens(text)).Count();
        return overlap >= (wanted.Count == 1 ? 1 : 2);
    }

    private static bool Similar(string left, string right)
    {
        var a = Tokens(left);
        var b = Tokens(right);
        if (a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        var union = a.Union(b).Count();
        return union > 0 && (double)a.Intersect(b).Count() / union >= 0.45;
    }

    private static string ReplaceCi(string haystack, string needle, string token)
    {
        var index = haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return haystack;
        }

        return haystack[..index] + token + haystack[(index + needle.Length)..];
    }
}
