namespace Heirloom.Services;

public sealed record CapabilityItem(
    string Id,
    string GroupId,
    string Label,
    string Cue,
    string TwinLead,
    string? DocumentId,
    IReadOnlyList<string> Steps,
    bool OwnerOnly = false);

public sealed record CapabilityGroup(
    string Id,
    string Label,
    IReadOnlyList<CapabilityItem> Items);

public sealed record ChatFirstRoute(
    string Kind,
    string CapabilityId,
    string Source,
    string Cue,
    string TwinLead,
    string? DocumentId,
    bool NeedsConfirm = false);

/// <summary>
/// Chat-first catalog and hybrid routing for Heirloom Unbound.
/// Menu clicks and natural-language cues resolve to the same guided flow.
/// </summary>
public static class ChatFirstCore
{
    public const string KindCapability = "capability";
    public const string KindSettings = "settings";
    public const string KindModels = "models";
    public const string KindBackup = "backup";
    public const string KindWorkstation = "workstation";
    public const string KindGrokBot = "grok-bot";
    public const string KindCursor = "cursor";
    public const string KindByoAi = "byo-ai";
    public const string KindShareScreen = "share-screen";

    public static IReadOnlyList<CapabilityGroup> Groups { get; } =
    [
        new(
            "story",
            "Tell Your Story (Biographer)",
            [
                Item("story", "story", "Tell Your Story (Biographer)", "help me tell my story",
                    "I can sit with you as a biographer. We will go one memory at a time, and nothing is filed until you say so.",
                    "interviewer",
                    ["Choose a chapter, or just start talking.", "I will ask one follow-up from what you already filed.", "You decide what to keep."]),
            ]),
        new(
            "voice",
            "Voice & Avatar",
            [
                Item("voice", "voice", "Voice & Avatar", "help me clone my voice",
                    "We can clone your voice and make a likeness. I will walk you through it here, step by step.",
                    "avatar",
                    ["Record a short, clean sample of your voice.", "Add three photos of you.", "Make a likeness only after those are in."]),
            ]),
        new(
            "vault",
            "Memory Vault",
            [
                Item("vault", "vault", "Memory Vault", "record a memory",
                    "Your Memory Vault holds what you file. Ask does not file. I can help you record a memory now.",
                    "archive",
                    ["Say or type the memory.", "I will show what I heard.", "File this sitting only when you want it kept."]),
            ]),
        new(
            "letters",
            "Letters & Heir Portal",
            [
                Item("letters", "letters", "Letters & Heir Portal", "write a letter for my heirs",
                    "Letters and the heir portal stay in your hands. I can help you write, seal, and decide who receives them.",
                    "letters",
                    ["Name who the letter is for.", "Write it in your words.", "Seal it only when you are ready."],
                    OwnerOnly: true),
            ]),
        new(
            "workstation",
            "Workstation & Add-Ons",
            [
                Item("workstation", "workstation", "Workstation & Add-Ons", "open workstation mode",
                    "Workstation Mode opens the full suite: Assist, Models, Mixer, and the rest. Chat stays here when you come back.",
                    null,
                    ["Turn on Workstation Mode when you want the full studio.", "Assist still works for you, never as you.", "Turn it off to return to this quiet sitting."],
                    OwnerOnly: true),
                Item("grok-bot", "workstation", "Connect Grok Bot", "connect grok bot",
                    "Grok Bot is optional. Nothing leaves this local Twin until you confirm.",
                    null,
                    ["Opt in only if you want outside multi-app help.", "I will show exactly what would leave this computer.", "You confirm before any context is shared."],
                    OwnerOnly: true),
                Item("cursor", "workstation", "Hand off to Cursor", "hand this off to cursor",
                    "Cursor is an optional workstation tool. I can prepare a task brief and a project folder for you.",
                    "code",
                    ["I check whether Cursor is installed.", "I write a structured brief in a project folder.", "You open that folder in Cursor when you are ready."],
                    OwnerOnly: true),
                Item("byo-ai", "workstation", "Ask another AI (BYO)", "ask another ai",
                    "Bring Your Own AI is optional. Nothing leaves this local Twin until you confirm.",
                    null,
                    ["Opt in only if you already have a paid AI account.", "Add the key in Settings. It stays in Credential Locker.", "You confirm before any prompt leaves this local Twin."],
                    OwnerOnly: true),
                Item("share-screen", "workstation", "Share Screen", "share my screen",
                    "Share Screen stays off until you opt in. The picture stays on this computer.",
                    null,
                    ["Turn Share Screen on only when you want the Twin to look.", "Confirm before the first capture.", "Stop sharing when you are done."],
                    OwnerOnly: true),
            ]),
    ];

    public static IReadOnlyList<CapabilityItem> AllItems { get; } =
        Groups.SelectMany(g => g.Items).ToList();

    public static CapabilityItem? ById(string? id) =>
        AllItems.FirstOrDefault(item => item.Id.Equals(id ?? "", StringComparison.OrdinalIgnoreCase));

    public static ChatFirstRoute FromMenu(string capabilityId)
    {
        var item = ById(capabilityId) ?? throw new ArgumentOutOfRangeException(nameof(capabilityId), capabilityId, "Unknown capability.");
        return RouteFor(item, "menu");
    }

    public static ChatFirstRoute? TryRoute(string? text)
    {
        var raw = (text ?? "").Trim();
        if (raw.Length == 0)
        {
            return null;
        }

        var n = Normalize(raw);

        if (IsMatch(n, "open settings", "open setting", "go to settings", "show settings"))
        {
            return new ChatFirstRoute(KindSettings, "settings", "language", raw, "Settings stay in the File menu until you need them. I can open them now.", "settings");
        }

        if (IsMatch(n, "models and storage", "models & storage", "open models", "choose a model tier"))
        {
            return new ChatFirstRoute(KindModels, "models", "language", raw, "I can recommend a talking mind from this computer's memory, with Standard as the quality floor.", "models");
        }

        if (IsMatch(n, "open backup", "backup my vault", "make a backup", "back up my vault"))
        {
            return new ChatFirstRoute(KindBackup, "backup", "language", raw, "Backup stays with you. I can open Setup Center so you can keep a copy of this vault.", "setup");
        }

        if (IsMatch(n, "workstation mode", "open workstation", "open workstation mode"))
        {
            return RouteFor(ById("workstation")!, "language");
        }

        if (IsMatch(n, "connect grok bot", "connect grok", "use grok bot"))
        {
            return RouteFor(ById("grok-bot")!, "language") with { NeedsConfirm = true };
        }

        if (IsMatch(n, "hand this off to cursor", "open cursor", "handoff to cursor", "build an app in cursor", "cursor workstation"))
        {
            return RouteFor(ById("cursor")!, "language") with { NeedsConfirm = true };
        }

        if (IsMatch(n, "ask another ai", "bring your own ai", "use my openai key", "ask claude", "ask grok", "ask gemini"))
        {
            return RouteFor(ById("byo-ai")!, "language") with { NeedsConfirm = true };
        }

        if (ShareScreenCore.IsStopRequest(raw)
            || (!n.Contains("do not stop sharing", StringComparison.Ordinal)
                && !n.Contains("don t stop sharing", StringComparison.Ordinal)
                && !n.Contains("never stop sharing", StringComparison.Ordinal)
                && IsMatch(n, "share my screen", "can you see my screen", "share screen", "look at my screen", "stop sharing")))
        {
            var route = RouteFor(ById("share-screen")!, "language");
            return ShareScreenCore.IsStopRequest(raw)
                ? route with { NeedsConfirm = false, TwinLead = "Stopped sharing. I cannot see this screen." }
                : route with { NeedsConfirm = true };
        }

        if (IsMatch(n, "clone my voice", "help me clone my voice", "voice clone", "make a likeness", "voice and avatar"))
        {
            return RouteFor(ById("voice")!, "language");
        }

        if (IsMatch(n, "tell my story", "help me tell my story", "interview me", "tell your story", "help me tell my story"))
        {
            return RouteFor(ById("story")!, "language");
        }

        if (IsMatch(n, "record a memory", "open memory vault", "file a memory", "open the vault", "open archive"))
        {
            return RouteFor(ById("vault")!, "language");
        }

        if (IsMatch(n, "write a letter", "open heir portal", "letters and heir portal", "write a sealed letter"))
        {
            return RouteFor(ById("letters")!, "language");
        }

        return null;
    }

    /// <summary>Enter sends the sitting. Shift+Enter keeps a newline.</summary>
    public static bool EnterSends(bool enterPressed, bool shiftHeld) => enterPressed && !shiftHeld;

    public static bool SameFlow(ChatFirstRoute menu, ChatFirstRoute language) =>
        menu.CapabilityId == language.CapabilityId
        && menu.Kind == language.Kind
        && menu.DocumentId == language.DocumentId
        && menu.TwinLead == language.TwinLead;

    public static string Normalize(string text)
    {
        var chars = text.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) ? c : ' ').ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static CapabilityItem Item(
        string id,
        string groupId,
        string label,
        string cue,
        string twinLead,
        string? documentId,
        IReadOnlyList<string> steps,
        bool OwnerOnly = false) =>
        new(id, groupId, label, cue, twinLead, documentId, steps, OwnerOnly);

    private static ChatFirstRoute RouteFor(CapabilityItem item, string source) =>
        new(
            item.Id is "workstation" ? KindWorkstation
                : item.Id is "grok-bot" ? KindGrokBot
                : item.Id is "cursor" ? KindCursor
                : item.Id is "byo-ai" ? KindByoAi
                : item.Id is "share-screen" ? KindShareScreen
                : KindCapability,
            item.Id,
            source,
            item.Cue,
            item.TwinLead,
            item.DocumentId,
            NeedsConfirm: item.Id is "grok-bot" or "cursor" or "byo-ai" or "share-screen");

    private static readonly HashSet<string> RequestStarts = new(StringComparer.Ordinal)
    {
        "help", "open", "record", "clone", "connect", "hand", "make", "write", "tell", "show", "go", "start", "please", "choose",
        "ask", "share", "look", "stop", "use", "bring",
    };

    private static bool IsMatch(string normalized, params string[] phrases)
    {
        foreach (var phrase in phrases)
        {
            var needle = Normalize(phrase);
            if (needle.Length == 0)
            {
                continue;
            }

            if (normalized == needle)
            {
                return true;
            }

            if (!ContainsWholePhrase(normalized, needle))
            {
                continue;
            }

            var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length <= 8 || RequestStarts.Contains(words[0]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsWholePhrase(string haystack, string needle) =>
        (" " + haystack + " ").Contains(" " + needle + " ", StringComparison.Ordinal);
}
