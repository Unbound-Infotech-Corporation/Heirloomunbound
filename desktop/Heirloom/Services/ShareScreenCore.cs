namespace Heirloom.Services;

public sealed record ShareScreenPlan(
    bool Allowed,
    bool Confirmed,
    bool Sharing,
    bool MayCapture,
    string TwinLead,
    string ConfirmPrompt);

public sealed record ShareScreenIndicator(bool Sharing, bool Visible, string Label, string StopLabel);

/// <summary>
/// Opt-in Share Screen for the chat-first Twin sitting.
/// Captures stay on this computer unless a later external send is confirmed.
/// </summary>
public static class ShareScreenCore
{
    public const string ConfirmPrompt = "Share this screen with your Twin? The picture stays on this computer.";
    public const string IndicatorLabel = "Sharing screen";
    public const string StopLabel = "Stop sharing";

    public static ShareScreenPlan PlanStart(bool allowed, bool confirmed)
    {
        if (!allowed)
        {
            return new ShareScreenPlan(
                false,
                false,
                false,
                false,
                "Share Screen stays off until you opt in. I will not look at this computer until you say so.",
                ConfirmPrompt);
        }

        if (!confirmed)
        {
            return new ShareScreenPlan(
                true,
                false,
                false,
                false,
                "Share Screen is opted in, but I will not capture until you confirm.",
                ConfirmPrompt);
        }

        return new ShareScreenPlan(
            true,
            true,
            true,
            true,
            "Sharing screen. I will look only when you ask, and the picture stays on this computer.",
            "Confirmed. Sharing screen.");
    }

    public static bool MayCapture(bool sharing, bool confirmed) => sharing && confirmed;

    public static bool IsNegatedStop(string? text)
    {
        var normalized = ChatFirstCore.Normalize(text ?? "");
        return normalized.Contains("dont stop sharing", StringComparison.Ordinal)
            || normalized.Contains("don t stop sharing", StringComparison.Ordinal)
            || normalized.Contains("do not stop sharing", StringComparison.Ordinal)
            || normalized.Contains("never stop sharing", StringComparison.Ordinal);
    }

    public static bool IsStopRequest(string? text)
    {
        var normalized = ChatFirstCore.Normalize(text ?? "");
        if (normalized.Length == 0 || IsNegatedStop(text))
        {
            return false;
        }

        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 8)
        {
            return false;
        }

        if (!normalized.Contains("stop sharing", StringComparison.Ordinal)
            && !normalized.Contains("stop share screen", StringComparison.Ordinal))
        {
            return false;
        }

        return words[0] is "stop" or "please" or "can" or "could" or "would" or "hey"
            || normalized.EndsWith(" please", StringComparison.Ordinal);
    }

    public static bool IsLookRequest(string? text)
    {
        var normalized = ChatFirstCore.Normalize(text ?? "");
        return normalized is "can you see my screen" or "look at my screen" or "what is on my screen"
            || normalized.Contains("can you see my screen", StringComparison.Ordinal)
            || normalized.Contains("look at my screen", StringComparison.Ordinal);
    }

    public static bool MaySendCaptureExternally(bool sharing, bool externalConfirmed)
    {
        _ = sharing;
        return externalConfirmed;
    }

    public static ShareScreenIndicator Indicator(bool sharing) =>
        new(sharing, sharing, sharing ? IndicatorLabel : "", sharing ? StopLabel : "");

    public static string LocalVisionPrompt(string? question, string? description)
    {
        var asked = string.IsNullOrWhiteSpace(question) ? "What is on this screen?" : question.Trim();
        var seen = (description ?? "").Trim();
        if (seen.Length == 0)
        {
            return asked;
        }

        return "The owner asked about this computer screen. Use only this local description.\n"
            + "Screen: " + seen + "\n"
            + "Question: " + asked;
    }

    public static string? PickVisionModel(IEnumerable<string>? models)
    {
        foreach (var model in models ?? [])
        {
            var name = (model ?? "").Trim();
            if (name.Contains("vl", StringComparison.OrdinalIgnoreCase)
                || name.Contains("vision", StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return "qwen2.5vl:7b";
    }
}
