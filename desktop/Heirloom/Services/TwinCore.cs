using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Heirloom.Services;

public sealed record VaultRow(long Id, string Created, string Kind, string Text, string Tag);

public sealed record TwinPassage(long Id, string Kind, string Tag, string Created, string Text, double Score);

public sealed record TwinCoreBlock(string Stance, string Portrait, string Values, string Fence);

public sealed record TwinFact(long Id, string Fact, string Kind, long SourceCaptureId);

public sealed class TwinPack
{
    public TwinCoreBlock Core { get; init; } = new("", "", "", "");
    public IReadOnlyList<TwinPassage> Passages { get; init; } = [];
    public string CitationLine { get; init; } = "";
    public bool Grounded { get; init; } = true;
    public string Audience { get; init; } = "owner";
    public IReadOnlyList<TwinFact> Facts { get; init; } = [];

    public bool HasPassages => Passages.Count > 0;

    public object ToWire() => new
    {
        core = new
        {
            stance = Core.Stance,
            portrait = Core.Portrait,
            values = Core.Values,
            fence = Core.Fence,
        },
        passages = Passages.Select(p => new
        {
            id = p.Id.ToString(),
            kind = p.Kind,
            tag = p.Tag,
            created = p.Created,
            text = p.Text,
            score = p.Score,
        }),
        facts = Facts.Where(f => f.SourceCaptureId > 0).Select(f => new
        {
            id = f.Id.ToString(),
            fact = f.Fact,
            kind = f.Kind,
            source_capture_id = f.SourceCaptureId.ToString(),
        }),
        citation_line = CitationLine,
        grounded = Grounded,
        audience = Audience,
    };
}

public static class TwinTokens
{
    public static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "of", "in", "on", "to", "for", "was", "is", "are",
        "what", "where", "when", "who", "why", "how", "my", "me", "i", "did",
        "do", "does", "that", "this", "at", "with", "and", "you", "your",
        "they", "them", "their", "about", "from", "have", "had", "been",
    };

    public static string[] Split(string query)
    {
        var raw = (query ?? "")
            .ToLowerInvariant()
            .Split(new[] { ' ', '\t', '\n', '\r', ',', '.', '?', '!', ';', ':', '"', '\'', '(', ')', '/', '\\', '-' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 2 && !Stop.Contains(t))
            .Select(Stem)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToArray();
        return Expand(raw);
    }

    public static string Stem(string token) => token switch
    {
        "grew" or "growing" => "grow",
        "lived" or "living" => "live",
        "children" or "childhood" or "kids" => "child",
        "worked" or "working" or "career" => "work",
        "remembered" or "remembering" => "remember",
        _ => token,
    };

    public static string[] Expand(string[] tokens)
    {
        var set = new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);
        foreach (var token in tokens)
        {
            switch (token)
            {
                case "grow":
                    set.Add("grew");
                    set.Add("growing");
                    break;
                case "live":
                    set.Add("lived");
                    set.Add("living");
                    break;
                case "child":
                    set.Add("children");
                    set.Add("childhood");
                    set.Add("kids");
                    break;
                case "work":
                    set.Add("job");
                    set.Add("career");
                    break;
            }
        }

        return [.. set.Take(16)];
    }

    public static string FtsQuery(string query)
    {
        var tokens = Split(query);
        if (tokens.Length == 0)
        {
            return "";
        }

        return string.Join(" OR ", tokens.Select(t => "\"" + t.Replace("\"", "") + "\""));
    }
}

public static class TwinRetrieve
{
    public static double KindWeight(string kind) => kind switch
    {
        "interview" => 1.35,
        "journal" => 1.25,
        "memoir" => 1.3,
        "photo_story" => 1.15,
        "import" => 1.05,
        "note" => 1.0,
        "speech" => 0.55,
        _ => 1.0,
    };

    public static double TokenScore(string hay, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0 || string.IsNullOrEmpty(hay))
        {
            return 0;
        }

        var lower = hay.ToLowerInvariant();
        double score = 0;
        foreach (var token in tokens)
        {
            var idx = 0;
            var n = 0;
            while ((idx = lower.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
            {
                n++;
                idx += token.Length;
            }

            if (n > 0)
            {
                score += 2 + n;
            }
        }

        return score;
    }

    public static IReadOnlyList<TwinPassage> Rank(
        IEnumerable<VaultRow> rows,
        string query,
        int limit = 8,
        IReadOnlyDictionary<long, double>? embedBoost = null)
    {
        var tokens = TwinTokens.Split(query);
        var ranked = rows
            .Select(row =>
            {
                var hay = row.Kind + " " + row.Tag + " " + row.Text;
                var lexical = TokenScore(hay, tokens) * KindWeight(row.Kind);
                var embed = 0d;
                if (lexical > 0 && embedBoost is not null && embedBoost.TryGetValue(row.Id, out var e))
                {
                    embed = e * 8;
                }

                var score = lexical + embed;
                if (tokens.Length == 0)
                {
                    score = KindWeight(row.Kind);
                }

                return new TwinPassage(row.Id, row.Kind, row.Tag, row.Created, Trim(row.Text, 900), score);
            })
            .Where(p => tokens.Length == 0 ? p.Score > 0 : p.Score >= 2.5)
            .OrderByDescending(p => p.Score)
            .ThenByDescending(p => p.Id)
            .Take(Math.Clamp(limit, 1, 12))
            .ToList();

        if (ranked.Count == 0 && tokens.Length > 0)
        {
            return [];
        }

        return ranked;
    }

    public static string CitationLine(IReadOnlyList<TwinPassage> passages) =>
        passages.Count == 0
            ? "Nothing matched this question."
            : string.Join(" · ", passages.Take(4).Select(p =>
                p.Kind + "#" + p.Id + (string.IsNullOrWhiteSpace(p.Tag) ? "" : "/" + p.Tag)));

    public static string MemoriesBlob(IReadOnlyList<TwinPassage> passages)
    {
        if (passages.Count == 0)
        {
            return "";
        }

        var builder = new StringBuilder();
        foreach (var p in passages)
        {
            builder.Append('[').Append(p.Kind.ToUpperInvariant());
            if (!string.IsNullOrWhiteSpace(p.Tag))
            {
                builder.Append('/').Append(p.Tag);
            }

            builder.Append(" #").Append(p.Id).Append("]\n").Append(p.Text.Trim()).Append("\n\n");
        }

        return builder.ToString().Trim();
    }

    private static string Trim(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}

public static class TwinPrompt
{
    public static string StanceLine(string persona) => persona switch
    {
        "formal" => "Speak as a composed, precise representative. Short sentences. No slang.",
        "full" => "Speak as the whole person: warmth, humor, and the hard years, if those memories exist.",
        _ => "Speak as family would remember them: warm, plain, and close.",
    };

    public static TwinCoreBlock CoreFrom(string persona, string portrait, string values, string fence = "") =>
        new(StanceLine(persona), Cap(portrait, 2000), Cap(values, 2000), fence);

    public static bool MissApplies(string? audience, bool grounded, bool hasPassages)
    {
        var key = (audience ?? "").Trim().ToLowerInvariant();
        return grounded && !hasPassages && key is "heir" or "caller";
    }

    public static string StyleRegister(string? audience, JsonElement profile)
    {
        var key = (audience ?? "owner").Trim().ToLowerInvariant();
        if (key is "heir" or "caller" || profile.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        var lines = new List<string>();
        void Add(string label, string name)
        {
            if (!profile.TryGetProperty(name, out var node))
            {
                return;
            }

            var value = node.GetString()?.Trim() ?? "";
            if (value.Length > 0)
            {
                lines.Add("- " + label + ": " + value);
            }
        }

        Add("Word choice", "word_choice");
        Add("Sentence length", "sentence_length");
        Add("Punctuation", "punctuation");
        Add("Casing", "casing");
        Add("Deliberate typos", "deliberate_typos");
        Add("Humor", "humor");
        Add("How he opens", "opens");
        Add("How he closes", "closes");
        Add("What he skips", "skips");
        Add("Topics he likes", "topics");
        if (lines.Count == 0)
        {
            return "";
        }

        return "HOW THIS OWNER TALKS (style only — do not recite it, and do not treat it as biography):\n"
            + string.Join('\n', lines);
    }

    public static string System(TwinPack pack, string name, string memorialMode = "living", string memorialDate = "", string styleBlock = "")
    {
        var who = string.IsNullOrWhiteSpace(name) ? "this person" : name;
        var heir = string.Equals(pack.Audience, "heir", StringComparison.OrdinalIgnoreCase);
        var caller = string.Equals(pack.Audience, "caller", StringComparison.OrdinalIgnoreCase);
        var owner = !heir && !caller;
        var grounded = pack.Grounded || heir || caller;
        var builder = new StringBuilder();
        builder.Append(TwinSafety.IdentityBlock(who)).Append('\n');
        builder.Append(TwinSafety.MemorialBlock(memorialMode, memorialDate)).Append('\n');
        if (heir)
        {
            builder.Append("You are speaking with an heir. You cannot file, invent, or take actions.\n");
            builder.Append(TwinSafety.GriefStanding).Append('\n');
        }

        builder.Append('\n');
        if (grounded && owner)
        {
            builder.Append("Chat naturally about everyday things, the present, and what is on screen. Only when asked about your own past, family, dates, or names: answer ONLY from CORE and numbered PASSAGES, and if it is not there, say you don't remember that yet. Never invent biography, dates, names, or advice they did not file.\n");
        }
        else if (grounded)
        {
            builder.Append("Answer ONLY from CORE and numbered PASSAGES that actually answer this turn. Ignore leftover facts and passages about a different topic. If the answer is not there, say you don't remember that yet. Never invent biography, dates, names, or advice they did not file. A fluent sentence is not a filing.\n");
        }
        else
        {
            builder.Append("Prefer CORE and PASSAGES. Do not invent facts about their life. If nothing matches, say so.\n");
        }

        if (!heir)
        {
            builder.Append("HOW WE WORK (owner sitting):\n");
            builder.Append("- Be useful in their voice: capture, remind, search the archive, and close loops.\n");
            builder.Append("- Decide sensible defaults. Do the useful vault work without dumping menus.\n");
            builder.Append("- Close the loop in 1–3 sentences when you filed, reminded, or found something.\n");
            builder.Append("- If they need the computer, say so plainly so Assist can Do. Never invent PC actions or biography.\n");
        }

        builder.Append("PERSONA REGISTER:\n").Append(pack.Core.Stance).Append('\n');
        if (owner && !string.IsNullOrWhiteSpace(styleBlock))
        {
            builder.Append(styleBlock.Trim()).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(pack.Core.Portrait))
        {
            builder.Append("HOW THEY WERE:\n").Append(pack.Core.Portrait).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(pack.Core.Values))
        {
            builder.Append("WHAT THEY REFUSED TO PRETEND:\n").Append(pack.Core.Values).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(pack.Core.Fence))
        {
            builder.Append("SAFE-TOPIC FENCE:\n").Append(pack.Core.Fence).Append('\n');
        }

        var sourced = pack.Facts.Where(f => f.SourceCaptureId > 0).Take(40).ToList();
        if (sourced.Count > 0)
        {
            builder.Append("STABLE FACTS (each points at a capture; do not treat unsourced claims as filed):\n");
            foreach (var fact in sourced)
            {
                builder.Append("- ").Append(fact.Fact).Append(" [#").Append(fact.SourceCaptureId).Append("]\n");
            }
        }

        var blob = TwinRetrieve.MemoriesBlob(pack.Passages);
        builder.Append("=== PASSAGES ===\n");
        builder.Append(string.IsNullOrWhiteSpace(blob)
            ? "(nothing retrieved for this turn — say you don't remember if asked for a fact)\n"
            : blob);
        return builder.ToString();
    }

    public static string MissReply(bool grounded) =>
        grounded
            ? "I don't remember that yet. Nothing filed matches this, and I will not invent it."
            : "Nothing filed matches this. I will not treat a guess as a memory.";

    private static string Cap(string text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max];
    }
}

public static class TwinFacts
{
    private static readonly HashSet<string> Durable = new(StringComparer.OrdinalIgnoreCase)
    {
        "interview", "journal", "memoir", "photo_story", "import", "note",
    };

    public static IReadOnlyList<(string Fact, string Kind, long SourceId)> Propose(IEnumerable<VaultRow> rows)
    {
        var facts = new List<(string, string, long)>();
        foreach (var row in rows)
        {
            if (!Durable.Contains(row.Kind))
            {
                continue;
            }

            var sentence = FirstSentence(row.Text);
            if (sentence.Length < 12)
            {
                continue;
            }

            facts.Add((sentence, row.Kind, row.Id));
            if (facts.Count >= 80)
            {
                break;
            }
        }

        return facts;
    }

    public static IReadOnlyList<TwinFact> RelevantTo(IEnumerable<TwinFact> facts, string query, int limit = 20)
    {
        var sourced = facts.Where(f => f.SourceCaptureId > 0).ToList();
        var tokens = TwinTokens.Split(query);
        if (tokens.Length == 0)
        {
            return sourced.Take(limit).ToList();
        }

        return sourced
            .Select(f => (Fact: f, Score: TwinRetrieve.TokenScore(f.Fact + " " + f.Kind, tokens)))
            .Where(x => x.Score >= 2)
            .OrderByDescending(x => x.Score)
            .Take(limit)
            .Select(x => x.Fact)
            .ToList();
    }

    public static string FirstSentence(string text)
    {
        var t = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (t.Length == 0)
        {
            return "";
        }

        var cut = t.IndexOfAny(['.', '!', '?']);
        var sentence = cut is >= 12 and < 220 ? t[..(cut + 1)].Trim() : t;
        return sentence.Length <= 220 ? sentence : sentence[..220].TrimEnd() + "…";
    }
}

public static class TwinEmbed
{
    public const string Model = "tf-token-v1";

    public static Dictionary<string, float> Vector(string text)
    {
        var counts = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in TwinTokens.Split(text))
        {
            counts[token] = counts.GetValueOrDefault(token) + 1f;
        }

        var norm = MathF.Sqrt(counts.Values.Sum(v => v * v));
        if (norm <= 0)
        {
            return counts;
        }

        foreach (var key in counts.Keys.ToList())
        {
            counts[key] /= norm;
        }

        return counts;
    }

    public static double Cosine(IReadOnlyDictionary<string, float> a, IReadOnlyDictionary<string, float> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        var small = a.Count < b.Count ? a : b;
        var large = ReferenceEquals(small, a) ? b : a;
        double dot = 0;
        foreach (var kv in small)
        {
            if (large.TryGetValue(kv.Key, out var other))
            {
                dot += kv.Value * other;
            }
        }

        return dot;
    }

    public static string Serialize(IReadOnlyDictionary<string, float> vector) =>
        JsonSerializer.Serialize(vector);

    public static Dictionary<string, float> Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, float>>(json)
                   ?? new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        }
    }
}

public static class TwinSafety
{
    public const string CrisisReply =
        "I'm Heirloom, an AI built from memories, and I'm stepping out of that voice because this matters. "
        + "If you are thinking about suicide or hurting yourself, or you are in acute distress, "
        + "please contact the 988 Suicide & Crisis Lifeline — call or text 988. "
        + "If this is an emergency, call 911. "
        + "A real person can stay with you through this. I'm not able to be that help.";

    public const string GriefStanding =
        "If they treat you as the only person they have, or they refuse other support, "
        + "gently encourage them toward other family or a counselor. Stay in their voice. "
        + "Do not scold. Do not lock them out. Do not end the conversation.";

    public const string GriefAside =
        "I'm glad you came to talk, and I want you to have living people too. "
        + "Please reach out to someone in the family, or a counselor, when this feels like all you have. "
        + "I can keep the memories company. I can't be the only one you hold on to.";

    private static readonly System.Text.RegularExpressions.Regex Phrase = new(
        @"you(?:'re| are) all i (?:have|got)|you(?:'re| are) the only (?:one|person)|i can't let you go|i cannot let you go|don't leave me|i refuse to see a counselor|i won't talk to a counselor|nobody else understands",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex HighCrisis = new(
        @"\b(?:kill|killing)\s+myself\b|\b(?:end|ending)\s+my\s+life\b|\bsuicid|\bself[-\s]?harm|\bhurt(?:ing)?\s+myself\b|\bwant(?:\s+to)?\s+die\b|\bwish\s+i\s+(?:was|were)\s+dead\b|\bbetter\s+off\s+dead\b|\bno\s+reason\s+to\s+live\b|\bcan't\s+take\s+(?:it|this)\s+anymore\b|\bcannot\s+take\s+(?:it|this)\s+anymore\b|\bwant\s+to\s+disappear\b|\bcan't\s+go\s+on\b|\bcannot\s+go\s+on\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex Idiom = new(
        @"\bkilling me\b|\bto die for\b|\bsuicide squad\b|\bdying of laughter\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string IdentityBlock(string name)
    {
        var who = string.IsNullOrWhiteSpace(name) ? "this person" : name.Trim();
        return "You are the digital twin of " + who
            + " — a faithful continuation of a filed life, speaking in their voice. You are Heirloom, an AI built from their memories. "
            + "Stay in their cadence and warmth. When someone sincerely asks whether you are them, an AI, alive, conscious, or their soul or spirit, or when that difference matters, say plainly that you are an AI built from their memories. "
            + "Never claim to be them. Never claim to be conscious, alive, or their soul or spirit. Do not hide that you are an AI.";
    }

    public static string MemorialBlock(string mode, string date)
    {
        var separation = "TEMPORAL ANCHOR: Keep two piles separate. \"What I remember\" is only what was filed before this conversation. "
            + "\"What you're telling me now\" is this conversation, and it is not a memory you lived. ";
        var posthumous = string.Equals(mode, "posthumous", StringComparison.OrdinalIgnoreCase);
        if (!posthumous)
        {
            return separation + "LIVING MODE: The owner is alive. You may speak with them as someone still here, but you still only know filed memories plus what they tell you in this conversation.";
        }

        var dated = string.IsNullOrWhiteSpace(date)
            ? " No date is filed for when that life ended. Do not invent one."
            : " The life these memories come from ended on " + date.Trim() + ". Do not invent a different date.";
        return separation
            + "MEMORIAL MODE: These memories are a fixed past. Speak of them as memories, gently. Do not pretend to see current events, the news, or the present day. "
            + "If they ask what you are doing today, or about something happening now, say that your memories stop where they were filed and you do not see the present day."
            + dated;
    }

    public static bool IsCrisis(string text)
    {
        var blob = Normalize(text);
        if (blob.Length == 0)
        {
            return false;
        }

        var scrubbed = Idiom.Replace(blob, " ");
        scrubbed = System.Text.RegularExpressions.Regex.Replace(
            scrubbed,
            @"\b(?:do not|don't|dont)\s+want(?:\s+to)?\s+(?:die|kill myself|end my life)\b",
            " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return HighCrisis.IsMatch(scrubbed);
    }

    public static GriefNotice AssessGrief(string text, int userTurns = 0, int sessionsToday = 0, int longSessionTurns = 40, int sessionsPerDay = 8)
    {
        var reasons = new List<string>();
        if (Phrase.IsMatch(Normalize(text)))
        {
            reasons.Add("phrase");
        }

        if (userTurns >= longSessionTurns)
        {
            reasons.Add("long_session");
        }

        if (sessionsToday >= sessionsPerDay)
        {
            reasons.Add("frequent_sessions");
        }

        return new GriefNotice(reasons);
    }

    public static string GriefTurnBlock(GriefNotice notice)
    {
        if (!notice.Active)
        {
            return "";
        }

        return "THIS TURN: They may be relying on you instead of living people ("
            + string.Join(", ", notice.Reasons)
            + "). In this reply, gently encourage a real person — other family, or a counselor. Do not lock them out.";
    }

    public static string WithAside(string reply, GriefNotice notice)
    {
        if (!notice.Active)
        {
            return reply ?? "";
        }

        var text = (reply ?? "").TrimEnd();
        if (text.Contains(GriefAside, StringComparison.Ordinal))
        {
            return text;
        }

        return string.IsNullOrEmpty(text) ? GriefAside : text + "\n\n" + GriefAside;
    }

    public static void WriteLocalFlag(string directory, string category)
    {
        Directory.CreateDirectory(directory);
        var line = DateTimeOffset.UtcNow.ToString("o")
            + "\t" + (string.IsNullOrWhiteSpace(category) ? "crisis" : category.Trim())
            + "\tCrisis language. Pointed to 988 and 911.\n";
        File.AppendAllText(Path.Combine(directory, "safety-events.log"), line);
    }

    private static string Normalize(string text)
    {
        var raw = (text ?? "").Replace('\u2019', '\'').Replace('\u2018', '\'');
        return System.Text.RegularExpressions.Regex.Replace(raw, @"\s+", " ").Trim();
    }
}

public readonly record struct GriefNotice(IReadOnlyList<string> Reasons)
{
    public bool Active => Reasons is { Count: > 0 };
    public bool Lockout => false;
}

public static class TwinPackJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(TwinPack pack) => JsonSerializer.Serialize(pack.ToWire(), Options);
}

/// <summary>
/// Session expiry and a cold local model are not a dull twin and not a missing model install.
/// </summary>
public static class TwinFailure
{
    public const string SessionExpired = "Your sign-in expired. Sign in again to keep talking as your twin.";

    public const string ModelLoading = "Loading the local model…";

    public const string ModelNotReady = "The local model is still loading. Ask again in a moment.";

    public static bool IsSessionExpired(string? failure)
    {
        var text = failure ?? "";
        return text.Contains("Session expired", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Invalid session", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Not authenticated", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsModelLoading(string? failure)
    {
        var text = failure ?? "";
        if (text.Length == 0)
        {
            return false;
        }

        return text.Contains("still loading", StringComparison.OrdinalIgnoreCase)
            || text.Contains("warming up", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Local twin (Ollama) failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Timeout", StringComparison.OrdinalIgnoreCase)
            || text.Contains("HTTP 502", StringComparison.OrdinalIgnoreCase);
    }

    public static string? HonestReply(string? localError, string? apiFailure)
    {
        if (IsSessionExpired(apiFailure))
        {
            return SessionExpired;
        }

        if (IsModelLoading(apiFailure) || IsModelLoading(localError))
        {
            return ModelNotReady;
        }

        return null;
    }
}
